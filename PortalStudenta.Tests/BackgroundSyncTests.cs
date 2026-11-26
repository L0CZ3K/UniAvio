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
    }
}
