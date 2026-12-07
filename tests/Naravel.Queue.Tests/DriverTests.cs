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

    protected virtual bool SupportsSize => true;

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

    protected static QueuedMessage Msg(string queue, int priority = 0, TimeSpan? delay = null) => new()
    {
        Queue = queue,
        JobType = "x",
        Payload = "{}",
        Priority = priority,
        AvailableAt = DateTimeOffset.UtcNow + (delay ?? TimeSpan.Zero),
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

    // Brokers with asynchronous consumer start-up (Kafka) override this so the first real assertion on a queue does not
    // race the consumer joining its group. Other drivers keep the default no-op and are tested exactly as before.
    protected virtual Task WarmUpQueueAsync(IQueueDriver driver, string queue) => Task.CompletedTask;

    // Kafka only prioritizes records that already reached the consumer in one poll batch (documented limitation: later
    // arrivals are not reordered). Drivers like that override this to let both pushed messages arrive before popping.
    protected virtual Task SettleBeforePriorityPopAsync() => Task.CompletedTask;

    protected static async Task WarmUpWithProbeAsync(IQueueDriver driver, string queue)
    {
        var probe = Msg(queue);
        await driver.PushAsync(probe);
        var popped = await PopEventuallyAsync(driver, queue);
        popped.Should().NotBeNull("the driver must deliver a probe message to a freshly created queue");
        await driver.AckAsync(popped!);
    }

    protected async Task RunContractAsync()
    {
        var driver = CreateDriver();
        try
        {
            var emptyQueue = QueueName("empty");
            (await driver.PopAsync(emptyQueue)).Should().BeNull();

            var ackQueue = QueueName("ack");
            await WarmUpQueueAsync(driver, ackQueue);
            var message = Msg(ackQueue);
            await driver.PushAsync(message);
            if (SupportsSize)
                (await driver.SizeAsync(ackQueue)).Should().Be(1);
            var popped = await PopEventuallyAsync(driver, ackQueue);
            popped!.Id.Should().Be(message.Id);
            (await driver.PopAsync(ackQueue)).Should().BeNull("a reserved message must not be handed out again");
            await driver.AckAsync(popped);
            (await driver.PopAsync(ackQueue)).Should().BeNull();
            if (SupportsSize)
                (await driver.SizeAsync(ackQueue)).Should().Be(0);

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
            var beforePush = DateTimeOffset.UtcNow;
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
                var delayed = Msg(delayedQueue, delay: TimeSpan.FromMilliseconds(300));
                await driver.PushAsync(delayed);
                var early = await driver.PopAsync(delayedQueue);
                if (early is not null)
                {
                    early.ReservedAt.Should().NotBeNull();
                    early.ReservedAt!.Value.Should().BeOnOrAfter(delayed.AvailableAt,
                        "a slow publish or pop must not turn an already-due message into a false early-delivery failure");
                    await driver.AckAsync(early);
                }
                else
                {
                    var remaining = delayed.AvailableAt - DateTimeOffset.UtcNow;
                    if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
                    (await PopEventuallyAsync(driver, delayedQueue)).Should().NotBeNull();
                }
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
                await SettleBeforePriorityPopAsync();
                (await PopEventuallyAsync(driver, priorityQueue))!.Id.Should().Be(high.Id);
                (await PopEventuallyAsync(driver, priorityQueue))!.Id.Should().Be(low.Id);
            }

            var releaseQueue = QueueName("release");
            await WarmUpQueueAsync(driver, releaseQueue);
            await driver.PushAsync(Msg(releaseQueue));
            var released = (await PopEventuallyAsync(driver, releaseQueue))!;
            released.Attempts = 1;
            var releaseClock = System.Diagnostics.Stopwatch.StartNew();
            await driver.ReleaseAsync(released, TimeSpan.FromMilliseconds(200));
            if (SupportsDelayedDelivery)
            {
                // Only assert "not yet visible" while the delay can still be running; a slow CI runner may take
                // longer than the delay just to confirm the publish (D-33).
                var early = await driver.PopAsync(releaseQueue);
                if (releaseClock.ElapsedMilliseconds < 150) early.Should().BeNull();
                else if (early is not null) await driver.ReleaseAsync(early, TimeSpan.Zero);
                await Task.Delay(300);
            }
            var retried = await PopEventuallyAsync(driver, releaseQueue);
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
            if (SupportsSize)
                (await driver.SizeAsync(failedQueue)).Should().Be(0);

            var isolatedQueue = QueueName("isolated");
            await WarmUpQueueAsync(driver, isolatedQueue);
            var otherQueue = QueueName("other");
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
    [Fact]
    public Task Shared_contract() => RunContractAsync();

    protected override IQueueDriver CreateDriver()
        => new MemoryQueueDriver("contract-" + Guid.NewGuid().ToString("N"));
}

public sealed class MemoryQueueTimeProviderTests
{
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
        var d = new FileQueueDriver(_dir, TimeSpan.FromMilliseconds(150));
        var m = new QueuedMessage { Queue = "q", JobType = "x", Payload = "{}" };
        await d.PushAsync(m);

        (await d.PopAsync("q"))!.Id.Should().Be(m.Id);   // worker takes it and "crashes" (never acks)
        (await d.PopAsync("q")).Should().BeNull();        // still within the timeout

        await Task.Delay(300);
        var reclaimed = await d.PopAsync("q");
        reclaimed!.Id.Should().Be(m.Id);
        reclaimed.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task Stale_worker_cannot_ack_release_or_fail_a_reservation_that_another_worker_now_owns()
    {
        var d = new FileQueueDriver(_dir, TimeSpan.FromMilliseconds(600));
        var m = new QueuedMessage { Queue = "fence", JobType = "x", Payload = "{}" };
        await d.PushAsync(m);

        var stale = (await d.PopAsync("fence"))!;
        stale.ReservationId.Should().NotBeNullOrEmpty();

        await Task.Delay(900); // the first worker is too slow: its reservation is reclaimed and re-reserved
        var current = (await d.PopAsync("fence"))!;
        current.Id.Should().Be(m.Id);
        current.ReservationId.Should().NotBe(stale.ReservationId);

        await d.AckAsync(stale);                               // must not delete the second worker's reserved file
        Directory.EnumerateFiles(Path.Combine(_dir, "fence", "reserved"), "*.json").Should().HaveCount(1);

        await d.ReleaseAsync(stale, TimeSpan.Zero);            // must not create a duplicate pending copy
        Directory.EnumerateFiles(Path.Combine(_dir, "fence", "pending"), "*.json").Should().BeEmpty();

        (await d.TryFailAsync(stale)).Should().BeFalse();                // must not move the live job to failed
        Directory.Exists(Path.Combine(_dir, "fence", "failed")).Should().BeFalse();

        await d.AckAsync(current);                             // the real owner still completes it
        Directory.EnumerateFiles(Path.Combine(_dir, "fence", "reserved"), "*.json").Should().BeEmpty();
    }

    [Fact]
    public async Task Envelope_without_reservation_id_deserializes_and_stays_unfenced()
    {
        const string legacyEnvelope = "{\"Id\":\"legacy1\",\"Queue\":\"q\",\"JobType\":\"x\",\"Payload\":\"{}\"}";
        var message = System.Text.Json.JsonSerializer.Deserialize<QueuedMessage>(legacyEnvelope)!;
        message.ReservationId.Should().BeNull();

        var d = new FileQueueDriver(_dir);
        await d.PushAsync(message);
        var popped = (await d.PopAsync("q"))!;
        popped.ReservationId.Should().NotBeNullOrEmpty();

        await d.AckAsync(new QueuedMessage { Id = "legacy1", Queue = "q", JobType = "x", Payload = "{}" });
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
}
