using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Naravel.Queue;
using Naravel.Queue.Drivers;
using Naravel.Queue.Extensions;
using Naravel.Queue.File;
using Naravel.Queue.Memory;

namespace Naravel.Queue.Tests;

/// <summary>Behaviour every driver must share. Run against each driver that needs no external service.</summary>
public abstract class QueueDriverContractTests : IDisposable
{
    private readonly string _queuePrefix = "q-" + Guid.NewGuid().ToString("N");
    private readonly HashSet<string> _usedQueues = new(StringComparer.Ordinal);

    protected abstract IQueueDriver CreateDriver();

    protected virtual bool SupportsPriority => true;

    protected virtual bool SizeIsUnavailable => false;

    protected virtual bool ReportsReservedCount => true;

    // Kafka cannot delay one record without blocking the ones behind it (PDR-012a): it rejects a delayed push and
    // delivers a released message immediately. Every other driver honors AvailableAt and the release delay.
    protected virtual bool SupportsDelayedDelivery => true;

    protected string QueuePrefix => _queuePrefix;

    protected IReadOnlyCollection<string> UsedQueueNames => _usedQueues;

    protected string QueueName(string suffix)
    {
        var queue = $"{_queuePrefix}-{suffix}";
        _usedQueues.Add(queue);
        return queue;
    }

    protected virtual TimeProvider ContractTimeProvider => TimeProvider.System;

    protected QueuedMessage Msg(string queue, int priority = 0, TimeSpan? delay = null) => new()
    {
        Queue = queue,
        JobType = "x",
        Payload = "{}",
        Priority = priority,
        AvailableAt = ContractTimeProvider.GetUtcNow() + (delay ?? TimeSpan.Zero),
    };

    protected static async Task<QueuedMessage?> PopEventuallyAsync(IQueueDriver driver, string queue, TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (true)
        {
            var message = await driver.PopAsync(queue);
            if (message is not null || DateTimeOffset.UtcNow >= deadline) return message;
            await Task.Delay(50);
        }
    }

    protected static async Task<QueueSizes> GetSizesEventuallyAsync(
        IQueueDriver driver,
        string queue,
        Func<QueueSizes, bool> condition,
        int timeoutMs = 5000)
    {
        QueueSizes? last = null;
        var reached = await Wait.UntilAsync(async () =>
        {
            var current = await driver.GetSizesAsync(queue);
            last = current;
            return condition(current);
        }, timeoutMs);

        reached.Should().BeTrue("the queue size snapshot should reach the expected counts");
        return last!;
    }

    // Brokers with asynchronous consumer start-up (Kafka) override this so the first real assertion on a queue does not
    // race the consumer joining its group. Other drivers keep the default no-op and are tested exactly as before.
    protected virtual Task WarmUpQueueAsync(IQueueDriver driver, string queue) => Task.CompletedTask;

    // Kafka only prioritizes records already available in one poll batch; its provider overrides this with a bounded
    // broker-visibility check before the shared priority assertion.
    protected virtual Task SettleBeforePriorityPopAsync(
        IQueueDriver driver,
        string queue,
        IReadOnlyCollection<string> messageIds) => Task.CompletedTask;

    protected async Task WarmUpWithProbeAsync(IQueueDriver driver, string queue)
    {
        var probe = Msg(queue);
        await driver.PushAsync(probe);
        var popped = await PopEventuallyAsync(driver, queue);
        popped.Should().NotBeNull("the driver must deliver a probe message to a freshly created queue");
        await driver.AckAsync(popped!);
    }

    protected virtual Task<QueuedMessage?> PopAtOrAfterAsync(IQueueDriver driver, string queue, DateTimeOffset availableAt)
        => PopEventuallyAsync(driver, queue);

    protected async Task RunContractAsync()
    {
        var driver = CreateDriver();
        try
        {
            var emptyQueue = QueueName("empty");
            await WarmUpQueueAsync(driver, emptyQueue);
            (await driver.PopAsync(emptyQueue)).Should().BeNull();

            var ackQueue = QueueName("ack");
            await WarmUpQueueAsync(driver, ackQueue);
            var message = Msg(ackQueue);
            await driver.PushAsync(message);
            (await driver.SizeAsync(ackQueue)).Should().Be(SizeIsUnavailable ? -1 : 1);
            var popped = await PopEventuallyAsync(driver, ackQueue);
            popped!.Id.Should().Be(message.Id);
            (await driver.PopAsync(ackQueue)).Should().BeNull("a reserved message must not be handed out again");
            await driver.AckAsync(popped);
            (await driver.PopAsync(ackQueue)).Should().BeNull();
            (await driver.SizeAsync(ackQueue)).Should().Be(SizeIsUnavailable ? -1 : 0);

            var sizesQueue = QueueName("sizes");
            if (SizeIsUnavailable)
            {
                var unavailable = await driver.GetSizesAsync(sizesQueue);
                unavailable.Ready.Should().Be(-1);
                unavailable.Delayed.Should().Be(0);
                unavailable.Reserved.Should().BeNull();
                (await driver.SizeAsync(sizesQueue)).Should().Be(-1);
            }
            else
            {
                await WarmUpQueueAsync(driver, sizesQueue);
                await driver.PushAsync(Msg(sizesQueue));
                await driver.PushAsync(Msg(sizesQueue, delay: TimeSpan.FromHours(1)));

                var pending = await GetSizesEventuallyAsync(
                    driver, sizesQueue, sizes => sizes.Ready == 1 && sizes.Delayed == 1);
                pending.Reserved.Should().Be(ReportsReservedCount ? (long?)0 : null);
                (await driver.SizeAsync(sizesQueue)).Should().Be(pending.Ready + pending.Delayed);

                var reserved = (await PopEventuallyAsync(driver, sizesQueue))!;
                var whileReserved = await GetSizesEventuallyAsync(
                    driver, sizesQueue,
                    sizes => sizes.Ready == 0 && sizes.Delayed == 1 &&
                        (!ReportsReservedCount || sizes.Reserved == 1));
                whileReserved.Reserved.Should().Be(ReportsReservedCount ? (long?)1 : null);
                (await driver.SizeAsync(sizesQueue)).Should().Be(1);

                await driver.AckAsync(reserved);
                var afterAck = await GetSizesEventuallyAsync(
                    driver, sizesQueue,
                    sizes => sizes.Ready == 0 && sizes.Delayed == 1 &&
                        (!ReportsReservedCount || sizes.Reserved == 0));
                afterAck.Reserved.Should().Be(ReportsReservedCount ? (long?)0 : null);
                (await driver.SizeAsync(sizesQueue)).Should().Be(afterAck.Ready + afterAck.Delayed);
            }

            var staleQueue = QueueName("stale-reservation");
            await WarmUpQueueAsync(driver, staleQueue);
            var uniqueOwnerToken = Guid.NewGuid().ToString("N");
            var staleMessage = Msg(staleQueue);
            staleMessage.UniqueOwnerToken = uniqueOwnerToken;
            await driver.PushAsync(staleMessage);
            var staleReservation = (await PopEventuallyAsync(driver, staleQueue))!;
            staleReservation.ReservationId.Should().NotBeNullOrEmpty();
            staleReservation.UniqueOwnerToken.Should().Be(uniqueOwnerToken);
            await driver.ReleaseAsync(staleReservation, TimeSpan.Zero);
            var currentReservation = (await PopEventuallyAsync(driver, staleQueue))!;
            currentReservation.ReservationId.Should().NotBe(staleReservation.ReservationId);
            currentReservation.UniqueOwnerToken.Should().Be(uniqueOwnerToken);
            (await driver.TryAckAsync(staleReservation)).Should().BeFalse();
            (await driver.TryFailAsync(staleReservation)).Should().BeFalse();
            (await driver.TryAckAsync(currentReservation)).Should().BeTrue();

            var timestampQueue = QueueName("default-timestamps");
            await WarmUpQueueAsync(driver, timestampQueue);
            var beforePush = ContractTimeProvider.GetUtcNow();
            var defaultTimestamps = new QueuedMessage
            {
                Queue = timestampQueue,
                JobType = "x",
                Payload = "{}"
            };
            await driver.PushAsync(defaultTimestamps);
            var timestamped = await PopEventuallyAsync(driver, timestampQueue);
            timestamped.Should().NotBeNull();
            timestamped!.CreatedAt.Should().BeOnOrAfter(beforePush);
            timestamped.AvailableAt.Should().BeOnOrAfter(beforePush);
            await driver.AckAsync(timestamped);

            var delayedQueue = QueueName("delayed");
            await WarmUpQueueAsync(driver, delayedQueue);
            if (SupportsDelayedDelivery)
            {
                var delay = TimeSpan.FromSeconds(5);
                var delayed = Msg(delayedQueue, delay: delay);
                await driver.PushAsync(delayed);
                var checkpoint = System.Diagnostics.Stopwatch.StartNew();
                var early = await driver.PopAsync(delayedQueue);
                var remaining = delayed.AvailableAt - ContractTimeProvider.GetUtcNow();
                if (checkpoint.Elapsed >= TimeSpan.FromSeconds(3) || remaining < TimeSpan.FromSeconds(2))
                    throw new Xunit.Sdk.XunitException(
                        $"The delayed-delivery checkpoint exceeded its safe budget: elapsed after push was {checkpoint.Elapsed}, remaining until availability was {remaining}.");
                early.Should().BeNull("the checkpoint occurs at least two seconds before the message becomes available");

                var delivered = await PopAtOrAfterAsync(driver, delayedQueue, delayed.AvailableAt);
                delivered.Should().NotBeNull();
                await driver.AckAsync(delivered!);
            }
            else
            {
                var delayedPush = () => driver.PushAsync(Msg(delayedQueue, delay: TimeSpan.FromSeconds(5)));
                await delayedPush.Should().ThrowAsync<NotSupportedException>();
            }

            if (SupportsPriority)
            {
                var priorityQueue = QueueName("priority");
                await WarmUpQueueAsync(driver, priorityQueue);
                var low = Msg(priorityQueue, priority: 0);
                var high = Msg(priorityQueue, priority: 9);
                await driver.PushAsync(low);
                await driver.PushAsync(high);
                await SettleBeforePriorityPopAsync(driver, priorityQueue, new[] { low.Id, high.Id });
                (await PopEventuallyAsync(driver, priorityQueue))!.Id.Should().Be(high.Id);
                (await PopEventuallyAsync(driver, priorityQueue))!.Id.Should().Be(low.Id);
            }

            var releaseQueue = QueueName("release");
            await WarmUpQueueAsync(driver, releaseQueue);
            await driver.PushAsync(Msg(releaseQueue));
            var released = (await PopEventuallyAsync(driver, releaseQueue))!;
            released.Attempts = 1;
            var releaseDelay = TimeSpan.FromSeconds(5);
            var releaseAvailableAt = ContractTimeProvider.GetUtcNow() + releaseDelay;
            await driver.ReleaseAsync(released, releaseDelay);
            if (SupportsDelayedDelivery)
            {
                var checkpoint = System.Diagnostics.Stopwatch.StartNew();
                var early = await driver.PopAsync(releaseQueue);
                var remaining = releaseAvailableAt - ContractTimeProvider.GetUtcNow();
                if (checkpoint.Elapsed >= TimeSpan.FromSeconds(3) || remaining < TimeSpan.FromSeconds(2))
                    throw new Xunit.Sdk.XunitException(
                        $"The release-delay checkpoint exceeded its safe budget: elapsed after release was {checkpoint.Elapsed}, remaining until availability was {remaining}.");
                early.Should().BeNull("the checkpoint occurs at least two seconds before the retry becomes available");
            }
            var retried = await PopAtOrAfterAsync(driver, releaseQueue, releaseAvailableAt);
            retried.Should().NotBeNull();
            retried!.Attempts.Should().Be(1);

            // R07.T07: worker-initiated retries. The worker stores the incremented Attempts on the envelope and releases
            // it; every driver must hand the next delivery exactly that value across consecutive retries (no extra
            // increment from Release itself, no lost update). Crash redelivery is a different path and is not asserted here.
            var retryQueue = QueueName("retry-attempts");
            await WarmUpQueueAsync(driver, retryQueue);
            await driver.PushAsync(Msg(retryQueue));
            var attempt = (await PopEventuallyAsync(driver, retryQueue))!;
            attempt.Attempts.Should().Be(0);
            for (var expected = 1; expected <= 3; expected++)
            {
                attempt.Attempts = expected;
                await driver.ReleaseAsync(attempt, TimeSpan.Zero);
                attempt = (await PopEventuallyAsync(driver, retryQueue))!;
                attempt.Attempts.Should().Be(expected, $"retry {expected} must carry the attempt count the worker stored");
            }

            // Shutdown hand-back: the worker releases without counting an attempt, so the value must be unchanged.
            await driver.ReleaseAsync(attempt, TimeSpan.Zero);
            (await PopEventuallyAsync(driver, retryQueue))!.Attempts.Should().Be(3);

            var failedQueue = QueueName("failed");
            await WarmUpQueueAsync(driver, failedQueue);
            await driver.PushAsync(Msg(failedQueue));
            await driver.FailAsync((await PopEventuallyAsync(driver, failedQueue))!);
            (await driver.PopAsync(failedQueue)).Should().BeNull();
            (await driver.SizeAsync(failedQueue)).Should().Be(SizeIsUnavailable ? -1 : 0);

            var isolatedQueue = QueueName("isolated");
            await WarmUpQueueAsync(driver, isolatedQueue);
            var otherQueue = QueueName("other");
            await WarmUpQueueAsync(driver, otherQueue);
            await driver.PushAsync(Msg(isolatedQueue));
            (await driver.PopAsync(otherQueue)).Should().BeNull();
            (await PopEventuallyAsync(driver, isolatedQueue)).Should().NotBeNull();

            var concurrentQueue = QueueName("concurrent");
            await WarmUpQueueAsync(driver, concurrentQueue);
            const int total = 60;
            for (var i = 0; i < total; i++) await driver.PushAsync(Msg(concurrentQueue));

            var received = new System.Collections.Concurrent.ConcurrentBag<string>();
            var consumers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                while (await driver.PopAsync(concurrentQueue) is { } item)
                {
                    received.Add(item.Id);
                    await driver.AckAsync(item);
                }
            }));
            await Task.WhenAll(consumers);
            received.Should().HaveCount(total);
            received.Distinct().Should().HaveCount(total);
        }
        finally
        {
            if (driver is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync();
            else if (driver is IDisposable disposable)
                disposable.Dispose();
            await CleanupAsync();
        }
    }

    protected virtual Task CleanupAsync() => Task.CompletedTask;

    public void Dispose() { }
}

public sealed class MemoryQueueDriverContractTests : QueueDriverContractTests
{
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    [Fact]
    public Task Shared_contract() => RunContractAsync();

    protected override TimeProvider ContractTimeProvider => _clock;

    protected override Task<QueuedMessage?> PopAtOrAfterAsync(IQueueDriver driver, string queue, DateTimeOffset availableAt)
    {
        var remaining = availableAt - _clock.GetUtcNow();
        if (remaining > TimeSpan.Zero) _clock.Advance(remaining);
        return driver.PopAsync(queue);
    }

    protected override IQueueDriver CreateDriver()
        => new MemoryQueueDriver("contract-" + Guid.NewGuid().ToString("N"), _clock);
}

public sealed class MemoryQueueTimeProviderTests
{
    [Fact]
    public async Task Size_snapshot_tracks_ready_delayed_and_reserved_work_when_the_fake_clock_advances()
    {
        var now = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var driver = new MemoryQueueDriver("size-clock-" + Guid.NewGuid().ToString("N"), timeProvider);
        var queue = "sizes";
        var ready = new QueuedMessage { Queue = queue, JobType = "test", Payload = "{}" };
        var delayed = new QueuedMessage
        {
            Queue = queue,
            JobType = "test",
            Payload = "{}",
            AvailableAt = now + TimeSpan.FromSeconds(5),
        };
        await driver.PushAsync(ready);
        await driver.PushAsync(delayed);

        var beforePop = await driver.GetSizesAsync(queue);
        beforePop.Ready.Should().Be(1);
        beforePop.Delayed.Should().Be(1);
        beforePop.Reserved.Should().Be(0);

        var reserved = (await driver.PopAsync(queue))!;
        var afterPop = await driver.GetSizesAsync(queue);
        afterPop.Ready.Should().Be(0);
        afterPop.Delayed.Should().Be(1);
        afterPop.Reserved.Should().Be(1);

        timeProvider.Advance(TimeSpan.FromSeconds(5));
        var afterDelay = await driver.GetSizesAsync(queue);
        afterDelay.Ready.Should().Be(1);
        afterDelay.Delayed.Should().Be(0);
        afterDelay.Reserved.Should().Be(1);
        (await driver.SizeAsync(queue)).Should().Be(afterDelay.Ready + afterDelay.Delayed);

        await driver.AckAsync(reserved);
        (await driver.GetSizesAsync(queue)).Reserved.Should().Be(0);
    }

    [Fact]
    public async Task Direct_push_fills_missing_timestamps_from_the_injected_time_provider()
    {
        var now = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var driver = new MemoryQueueDriver("clock-" + Guid.NewGuid().ToString("N"), timeProvider);
        var message = new QueuedMessage { Queue = "timestamps", JobType = "test", Payload = "{}" };

        await driver.PushAsync(message);

        message.CreatedAt.Should().Be(now);
        message.AvailableAt.Should().Be(now);
    }

    [Fact]
    public async Task Delayed_message_becomes_available_when_the_injected_clock_advances()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var driver = new MemoryQueueDriver("clock-" + Guid.NewGuid().ToString("N"), timeProvider);
        var queue = "delayed";
        var message = new QueuedMessage
        {
            Queue = queue,
            JobType = "test",
            Payload = "{}",
            AvailableAt = timeProvider.GetUtcNow() + TimeSpan.FromSeconds(5),
        };
        await driver.PushAsync(message);

        (await driver.PopAsync(queue)).Should().BeNull();
        timeProvider.Advance(TimeSpan.FromSeconds(5));

        (await driver.PopAsync(queue))!.Id.Should().Be(message.Id);
    }

    [Fact]
    public async Task Expired_reservation_is_reclaimed_with_a_new_token_and_stale_operations_are_noops()
    {
        var now = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var driver = new MemoryQueueDriver(
            "memory-reclaim-" + Guid.NewGuid().ToString("N"),
            TimeSpan.FromSeconds(5),
            timeProvider);
        var queue = "reclaim";
        var message = new QueuedMessage { Queue = queue, JobType = "test", Payload = "{}" };
        await driver.PushAsync(message);

        var stale = (await driver.PopAsync(queue))!;
        stale.ReservationId.Should().NotBeNullOrEmpty();
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        var current = (await driver.PopAsync(queue))!;

        current.Id.Should().Be(stale.Id);
        current.ReservationId.Should().NotBe(stale.ReservationId);
        current.Attempts.Should().Be(1);
        (await driver.TryAckAsync(stale)).Should().BeFalse();
        (await driver.TryReleaseAsync(stale, TimeSpan.Zero)).Should().BeFalse();
        (await driver.TryFailAsync(stale)).Should().BeFalse();
        (await driver.PopAsync(queue)).Should().BeNull();
        (await driver.GetSizesAsync(queue)).Reserved.Should().Be(1);
        (await driver.TryAckAsync(current)).Should().BeTrue();
    }

    [Fact]
    public async Task Concurrent_memory_workers_reserve_and_reclaim_one_message_once()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var driver = new MemoryQueueDriver(
            "memory-workers-" + Guid.NewGuid().ToString("N"),
            TimeSpan.FromSeconds(5),
            timeProvider);
        var queue = "workers";
        await driver.PushAsync(new QueuedMessage { Queue = queue, JobType = "test", Payload = "{}" });

        async Task<QueuedMessage?> PopTogetherAsync(int count)
        {
            var readyCount = 0;
            var allReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var workers = Enumerable.Range(0, count).Select(async _ =>
            {
                if (Interlocked.Increment(ref readyCount) == count) allReady.TrySetResult();
                await start.Task;
                return await driver.PopAsync(queue);
            }).ToArray();
            await allReady.Task;
            start.TrySetResult();
            var results = await Task.WhenAll(workers);
            results.Where(result => result is not null).Should().HaveCount(1);
            return results.SingleOrDefault(result => result is not null);
        }

        var first = await PopTogetherAsync(2);
        first!.Attempts.Should().Be(0);
        timeProvider.Advance(TimeSpan.FromSeconds(5));

        var reclaimed = await PopTogetherAsync(16);
        reclaimed!.Id.Should().Be(first.Id);
        reclaimed.ReservationId.Should().NotBe(first.ReservationId);
        reclaimed.Attempts.Should().Be(1);
        (await driver.PopAsync(queue)).Should().BeNull();
    }

    [Fact]
    public void Memory_visibility_timeout_must_be_positive()
    {
        var construct = () => new MemoryQueueDriver("invalid", TimeSpan.Zero);

        construct.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("visibilityTimeout");
    }

    [Fact]
    public void Memory_registration_rejects_a_non_positive_visibility_timeout()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NaravelQueue:Default"] = "memory",
                ["NaravelQueue:Stores:memory:Driver"] = "memory",
                ["NaravelQueue:Stores:memory:VisibilityTimeoutSeconds"] = "0",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddQueue(configuration).AddMemoryDriver(configuration);
        using var provider = services.BuildServiceProvider();

        var resolve = () => provider.GetRequiredService<QueueManager>().Connection("memory");

        var message = resolve.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain("'memory'").And.Contain("VisibilityTimeoutSeconds");
    }

    [Fact]
    public async Task Queue_registration_uses_a_host_supplied_time_provider()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NaravelQueue:Stores:clock:Driver"] = "memory",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddQueue(configuration).AddMemoryDriver(configuration);
        using var provider = services.BuildServiceProvider();
        var driver = provider.GetRequiredService<QueueManager>().Connection("clock");
        var queue = "di-delayed";
        var message = new QueuedMessage
        {
            Queue = queue,
            JobType = "test",
            Payload = "{}",
            AvailableAt = timeProvider.GetUtcNow() + TimeSpan.FromSeconds(5),
        };
        await driver.PushAsync(message);

        (await driver.PopAsync(queue)).Should().BeNull();
        timeProvider.Advance(TimeSpan.FromSeconds(5));

        (await driver.PopAsync(queue))!.Id.Should().Be(message.Id);
    }

    [Fact]
    public async Task Cancelled_token_is_rejected_before_mutating_memory_queue()
    {
        var driver = new MemoryQueueDriver("cancel-" + Guid.NewGuid().ToString("N"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var message = new QueuedMessage { Queue = "q", JobType = "test", Payload = "{}" };

        await ((Func<Task>)(() => driver.PushAsync(message, cts.Token))).Should().ThrowAsync<OperationCanceledException>();
        await ((Func<Task>)(() => driver.PopAsync("q", cts.Token))).Should().ThrowAsync<OperationCanceledException>();
        await ((Func<Task>)(() => driver.TryAckAsync(message, cts.Token))).Should().ThrowAsync<OperationCanceledException>();
        await ((Func<Task>)(() => driver.ReleaseAsync(message, TimeSpan.Zero, cts.Token))).Should().ThrowAsync<OperationCanceledException>();
        await ((Func<Task>)(() => driver.TryFailAsync(message, cts.Token))).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Dynamic_empty_queue_probes_do_not_leave_process_lifetime_state()
    {
        var connectionName = "state-stress-" + Guid.NewGuid().ToString("N");
        var driver = new MemoryQueueDriver(connectionName);

        await Task.WhenAll(Enumerable.Range(0, 500).Select(async i =>
        {
            await driver.PopAsync($"probe-{i}");
            await driver.GetSizesAsync($"probe-{i}");
        }));

        MemoryQueueDriver.StateCountForTests(connectionName + "::").Should().Be(0);
    }

    [Fact]
    public async Task Concurrent_dynamic_queue_use_and_terminal_cleanup_leave_no_empty_state()
    {
        var connectionName = "state-concurrency-" + Guid.NewGuid().ToString("N");
        var driver = new MemoryQueueDriver(connectionName);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 100).Select(async i =>
        {
            await start.Task;
            var queue = $"queue-{i}";
            await driver.PushAsync(new QueuedMessage { Queue = queue, JobType = "test", Payload = "{}" });
            var popped = await driver.PopAsync(queue);
            popped.Should().NotBeNull();
            (await driver.TryAckAsync(popped!)).Should().BeTrue();
        }).ToArray();
        start.SetResult();
        await Task.WhenAll(tasks);

        MemoryQueueDriver.StateCountForTests(connectionName + "::").Should().Be(0);
    }
}

public sealed class FileQueueDriverContractTests : QueueDriverContractTests
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "naravel-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public Task Shared_contract() => RunContractAsync();

    protected override IQueueDriver CreateDriver() => new FileQueueDriver(_dir);

    protected override Task CleanupAsync()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        return Task.CompletedTask;
    }
}

public class FileDriverRecoveryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "naravel-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task A_message_reserved_by_a_crashed_worker_is_reclaimed_after_the_visibility_timeout()
    {
        var now = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var d = new FileQueueDriver(_dir, TimeSpan.FromSeconds(5), timeProvider);
        var m = new QueuedMessage { Queue = "q", JobType = "x", Payload = "{}" };
        await d.PushAsync(m);

        (await d.PopAsync("q"))!.Id.Should().Be(m.Id);   // worker takes it and "crashes" (never acks)
        (await d.PopAsync("q")).Should().BeNull();        // still within the timeout
        timeProvider.Advance(TimeSpan.FromSeconds(5));

        var reclaimedMessage = (await d.PopAsync("q"))!;
        reclaimedMessage.Id.Should().Be(m.Id);
        reclaimedMessage.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task Stale_worker_cannot_ack_release_or_fail_a_reservation_that_another_worker_now_owns()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var d = new FileQueueDriver(_dir, TimeSpan.FromSeconds(5), timeProvider);
        var m = new QueuedMessage { Queue = "fence", JobType = "x", Payload = "{}" };
        await d.PushAsync(m);

        var stale = (await d.PopAsync("fence"))!;
        stale.ReservationId.Should().NotBeNullOrEmpty();
        timeProvider.Advance(TimeSpan.FromSeconds(5));

        var currentReservation = (await d.PopAsync("fence"))!;
        currentReservation.Id.Should().Be(m.Id);
        currentReservation.ReservationId.Should().NotBe(stale.ReservationId);

        await d.AckAsync(stale);                               // must not delete the second worker's reserved file
        Directory.EnumerateFiles(Path.Combine(_dir, "fence", "reserved"), "*.json").Should().HaveCount(1);

        (await d.TryReleaseAsync(stale, TimeSpan.Zero)).Should().BeFalse(); // must not create a duplicate pending copy
        Directory.EnumerateFiles(Path.Combine(_dir, "fence", "pending"), "*.json").Should().BeEmpty();

        (await d.TryFailAsync(stale)).Should().BeFalse();                // must not move the live job to failed
        Directory.Exists(Path.Combine(_dir, "fence", "failed")).Should().BeFalse();

        await d.AckAsync(currentReservation);                  // the real owner still completes it
        Directory.EnumerateFiles(Path.Combine(_dir, "fence", "reserved"), "*.json").Should().BeEmpty();
    }

    [Fact]
    public async Task Envelope_without_reservation_id_deserializes_but_cannot_settle_a_reserved_message()
    {
        const string legacyEnvelope = "{\"Id\":\"legacy1\",\"Queue\":\"q\",\"JobType\":\"x\",\"Payload\":\"{}\"}";
        var message = System.Text.Json.JsonSerializer.Deserialize<QueuedMessage>(legacyEnvelope)!;
        message.ReservationId.Should().BeNull();

        var d = new FileQueueDriver(_dir);
        await d.PushAsync(message);
        var popped = (await d.PopAsync("q"))!;
        popped.ReservationId.Should().NotBeNullOrEmpty();

        (await d.TryAckAsync(new QueuedMessage { Id = "legacy1", Queue = "q", JobType = "x", Payload = "{}" })).Should().BeFalse();
        Directory.EnumerateFiles(Path.Combine(_dir, "q", "reserved"), "*.json").Should().HaveCount(1);
        await d.AckAsync(popped);
        Directory.EnumerateFiles(Path.Combine(_dir, "q", "reserved"), "*.json").Should().BeEmpty();
    }

    [Fact]
    public async Task Many_concurrent_consumers_deliver_every_message_exactly_once_without_throwing()
    {
        // Regression for the Windows-only UnauthorizedAccessException seen in CI: reserve/rewrite/delete races between
        // workers must be absorbed by the driver, never surface as an exception.
        var d = new FileQueueDriver(_dir);
        const int total = 200;
        for (var i = 0; i < total; i++)
            await d.PushAsync(new QueuedMessage { Queue = "stress", JobType = "x", Payload = "{}" });

        var seen = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var consumers = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            var idle = 0;
            while (idle < 20)
            {
                var m = await d.PopAsync("stress");
                if (m is null) { idle++; await Task.Delay(2); continue; }
                idle = 0;
                seen.AddOrUpdate(m.Id, 1, (_, n) => n + 1);
                await d.AckAsync(m);
            }
        })).ToArray();

        await Task.WhenAll(consumers);

        seen.Should().HaveCount(total);
        seen.Values.Should().OnlyContain(n => n == 1);
        (await d.SizeAsync("stress")).Should().Be(0);
    }

    [Fact]
    public async Task Dynamic_file_queue_probes_do_not_leave_gate_state()
    {
        var d = new FileQueueDriver(_dir);
        await Task.WhenAll(Enumerable.Range(0, 500).Select(async i =>
        {
            await d.PopAsync($"probe-{i}");
            await d.GetSizesAsync($"probe-{i}");
        }));

        FileQueueDriver.GateCountForTests(Path.GetFullPath(_dir)).Should().Be(0);
    }

    [Fact]
    public async Task Gate_count_probe_is_safe_during_concurrent_queue_gate_changes()
    {
        var d = new FileQueueDriver(_dir);
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = Enumerable.Range(0, 500).Select(async i =>
        {
            await start.Task;
            await d.PopAsync($"concurrent-probe-{i}");
            await d.GetSizesAsync($"concurrent-probe-{i}");
        }).ToArray();

        var observer = Task.Run(async () =>
        {
            await start.Task;
            while (probes.Any(probe => !probe.IsCompleted))
            {
                _ = FileQueueDriver.GateCountForTests(Path.GetFullPath(_dir));
                await Task.Yield();
            }
        });

        start.SetResult(true);
        await Task.WhenAll(probes.Append(observer));

        FileQueueDriver.GateCountForTests(Path.GetFullPath(_dir)).Should().Be(0);
    }
}
