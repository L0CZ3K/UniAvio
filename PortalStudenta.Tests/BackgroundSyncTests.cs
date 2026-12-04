using System;
using System.Threading;
using System.Threading.Tasks;
using Portal_Studenta.Services;
using Xunit;

namespace PortalStudenta.Tests
{
    public class BackgroundSyncTests
    {
        [Fact]
        public async Task Start_PeriodicTimerFiresTicksWhenOnlineAndStopsOnDispose()
        {
            int uiTicks = 0;
            int networkTicks = 0;
            var twoTicksDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var scheduler = new BackgroundSyncScheduler(
                TimeSpan.FromMilliseconds(20),
                isOnline: () => true,
                onUiTick: _ => Interlocked.Increment(ref uiTicks),
                onNetworkSync: (_, _) =>
                {
                    if (Interlocked.Increment(ref networkTicks) >= 2)
                    {
                        twoTicksDone.TrySetResult();
                    }
                    return Task.CompletedTask;
                });

            scheduler.Start();
            Assert.True(scheduler.IsRunning);

            var completed = await Task.WhenAny(twoTicksDone.Task, Task.Delay(5000));
            Assert.Same(twoTicksDone.Task, completed);

            scheduler.Dispose();
            Assert.False(scheduler.IsRunning);

            await Task.Delay(60);
            int countAfterDispose = Volatile.Read(ref networkTicks);
            await Task.Delay(80);
            Assert.Equal(countAfterDispose, Volatile.Read(ref networkTicks));
        }

        [Fact]
        public async Task ExecuteSingleTickAsync_SlowNetworkSync_PreventsConcurrentOverlap()
        {
            int networkCalls = 0;
            int uiTicks = 0;
            var enteredFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var scheduler = new BackgroundSyncScheduler(
                TimeSpan.FromMinutes(1),
                isOnline: () => true,
                onUiTick: _ => Interlocked.Increment(ref uiTicks),
                onNetworkSync: async (_, _) =>
                {
                    Interlocked.Increment(ref networkCalls);
                    enteredFirst.TrySetResult();
                    await releaseFirst.Task;
                });

            var firstTickTask = scheduler.ExecuteSingleTickAsync();
            await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(scheduler.IsSyncing);

            // Kolejne wywołania podczas trwającej synchronizacji nie powinny uruchamiać równoległego żądania sieciowego
            await scheduler.ExecuteSingleTickAsync();
            await scheduler.ExecuteSingleTickAsync();

            Assert.Equal(3, Volatile.Read(ref uiTicks));
            Assert.Equal(1, Volatile.Read(ref networkCalls));

            releaseFirst.TrySetResult();
            await firstTickTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(scheduler.IsSyncing);
            Assert.Equal(1, Volatile.Read(ref networkCalls));
        }

        [Fact]
        public async Task ExecuteSingleTickAsync_OfflineMode_SkipsNetworkSyncAndKeepsUiTicks()
        {
            int uiTicks = 0;
            int networkCalls = 0;

            using var scheduler = new BackgroundSyncScheduler(
                TimeSpan.FromMinutes(1),
                isOnline: () => false,
                onUiTick: _ => Interlocked.Increment(ref uiTicks),
                onNetworkSync: (_, _) =>
                {
                    Interlocked.Increment(ref networkCalls);
                    return Task.CompletedTask;
                });

            await scheduler.ExecuteSingleTickAsync();
            await scheduler.ExecuteSingleTickAsync();
            await scheduler.ExecuteSingleTickAsync();

            Assert.Equal(3, Volatile.Read(ref uiTicks));
            Assert.Equal(0, Volatile.Read(ref networkCalls));
        }

        [Fact]
        public async Task ExecuteSingleTickAsync_OfflineThenOnline_ResumesNetworkSyncAutomatically()
        {
            bool isOnline = false;
            int uiTicks = 0;
            int networkCalls = 0;

            using var scheduler = new BackgroundSyncScheduler(
                TimeSpan.FromMinutes(1),
                isOnline: () => Volatile.Read(ref isOnline),
                onUiTick: _ => Interlocked.Increment(ref uiTicks),
                onNetworkSync: (_, _) =>
                {
                    Interlocked.Increment(ref networkCalls);
                    return Task.CompletedTask;
                });

            await scheduler.ExecuteSingleTickAsync();
            await scheduler.ExecuteSingleTickAsync();
            Assert.Equal(2, uiTicks);
            Assert.Equal(0, networkCalls);

            Volatile.Write(ref isOnline, true);

            await scheduler.ExecuteSingleTickAsync();
            await scheduler.ExecuteSingleTickAsync();
            Assert.Equal(4, uiTicks);
            Assert.Equal(2, networkCalls);
        }

        [Fact]
        public async Task ExecuteSingleTickAsync_CallbackThrowsException_CaughtAndDoesNotBreakSubsequentTicks()
        {
            int uiAttempts = 0;
            int networkAttempts = 0;
            int successfulNetworkTicks = 0;

            using var scheduler = new BackgroundSyncScheduler(
                TimeSpan.FromMinutes(1),
                isOnline: () => true,
                onUiTick: _ =>
                {
                    if (Interlocked.Increment(ref uiAttempts) == 1)
                    {
                        throw new InvalidOperationException("Simulated UI tick failure");
                    }
                },
                onNetworkSync: (_, _) =>
                {
                    if (Interlocked.Increment(ref networkAttempts) == 1)
                    {
                        throw new InvalidOperationException("Simulated network sync failure");
                    }
                    Interlocked.Increment(ref successfulNetworkTicks);
                    return Task.CompletedTask;
                });

            await scheduler.ExecuteSingleTickAsync();
            await scheduler.ExecuteSingleTickAsync();

            Assert.Equal(2, Volatile.Read(ref uiAttempts));
            Assert.Equal(2, Volatile.Read(ref networkAttempts));
            Assert.Equal(1, Volatile.Read(ref successfulNetworkTicks));
        }

        [Fact]
        public void Start_IsIdempotentAndIgnoredAfterDispose()
        {
            using var scheduler = new BackgroundSyncScheduler(
                TimeSpan.FromMinutes(1),
                isOnline: () => false,
                onUiTick: null,
                onNetworkSync: (_, _) => Task.CompletedTask);

            scheduler.Start();
            scheduler.Start();
            Assert.True(scheduler.IsRunning);

            scheduler.Dispose();
            Assert.False(scheduler.IsRunning);

            scheduler.Start();
            Assert.False(scheduler.IsRunning);
        }

        [Fact]
        public async Task CoalescingAsyncRunner_ConcurrentCallsDuringExecution_CoalescesIntoSingleFollowUpRun()
        {
            var runner = new CoalescingAsyncRunner();
            int runCount = 0;
            int activeCount = 0;
            int maxConcurrency = 0;
            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var firstTask = runner.RunAsync(async _ =>
            {
                int active = Interlocked.Increment(ref activeCount);
                maxConcurrency = Math.Max(maxConcurrency, active);
                int current = Interlocked.Increment(ref runCount);
                if (current == 1)
                {
                    firstStarted.TrySetResult();
                    await releaseFirst.Task;
                }
                Interlocked.Decrement(ref activeCount);
            });

            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(runner.IsRunning);

            // 5 współbieżnych wywołań podczas aktywnego przebiegu powinno scalić się do dokładnie 1 powtórki
            var concurrentTasks = new Task[5];
            for (int i = 0; i < concurrentTasks.Length; i++)
            {
                concurrentTasks[i] = runner.RunAsync(async _ =>
                {
                    int active = Interlocked.Increment(ref activeCount);
                    maxConcurrency = Math.Max(maxConcurrency, active);
                    Interlocked.Increment(ref runCount);
                    await Task.Yield();
                    Interlocked.Decrement(ref activeCount);
                });
            }

            await Task.WhenAll(concurrentTasks).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(runner.HasPendingRerun);

            releaseFirst.TrySetResult();
            await firstTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(2, Volatile.Read(ref runCount));
            Assert.Equal(1, maxConcurrency);
            Assert.False(runner.IsRunning);
            Assert.False(runner.HasPendingRerun);
        }

        [Fact]
        public async Task CoalescingAsyncRunner_RespectsCancellationToken_CancelsCleanlyAndResetsState()
        {
            var runner = new CoalescingAsyncRunner();

            using (var preCancelled = new CancellationTokenSource())
            {
                preCancelled.Cancel();
                int executed = 0;
                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    runner.RunAsync(_ =>
                    {
                        Interlocked.Increment(ref executed);
                        return Task.CompletedTask;
                    }, preCancelled.Token));
                Assert.Equal(0, executed);
                Assert.False(runner.IsRunning);
            }

            using (var midRunCts = new CancellationTokenSource())
            {
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var runningTask = runner.RunAsync(async ct =>
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }, midRunCts.Token);

                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                midRunCts.Cancel();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runningTask);
                Assert.False(runner.IsRunning);
                Assert.False(runner.HasPendingRerun);
            }

            // Kolejne uruchomienie po anulowaniu działa poprawnie
            int nextRuns = 0;
            await runner.RunAsync(_ =>
            {
                Interlocked.Increment(ref nextRuns);
                return Task.CompletedTask;
            });
            Assert.Equal(1, nextRuns);
        }

        [Fact]
        public async Task Pause_StopsTimerTicks_AndResumeRestartsLoop()
        {
            int ticks = 0;
            var resumedTick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int captureAfterResume = 0;

            using var scheduler = new BackgroundSyncScheduler(
                TimeSpan.FromMilliseconds(20),
                isOnline: () => true,
                onUiTick: _ =>
                {
                    int current = Interlocked.Increment(ref ticks);
                    if (Volatile.Read(ref captureAfterResume) == 1 && current > 0)
                    {
                        resumedTick.TrySetResult();
                    }
                },
                onNetworkSync: (_, _) => Task.CompletedTask);

            scheduler.Start();
            await Task.Delay(70);

            Assert.True(scheduler.Pause());
            Assert.False(scheduler.Pause()); // idempotent
            Assert.True(scheduler.IsPaused);
            Assert.False(scheduler.IsRunning);

            await Task.Delay(40);
            int countWhilePaused = Volatile.Read(ref ticks);
            await Task.Delay(90);
            Assert.Equal(countWhilePaused, Volatile.Read(ref ticks));

            Volatile.Write(ref captureAfterResume, 1);
            scheduler.Resume(triggerImmediateRefresh: false);

            Assert.False(scheduler.IsPaused);
            Assert.True(scheduler.IsRunning);

            var completed = await Task.WhenAny(resumedTick.Task, Task.Delay(5000));
            Assert.Same(resumedTick.Task, completed);
        }

        [Fact]
        public async Task Resume_WithImmediateRefresh_RespectsCooldownAndCoalescesRapidToggles()
        {
            var fakeNow = new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);
            int immediateSyncs = 0;

            using var scheduler = new BackgroundSyncScheduler(
                TimeSpan.FromMinutes(5),
                isOnline: () => true,
                onUiTick: null,
                onNetworkSync: (_, _) => Task.CompletedTask,
                resumeRefreshCooldown: TimeSpan.FromSeconds(18),
                utcNowProvider: () => fakeNow,
                onImmediateResumeSync: _ =>
                {
                    Interlocked.Increment(ref immediateSyncs);
                    return Task.CompletedTask;
                });

            scheduler.Start();

            // 1. Pierwsze wznowienie po pauzie wyzwala natychmiastowe odświeżenie
            scheduler.Pause();
            bool triggered1 = scheduler.Resume(triggerImmediateRefresh: true);
            Assert.True(triggered1);
            await scheduler.LastResumeRefreshTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, Volatile.Read(ref immediateSyncs));

            // 2. Wznowienie po 5 s jest tłumione przez cooldown 18 s
            scheduler.Pause();
            fakeNow = fakeNow.AddSeconds(5);
            bool triggered2 = scheduler.Resume(triggerImmediateRefresh: true);
            Assert.False(triggered2);
            await scheduler.LastResumeRefreshTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, Volatile.Read(ref immediateSyncs));

            // 3. Wznowienie po upływie cooldownu (+20 s od pierwszego) znów odświeża
            scheduler.Pause();
            fakeNow = fakeNow.AddSeconds(20);
            bool triggered3 = scheduler.Resume(triggerImmediateRefresh: true);
            Assert.True(triggered3);
            await scheduler.LastResumeRefreshTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, Volatile.Read(ref immediateSyncs));
        }

        [Fact]
        public async Task Stop_PreventsResumeFromRestartingSchedulerUntilStartIsCalledAgain()
        {
            int networkCalls = 0;

            using var scheduler = new BackgroundSyncScheduler(
                TimeSpan.FromMilliseconds(20),
                isOnline: () => true,
                onUiTick: null,
                onNetworkSync: (_, _) =>
                {
                    Interlocked.Increment(ref networkCalls);
                    return Task.CompletedTask;
                });

            scheduler.Start();
            Assert.True(scheduler.IsEnabled);
            Assert.True(scheduler.IsRunning);

            // Symulacja wylogowania: Stop()
            scheduler.Stop();
            Assert.False(scheduler.IsEnabled);
            Assert.False(scheduler.IsRunning);

            int callsBeforePause = Volatile.Read(ref networkCalls);

            // Przełączenie aplikacji w tło i powrót na /login nie może wznowić timera
            scheduler.Pause();
            bool triggered = scheduler.Resume(triggerImmediateRefresh: true);
            Assert.False(triggered);
            Assert.False(scheduler.IsRunning);
            await Task.Delay(70);
            Assert.Equal(callsBeforePause, Volatile.Read(ref networkCalls));

            // Ponowne zalogowanie wywołuje Start() i przywraca pętlę
            scheduler.Start();
            Assert.True(scheduler.IsEnabled);
            Assert.True(scheduler.IsRunning);
        }
    }
}
