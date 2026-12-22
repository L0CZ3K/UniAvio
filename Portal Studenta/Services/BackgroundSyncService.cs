using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui.Networking;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Centralny koordynator okresowej synchronizacji danych (Firebase, USOS, ankiety, notatki)
    /// i zdarzeń odświeżania UI oparty o pojedynczy <see cref="PeriodicTimer"/>.
    /// </summary>
    public sealed class BackgroundSyncService : IDisposable
    {
        private const int SubscriptionPollTickInterval = 5;

        private readonly ScheduleService _scheduleService;
        private readonly FirebaseService _firebaseService;
        private readonly AppState _appState;
        private readonly UsosApiService? _usosApiService;
        private readonly UsosAuthService? _usosAuthService;
        private readonly AnnouncementService? _announcementService;
        private readonly NotificationService? _notificationService;
        private readonly BackgroundSyncScheduler _scheduler;

        private readonly SemaphoreSlim _pollsLock = new(1, 1);
        private readonly SemaphoreSlim _usosRefreshLock = new(1, 1);
        private string _latestPollsGroupCode = "";
        private int _disposed;

        public BackgroundSyncService(
            ScheduleService scheduleService,
            FirebaseService firebaseService,
            AppState appState,
            UsosApiService? usosApiService = null,
            UsosAuthService? usosAuthService = null,
            AnnouncementService? announcementService = null,
            NotificationService? notificationService = null)
        {
            _scheduleService = scheduleService ?? throw new ArgumentNullException(nameof(scheduleService));
            _firebaseService = firebaseService ?? throw new ArgumentNullException(nameof(firebaseService));
            _appState = appState ?? throw new ArgumentNullException(nameof(appState));
            _usosApiService = usosApiService;
            _usosAuthService = usosAuthService;
            _announcementService = announcementService;
            _notificationService = notificationService;

            _scheduler = new BackgroundSyncScheduler(
                TimeSpan.FromSeconds(15),
                IsOnline,
                HandleUiTick,
                RunNetworkSyncCycleAsync,
                resumeRefreshCooldown: TimeSpan.FromSeconds(18),
                onImmediateResumeSync: RunImmediateResumeSyncCycleAsync);
        }

        public event Action? OnUiTick;
        public event Action? OnMinuteTick;
        public event Action<IReadOnlyList<GroupPoll>>? OnPollsUpdated;
        public event Func<CancellationToken, Task>? OnNotesSyncRequested;
        public event Action<bool>? OnAppPauseStateChanged;

        public IReadOnlyList<GroupPoll> LatestPolls { get; private set; } = Array.Empty<GroupPoll>();

        public bool IsAppPaused => _scheduler.IsPaused;

        public bool IsOnline() => NetworkStatusHelper.IsInternetAvailable();

        public void Start() => _scheduler.Start();

        public void Stop() => _scheduler.Stop();

        public void Pause()
        {
            if (_scheduler.Pause())
            {
                InvokePauseStateChanged(true);
            }
        }

        public void Resume(bool triggerImmediateRefresh = false)
        {
            bool wasPaused = _scheduler.IsPaused;
            _scheduler.Resume(triggerImmediateRefresh);
            if (wasPaused && !_scheduler.IsPaused)
            {
                InvokePauseStateChanged(false);
            }
        }

        public void ClearCachedState()
        {
            LatestPolls = Array.Empty<GroupPoll>();
            _latestPollsGroupCode = "";
        }

        public bool HasCachedPollsForCurrentGroup()
        {
            return !string.IsNullOrWhiteSpace(_appState.GroupCode)
                && string.Equals(_latestPollsGroupCode, _appState.GroupCode, StringComparison.OrdinalIgnoreCase)
                && LatestPolls.Count > 0;
        }

        public async Task<IReadOnlyList<GroupPoll>> RefreshPollsNowAsync(CancellationToken ct = default)
        {
            var groupCode = _appState.GroupCode;
            if (string.IsNullOrWhiteSpace(groupCode))
            {
                LatestPolls = Array.Empty<GroupPoll>();
                _latestPollsGroupCode = "";
                InvokePollsUpdated(LatestPolls);
                return LatestPolls;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return LatestPolls;
            }

            if (!IsOnline())
            {
                return HasCachedPollsForCurrentGroup() ? LatestPolls : Array.Empty<GroupPoll>();
            }

            bool pollsLockAcquired = false;
            try
            {
                pollsLockAcquired = await _pollsLock.WaitAsync(0, ct);
            }
            catch (ObjectDisposedException)
            {
                return LatestPolls;
            }

            if (!pollsLockAcquired)
            {
                return LatestPolls;
            }

            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return LatestPolls;
                }

                groupCode = _appState.GroupCode;
                if (string.IsNullOrWhiteSpace(groupCode))
                {
                    LatestPolls = Array.Empty<GroupPoll>();
                    _latestPollsGroupCode = "";
                    InvokePollsUpdated(LatestPolls);
                    return LatestPolls;
                }

                var polls = await _firebaseService.GetGroupPollsAsync(groupCode);
                LatestPolls = polls;
                _latestPollsGroupCode = groupCode;
                _notificationService?.ProcessIncomingGroupPolls(groupCode, polls);
                InvokePollsUpdated(LatestPolls);
                return LatestPolls;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BackgroundSyncService] Błąd pobierania ankiet: {ex.Message}");
                return LatestPolls;
            }
            finally
            {
                try
                {
                    _pollsLock.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public async Task TriggerHourlyUsosRefreshIfNeededAsync(CancellationToken ct = default)
        {
            if (Volatile.Read(ref _disposed) != 0 || !IsOnline() || _usosApiService == null || _scheduleService.HasUsosAuthError || _scheduleService.IsCacheFresh)
            {
                return;
            }

            if (_usosAuthService != null && !await _usosAuthService.IsAuthenticatedAsync())
            {
                return;
            }

            bool refreshLockAcquired = false;
            try
            {
                refreshLockAcquired = await _usosRefreshLock.WaitAsync(0, ct);
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (!refreshLockAcquired)
            {
                return;
            }

            try
            {
                if (Volatile.Read(ref _disposed) != 0 || _scheduleService.IsCacheFresh || _scheduleService.HasUsosAuthError)
                {
                    return;
                }

                var thisMonday = ScheduleLogic.GetMondayOfWeek(DateTime.Today);
                await _scheduleService.EnsureDataLoadedAsync(_usosApiService, thisMonday, 14, force: true, cancellationToken: ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (UnauthorizedAccessException authEx)
            {
                Console.WriteLine($"[BackgroundSyncService] Sesja USOS wygasła podczas odświeżania w tle: {authEx.Message}");
                UsosAuthService.NotifySessionExpired();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BackgroundSyncService] Błąd godzinnego odświeżania USOS w tle: {ex.Message}");
            }
            finally
            {
                try
                {
                    _usosRefreshLock.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private void HandleUiTick(long tick)
        {
            InvokeActionSafely(OnUiTick, "OnUiTick");
            if (tick % 4 == 0)
            {
                InvokeActionSafely(OnMinuteTick, "OnMinuteTick");
            }
        }

        private async Task RunNetworkSyncCycleAsync(long tick, CancellationToken ct)
        {
            // Co 15s: synchronizacja notatek, tylko gdy widok Notatek aktywnie subskrybuje
            await InvokeNotesSyncHandlersAsync(ct);

            // Co 30s: synchronizacja chmurowych zmian planu oraz ankiet
            if (tick % 2 == 0)
            {
                await _scheduleService.SyncCloudEventsAsync(ct);

                if (!string.IsNullOrWhiteSpace(_appState.GroupCode) && (OnPollsUpdated != null || _notificationService != null))
                {
                    await RefreshPollsNowAsync(ct);
                }
            }

            // Co 75s: rzadszy polling aktywnych subskrypcji Firebase dla oszczędzania baterii
            if (tick % SubscriptionPollTickInterval == 0)
            {
                await _firebaseService.PollActiveSubscriptionsAsync(ct);
            }

            // Co 60s: sprawdzenie ogłoszeń grupy oraz godzinnego okna ważności cache USOS
            if (tick % 4 == 0)
            {
                if (_announcementService != null && !string.IsNullOrWhiteSpace(_appState.GroupCode))
                {
                    try
                    {
                        await _announcementService.GetAnnouncementsAsync();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[BackgroundSyncService] Błąd synchronizacji ogłoszeń: {ex.Message}");
                    }
                }

                if (_scheduleService.IsLoaded && !_scheduleService.IsCacheFresh && !_scheduleService.HasUsosAuthError)
                {
                    await TriggerHourlyUsosRefreshIfNeededAsync(ct);
                }
            }
        }

        private async Task RunImmediateResumeSyncCycleAsync(CancellationToken ct)
        {
            HandleUiTick(0);

            await _scheduleService.SyncCloudEventsAsync(ct);
            await _firebaseService.PollActiveSubscriptionsAsync(ct);

            if (OnPollsUpdated != null && !string.IsNullOrWhiteSpace(_appState.GroupCode))
            {
                await RefreshPollsNowAsync(ct);
            }

            await InvokeNotesSyncHandlersAsync(ct);

            if (_scheduleService.IsLoaded && !_scheduleService.IsCacheFresh && !_scheduleService.HasUsosAuthError)
            {
                await TriggerHourlyUsosRefreshIfNeededAsync(ct);
            }
        }

        private async Task InvokeNotesSyncHandlersAsync(CancellationToken ct)
        {
            var notesHandlers = OnNotesSyncRequested;
            if (notesHandlers == null) return;

            foreach (var handler in notesHandlers.GetInvocationList().OfType<Func<CancellationToken, Task>>())
            {
                try
                {
                    await handler(ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[BackgroundSyncService] Błąd synchronizacji notatek: {ex.Message}");
                }
            }
        }

        private void InvokePauseStateChanged(bool isPaused)
        {
            var handlers = OnAppPauseStateChanged;
            if (handlers == null) return;

            foreach (var handler in handlers.GetInvocationList().OfType<Action<bool>>())
            {
                try
                {
                    handler(isPaused);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[BackgroundSyncService] Błąd obsługi OnAppPauseStateChanged: {ex.Message}");
                }
            }
        }

        private void InvokePollsUpdated(IReadOnlyList<GroupPoll> polls)
        {
            var handlers = OnPollsUpdated;
            if (handlers == null) return;

            foreach (var handler in handlers.GetInvocationList().OfType<Action<IReadOnlyList<GroupPoll>>>())
            {
                try
                {
                    handler(polls);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[BackgroundSyncService] Błąd obsługi OnPollsUpdated: {ex.Message}");
                }
            }
        }

        private static void InvokeActionSafely(Action? multicast, string eventName)
        {
            if (multicast == null) return;

            foreach (var handler in multicast.GetInvocationList().OfType<Action>())
            {
                try
                {
                    handler();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[BackgroundSyncService] Błąd obsługi {eventName}: {ex.Message}");
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _scheduler.Dispose();
            _pollsLock.Dispose();
            _usosRefreshLock.Dispose();
        }
    }
}
