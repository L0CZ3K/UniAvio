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
        private readonly ScheduleService _scheduleService;
        private readonly FirebaseService _firebaseService;
        private readonly AppState _appState;
        private readonly UsosApiService? _usosApiService;
        private readonly UsosAuthService? _usosAuthService;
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
            UsosAuthService? usosAuthService = null)
        {
            _scheduleService = scheduleService ?? throw new ArgumentNullException(nameof(scheduleService));
            _firebaseService = firebaseService ?? throw new ArgumentNullException(nameof(firebaseService));
            _appState = appState ?? throw new ArgumentNullException(nameof(appState));
            _usosApiService = usosApiService;
            _usosAuthService = usosAuthService;

            _scheduler = new BackgroundSyncScheduler(
                TimeSpan.FromSeconds(15),
                IsOnline,
                HandleUiTick,
                RunNetworkSyncCycleAsync);
        }

        public event Action? OnUiTick;
        public event Action? OnMinuteTick;
        public event Action<IReadOnlyList<GroupPoll>>? OnPollsUpdated;
        public event Func<CancellationToken, Task>? OnNotesSyncRequested;

        public IReadOnlyList<GroupPoll> LatestPolls { get; private set; } = Array.Empty<GroupPoll>();

        public bool IsOnline()
        {
            try
            {
                return Connectivity.Current.NetworkAccess == NetworkAccess.Internet;
            }
            catch
            {
                return true;
            }
        }

        public void Start() => _scheduler.Start();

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

                int diff = (7 + (DateTime.Today.DayOfWeek - DayOfWeek.Monday)) % 7;
                var thisMonday = DateTime.Today.AddDays(-diff);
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
            var notesHandlers = OnNotesSyncRequested;
            if (notesHandlers != null)
            {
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

            // Co 30s: synchronizacja chmurowych zmian planu, aktywnych subskrypcji Firebase oraz ankiet
            if (tick % 2 == 0)
            {
                await _scheduleService.SyncCloudEventsAsync(ct);
                await _firebaseService.PollActiveSubscriptionsAsync(ct);

                if (OnPollsUpdated != null && !string.IsNullOrWhiteSpace(_appState.GroupCode))
                {
                    await RefreshPollsNowAsync(ct);
                }
            }

            // Co 60s: sprawdzenie godzinnego okna ważności cache USOS
            if (tick % 4 == 0)
            {
                if (_scheduleService.IsLoaded && !_scheduleService.IsCacheFresh && !_scheduleService.HasUsosAuthError)
                {
                    await TriggerHourlyUsosRefreshIfNeededAsync(ct);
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
