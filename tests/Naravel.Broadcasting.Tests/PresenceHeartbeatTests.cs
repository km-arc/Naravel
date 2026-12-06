using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Naravel.Cache.Locks;
using Naravel.Cache.Stores;

namespace Naravel.Broadcasting.Tests;

public sealed class PresenceHeartbeatTests
{
    [Fact]
    public async Task Changing_PresenceEntryTtl_rebuilds_the_heartbeat_timer_with_the_new_period()
    {
        var clock = new ControllableClock(DateTimeOffset.Parse("2026-10-26T09:00:00Z"));
        var options = new MutableOptionsMonitor(new BroadcastingOptions { PresenceEntryTtl = TimeSpan.FromSeconds(90) });
        var cache = new MemoryCacheStore("shared", new MemoryCache(new MemoryCacheOptions()));
        var store = new PresenceStore(cache, new MemoryLock($"presence-heartbeat-{Guid.NewGuid():N}", clock), clock, options, NullLogger.Instance);
        var service = new PresenceService(store, new PresenceTracker());
        using var joinTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await service.JoinAsync("presence-room.1", "c1", new PresenceMember("1"), joinTimeout.Token);

        using var heartbeat = new PresenceHeartbeatService(
            service,
            options,
            clock,
            NullLogger<PresenceHeartbeatService>.Instance);

        using var startTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await heartbeat.StartAsync(startTimeout.Token);
        var firstTimer = await clock.WaitForTimerAsync(0);
        firstTimer.DueTime.Should().Be(TimeSpan.FromSeconds(30));

        options.Update(new BroadcastingOptions { PresenceEntryTtl = TimeSpan.FromSeconds(9) });

        var secondTimer = await clock.WaitForTimerAsync(1);
        firstTimer.Disposed.Should().BeTrue("the old 30s timer is disposed immediately instead of waiting for a full cycle");
        secondTimer.DueTime.Should().Be(TimeSpan.FromSeconds(3));

        clock.Advance(TimeSpan.FromSeconds(85));
        var refreshStarted = clock.WaitForNextUtcNowAsync();
        secondTimer.Fire();
        await refreshStarted.WaitAsync(TimeSpan.FromSeconds(10)); // fail instead of hanging if the refresh never reads the clock
        clock.Advance(TimeSpan.FromSeconds(7)); // 92s total: past initial 90s TTL, still inside the refreshed window.

        using var membersTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        (await store.MembersAsync("presence-room.1", membersTimeout.Token)).Should().ContainSingle();

        using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await heartbeat.StopAsync(stopTimeout.Token);
        secondTimer.Disposed.Should().BeTrue();
    }

    private sealed class MutableOptionsMonitor(BroadcastingOptions current) : IOptionsMonitor<BroadcastingOptions>
    {
        private readonly List<Action<BroadcastingOptions, string?>> _listeners = new();
        private BroadcastingOptions _current = current;

        public BroadcastingOptions CurrentValue => _current;

        public BroadcastingOptions Get(string? name) => _current;

        public IDisposable OnChange(Action<BroadcastingOptions, string?> listener)
        {
            lock (_listeners) _listeners.Add(listener);
            return new Subscription(() =>
            {
                lock (_listeners) _listeners.Remove(listener);
            });
        }

        public void Update(BroadcastingOptions next)
        {
            _current = next;
            Action<BroadcastingOptions, string?>[] snapshot;
            lock (_listeners) snapshot = _listeners.ToArray();
            foreach (var listener in snapshot)
            {
                listener(next, Options.DefaultName);
            }
        }

        private sealed class Subscription(Action onDispose) : IDisposable
        {
            public void Dispose() => onDispose();
        }
    }

    private sealed class ControllableClock(DateTimeOffset start) : TimeProvider
    {
        private readonly List<FakeTimer> _timers = new();
        private readonly SemaphoreSlim _created = new(0);
        private TaskCompletionSource<bool>? _nextUtcNowRead;
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Exchange(ref _nextUtcNowRead, null)?.TrySetResult(true);
            return _now;
        }

        public void Advance(TimeSpan by) => _now += by;

        public Task WaitForNextUtcNowAsync()
        {
            var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Interlocked.CompareExchange(ref _nextUtcNowRead, signal, null) is not null)
            {
                throw new InvalidOperationException("A clock read is already being awaited.");
            }

            return signal.Task;
        }

        public async Task<FakeTimer> WaitForTimerAsync(int index)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (true)
            {
                lock (_timers)
                {
                    if (_timers.Count > index) return _timers[index];
                }

                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero || !await _created.WaitAsync(remaining))
                {
                    throw new TimeoutException($"Timed out waiting for timer index {index}.");
                }
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(callback, state, dueTime);
            lock (_timers) _timers.Add(timer);
            _created.Release();
            return timer;
        }

        public sealed class FakeTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
        {
            public TimeSpan DueTime { get; private set; } = dueTime;
            public bool Disposed { get; private set; }

            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                DueTime = dueTime;
                return !Disposed;
            }

            public void Dispose() => Disposed = true;

            public ValueTask DisposeAsync()
            {
                Disposed = true;
                return ValueTask.CompletedTask;
            }
        }
    }
}
