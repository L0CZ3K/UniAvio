using System;
using System.Threading;
using System.Threading.Tasks;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Lekki harmonogram cyklicznych zadań tła oparty o <see cref="PeriodicTimer"/>,
    /// chroniący przed nakładaniem się wywołań i pomijający ruch sieciowy w trybie offline.
    /// </summary>
    public sealed class BackgroundSyncScheduler : IDisposable
    {
        private readonly TimeSpan _tickInterval;
        private readonly Func<bool> _isOnline;
        private readonly Action<long>? _onUiTick;
        private readonly Func<long, CancellationToken, Task> _onNetworkSync;
        private readonly SemaphoreSlim _syncLock = new(1, 1);
        private readonly CancellationTokenSource _cts = new();
        private readonly object _lifecycleLock = new();

        private PeriodicTimer? _timer;
        private long _tickCount;
        private int _started;
        private int _disposed;

        public BackgroundSyncScheduler(
            TimeSpan tickInterval,
            Func<bool> isOnline,
            Action<long>? onUiTick,
            Func<long, CancellationToken, Task> onNetworkSync)
        {
            if (tickInterval <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(tickInterval), "Tick interval must be positive.");

            _tickInterval = tickInterval;
            _isOnline = isOnline ?? throw new ArgumentNullException(nameof(isOnline));
            _onUiTick = onUiTick;
            _onNetworkSync = onNetworkSync ?? throw new ArgumentNullException(nameof(onNetworkSync));
        }

        public bool IsRunning => Volatile.Read(ref _started) == 1 && Volatile.Read(ref _disposed) == 0;

        public bool IsSyncing => _syncLock.CurrentCount == 0;

        public long TickCount => Volatile.Read(ref _tickCount);

        public void Start()
        {
            lock (_lifecycleLock)
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                if (Interlocked.CompareExchange(ref _started, 1, 0) != 0) return;

                var timer = new PeriodicTimer(_tickInterval);
                _timer = timer;
                _ = Task.Run(() => RunLoopAsync(timer, _cts.Token));
            }
        }

        private async Task RunLoopAsync(PeriodicTimer timer, CancellationToken cancellationToken)
        {
            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken))
                {
                    if (Volatile.Read(ref _disposed) != 0 || cancellationToken.IsCancellationRequested)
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
                _syncLock.Release();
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
                try { _cts.Cancel(); } catch (ObjectDisposedException) { }
                try { _timer?.Dispose(); } catch { }
                _timer = null;
                try { _cts.Dispose(); } catch { }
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
