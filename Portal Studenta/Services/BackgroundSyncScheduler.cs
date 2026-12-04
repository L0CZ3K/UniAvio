using System;
using System.Threading;
using System.Threading.Tasks;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Lekki harmonogram cyklicznych zadań tła oparty o <see cref="PeriodicTimer"/>,
    /// chroniący przed nakładaniem się wywołań, pomijający ruch sieciowy w trybie offline
    /// oraz wspierający pauzowanie i wznawianie z cooldownem dla oszczędzania baterii.
    /// </summary>
    public sealed class BackgroundSyncScheduler : IDisposable
    {
        public static readonly TimeSpan DefaultResumeRefreshCooldown = TimeSpan.FromSeconds(18);

        private readonly TimeSpan _tickInterval;
        private readonly TimeSpan _resumeRefreshCooldown;
        private readonly Func<bool> _isOnline;
        private readonly Func<DateTimeOffset> _utcNowProvider;
        private readonly Action<long>? _onUiTick;
        private readonly Func<long, CancellationToken, Task> _onNetworkSync;
        private readonly Func<CancellationToken, Task>? _onImmediateResumeSync;
        private readonly SemaphoreSlim _syncLock = new(1, 1);
        private readonly object _lifecycleLock = new();

        private CancellationTokenSource? _runCts;
        private PeriodicTimer? _timer;
        private Task _lastResumeRefreshTask = Task.CompletedTask;
        private long _tickCount;
        private long _lastNetworkSyncUtcTicks;
        private int _enabled;
        private int _paused;
        private int _running;
        private int _disposed;

        public BackgroundSyncScheduler(
            TimeSpan tickInterval,
            Func<bool> isOnline,
            Action<long>? onUiTick,
            Func<long, CancellationToken, Task> onNetworkSync,
            TimeSpan? resumeRefreshCooldown = null,
            Func<DateTimeOffset>? utcNowProvider = null,
            Func<CancellationToken, Task>? onImmediateResumeSync = null)
        {
            if (tickInterval <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(tickInterval), "Tick interval must be positive.");

            if (resumeRefreshCooldown.HasValue && resumeRefreshCooldown.Value < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(resumeRefreshCooldown), "Cooldown cannot be negative.");

            _tickInterval = tickInterval;
            _isOnline = isOnline ?? throw new ArgumentNullException(nameof(isOnline));
            _onUiTick = onUiTick;
            _onNetworkSync = onNetworkSync ?? throw new ArgumentNullException(nameof(onNetworkSync));
            _resumeRefreshCooldown = resumeRefreshCooldown ?? DefaultResumeRefreshCooldown;
            _utcNowProvider = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
            _onImmediateResumeSync = onImmediateResumeSync;
        }

        public bool IsRunning => Volatile.Read(ref _running) == 1 && Volatile.Read(ref _disposed) == 0;

        public bool IsEnabled => Volatile.Read(ref _enabled) == 1 && Volatile.Read(ref _disposed) == 0;

        public bool IsPaused => Volatile.Read(ref _paused) == 1;

        public bool IsSyncing => _syncLock.CurrentCount == 0;

        public long TickCount => Volatile.Read(ref _tickCount);

        public Task LastResumeRefreshTask => Volatile.Read(ref _lastResumeRefreshTask);

        public void Start()
        {
            lock (_lifecycleLock)
            {
                if (Volatile.Read(ref _disposed) != 0) return;

                Interlocked.Exchange(ref _enabled, 1);
                if (Volatile.Read(ref _paused) == 0 && Volatile.Read(ref _running) == 0)
                {
                    StartLoopLocked();
                }
            }
        }

        /// <summary>
        /// Trwale zatrzymuje harmonogram (np. po wylogowaniu) i uniemożliwia jego automatyczne wznowienie przez <see cref="Resume"/>.
        /// </summary>
        public void Stop()
        {
            lock (_lifecycleLock)
            {
                if (Volatile.Read(ref _disposed) != 0) return;

                Interlocked.Exchange(ref _enabled, 0);
                StopLoopLocked();
            }
        }

        /// <summary>
        /// Wstrzymuje wykonywanie cykli timera podczas pobytu aplikacji w tle, bez wyłączania gotowości do wznowienia po powrocie.
        /// </summary>
        /// <returns><c>true</c>, jeśli stan zmienił się z aktywnego na wstrzymany.</returns>
        public bool Pause()
        {
            lock (_lifecycleLock)
            {
                if (Volatile.Read(ref _disposed) != 0) return false;

                bool changed = Interlocked.Exchange(ref _paused, 1) == 0;
                StopLoopLocked();
                return changed;
            }
        }

        /// <summary>
        /// Wznawia harmonogram po powrocie aplikacji na pierwszy plan i opcjonalnie zleca natychmiastowe odświeżenie z zachowaniem cooldownu.
        /// </summary>
        /// <returns><c>true</c>, jeśli uruchomiono natychmiastowy cykl odświeżenia po wyjściu z pauzy.</returns>
        public bool Resume(bool triggerImmediateRefresh = false)
        {
            lock (_lifecycleLock)
            {
                if (Volatile.Read(ref _disposed) != 0) return false;

                bool wasPaused = Interlocked.Exchange(ref _paused, 0) == 1;
                if (Volatile.Read(ref _enabled) == 0)
                {
                    return false;
                }

                if (Volatile.Read(ref _running) == 0)
                {
                    StartLoopLocked();
                }

                if (!triggerImmediateRefresh || !wasPaused || !SafeIsOnline())
                {
                    return false;
                }

                DateTimeOffset nowUtc = _utcNowProvider();
                long lastTicks = Interlocked.Read(ref _lastNetworkSyncUtcTicks);
                if (lastTicks != 0 && (nowUtc.UtcTicks - lastTicks) < _resumeRefreshCooldown.Ticks)
                {
                    return false;
                }

                Interlocked.Exchange(ref _lastNetworkSyncUtcTicks, nowUtc.UtcTicks);
                CancellationToken token = _runCts?.Token ?? CancellationToken.None;
                var task = Task.Run(() => ExecuteImmediateResumeSyncAsync(token));
                Volatile.Write(ref _lastResumeRefreshTask, task);
                return true;
            }
        }

        private void StartLoopLocked()
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _running) == 1)
            {
                return;
            }

            StopLoopLocked();

            var cts = new CancellationTokenSource();
            var timer = new PeriodicTimer(_tickInterval);
            _runCts = cts;
            _timer = timer;
            Interlocked.Exchange(ref _running, 1);

            _ = Task.Run(() => RunLoopAsync(timer, cts.Token));
        }

        private void StopLoopLocked()
        {
            Interlocked.Exchange(ref _running, 0);

            var cts = _runCts;
            _runCts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }

            var timer = _timer;
            _timer = null;
            if (timer != null)
            {
                try { timer.Dispose(); } catch { }
            }

            if (cts != null)
            {
                try { cts.Dispose(); } catch { }
            }
        }

        private async Task RunLoopAsync(PeriodicTimer timer, CancellationToken cancellationToken)
        {
            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken))
                {
                    if (Volatile.Read(ref _disposed) != 0
                        || Volatile.Read(ref _paused) != 0
                        || Volatile.Read(ref _enabled) == 0
                        || cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    await ExecuteSingleTickAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BackgroundSyncScheduler] Loop error: {ex.Message}");
            }
        }

        public async Task ExecuteSingleTickAsync(CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) != 0) return;

            long tick = Interlocked.Increment(ref _tickCount);

            try
            {
                _onUiTick?.Invoke(tick);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BackgroundSyncScheduler] UI tick error: {ex.Message}");
            }

            if (!SafeIsOnline()) return;

            bool acquired;
            try
            {
                acquired = await _syncLock.WaitAsync(0, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (!acquired) return;

            try
            {
                Interlocked.Exchange(ref _lastNetworkSyncUtcTicks, _utcNowProvider().UtcTicks);
                await _onNetworkSync(tick, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BackgroundSyncScheduler] Sync cycle error: {ex.Message}");
            }
            finally
            {
                try
                {
                    _syncLock.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private async Task ExecuteImmediateResumeSyncAsync(CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _disposed) != 0 || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            bool acquired;
            try
            {
                acquired = await _syncLock.WaitAsync(0, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (!acquired) return;

            try
            {
                if (Volatile.Read(ref _disposed) != 0 || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                Interlocked.Exchange(ref _lastNetworkSyncUtcTicks, _utcNowProvider().UtcTicks);
                if (_onImmediateResumeSync != null)
                {
                    await _onImmediateResumeSync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await _onNetworkSync(Interlocked.Increment(ref _tickCount), cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BackgroundSyncScheduler] Resume sync error: {ex.Message}");
            }
            finally
            {
                try
                {
                    _syncLock.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private bool SafeIsOnline()
        {
            try
            {
                return _isOnline();
            }
            catch
            {
                return true;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            lock (_lifecycleLock)
            {
                Interlocked.Exchange(ref _enabled, 0);
                StopLoopLocked();
            }
            _syncLock.Dispose();
        }
    }

    /// <summary>
    /// Koordynator wywołań asynchronicznych z mechanizmem coalescing: nie uruchamia równoległych
    /// przebiegów operacji, a gdy podczas aktywnego przebiegu nadejdą kolejne żądania, gwarantuje dokładnie
    /// jedną dodatkową powtórkę po zakończeniu bieżącej pracy.
    /// </summary>
    public sealed class CoalescingAsyncRunner
    {
        private readonly object _gate = new();
        private bool _isRunning;
        private bool _pendingRerun;

        public bool IsRunning
        {
            get
            {
                lock (_gate)
                {
                    return _isRunning;
                }
            }
        }

        public bool HasPendingRerun
        {
            get
            {
                lock (_gate)
                {
                    return _pendingRerun;
                }
            }
        }

        public async Task RunAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(operation);
            cancellationToken.ThrowIfCancellationRequested();

            lock (_gate)
            {
                if (_isRunning)
                {
                    _pendingRerun = true;
                    return;
                }

                _isRunning = true;
                _pendingRerun = false;
            }

            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await operation(cancellationToken).ConfigureAwait(false);

                    lock (_gate)
                    {
                        if (!_pendingRerun || cancellationToken.IsCancellationRequested)
                        {
                            _isRunning = false;
                            _pendingRerun = false;
                            return;
                        }

                        _pendingRerun = false;
                    }
                }
            }
            catch
            {
                lock (_gate)
                {
                    _isRunning = false;
                    _pendingRerun = false;
                }
                throw;
            }
        }
    }
}
