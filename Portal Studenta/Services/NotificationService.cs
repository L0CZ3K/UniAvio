using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;
using Portal_Studenta.Models;

#if IOS || MACCATALYST
using Foundation;
using UserNotifications;
#elif ANDROID
using Android.App;
using Android.Content;
using Portal_Studenta.Platforms.Android;
#elif WINDOWS
using System.Diagnostics;
using Portal_Studenta.Platforms.Windows;
#endif

namespace Portal_Studenta.Services
{
    public class NotificationService : IDisposable
    {
        public const string PrefNotificationsEnabled = "notifications_enabled";
        public const string PrefNotifyCancellations = "notify_cancellations";
        public const string PrefNotifyRoomChanges = "notify_room_changes";
        public const string PrefNotifyReschedules = "notify_reschedules";
        public const string PrefNotifyAnnouncements = "notify_announcements";
        public const string PrefNotifyDevAnnouncements = "notify_dev_announcements";
        public const string PrefNotifyStarostaAnnouncements = "notify_starosta_announcements";
        public const string PrefNotifyUpcomingClasses = "notify_upcoming_classes";
        public const string PrefNotifyPolls = "notify_polls";
        public const string PrefReminderMinutes = "notify_reminder_minutes";
        public const string PrefAndroidNotifPermissionRequested = "android_notif_perm_requested";

        public event Action<string, string>? OnInAppNotification;

        private static readonly object _pendingRouteLock = new();
        private static string? _pendingNavigationRoute;
        public static event Action<string>? OnNotificationNavigateRequested;

        private readonly SemaphoreSlim _reminderSyncLock = new(1, 1);
#if WINDOWS
        private readonly InProcessReminderScheduler _windowsReminderScheduler;
#endif
        private string? _lastSyncedFingerprint;
        private int _disposed;

        /// <summary>
        /// Określa, czy aplikacja działa na systemie Windows (tryb unpackaged <c>WindowsPackageType=None</c>).
        /// </summary>
        public bool IsWindowsPlatform =>
#if WINDOWS
            true;
#else
            false;
#endif

        /// <summary>
        /// Określa, czy bieżąca platforma wspiera natywne powiadomienia systemowe
        /// (w tym na Windowsie w trybie unpackaged przez Windows App SDK, o ile WpnService
        /// i ustawienia systemu pozwalają na wyświetlanie toastów).
        /// </summary>
        public bool SupportsNativeSystemNotifications
        {
            get
            {
#if IOS || MACCATALYST || ANDROID
                return true;
#elif WINDOWS
                return WindowsNotificationHelper.IsNativeToastAvailable();
#else
                return false;
#endif
            }
        }

        public bool IsEnabled
        {
            get => Preferences.Default.Get(PrefNotificationsEnabled, true);
            set => Preferences.Default.Set(PrefNotificationsEnabled, value);
        }

        public bool NotifyUpcomingClasses
        {
            get => Preferences.Default.Get(PrefNotifyUpcomingClasses, true);
            set => Preferences.Default.Set(PrefNotifyUpcomingClasses, value);
        }

        public bool NotifyPolls
        {
            get => Preferences.Default.Get(PrefNotifyPolls, true);
            set => Preferences.Default.Set(PrefNotifyPolls, value);
        }

        public int ReminderMinutes
        {
            get => Preferences.Default.Get(PrefReminderMinutes, 15);
            set => Preferences.Default.Set(PrefReminderMinutes, value);
        }

        public bool NotifyCancellations
        {
            get => Preferences.Default.Get(PrefNotifyCancellations, true);
            set => Preferences.Default.Set(PrefNotifyCancellations, value);
        }

        public bool NotifyRoomChanges
        {
            get => Preferences.Default.Get(PrefNotifyRoomChanges, true);
            set => Preferences.Default.Set(PrefNotifyRoomChanges, value);
        }

        public bool NotifyReschedules
        {
            get => Preferences.Default.Get(PrefNotifyReschedules, true);
            set => Preferences.Default.Set(PrefNotifyReschedules, value);
        }

        public bool NotifyAnnouncements
        {
            get => Preferences.Default.Get(PrefNotifyAnnouncements, true);
            set => Preferences.Default.Set(PrefNotifyAnnouncements, value);
        }

        public bool NotifyDevAnnouncements
        {
            get => Preferences.Default.Get(PrefNotifyDevAnnouncements, true);
            set => Preferences.Default.Set(PrefNotifyDevAnnouncements, value);
        }

        public bool NotifyStarostaAnnouncements
        {
            get => Preferences.Default.Get(PrefNotifyStarostaAnnouncements, true);
            set => Preferences.Default.Set(PrefNotifyStarostaAnnouncements, value);
        }

#if IOS || MACCATALYST
        public static readonly ForegroundNotificationDelegate NotificationDelegate = new ForegroundNotificationDelegate();
#endif

        public NotificationService()
        {
#if IOS || MACCATALYST
            try
            {
                UNUserNotificationCenter.Current.Delegate = NotificationDelegate;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] Delegate setup error: {ex.Message}");
            }
#elif ANDROID
            try
            {
                AndroidNotificationHelper.EnsureNotificationChannels(Android.App.Application.Context);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] Android channel init error: {ex.Message}");
            }
#elif WINDOWS
            _windowsReminderScheduler = new InProcessReminderScheduler(HandleWindowsReminderDueAsync);
            try
            {
                WindowsNotificationHelper.Initialize(out _);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] Windows notification init error: {ex.Message}");
            }
#endif
        }

        /// <summary>
        /// Przekazuje zwalidowaną trasę docelową po kliknięciu powiadomienia systemowego do aktywnego layoutu Blazor
        /// lub buforuje ją do czasu zamontowania komponentu <c>MainLayout</c>.
        /// </summary>
        public static void DispatchNotificationRoute(string? rawRoute)
        {
            var normalized = NotificationScheduleLogic.TryNormalizeNavigationRoute(rawRoute);
            if (string.IsNullOrEmpty(normalized))
            {
                return;
            }

            Action<string>? handlers;
            lock (_pendingRouteLock)
            {
                handlers = OnNotificationNavigateRequested;
                if (handlers == null)
                {
                    _pendingNavigationRoute = normalized;
                    return;
                }

                _pendingNavigationRoute = null;
            }

            foreach (var handler in handlers.GetInvocationList().OfType<Action<string>>())
            {
                try
                {
                    handler(normalized);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[NotificationService] Navigation dispatch error: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Pobiera i czyści zbuforowaną trasę nawigacji z kliknięcia powiadomienia podczas zimnego startu aplikacji.
        /// </summary>
        public static string? ConsumePendingNavigationRoute()
        {
            lock (_pendingRouteLock)
            {
                var route = _pendingNavigationRoute;
                _pendingNavigationRoute = null;
                return route;
            }
        }

        /// <summary>
        /// Zeruje plakietkę (badge) na ikonie aplikacji na iOS i macOS.
        /// </summary>
        public static async Task ClearBadgeAsync()
        {
#if IOS || MACCATALYST
            try
            {
                if (OperatingSystem.IsIOSVersionAtLeast(17) || OperatingSystem.IsMacCatalystVersionAtLeast(17))
                {
                    var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    UNUserNotificationCenter.Current.SetBadgeCount((nint)0, error =>
                    {
                        if (error != null)
                        {
                            Console.WriteLine($"[NotificationService] SetBadgeCount(0) error: {error.LocalizedDescription}");
                            tcs.TrySetResult(false);
                        }
                        else
                        {
                            tcs.TrySetResult(true);
                        }
                    });
                    await tcs.Task.ConfigureAwait(false);
                }
#if IOS
                else
                {
                    await MainThread.InvokeOnMainThreadAsync(() =>
                    {
#pragma warning disable CA1422
                        UIKit.UIApplication.SharedApplication.ApplicationIconBadgeNumber = 0;
#pragma warning restore CA1422
                    }).ConfigureAwait(false);
                }
#endif
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] ClearBadgeAsync error: {ex.Message}");
            }
#else
            await Task.CompletedTask;
#endif
        }

        public async Task<bool> EnsurePermissionRequestedAsync()
        {
#if IOS || MACCATALYST
            try
            {
                var tcs = new TaskCompletionSource<UNAuthorizationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
                UNUserNotificationCenter.Current.GetNotificationSettings(settings =>
                {
                    tcs.TrySetResult(settings.AuthorizationStatus);
                });
                var status = await tcs.Task.ConfigureAwait(false);
                if (status == UNAuthorizationStatus.NotDetermined)
                {
                    return await RequestPermissionAsync().ConfigureAwait(false);
                }

                return status == UNAuthorizationStatus.Authorized
                    || status == UNAuthorizationStatus.Provisional
                    || status == UNAuthorizationStatus.Ephemeral;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] EnsurePermissionRequestedAsync error: {ex.Message}");
                return false;
            }
#elif ANDROID
            try
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(33))
                {
                    var status = await MainThread.InvokeOnMainThreadAsync(async () =>
                        await Permissions.CheckStatusAsync<Permissions.PostNotifications>()).ConfigureAwait(false);
                    if (status == PermissionStatus.Granted)
                    {
                        return true;
                    }

                    if (Preferences.Default.Get(PrefAndroidNotifPermissionRequested, false))
                    {
                        return false;
                    }

                    return await RequestPermissionAsync().ConfigureAwait(false);
                }

                return AndroidNotificationHelper.CanPostNotifications(Android.App.Application.Context);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] Android EnsurePermission error: {ex.Message}");
                return false;
            }
#elif WINDOWS
            await Task.CompletedTask;
            return WindowsNotificationHelper.Initialize(out _);
#else
            await Task.CompletedTask;
            return false;
#endif
        }

        public async Task<bool> RequestPermissionAsync()
        {
#if IOS || MACCATALYST
            try
            {
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    var center = UNUserNotificationCenter.Current;
                    center.Delegate = NotificationDelegate;
                    center.RequestAuthorization(
                        UNAuthorizationOptions.Alert | UNAuthorizationOptions.Sound | UNAuthorizationOptions.Badge,
                        (granted, error) =>
                        {
                            if (error != null)
                            {
                                Console.WriteLine($"[NotificationService] Authorization error: {error.LocalizedDescription}");
                            }
                            tcs.TrySetResult(granted);
                        });
                }).ConfigureAwait(false);
                var result = await tcs.Task.ConfigureAwait(false);
                IsEnabled = result;
                return result;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] RequestPermissionAsync error: {ex.Message}");
                return false;
            }
#elif ANDROID
            try
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(33))
                {
                    Preferences.Default.Set(PrefAndroidNotifPermissionRequested, true);
                    var status = await MainThread.InvokeOnMainThreadAsync(async () =>
                        await Permissions.RequestAsync<Permissions.PostNotifications>()).ConfigureAwait(false);
                    bool granted = status == PermissionStatus.Granted;
                    IsEnabled = granted;
                    return granted;
                }

                bool enabled = AndroidNotificationHelper.CanPostNotifications(Android.App.Application.Context);
                IsEnabled = enabled;
                return enabled;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] Android RequestPermission error: {ex.Message}");
                return false;
            }
#elif WINDOWS
            await Task.CompletedTask;
            return WindowsNotificationHelper.Initialize(out _);
#else
            await Task.CompletedTask;
            return false;
#endif
        }

        private void InvokeInAppNotificationSafely(string title, string body)
        {
            try
            {
                OnInAppNotification?.Invoke(title, body);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] In-app notification handler error: {ex.Message}");
            }
        }

        public async Task<bool> SendNotificationAsync(
            string title,
            string body,
            NotificationCategory category = NotificationCategory.ScheduleChange,
            string? route = null)
        {
            if (!IsEnabled) return false;

            string targetRoute = NotificationScheduleLogic.TryNormalizeNavigationRoute(route)
                ?? NotificationScheduleLogic.GetDefaultRoute(category);

#if IOS || MACCATALYST
            InvokeInAppNotificationSafely(title, body);
            try
            {
                var center = UNUserNotificationCenter.Current;
                center.Delegate = NotificationDelegate;

                var settingsTcs = new TaskCompletionSource<UNNotificationSettings>(TaskCreationOptions.RunContinuationsAsynchronously);
                center.GetNotificationSettings(settings => settingsTcs.TrySetResult(settings));
                var settings = await settingsTcs.Task.ConfigureAwait(false);

                bool isAuthorized = settings.AuthorizationStatus == UNAuthorizationStatus.Authorized
                    || settings.AuthorizationStatus == UNAuthorizationStatus.Provisional
                    || settings.AuthorizationStatus == UNAuthorizationStatus.Ephemeral;
                if (!isAuthorized)
                {
                    Console.WriteLine($"[NotificationService] Pominięto natywne powiadomienie (status uprawnień: {settings.AuthorizationStatus}).");
                    return false;
                }

                var content = new UNMutableNotificationContent
                {
                    Title = title,
                    Body = body,
                    Sound = UNNotificationSound.Default,
                    Badge = 1,
                    UserInfo = NSDictionary.FromObjectAndKey(
                        new NSString(targetRoute),
                        new NSString(NotificationScheduleLogic.RouteUserInfoKey))
                };

                // null trigger oznacza natychmiastowe doręczenie powiadomienia
                var request = UNNotificationRequest.FromIdentifier(Guid.NewGuid().ToString(), content, null);

                var addTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                center.AddNotificationRequest(request, (error) =>
                {
                    if (error != null)
                    {
                        Console.WriteLine($"[NotificationService] Błąd dodawania powiadomienia: {error.LocalizedDescription}");
                        addTcs.TrySetResult(false);
                    }
                    else
                    {
                        Console.WriteLine($"[NotificationService] Powiadomienie wysłane pomyślnie: {title}");
                        addTcs.TrySetResult(true);
                    }
                });

                return await addTcs.Task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] SendNotification error: {ex.Message}");
                return false;
            }
#elif ANDROID
            InvokeInAppNotificationSafely(title, body);
            try
            {
                var context = Android.App.Application.Context;
                if (!AndroidNotificationHelper.CanPostNotifications(context))
                {
                    Console.WriteLine("[NotificationService] Brak uprawnień POST_NOTIFICATIONS lub wyłączone powiadomienia w ustawieniach systemu.");
                    return false;
                }

                string channelId = NotificationScheduleLogic.GetAndroidChannelId(category);
                int notifId = AndroidNotificationHelper.NextImmediateNotificationId(context);
                return AndroidNotificationHelper.ShowNotification(context, notifId, channelId, title, body, targetRoute);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] Android SendNotification error: {ex.Message}");
                return false;
            }
#elif WINDOWS
            await Task.CompletedTask;
            if (WindowsNotificationHelper.TryShowNativeToast(title, body, targetRoute, out var failureReason))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(failureReason))
            {
                Debug.WriteLine($"[NotificationService] Windows fallback na baner in-app: {failureReason}");
                Console.WriteLine($"[NotificationService] Windows fallback na baner in-app: {failureReason}");
            }

            InvokeInAppNotificationSafely(title, body);
            return false;
#else
            InvokeInAppNotificationSafely(title, body);
            await Task.CompletedTask;
            return false;
#endif
        }

        public void NotifyLessonCanceled(Lesson lesson, string? reason = null)
        {
            if (!IsEnabled || !NotifyCancellations) return;
            var (title, body) = NotificationMessageLogic.FormatLessonCanceled(lesson, reason, DateTime.Now);
            _ = SendNotificationAsync(title, body, NotificationCategory.ScheduleChange, NotificationScheduleLogic.RouteSchedule);
        }

        public void NotifyLessonRoomChanged(Lesson lesson, string newRoom)
        {
            if (!IsEnabled || !NotifyRoomChanges) return;
            var (title, body) = NotificationMessageLogic.FormatLessonRoomChanged(lesson, newRoom, DateTime.Now);
            _ = SendNotificationAsync(title, body, NotificationCategory.ScheduleChange, NotificationScheduleLogic.RouteSchedule);
        }

        public void NotifyLessonRescheduled(Lesson lesson, DateTime newStart, DateTime newEnd)
        {
            if (!IsEnabled || !NotifyReschedules) return;
            var (title, body) = NotificationMessageLogic.FormatLessonRescheduled(lesson, newStart, newEnd);
            _ = SendNotificationAsync(title, body, NotificationCategory.ScheduleChange, NotificationScheduleLogic.RouteSchedule);
        }

        public void NotifyUrgentAnnouncement(AnnouncementItem announcement)
        {
            if (!IsEnabled || !NotifyAnnouncements) return;

            var isDev = announcement.IsSystem;
            if (isDev)
            {
                if (!NotifyDevAnnouncements) return;
            }
            else
            {
                if (!NotifyStarostaAnnouncements) return;
            }

            var (title, body) = NotificationMessageLogic.FormatAnnouncement(announcement);
            _ = SendNotificationAsync(title, body, NotificationCategory.Announcement, NotificationScheduleLogic.RouteAnnouncements);
        }

        public void NotifyNewPoll(GroupPoll poll)
        {
            if (!IsEnabled || !NotifyPolls || poll == null) return;
            var (title, body) = NotificationMessageLogic.FormatNewPoll(poll);
            _ = SendNotificationAsync(title, body, NotificationCategory.Poll, NotificationScheduleLogic.RouteHome);
        }

        public const string KnownGroupPollsPrefKey = "known_group_polls";
        public const string PollsBaselineGroupPrefKey = "notif_baseline_group_polls";

        public static void MarkPollAsKnown(string? pollId)
        {
            if (string.IsNullOrWhiteSpace(pollId)) return;
            try
            {
                var knownPollsRaw = Preferences.Default.Get(KnownGroupPollsPrefKey, "");
                var knownPolls = (knownPollsRaw ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
                if (knownPolls.Add(pollId))
                {
                    Preferences.Default.Set(KnownGroupPollsPrefKey, string.Join(";", knownPolls.TakeLast(60)));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[NotificationService] MarkPollAsKnown error: {ex.Message}");
            }
        }

        public void ProcessIncomingGroupPolls(string? groupCode, IEnumerable<GroupPoll>? polls)
        {
            if (string.IsNullOrWhiteSpace(groupCode) || polls == null) return;

            try
            {
                var normalizedGroup = FirebaseService.SanitizeKey(groupCode).ToUpperInvariant();
                var knownPollsRaw = Preferences.Default.Get(KnownGroupPollsPrefKey, "");
                var knownPolls = (knownPollsRaw ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
                var baselineGroup = Preferences.Default.Get(PollsBaselineGroupPrefKey, string.Empty);

                var pollsById = polls
                    .Where(p => p != null && !string.IsNullOrWhiteSpace(p.Id))
                    .GroupBy(p => p.Id, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

                var (toNotify, updatedBaseline, _) = NotificationScheduleLogic.EvaluateGroupNotificationBatch(
                    normalizedGroup,
                    baselineGroup,
                    knownPolls,
                    pollsById.Keys,
                    canCommitBaseline: true);

                foreach (var id in toNotify)
                {
                    if (pollsById.TryGetValue(id, out var poll) && !poll.IsClosed)
                    {
                        NotifyNewPoll(poll);
                    }
                }

                if (!string.Equals(baselineGroup, updatedBaseline, StringComparison.OrdinalIgnoreCase))
                {
                    Preferences.Default.Set(PollsBaselineGroupPrefKey, updatedBaseline);
                }
                Preferences.Default.Set(KnownGroupPollsPrefKey, string.Join(";", knownPolls.TakeLast(100)));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[NotificationService] ProcessIncomingGroupPolls error: {ex.Message}");
            }
        }

        public async Task ScheduleClassReminderAsync(Lesson lesson, int? minutesBefore = null)
        {
            if (Volatile.Read(ref _disposed) != 0 || !IsEnabled || !NotifyUpcomingClasses || lesson == null || lesson.IsCanceled) return;

            int minutes = minutesBefore ?? ReminderMinutes;
            var triggerTime = lesson.Start.AddMinutes(-minutes);
            var secondsFromNow = (triggerTime - DateTime.Now).TotalSeconds;
            if (secondsFromNow <= NotificationScheduleLogic.MinLeadSeconds) return;

            _lastSyncedFingerprint = null;

            string safeTitle = string.IsNullOrWhiteSpace(lesson.Title) ? "Zajęcia" : lesson.Title.Trim();
            string safeType = string.IsNullOrWhiteSpace(lesson.Type) ? "Zajęcia" : lesson.Type.Trim();
            string safePlace = string.IsNullOrWhiteSpace(lesson.Place) ? "Brak sali" : lesson.Place.Trim();
            string reqId = NotificationScheduleLogic.BuildReminderRequestId(lesson);
            string title = $"⏰ Zaraz zajęcia: {safeTitle}";
            string body = $"Zajęcia {safeType} o godz. {lesson.Start:HH:mm} w sali: {safePlace}";

#if IOS || MACCATALYST
            try
            {
                await AddAppleReminderRequestAsync(
                    UNUserNotificationCenter.Current,
                    reqId,
                    title,
                    body,
                    triggerTime,
                    NotificationScheduleLogic.RouteSchedule).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] Błąd planowania przypomnienia o zajęciach: {ex.Message}");
            }
#elif ANDROID
            try
            {
                int notifId = NotificationScheduleLogic.ComputeDeterministicNotificationId(reqId);
                var singlePlan = new[]
                {
                    new ScheduledClassReminder(
                        reqId,
                        notifId,
                        ScheduleLogic.GetLessonKey(lesson),
                        title,
                        body,
                        lesson.Start,
                        triggerTime,
                        safePlace,
                        safeType)
                };
                var persisted = NotificationScheduleLogic.ToPersistedAlarms(singlePlan);
                if (persisted.Count > 0)
                {
                    AndroidNotificationHelper.UpsertSingleAlarm(Android.App.Application.Context, persisted[0]);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] Błąd planowania przypomnienia Android: {ex.Message}");
            }
            await Task.CompletedTask;
#elif WINDOWS
            int notifId = NotificationScheduleLogic.ComputeDeterministicNotificationId(reqId);
            _windowsReminderScheduler.UpsertReminder(new ScheduledClassReminder(
                reqId,
                notifId,
                ScheduleLogic.GetLessonKey(lesson),
                title,
                body,
                lesson.Start,
                triggerTime,
                safePlace,
                safeType));
            await Task.CompletedTask;
#else
            await Task.CompletedTask;
#endif
        }

        public void CancelClassReminder(Lesson? lesson)
        {
            if (lesson == null) return;

            _lastSyncedFingerprint = null;

#if IOS || MACCATALYST
            try
            {
                var ids = new List<string>(4);
                if (lesson.Start != default)
                {
                    ids.Add(NotificationScheduleLogic.BuildReminderRequestId(lesson, lesson.Start));
                    ids.Add($"lesson_alarm_{lesson.Id}_{lesson.Start:yyyyMMddHHmm}");
                }
                if (lesson.OriginalStart != default && lesson.OriginalStart != lesson.Start)
                {
                    ids.Add(NotificationScheduleLogic.BuildReminderRequestId(lesson, lesson.OriginalStart));
                    ids.Add($"lesson_alarm_{lesson.Id}_{lesson.OriginalStart:yyyyMMddHHmm}");
                }
                if (ids.Count > 0)
                {
                    UNUserNotificationCenter.Current.RemovePendingNotificationRequests(ids.Distinct(StringComparer.Ordinal).ToArray());
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] Błąd anulowania przypomnienia o zajęciach: {ex.Message}");
            }
#elif ANDROID
            try
            {
                var notifIds = CollectDeterministicReminderIds(lesson);
                if (notifIds.Length > 0)
                {
                    AndroidNotificationHelper.RemoveAlarmsByIds(Android.App.Application.Context, notifIds);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] Błąd anulowania przypomnienia Android: {ex.Message}");
            }
#elif WINDOWS
            var notifIds = CollectDeterministicReminderIds(lesson);
            if (notifIds.Length > 0)
            {
                _windowsReminderScheduler.RemoveRemindersByIds(notifIds);
            }
#endif
        }

#if ANDROID || WINDOWS
        private static int[] CollectDeterministicReminderIds(Lesson lesson)
        {
            var notifIds = new List<int>(2);
            if (lesson.Start != default)
            {
                var reqId = NotificationScheduleLogic.BuildReminderRequestId(lesson, lesson.Start);
                notifIds.Add(NotificationScheduleLogic.ComputeDeterministicNotificationId(reqId));
            }
            if (lesson.OriginalStart != default && lesson.OriginalStart != lesson.Start)
            {
                var origReqId = NotificationScheduleLogic.BuildReminderRequestId(lesson, lesson.OriginalStart);
                notifIds.Add(NotificationScheduleLogic.ComputeDeterministicNotificationId(origReqId));
            }
            return notifIds.Count > 1 ? notifIds.Distinct().ToArray() : notifIds.ToArray();
        }
#endif

        /// <summary>
        /// Synchronizuje systemową kolejkę przypomnień przed zajęciami z pełnym planem zajęć
        /// (USOS + wydarzenia prywatne + wydarzenia Starosty), z deduplikacją po fingerprincie SHA-256
        /// i usuwaniem nieaktualnych wpisów. Zwraca <c>true</c>, gdy kolejka systemowa uległa zmianie.
        /// </summary>
        public async Task<bool> SyncUpcomingClassRemindersAsync(IEnumerable<Lesson>? allEvents, bool force = false, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;

            bool lockAcquired = false;
            try
            {
                await _reminderSyncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                lockAcquired = true;
                if (Volatile.Read(ref _disposed) != 0) return false;

                bool enabled = IsEnabled;
                bool upcomingEnabled = NotifyUpcomingClasses;
                int minutes = ReminderMinutes;

                var plan = NotificationScheduleLogic.BuildReminderPlan(
                    allEvents,
                    DateTime.Now,
                    minutes,
                    enabled,
                    upcomingEnabled);

                var fingerprint = NotificationScheduleLogic.ComputeScheduleFingerprint(
                    enabled,
                    upcomingEnabled,
                    minutes,
                    plan);

                if (!force && string.Equals(_lastSyncedFingerprint, fingerprint, StringComparison.Ordinal))
                {
                    return false;
                }

#if IOS || MACCATALYST
                var center = UNUserNotificationCenter.Current;
                var existingIds = await GetPendingAppleNotificationIdsAsync(center).ConfigureAwait(false);
                var staleIds = NotificationScheduleLogic.GetStaleReminderIds(existingIds, plan);
                if (staleIds.Count > 0)
                {
                    center.RemovePendingNotificationRequests(staleIds.ToArray());
                }

                bool allAdded = true;
                foreach (var item in plan)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    double secondsFromNow = (item.TriggerAt - DateTime.Now).TotalSeconds;
                    if (secondsFromNow <= NotificationScheduleLogic.MinLeadSeconds)
                    {
                        continue;
                    }

                    bool added = await AddAppleReminderRequestAsync(
                        center,
                        item.RequestId,
                        item.Title,
                        item.Body,
                        item.TriggerAt,
                        NotificationScheduleLogic.RouteSchedule).ConfigureAwait(false);
                    if (!added)
                    {
                        allAdded = false;
                    }
                }

                if (allAdded)
                {
                    _lastSyncedFingerprint = fingerprint;
                }
                return staleIds.Count > 0 || plan.Count > 0;
#elif ANDROID
                AndroidNotificationHelper.SyncAlarms(Android.App.Application.Context, plan);
                _lastSyncedFingerprint = fingerprint;
                return true;
#elif WINDOWS
                _windowsReminderScheduler.ReplacePlan(plan);
                _lastSyncedFingerprint = fingerprint;
                return true;
#else
                _lastSyncedFingerprint = fingerprint;
                return false;
#endif
            }
            catch (System.OperationCanceledException)
            {
                throw;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] Błąd synchronizacji kolejki przypomnień: {ex.Message}");
                return false;
            }
            finally
            {
                if (lockAcquired)
                {
                    try { _reminderSyncLock.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }

        /// <summary>
        /// Usuwa wszystkie zaplanowane przypomnienia o zajęciach z kolejki systemowej i resetuje cache fingerprintu.
        /// </summary>
        public async Task CancelAllScheduledRemindersAsync(CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) != 0) return;

            bool lockAcquired = false;
            try
            {
                await _reminderSyncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                lockAcquired = true;
                _lastSyncedFingerprint = null;

#if IOS || MACCATALYST
                var center = UNUserNotificationCenter.Current;
                var existingIds = await GetPendingAppleNotificationIdsAsync(center).ConfigureAwait(false);
                var reminderIds = existingIds
                    .Where(id => id.StartsWith(NotificationScheduleLogic.ReminderIdPrefix, StringComparison.Ordinal))
                    .ToArray();
                if (reminderIds.Length > 0)
                {
                    center.RemovePendingNotificationRequests(reminderIds);
                }
#elif ANDROID
                AndroidNotificationHelper.CancelAllAlarms(Android.App.Application.Context);
#elif WINDOWS
                _windowsReminderScheduler.Clear();
#endif
            }
            catch (System.OperationCanceledException)
            {
                throw;
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NotificationService] Błąd czyszczenia wszystkich przypomnień: {ex.Message}");
            }
            finally
            {
                if (lockAcquired)
                {
                    try { _reminderSyncLock.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }

        public Task ScheduleUpcomingClassRemindersAsync(IEnumerable<Lesson> lessons)
            => SyncUpcomingClassRemindersAsync(lessons, force: false);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            bool lockAcquired = false;
            try
            {
                lockAcquired = _reminderSyncLock.Wait(TimeSpan.FromSeconds(2));
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                if (lockAcquired)
                {
                    try { _reminderSyncLock.Release(); } catch (ObjectDisposedException) { }
                }
            }

            _reminderSyncLock.Dispose();
#if WINDOWS
            _windowsReminderScheduler.Dispose();
#endif
            GC.SuppressFinalize(this);
        }

#if WINDOWS
        private async Task HandleWindowsReminderDueAsync(ScheduledClassReminder reminder)
        {
            if (Volatile.Read(ref _disposed) != 0 || !IsEnabled || !NotifyUpcomingClasses)
            {
                return;
            }

            await SendNotificationAsync(
                reminder.Title,
                reminder.Body,
                NotificationCategory.ClassReminder,
                NotificationScheduleLogic.RouteSchedule).ConfigureAwait(false);
        }
#endif

#if IOS || MACCATALYST
        private static async Task<string[]> GetPendingAppleNotificationIdsAsync(UNUserNotificationCenter center)
        {
            var tcs = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            center.GetPendingNotificationRequests(requests =>
            {
                var ids = requests == null
                    ? Array.Empty<string>()
                    : requests
                        .Select(r => r?.Identifier)
                        .Where(id => !string.IsNullOrEmpty(id))
                        .Cast<string>()
                        .ToArray();
                tcs.TrySetResult(ids);
            });
            return await tcs.Task.ConfigureAwait(false);
        }

        private static async Task<bool> AddAppleReminderRequestAsync(
            UNUserNotificationCenter center,
            string requestId,
            string title,
            string body,
            DateTime triggerAtLocal,
            string route)
        {
            string targetRoute = NotificationScheduleLogic.TryNormalizeNavigationRoute(route)
                ?? NotificationScheduleLogic.RouteSchedule;

            var content = new UNMutableNotificationContent
            {
                Title = title,
                Body = body,
                Sound = UNNotificationSound.Default,
                Badge = 1,
                UserInfo = NSDictionary.FromObjectAndKey(
                    new NSString(targetRoute),
                    new NSString(NotificationScheduleLogic.RouteUserInfoKey))
            };

            var dateComponents = new NSDateComponents
            {
                Year = triggerAtLocal.Year,
                Month = triggerAtLocal.Month,
                Day = triggerAtLocal.Day,
                Hour = triggerAtLocal.Hour,
                Minute = triggerAtLocal.Minute,
                Second = triggerAtLocal.Second
            };
            var trigger = UNCalendarNotificationTrigger.CreateTrigger(dateComponents, repeats: false);
            var request = UNNotificationRequest.FromIdentifier(requestId, content, trigger);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            center.AddNotificationRequest(request, error =>
            {
                if (error != null)
                {
                    Console.WriteLine($"[NotificationService] Błąd dodawania przypomnienia ({requestId}): {error.LocalizedDescription}");
                    tcs.TrySetResult(false);
                }
                else
                {
                    tcs.TrySetResult(true);
                }
            });
            return await tcs.Task.ConfigureAwait(false);
        }
#endif
    }

#if IOS || MACCATALYST
    public class ForegroundNotificationDelegate : UNUserNotificationCenterDelegate
    {
        public override void WillPresentNotification(
            UNUserNotificationCenter center,
            UNNotification notification,
            Action<UNNotificationPresentationOptions> completionHandler)
        {
            try
            {
                var options = UNNotificationPresentationOptions.Sound | UNNotificationPresentationOptions.Badge;
                if (UIKit.UIDevice.CurrentDevice.CheckSystemVersion(14, 0))
                {
                    options |= UNNotificationPresentationOptions.Banner | UNNotificationPresentationOptions.List;
                }
                else
                {
                    options |= UNNotificationPresentationOptions.Alert;
                }
                completionHandler(options);
            }
            catch
            {
                completionHandler(UNNotificationPresentationOptions.Sound);
            }
        }

        public override void DidReceiveNotificationResponse(
            UNUserNotificationCenter center,
            UNNotificationResponse response,
            Action completionHandler)
        {
            try
            {
                var userInfo = response?.Notification?.Request?.Content?.UserInfo;
                if (userInfo != null)
                {
                    using var key = new NSString(NotificationScheduleLogic.RouteUserInfoKey);
                    var routeObj = userInfo.ObjectForKey(key);
                    if (routeObj is NSString routeStr)
                    {
                        NotificationService.DispatchNotificationRoute(routeStr.ToString());
                    }
                }

                _ = NotificationService.ClearBadgeAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ForegroundNotificationDelegate] DidReceiveNotificationResponse error: {ex.Message}");
            }
            finally
            {
                try
                {
                    completionHandler?.Invoke();
                }
                catch
                {
                }
            }
        }
    }
#endif
}
