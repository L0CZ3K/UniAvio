using Portal_Studenta.Models;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Maui.Storage;

namespace Portal_Studenta.Services
{
    public partial class ScheduleService : IDisposable
    {
        private readonly FirebaseService? _firebaseService;
        private readonly AppState? _appState;
        private readonly ProfileService? _profileService;
        private readonly NotificationService? _notificationService;

        private readonly object _collectionsLock = new();
        private readonly SemaphoreSlim _diskIoLock = new(1, 1);
        private readonly CoalescingAsyncRunner _cloudSyncRunner = new();
        private int _disposed;

        private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        private List<Lesson> _lessons = new();
        private List<Lesson> _godModeLessons = new();
        public List<Lesson> CustomEvents { get; set; } = new();
        private Dictionary<string, LessonModification> _modifications = new(StringComparer.OrdinalIgnoreCase);

        private const string KnownLessonNotificationsPrefKey = "known_lesson_notifications";
        internal const string ScheduleBaselineGroupPrefKey = "notif_baseline_group_schedule";
        internal const string AnnouncementsBaselineGroupPrefKey = "notif_baseline_group_announcements";
        internal const string PollsBaselineGroupPrefKey = "notif_baseline_group_polls";
        private const int MaxKnownLessonNotifications = 500;
        private bool _knownLessonNotificationsLoaded;
        private readonly List<string> _knownLessonNotificationOrder = new();
        private readonly HashSet<string> _knownLessonNotificationSet = new(StringComparer.Ordinal);
        private readonly HashSet<string> _deferredColdStartEventKeys = new(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, string> _lecturersCache = new();
        private bool _requiresTitleCacheRefresh;
        private DateTime? _lastGodModeFetchTime;

        public bool IsLoaded { get; private set; } = false;
        public bool IsGodModeLoaded
        {
            get
            {
                lock (_collectionsLock)
                {
                    return _godModeLessons.Any();
                }
            }
        }
        public event Action? OnScheduleLoaded;

        public const int CacheValidityMinutes = 60;

        public bool IsGodModeFresh(DateTime start, int days)
        {
            lock (_collectionsLock)
            {
                return _godModeLessons.Any(l => l.Start >= start && l.Start < start.AddDays(days)) &&
                       _lastGodModeFetchTime.HasValue &&
                       (DateTime.UtcNow - _lastGodModeFetchTime.Value).TotalMinutes < 30;
            }
        }

        public DateTime? LastUsosFetchTime
        {
            get
            {
                var raw = Preferences.Default.Get("usos_schedule_last_fetch_utc", string.Empty);
                if (DateTime.TryParse(raw, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt))
                {
                    return dt;
                }
                return null;
            }
            set
            {
                if (value.HasValue)
                {
                    Preferences.Default.Set("usos_schedule_last_fetch_utc", value.Value.ToString("O"));
                }
                else
                {
                    Preferences.Default.Remove("usos_schedule_last_fetch_utc");
                }
            }
        }

        public bool IsCacheFresh
        {
            get
            {
                lock (_collectionsLock)
                {
                    return ScheduleLogic.IsCacheFresh(_lessons.Count, LastUsosFetchTime, DateTime.UtcNow, CacheValidityMinutes);
                }
            }
        }

        public string? LastUsosErrorMessage { get; private set; }
        public bool HasUsosAuthError { get; private set; }

        private readonly SemaphoreSlim _loadLock = new(1, 1);

        private static string ModificationsFilePath => Path.Combine(FileSystem.AppDataDirectory, "schedule_modifications.json");
        private static string CacheFilePath => Path.Combine(FileSystem.AppDataDirectory, "usos_schedule_cache.json");
        private static string CustomEventsFilePath => Path.Combine(FileSystem.AppDataDirectory, "custom_events_cache.json");
        private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

        private string _lastSyncedGroupCode = "";

        public ScheduleService(
            FirebaseService? firebaseService = null,
            AppState? appState = null,
            ProfileService? profileService = null,
            NotificationService? notificationService = null)
        {
            _firebaseService = firebaseService;
            _appState = appState;
            _profileService = profileService;
            _notificationService = notificationService;

            if (_appState != null)
            {
                _lastSyncedGroupCode = _appState.GroupCode;
                _appState.OnChange += OnAppStateChanged;
                _appState.OnGroupCodeMigrated += OnGroupCodeMigrated;
            }

            LoadModificationsFromDisk();
            LoadCustomEventsFromDisk();
            LoadCacheFromDisk();
            if (!IsLoaded && CustomEvents.Count > 0)
            {
                TriggerReminderSyncInBackground();
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await SyncCloudEventsAsync();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ScheduleService] Background sync error: {ex.Message}");
                }
            });
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            if (_appState != null)
            {
                _appState.OnChange -= OnAppStateChanged;
                _appState.OnGroupCodeMigrated -= OnGroupCodeMigrated;
            }

            lock (_pendingWritesLock)
            {
                _pendingDiskWrites.Clear();
                Interlocked.Increment(ref _diskClearEpoch);
            }

            bool diskLockAcquired = false;
            try
            {
                diskLockAcquired = _diskIoLock.Wait(TimeSpan.FromSeconds(2));
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                if (diskLockAcquired)
                {
                    try { _diskIoLock.Release(); } catch (ObjectDisposedException) { }
                }
            }

            _diskIoLock.Dispose();
            _loadLock.Dispose();
            GC.SuppressFinalize(this);
        }

        private void OnAppStateChanged()
        {
            var curGroup = _appState?.GroupCode ?? "";
            if (string.IsNullOrEmpty(curGroup))
            {
                if (!string.IsNullOrEmpty(_lastSyncedGroupCode))
                {
                    _lastSyncedGroupCode = "";
                    PurgeGroupScheduleData();
                }
            }
            else if (curGroup != _lastSyncedGroupCode)
            {
                if (!string.IsNullOrEmpty(_lastSyncedGroupCode))
                {
                    PurgeGroupScheduleData();
                }
                _lastSyncedGroupCode = curGroup;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await SyncCloudEventsAsync();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[ScheduleService] Błąd synchronizacji po zmianie grupy: {ex.Message}");
                    }
                });
            }
        }

        private void OnGroupCodeMigrated(string oldCode, string newCode)
        {
            MigrateActiveGroupCode(oldCode, newCode);
        }

        /// <summary>
        /// Przenosi lokalny stan grupy i baseline powiadomień podczas zmiany ID pokoju (bez czyszczenia modyfikacji i bez wysypu powiadomień).
        /// </summary>
        public void MigrateActiveGroupCode(string? oldGroupCode, string? newGroupCode)
        {
            var normalizedOld = string.IsNullOrWhiteSpace(oldGroupCode)
                ? string.Empty
                : FirebaseService.SanitizeKey(oldGroupCode).ToUpperInvariant();
            var normalizedNew = string.IsNullOrWhiteSpace(newGroupCode)
                ? string.Empty
                : FirebaseService.SanitizeKey(newGroupCode).ToUpperInvariant();

            if (string.IsNullOrEmpty(normalizedNew) || string.Equals(normalizedOld, normalizedNew, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            lock (_collectionsLock)
            {
                _lastSyncedGroupCode = normalizedNew;
                EnsureKnownLessonNotificationsLoadedLocked();
                bool knownChanged = false;

                foreach (var kvp in _modifications)
                {
                    var m = kvp.Value;
                    if (m == null) continue;

                    bool belongsToOldGroup = m.IsGroupModification
                        || (!string.IsNullOrEmpty(normalizedOld) && string.Equals(m.GroupCode, normalizedOld, StringComparison.OrdinalIgnoreCase));
                    if (!belongsToOldGroup) continue;

                    m.GroupCode = normalizedNew;
                    if (m.HasNonTaskModifications())
                    {
                        var sig = NotificationScheduleLogic.BuildLessonNotificationSignature(
                            kvp.Key,
                            m.IsCanceled,
                            m.ModifiedStart ?? m.OriginalStart,
                            m.ModifiedPlace);
                        if (RecordKnownLessonNotificationSignatureLocked(sig, persist: false))
                        {
                            knownChanged = true;
                        }
                    }
                }

                if (knownChanged)
                {
                    SaveKnownLessonNotificationsLocked();
                }
            }

            try
            {
                Preferences.Default.Set(ScheduleBaselineGroupPrefKey, normalizedNew);
                Preferences.Default.Set(AnnouncementsBaselineGroupPrefKey, normalizedNew);
                Preferences.Default.Set(PollsBaselineGroupPrefKey, normalizedNew);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ScheduleService] MigrateActiveGroupCode prefs error: {ex.Message}");
            }

            SaveModificationsToDisk();
        }

        public void PurgeGroupScheduleData()
        {
            try
            {
                try
                {
                    Preferences.Default.Remove(ScheduleBaselineGroupPrefKey);
                    Preferences.Default.Remove(AnnouncementsBaselineGroupPrefKey);
                    Preferences.Default.Remove(PollsBaselineGroupPrefKey);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[ScheduleService] Clear baseline prefs error: {ex.Message}");
                }

                lock (_collectionsLock)
                {
                    _deferredColdStartEventKeys.Clear();
                    // 1. Usuń wszystkie wydarzenia starosty z grupy (STAR) oraz modyfikacje grupowe
                    CustomEvents.RemoveAll(c => !c.IsPersonal || c.Type == "STAR");

                    // 2. Usuń modyfikacje należące do grupy z pamięci (zachowaj prywatne zadania/kolokwia studenta)
                    var groupKeys = _modifications.Values
                        .Where(m => m.IsGroupModification || !string.IsNullOrEmpty(m.GroupCode))
                        .Select(m => m.LessonKey)
                        .ToList();
                    foreach (var gk in groupKeys)
                    {
                        if (_modifications.TryGetValue(gk, out var m))
                        {
                            if (m.HasExam && m.GetEffectiveIsExamGlobal())
                            {
                                m.ClearTaskOrExam(clearExamOnly: true);
                            }
                            if (m.HasTask && m.GetEffectiveIsTaskGlobal())
                            {
                                m.ClearTaskOrExam(clearExamOnly: false);
                            }
                            if (m.IsGroupModification)
                            {
                                m.IsCanceled = false;
                                m.CancelReason = null;
                                m.ModifiedStart = null;
                                m.ModifiedEnd = null;
                                m.ModifiedPlace = null;
                                m.IsGroupModification = false;
                            }
                            m.GroupCode = null;

                            if (!m.HasActiveModifications())
                            {
                                _modifications.Remove(gk);
                            }
                        }
                    }

                    // 3. Przywróć czysty plan z USOS (z pliku cache lub pamięci) i zresetuj stan odwołania
                    if (File.Exists(CacheFilePath))
                    {
                        try
                        {
                            var json = File.ReadAllText(CacheFilePath);
                            var cached = JsonSerializer.Deserialize<List<Lesson>>(json);
                            if (cached != null && cached.Any())
                            {
                                _lessons = cached;
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[ScheduleService] Błąd wczytywania cache planu: {ex.Message}");
                        }
                    }

                    // ZAWSZE resetujemy odwołania grupowe, aby przywrócić zajęcia do stanu pierwotnego
                    foreach (var l in _lessons)
                    {
                        l.IsCanceled = false;
                        if (l.OriginalStart != default) l.Start = l.OriginalStart;
                        if (l.OriginalEnd != default) l.End = l.OriginalEnd;
                        if (!string.IsNullOrEmpty(l.OriginalPlace)) l.Place = l.OriginalPlace;
                        l.HasExam = false;
                        l.ExamDetails = string.Empty;
                        l.IsExamGlobal = false;
                        l.ExamAuthorId = string.Empty;
                        l.HasTask = false;
                        l.TaskDetails = string.Empty;
                        l.IsTaskGlobal = false;
                        l.TaskAuthorId = string.Empty;
                        if (!l.IsPersonal && l.Type != "STAR" && l.Type != "WŁASNE")
                        {
                            l.IsHighPriority = false;
                        }
                    }

                    ApplyModificationsLocked(_lessons);
                }

                SaveCustomEventsToDisk();
                SaveModificationsToDisk();
                SaveCacheToDisk();
                TriggerReminderSyncInBackground();
                OnScheduleLoaded?.Invoke();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ScheduleService] Błąd czyszczenia danych grupy: {ex.Message}");
            }
        }

        public string GetCurrentUserKey()
        {
            return _firebaseService != null
                ? _firebaseService.ResolveCurrentUserUid(_profileService)
                : FirebaseService.ResolveAuthorizedUserUid(null, _profileService?.StudentNumber);
        }

        private static void DeleteFileIfExists(string path)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        /// <summary>
        /// Czyści historię wysłanych powiadomień o zmianach w planie zajęć (pamięć oraz <see cref="Preferences"/>).
        /// </summary>
        public void ClearKnownLessonNotifications()
        {
            lock (_collectionsLock)
            {
                _knownLessonNotificationOrder.Clear();
                _knownLessonNotificationSet.Clear();
                _knownLessonNotificationsLoaded = false;
            }

            try
            {
                Preferences.Default.Remove(KnownLessonNotificationsPrefKey);
                Preferences.Default.Remove(ScheduleBaselineGroupPrefKey);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ScheduleService] ClearKnownLessonNotifications error: {ex.Message}");
            }
        }

        private void TriggerReminderSyncInBackground(bool force = false)
        {
            if (_notificationService == null || IsDisposed)
            {
                return;
            }

            var snapshot = GetAllEvents();
            _ = Task.Run(async () =>
            {
                try
                {
                    if (IsDisposed) return;
                    await _notificationService.SyncUpcomingClassRemindersAsync(snapshot, force).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ScheduleService] Błąd synchronizacji przypomnień: {ex.Message}");
                }
            });
        }

        public void Clear()
        {
            ClearKnownLessonNotifications();

            lock (_collectionsLock)
            {
                _deferredColdStartEventKeys.Clear();
                _lessons.Clear();
                _godModeLessons.Clear();
                CustomEvents.Clear();
                _modifications.Clear();
                _lecturersCache.Clear();
                _requiresTitleCacheRefresh = false;
                IsLoaded = false;
                LastUsosFetchTime = null;
                _lastGodModeFetchTime = null;
                HasUsosAuthError = false;
                LastUsosErrorMessage = null;
            }

            lock (_pendingWritesLock)
            {
                _pendingDiskWrites.Clear();
                Interlocked.Increment(ref _diskClearEpoch);
            }

            if (IsDisposed) return;

            bool diskLockAcquired = false;
            try
            {
                _diskIoLock.Wait();
                diskLockAcquired = true;

                lock (_pendingWritesLock)
                {
                    _pendingDiskWrites.Clear();
                    Interlocked.Increment(ref _diskClearEpoch);
                }

                DeleteFileIfExists(CacheFilePath);
                DeleteFileIfExists(CacheFilePath + ".tmp");
                DeleteFileIfExists(ModificationsFilePath);
                DeleteFileIfExists(ModificationsFilePath + ".tmp");
                DeleteFileIfExists(CustomEventsFilePath);
                DeleteFileIfExists(CustomEventsFilePath + ".tmp");
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ScheduleService] Clear cache files error: {ex.Message}");
            }
            finally
            {
                if (diskLockAcquired)
                {
                    try { _diskIoLock.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }

        public static string GetLessonKey(Lesson l)
        {
            return ScheduleLogic.GetLessonKey(l);
        }

        public List<Lesson> GetPreparedData(bool godMode = false)
        {
            lock (_collectionsLock)
            {
                if (godMode && _godModeLessons.Any())
                {
                    return _godModeLessons.ToList();
                }
                return _lessons.ToList();
            }
        }

        public List<Lesson> GetAllEvents(bool godMode = false)
        {
            lock (_collectionsLock)
            {
                var baseList = (godMode && _godModeLessons.Any()) ? _godModeLessons : _lessons;
                return baseList.Concat(CustomEvents).OrderBy(l => l.Start).ToList();
            }
        }

        /// <summary>
        /// Zwraca plan USOS połączony wyłącznie z prywatnymi wydarzeniami osobistymi studenta
        /// (używane w wymuszonym trybie USOS, gdy student nie należy do żadnej grupy Starosty).
        /// </summary>
        public List<Lesson> GetUsosWithPersonalEvents(bool godMode = false)
        {
            lock (_collectionsLock)
            {
                var baseList = (godMode && _godModeLessons.Any()) ? _godModeLessons : _lessons;
                return ScheduleLogic.SelectScheduleEvents(baseList, CustomEvents, showModified: false, hasGroup: false);
            }
        }
    }
}
