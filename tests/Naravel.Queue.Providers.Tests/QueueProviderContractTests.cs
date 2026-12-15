using System.Diagnostics;
using Confluent.Kafka;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Naravel.Queue.Batching;
using Naravel.Queue.Database;
using Naravel.Queue.Drivers;
using Naravel.Queue.Failed;
using Naravel.Queue.Jobs;
using Naravel.Queue.Kafka;
using Naravel.Queue.Providers.Tests;
using Naravel.Queue.RabbitMQ;
using Naravel.Queue.Redis;
using Naravel.Queue.Serialization;
using Naravel.Queue.Tests;
using Naravel.Testing;
using RabbitMQ.Client;
using StackExchange.Redis;
using Xunit.Abstractions;

namespace Naravel.Queue.Providers.Tests;

public sealed class DatabaseQueueProviderTests : QueueDriverContractTests
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), "naravel-queue-" + Guid.NewGuid().ToString("N") + ".db");
    private readonly DbContextOptions<SqliteQueueContext> _options;

    public DatabaseQueueProviderTests()
    {
        _options = new DbContextOptionsBuilder<SqliteQueueContext>()
            .UseSqlite($"Data Source={_databasePath}")
            .Options;
        using var context = new SqliteQueueContext(_options);
        context.Database.EnsureCreated();
    }

    [Fact]
    public Task Shared_contract() => RunContractAsync();

    [Fact]
    public async Task Reclaimed_reservation_increments_attempt_count()
    {
        var driver = new DatabaseQueueDriver<SqliteQueueContext>(
            new SqliteQueueContextFactory(_options), TimeSpan.FromMilliseconds(100));
        var message = new QueuedMessage { Queue = "reclaim", JobType = "job", Payload = "{}" };
        await driver.PushAsync(message);
        (await driver.PopAsync("reclaim"))!.Attempts.Should().Be(0);

        var reclaimed = await PopEventuallyAsync(driver, "reclaim");
        reclaimed!.Id.Should().Be(message.Id);
        reclaimed.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task Legacy_reservation_without_token_or_expiry_is_reclaimed()
    {
        var driver = new DatabaseQueueDriver<SqliteQueueContext>(new SqliteQueueContextFactory(_options));
        var message = new QueuedMessage { Queue = "legacy-reservation", JobType = "job", Payload = "{}" };
        await driver.PushAsync(message);

        await using (var db = new SqliteQueueContext(_options))
        {
            var row = await db.Set<JobRecord>().SingleAsync(job => job.Id == message.Id);
            row.ReservedAt = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
            row.ReservationId = null;
            row.ReservationExpiresAtTicks = null;
            await db.SaveChangesAsync();
        }

        var reclaimed = await driver.PopAsync("legacy-reservation");
        reclaimed.Should().NotBeNull();
        reclaimed!.Id.Should().Be(message.Id);
        reclaimed.Attempts.Should().Be(1);
        reclaimed.ReservationId.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Stale_worker_cannot_ack_release_or_fail_a_reservation_that_another_worker_now_owns()
    {
        var driver = new DatabaseQueueDriver<SqliteQueueContext>(
            new SqliteQueueContextFactory(_options), TimeSpan.FromMilliseconds(600));
        var message = new QueuedMessage { Queue = "fencing", JobType = "job", Payload = "{}" };
        await driver.PushAsync(message);

        var stale = (await driver.PopAsync("fencing"))!;
        stale.ReservationId.Should().NotBeNullOrEmpty();

        var current = (await PopEventuallyAsync(driver, "fencing"))!;
        current.Id.Should().Be(message.Id);
        current.ReservationId.Should().NotBe(stale.ReservationId);

        await driver.AckAsync(stale);                              // must NOT delete the row the second worker owns
        var afterStaleAck = await driver.GetSizesAsync("fencing");
        afterStaleAck.Ready.Should().Be(0);
        afterStaleAck.Delayed.Should().Be(0);
        afterStaleAck.Reserved.Should().Be(1);
        (await driver.SizeAsync("fencing")).Should().Be(0);

        (await driver.TryReleaseAsync(stale, TimeSpan.Zero)).Should().BeFalse(); // must NOT make it available to a third worker
        (await driver.PopAsync("fencing")).Should().BeNull();

        (await driver.TryFailAsync(stale)).Should().BeFalse();               // must NOT mark the live job as failed
        (await driver.GetSizesAsync("fencing")).Reserved.Should().Be(1);
        (await driver.SizeAsync("fencing")).Should().Be(0);

        await driver.AckAsync(current);                            // the real owner still completes it
        (await driver.SizeAsync("fencing")).Should().Be(0);
    }

    [Fact]
    public async Task A_message_without_a_reservation_id_keeps_the_unfenced_behaviour()
    {
        var driver = new DatabaseQueueDriver<SqliteQueueContext>(new SqliteQueueContextFactory(_options));
        var message = new QueuedMessage { Queue = "legacy-ack", JobType = "job", Payload = "{}" };
        await driver.PushAsync(message);
        await driver.PopAsync("legacy-ack");

        await driver.AckAsync(new QueuedMessage { Id = message.Id, Queue = "legacy-ack", JobType = "job", Payload = "{}" });

        (await driver.SizeAsync("legacy-ack")).Should().Be(0);
    }

    [Fact]
    public async Task Database_driver_roundtrips_connection_and_trace_context()
    {
        var driver = new DatabaseQueueDriver<SqliteQueueContext>(new SqliteQueueContextFactory(_options));
        var message = new QueuedMessage
        {
            Queue = "trace",
            Connection = "sqlite-store",
            JobType = "job",
            Payload = "{}",
            TraceParent = "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01",
            TraceState = "vendor=naravel"
        };

        await driver.PushAsync(message);
        var popped = await driver.PopAsync("trace");

        popped!.Connection.Should().Be("sqlite-store");
        popped.TraceParent.Should().Be(message.TraceParent);
        popped.TraceState.Should().Be(message.TraceState);
    }

    [Fact]
    public async Task Batch_state_survives_repository_recreation_and_cancellation_skips_pending_jobs()
    {
        var factory = new SqliteQueueContextFactory(_options);
        var gate = new BatchGate();
        var blockingId = Guid.NewGuid().ToString("N");
        var skippedId = Guid.NewGuid().ToString("N");
        var callbackResult = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = new BatchCallbackRegistry();
        callbacks.Register<string>("batch.finished", (completedBatch, payload, _) =>
        {
            callbackResult.TrySetResult($"{payload}:{completedBatch.CompletedJobs}:{completedBatch.CancelledJobs}");
            return Task.CompletedTask;
        });
        BatchGates.Add(blockingId, gate);
        try
        {
            await using var host = new QueueTestHost(configureServices: services =>
            {
                services.AddSingleton<IDbContextFactory<SqliteQueueContext>>(factory);
                services.AddSingleton(callbacks);
                services.AddDatabaseBatchRepository<SqliteQueueContext>();
            });
            var batch = await host.Dispatcher.BatchAsync(
                new IJob[]
                {
                    new BlockingBatchJob { RunId = blockingId },
                    new RecordingJob { RunId = skippedId }
                },
                options => options.OnQueue("q"),
                options =>
                {
                    options.AllowFailures = true;
                    options.Finally("batch.finished", "persisted");
                });
            var repository = new DatabaseBatchRepository<SqliteQueueContext>(factory, new BatchCallbackRegistry());

            await gate.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            (await repository.GetAsync(batch.Id, CancellationToken.None))!.PendingJobs.Should().Be(2);
            await repository.CancelAsync(batch.Id, CancellationToken.None);
            gate.Continue.TrySetResult(true);

            (await Wait.UntilAsync(async () => (await repository.GetAsync(batch.Id, CancellationToken.None))?.IsFinished == true)).Should().BeTrue();
            var persisted = await new DatabaseBatchRepository<SqliteQueueContext>(factory, new BatchCallbackRegistry())
                .GetAsync(batch.Id, CancellationToken.None);
            persisted!.CompletedJobs.Should().Be(1);
            persisted.CancelledJobs.Should().Be(1);
            persisted.AllowFailures.Should().BeTrue();
            Recorder.Count(skippedId, "run").Should().Be(0);
            (await callbackResult.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be("persisted:1:1");
        }
        finally
        {
            BatchGates.Remove(blockingId);
        }
    }

    [Fact]
    public async Task Dispatch_members_persist_before_publication_and_reconcile_after_repository_recreation()
    {
        var factory = new SqliteQueueContextFactory(_options);
        var repository = new DatabaseBatchRepository<SqliteQueueContext>(factory, new BatchCallbackRegistry());
        var batch = new QueueBatch { TotalJobs = 2 };
        var messages = Enumerable.Range(0, 2).Select(index => new QueuedMessage
        {
            Id = $"{batch.Id}-{index}",
            BatchId = batch.Id,
            Queue = "batch-recovery",
            JobType = "test",
            Payload = "{}"
        }).ToArray();

        await repository.RegisterDispatchAsync(
            batch,
            new BatchOptions(),
            messages,
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        var restarted = new DatabaseBatchRepository<SqliteQueueContext>(factory, new BatchCallbackRegistry());
        var persisted = (await restarted.GetAsync(batch.Id, CancellationToken.None))!;
        persisted.DispatchStatus.Should().Be(BatchDispatchStatus.Dispatching);
        persisted.DispatchMembers.Select(member => member.Status)
            .Should().OnlyContain(status => status == BatchDispatchStatus.Dispatching);

        Func<Task> cancelledReconcile = () => restarted.ReconcileAsync(
            batch.Id,
            null,
            (_, _) => throw new OperationCanceledException(),
            CancellationToken.None);
        await cancelledReconcile.Should().ThrowAsync<OperationCanceledException>();

        var publishedIds = new List<string>();
        await restarted.ReconcileAsync(batch.Id, null, (message, _) =>
        {
            message.BatchId.Should().Be(batch.Id);
            publishedIds.Add(message.Id);
            return Task.FromResult(true);
        }, CancellationToken.None);
        await restarted.ReconcileAsync(batch.Id, null, (message, _) =>
        {
            message.BatchId.Should().Be(batch.Id);
            publishedIds.Add(message.Id);
            return Task.FromResult(true);
        }, CancellationToken.None);

        publishedIds.Should().Equal($"{batch.Id}-0", $"{batch.Id}-1");
        (await restarted.GetAsync(batch.Id, CancellationToken.None))!.DispatchStatus.Should().Be(BatchDispatchStatus.Dispatched);
    }

    [Fact]
    public async Task Database_driver_deduplicates_batch_republication_by_message_id()
    {
        var driver = new DatabaseQueueDriver<SqliteQueueContext>(new SqliteQueueContextFactory(_options));
        var message = new QueuedMessage
        {
            Id = Guid.NewGuid().ToString("N"),
            BatchId = Guid.NewGuid().ToString("N"),
            Queue = "batch-idempotency",
            JobType = "test",
            Payload = "{}"
        };

        await driver.PushIfAbsentAsync(message);
        await driver.PushIfAbsentAsync(message);

        var sizes = await driver.GetSizesAsync(message.Queue);
        sizes.Ready.Should().Be(1);
        (await driver.PopAsync(message.Queue))!.Id.Should().Be(message.Id);
        (await driver.PopAsync(message.Queue)).Should().BeNull();
    }

    [Fact]
    public async Task Failed_job_can_be_retried_after_recreating_the_sqlite_store()
    {
        var factory = new SqliteQueueContextFactory(_options);
        await using var host = new QueueTestHost(configureServices: services =>
        {
            services.AddSingleton<IDbContextFactory<SqliteQueueContext>>(factory);
            services.AddDatabaseFailedJobStore<SqliteQueueContext>();
        });
        var failedJobs = host.Services.GetRequiredService<FailedJobManager>();
        var runId = Guid.NewGuid().ToString("N");
        var messageId = await host.Dispatch(new FailFirstExecutionsJob
        {
            RunId = runId,
            FailuresBeforeSuccess = 2
        });

        (await Wait.UntilAsync(async () => (await new DatabaseFailedJobStore<SqliteQueueContext>(factory)
            .ListAsync(CancellationToken.None)).Count == 1)).Should().BeTrue();
        (await failedJobs.RetryAsync(messageId)).Should().BeTrue();
        (await Wait.Until(() => Recorder.Count(runId, "succeeded") == 1)).Should().BeTrue();
        (await new DatabaseFailedJobStore<SqliteQueueContext>(factory)
            .ListAsync(CancellationToken.None)).Should().BeEmpty();
    }

    protected override IQueueDriver CreateDriver()
        => new DatabaseQueueDriver<SqliteQueueContext>(new SqliteQueueContextFactory(_options));

    protected override Task CleanupAsync()
    {
        SqliteConnection.ClearAllPools();
        if (System.IO.File.Exists(_databasePath)) System.IO.File.Delete(_databasePath);
        return Task.CompletedTask;
    }
}

public sealed class RedisQueueProviderTests : QueueDriverContractTests
{
    private IConnectionMultiplexer? _multiplexer;

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public Task Shared_contract() => RunContractAsync();

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public async Task Due_delayed_messages_are_reported_ready_before_they_are_popped()
    {
        _multiplexer = ConnectionMultiplexer.Connect(Environment.GetEnvironmentVariable("NARAVEL_TEST_REDIS")!);
        try
        {
            var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var clock = new FakeTimeProvider(now);
            var driver = new RedisQueueDriver(_multiplexer, TimeSpan.FromMinutes(1), timeProvider: clock);
            var queue = QueueName("sizes-delay");
            var message = new QueuedMessage
            {
                Queue = queue,
                JobType = "job",
                Payload = "{}",
                CreatedAt = now,
                AvailableAt = now.AddSeconds(5)
            };

            await driver.PushAsync(message);
            var beforeDue = await driver.GetSizesAsync(queue);
            beforeDue.Ready.Should().Be(0);
            beforeDue.Delayed.Should().Be(1);

            clock.Advance(TimeSpan.FromSeconds(5));
            var due = await driver.GetSizesAsync(queue);
            due.Ready.Should().Be(1);
            due.Delayed.Should().Be(0);
            due.Reserved.Should().Be(0);
            (await driver.SizeAsync(queue)).Should().Be(1);

            var popped = await driver.PopAsync(queue);
            popped!.Id.Should().Be(message.Id);
            (await driver.GetSizesAsync(queue)).Reserved.Should().Be(1);
            await driver.AckAsync(popped);
        }
        finally
        {
            await CleanupAsync();
        }
    }

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public async Task Stale_worker_cannot_ack_release_or_fail_a_reservation_that_another_worker_now_owns()
    {
        _multiplexer = ConnectionMultiplexer.Connect(Environment.GetEnvironmentVariable("NARAVEL_TEST_REDIS")!);
        try
        {
            var driver = new RedisQueueDriver(_multiplexer, TimeSpan.FromSeconds(1));
            var queue = QueueName("fencing");
            var message = Msg(queue);
            await driver.PushAsync(message);

            var stale = (await driver.PopAsync(queue))!;
            stale.ReservationId.Should().NotBeNullOrEmpty();

            var current = (await PopEventuallyAsync(driver, queue))!;
            current.Id.Should().Be(message.Id);
            current.ReservationId.Should().NotBe(stale.ReservationId);
            current.Attempts.Should().Be(1);

            await driver.AckAsync(stale);
            (await driver.TryReleaseAsync(stale, TimeSpan.Zero)).Should().BeFalse();
            (await driver.TryFailAsync(stale)).Should().BeFalse();
            (await driver.PopAsync(queue)).Should().BeNull("the live reservation must survive a stale worker's Ack/Release/Fail");

            await driver.AckAsync(current);
            (await driver.SizeAsync(queue)).Should().Be(0);
        }
        finally
        {
            await CleanupAsync();
        }
    }

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public async Task Two_independent_workers_fence_late_ack_and_fail_after_reclaim()
    {
        _multiplexer = ConnectionMultiplexer.Connect(Environment.GetEnvironmentVariable("NARAVEL_TEST_REDIS")!);
        try
        {
            using var workerBConnection = ConnectionMultiplexer.Connect(Environment.GetEnvironmentVariable("NARAVEL_TEST_REDIS")!);
            workerBConnection.Should().NotBeSameAs(_multiplexer);

            var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var clock = new FakeTimeProvider(now);
            var workerA = new RedisQueueDriver(_multiplexer, TimeSpan.FromSeconds(1), timeProvider: clock);
            var workerB = new RedisQueueDriver(workerBConnection, TimeSpan.FromSeconds(1), timeProvider: clock);
            var queue = QueueName("two-worker-fencing");
            var message = new QueuedMessage
            {
                Queue = queue,
                JobType = "job",
                Payload = "{}",
                CreatedAt = now,
                AvailableAt = now
            };

            await workerA.PushAsync(message);
            var workerAReservation = (await workerA.PopAsync(queue))!;
            workerAReservation.ReservationId.Should().NotBeNullOrEmpty();
            (await workerB.PopAsync(queue)).Should().BeNull("Worker A's visibility lease is still live");

            clock.Advance(TimeSpan.FromSeconds(2));
            var workerBReservation = (await workerB.PopAsync(queue))!;
            workerBReservation.Id.Should().Be(message.Id);
            workerBReservation.ReservationId.Should().NotBeNullOrEmpty()
                .And.NotBe(workerAReservation.ReservationId);
            workerBReservation.Attempts.Should().Be(1);

            (await workerA.TryAckAsync(workerAReservation)).Should().BeFalse();
            (await workerA.TryFailAsync(workerAReservation)).Should().BeFalse();
            var afterStaleSettlement = await workerB.GetSizesAsync(queue);
            afterStaleSettlement.Ready.Should().Be(0);
            afterStaleSettlement.Reserved.Should().Be(1);
            (await workerB.PopAsync(queue)).Should().BeNull("the reclaimed reservation remains with Worker B");

            (await workerB.TryAckAsync(workerBReservation)).Should().BeTrue();
            (await workerB.TryAckAsync(workerBReservation)).Should().BeFalse();
            (await workerB.TryFailAsync(workerBReservation)).Should().BeFalse();
            var afterCompletion = await workerB.GetSizesAsync(queue);
            afterCompletion.Ready.Should().Be(0);
            afterCompletion.Reserved.Should().Be(0);
            (await workerB.SizeAsync(queue)).Should().Be(0);
        }
        finally
        {
            await CleanupAsync();
        }
    }

    protected override IQueueDriver CreateDriver()
    {
        _multiplexer = ConnectionMultiplexer.Connect(Environment.GetEnvironmentVariable("NARAVEL_TEST_REDIS")!);
        return new RedisQueueDriver(_multiplexer, TimeSpan.FromSeconds(30));
    }

    protected override Task CleanupAsync()
    {
        if (_multiplexer is null) return Task.CompletedTask;

        var database = _multiplexer.GetDatabase();
        foreach (var endpoint in _multiplexer.GetEndPoints())
        {
            var server = _multiplexer.GetServer(endpoint);
            if (!server.IsConnected || server.IsReplica) continue;
            var keys = server.Keys(database.Database, $"netqueue:{QueuePrefix}*").ToArray();
            if (keys.Length > 0) database.KeyDelete(keys);
        }

        _multiplexer.Dispose();
        return Task.CompletedTask;
    }
}

public sealed class RedisFailedJobStoreTests
{
    [ServiceFact("NARAVEL_TEST_REDIS")]
    public async Task Failed_records_survive_store_recreation_and_support_forget_and_flush()
    {
        using var multiplexer = ConnectionMultiplexer.Connect(Environment.GetEnvironmentVariable("NARAVEL_TEST_REDIS")!);
        var key = $"netqueue:tests:failed:{Guid.NewGuid():N}";
        var store = new RedisFailedJobStore(multiplexer, key);
        var first = new QueuedMessage { Id = Guid.NewGuid().ToString("N"), Queue = "q", JobType = "recording", Payload = "{}" };
        var second = new QueuedMessage { Id = Guid.NewGuid().ToString("N"), Queue = "q", JobType = "recording", Payload = "{}" };
        await store.RecordAsync(first, new InvalidOperationException("first"), CancellationToken.None);
        await store.RecordAsync(second, new InvalidOperationException("second"), CancellationToken.None);

        var recreatedStore = new RedisFailedJobStore(multiplexer, key);
        (await recreatedStore.ListAsync(CancellationToken.None)).Should().HaveCount(2);
        (await recreatedStore.ForgetAsync(first.Id, CancellationToken.None)).Should().BeTrue();
        (await recreatedStore.FlushAsync(CancellationToken.None)).Should().Be(1);
        (await recreatedStore.ListAsync(CancellationToken.None)).Should().BeEmpty();
    }
}

public sealed class RedisBatchRepositoryTests
{
    [ServiceFact("NARAVEL_TEST_REDIS")]
    public async Task Batch_state_survives_repository_recreation()
    {
        using var multiplexer = ConnectionMultiplexer.Connect(Environment.GetEnvironmentVariable("NARAVEL_TEST_REDIS")!);
        var keyPrefix = $"netqueue:tests:batches:{Guid.NewGuid():N}";
        var callbacks = new BatchCallbackRegistry();
        var repository = new RedisBatchRepository(multiplexer, callbacks, keyPrefix);
        var batch = new QueueBatch { TotalJobs = 2 };
        await repository.RegisterAsync(batch, new BatchOptions { AllowFailures = true }, CancellationToken.None);
        await repository.MarkJobCompletedAsync(batch.Id, CancellationToken.None);

        var recreated = new RedisBatchRepository(multiplexer, callbacks, keyPrefix);
        (await recreated.GetAsync(batch.Id, CancellationToken.None))!.CompletedJobs.Should().Be(1);
        await recreated.CancelAsync(batch.Id, CancellationToken.None);
        await recreated.MarkJobCancelledAsync(batch.Id, CancellationToken.None);
        var persisted = await recreated.GetAsync(batch.Id, CancellationToken.None);
        persisted!.IsFinished.Should().BeTrue();
        persisted.IsCancelled.Should().BeTrue();

        var database = multiplexer.GetDatabase();
        await database.KeyDeleteAsync($"{keyPrefix}:{batch.Id}");
        await database.SetRemoveAsync($"{keyPrefix}:index", batch.Id);
    }

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public async Task Dispatch_members_survive_repository_recreation_and_resume_idempotently()
    {
        using var multiplexer = ConnectionMultiplexer.Connect(Environment.GetEnvironmentVariable("NARAVEL_TEST_REDIS")!);
        var keyPrefix = $"netqueue:tests:batches:dispatch:{Guid.NewGuid():N}";
        var callbacks = new BatchCallbackRegistry();
        var repository = new RedisBatchRepository(multiplexer, callbacks, keyPrefix);
        var batch = new QueueBatch { TotalJobs = 2 };
        var messages = Enumerable.Range(0, 2).Select(index => new QueuedMessage
        {
            Id = $"{batch.Id}-{index}",
            BatchId = batch.Id,
            Queue = "batch-recovery",
            JobType = "test",
            Payload = "{}"
        }).ToArray();

        try
        {
            await repository.RegisterDispatchAsync(
                batch,
                new BatchOptions(),
                messages,
                DateTimeOffset.UtcNow,
                CancellationToken.None);

            var restarted = new RedisBatchRepository(multiplexer, callbacks, keyPrefix);
            var persisted = (await restarted.GetAsync(batch.Id, CancellationToken.None))!;
            persisted.DispatchStatus.Should().Be(BatchDispatchStatus.Dispatching);
            persisted.DispatchMembers.Select(member => member.Status)
                .Should().OnlyContain(status => status == BatchDispatchStatus.Dispatching);

            Func<Task> cancelledReconcile = () => restarted.ReconcileAsync(
                batch.Id,
                null,
                (_, _) => throw new OperationCanceledException(),
                CancellationToken.None);
            await cancelledReconcile.Should().ThrowAsync<OperationCanceledException>();

            var publishedIds = new List<string>();
            await restarted.ReconcileAsync(batch.Id, null, (message, _) =>
            {
                message.BatchId.Should().Be(batch.Id);
                publishedIds.Add(message.Id);
                return Task.FromResult(true);
            }, CancellationToken.None);
            await restarted.ReconcileAsync(batch.Id, null, (message, _) =>
            {
                message.BatchId.Should().Be(batch.Id);
                publishedIds.Add(message.Id);
                return Task.FromResult(true);
            }, CancellationToken.None);

            publishedIds.Should().Equal($"{batch.Id}-0", $"{batch.Id}-1");
            (await restarted.GetAsync(batch.Id, CancellationToken.None))!.DispatchStatus.Should().Be(BatchDispatchStatus.Dispatched);
        }
        finally
        {
            var database = multiplexer.GetDatabase();
            await database.KeyDeleteAsync($"{keyPrefix}:{batch.Id}");
            await database.SetRemoveAsync($"{keyPrefix}:index", batch.Id);
        }
    }
}

public sealed class RabbitMqQueueProviderTests : QueueDriverContractTests
{
    protected override bool ReportsReservedCount => false;

    [ServiceFact("NARAVEL_TEST_RABBITMQ")]
    public Task Shared_contract() => RunContractAsync();

    [ServiceFact("NARAVEL_TEST_RABBITMQ")]
    public async Task Sizes_include_delayed_messages_until_expiry_and_exclude_reserved_messages()
    {
        var driver = CreateDriver();
        var queue = QueueName("sizes-delay");
        try
        {
            await driver.GetSizesAsync(queue);
            await driver.PushAsync(Msg(queue, delay: TimeSpan.FromSeconds(10)));
            var delayed = await GetSizesEventuallyAsync(
                driver, queue, sizes => sizes.Ready == 0 && sizes.Delayed == 1, timeoutMs: 30000);
            delayed.Reserved.Should().BeNull();
            (await driver.SizeAsync(queue)).Should().Be(1);

            var ready = await GetSizesEventuallyAsync(
                driver, queue, sizes => sizes.Ready == 1 && sizes.Delayed == 0, timeoutMs: 30000);
            ready.Reserved.Should().BeNull();

            var reserved = (await PopEventuallyAsync(driver, queue, TimeSpan.FromSeconds(10)))!;
            var afterPop = await GetSizesEventuallyAsync(
                driver, queue, sizes => sizes.Ready == 0 && sizes.Delayed == 0, timeoutMs: 10000);
            afterPop.Reserved.Should().BeNull();
            (await driver.SizeAsync(queue)).Should().Be(0);

            await driver.AckAsync(reserved);
            (await driver.SizeAsync(queue)).Should().Be(0);
        }
        finally
        {
            if (driver is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync();
            await CleanupAsync();
        }
    }

    protected override IQueueDriver CreateDriver()
    {
        var uri = new Uri(Environment.GetEnvironmentVariable("NARAVEL_TEST_RABBITMQ")!);
        var credentials = uri.UserInfo.Split(':', 2);
        var virtualHost = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        return new RabbitMqQueueDriver(
            uri.Host,
            uri.Port,
            credentials.Length > 0 ? Uri.UnescapeDataString(credentials[0]) : null,
            credentials.Length > 1 ? Uri.UnescapeDataString(credentials[1]) : null,
            string.IsNullOrEmpty(virtualHost) ? "/" : virtualHost);
    }

    protected override async Task CleanupAsync()
    {
        var uri = new Uri(Environment.GetEnvironmentVariable("NARAVEL_TEST_RABBITMQ")!);
        var credentials = uri.UserInfo.Split(':', 2);
        var factory = new ConnectionFactory
        {
            HostName = uri.Host,
            Port = uri.Port,
            UserName = credentials.Length > 0 ? Uri.UnescapeDataString(credentials[0]) : "guest",
            Password = credentials.Length > 1 ? Uri.UnescapeDataString(credentials[1]) : "guest",
            VirtualHost = string.IsNullOrEmpty(uri.AbsolutePath.TrimStart('/'))
                ? "/"
                : Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')),
            ClientProvidedName = "naravel-tests-cleanup"
        };

        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        foreach (var queue in UsedQueueNames)
        {
            await channel.QueueDeleteAsync($"netqueue.ready.{queue}");
            await channel.QueueDeleteAsync($"netqueue.delay.{queue}");
            await channel.QueueDeleteAsync($"netqueue.failed.{queue}");
        }
    }
}

public sealed class KafkaQueueProviderTests : QueueDriverContractTests
{
    private readonly ITestOutputHelper _output;

    public KafkaQueueProviderTests(ITestOutputHelper output) => _output = output;

    [ServiceFact("NARAVEL_TEST_KAFKA")]
    public Task Shared_contract() => RunContractAsync();

    [ServiceFact("NARAVEL_TEST_KAFKA")]
    public async Task Pop_on_an_empty_queue_honours_cancellation_without_waiting_for_the_poll_window()
    {
        var driver = CreateDriver();
        try
        {
            var queue = QueueName($"cancel-{Guid.NewGuid():N}");
            using var cancel = new CancellationTokenSource();
            await cancel.CancelAsync();

            // A token that is already cancelled must surface at once, not after a 200 ms blocking poll.
            var pop = () => driver.PopAsync(queue, cancel.Token);
            await pop.Should().ThrowAsync<OperationCanceledException>();
        }
        finally { (driver as IDisposable)?.Dispose(); }
    }

    [ServiceFact("NARAVEL_TEST_KAFKA")]
    public async Task Idle_consumer_of_another_queue_does_not_stall_a_new_queue()
    {
        var driver = CreateDriver();
        try
        {
            for (var trial = 1; trial <= 5; trial++)
            {
                var queue = QueueName($"idle-consumer-{trial}-{Guid.NewGuid():N}");
                var probe = new QueuedMessage
                {
                    Queue = queue,
                    JobType = "idle-consumer-regression",
                    Payload = "{}"
                };

                await driver.PushAsync(probe);
                var pushedAt = Stopwatch.GetTimestamp();
                var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
                var nullPolls = 0;
                QueuedMessage? popped = null;

                while (DateTimeOffset.UtcNow < deadline)
                {
                    popped = await driver.PopAsync(queue);
                    if (popped is not null) break;

                    nullPolls++;
                    await Task.Delay(TimeSpan.FromMilliseconds(200));
                }

                var elapsedMilliseconds = Stopwatch.GetElapsedTime(pushedAt).TotalMilliseconds;
                _output.WriteLine(
                    $"idle-consumer trial={trial} queue={queue} latencyMs={elapsedMilliseconds:F1} nullPolls={nullPolls} received={popped is not null}");

                popped.Should().NotBeNull($"a new queue must not be stalled by the idle consumers of earlier queues (probe {probe.Id}, trial {trial})");
                popped!.Id.Should().Be(probe.Id);
                await driver.AckAsync(popped);
            }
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

    // PDR-012a (AUDIT D-29): Kafka cannot delay one record without blocking the ones behind it, so a worker retry is
    // delivered immediately and the backoff is not applied. Before the change a 30 s backoff held back every record in
    // the (single-partition) queue for 30 s, which would exceed the 15 s windows below.
    [ServiceFact("NARAVEL_TEST_KAFKA")]
    public async Task A_retry_with_backoff_is_delivered_immediately_and_does_not_block_later_records()
    {
        var driver = CreateDriver();
        try
        {
            var queue = QueueName("retry-now-" + Guid.NewGuid().ToString("N"));
            await WarmUpQueueAsync(driver, queue);

            var job = Msg(queue);
            await driver.PushAsync(job);
            var attempt = (await PopEventuallyAsync(driver, queue, TimeSpan.FromSeconds(20)))!;
            attempt.Attempts = 1;
            await driver.ReleaseAsync(attempt, TimeSpan.FromSeconds(30));

            var other = Msg(queue);
            await driver.PushAsync(other);
            var releasedAt = Stopwatch.GetTimestamp();

            var delivered = new List<string>();
            for (var i = 0; i < 2; i++)
            {
                var message = await PopEventuallyAsync(driver, queue, TimeSpan.FromSeconds(15));
                message.Should().NotBeNull("the retry and the unrelated record must both be delivered without waiting for the backoff");
                delivered.Add(message!.Id);
                await driver.AckAsync(message);
            }

            Stopwatch.GetElapsedTime(releasedAt).Should().BeLessThan(TimeSpan.FromSeconds(15));
            delivered.Should().BeEquivalentTo(new[] { job.Id, other.Id });
        }
        finally
        {
            if (driver is IDisposable disposable) disposable.Dispose();
            await CleanupAsync();
        }
    }

    // Compatibility: a record that an earlier preview wrote with a future AvailableAt (delayed dispatch) is still read and
    // honored. It is produced here with a raw producer because the driver now refuses to write such a record.
    [ServiceFact("NARAVEL_TEST_KAFKA")]
    public async Task A_record_written_by_an_older_version_with_a_future_AvailableAt_is_still_honored()
    {
        var driver = CreateDriver();
        try
        {
            var queue = QueueName("legacy-delayed-" + Guid.NewGuid().ToString("N"));
            await WarmUpQueueAsync(driver, queue);

            var legacy = Msg(queue, delay: TimeSpan.FromSeconds(3));
            using (var producer = new ProducerBuilder<string, string>(new ProducerConfig
            {
                BootstrapServers = Environment.GetEnvironmentVariable("NARAVEL_TEST_KAFKA")!
            }).Build())
            {
                await producer.ProduceAsync($"netqueue-{queue}", new Message<string, string>
                {
                    Key = legacy.Id,
                    Value = System.Text.Json.JsonSerializer.Serialize(legacy)
                });
            }

            await AssertNothingDeliveredForAsync(driver, queue, TimeSpan.FromSeconds(1.5));

            var popped = await PopEventuallyAsync(driver, queue, TimeSpan.FromSeconds(20));
            popped.Should().NotBeNull();
            popped!.Id.Should().Be(legacy.Id);
            await driver.AckAsync(popped);
        }
        finally
        {
            if (driver is IDisposable disposable) disposable.Dispose();
            await CleanupAsync();
        }
    }

    private static async Task AssertNothingDeliveredForAsync(IQueueDriver driver, string queue, TimeSpan window)
    {
        var until = DateTimeOffset.UtcNow + window;
        while (DateTimeOffset.UtcNow < until)
        {
            (await driver.PopAsync(queue)).Should().BeNull("a legacy record with a future AvailableAt is not delivered before it is due");
            await Task.Delay(200);
        }
    }

    protected override bool SizeIsUnavailable => true;

    protected override bool ReportsReservedCount => false;

    protected override bool SupportsDelayedDelivery => false;

    protected override Task WarmUpQueueAsync(IQueueDriver driver, string queue) => WarmUpWithProbeAsync(driver, queue);

    protected override Task SettleBeforePriorityPopAsync(
        IQueueDriver driver,
        string queue,
        IReadOnlyCollection<string> messageIds)
    {
        var remaining = new HashSet<string>(messageIds, StringComparer.Ordinal);
        var bootstrapServers = Environment.GetEnvironmentVariable("NARAVEL_TEST_KAFKA")!;
        var config = new ConsumerConfig
        {
            BootstrapServers = bootstrapServers,
            GroupId = "naravel-priority-probe-" + Guid.NewGuid().ToString("N"),
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false
        };
        using var consumer = new ConsumerBuilder<string, string>(config).Build();
        consumer.Subscribe($"netqueue-{queue}");
        var started = Stopwatch.GetTimestamp();
        while (remaining.Count > 0)
        {
            var result = consumer.Consume(TimeSpan.FromMilliseconds(100));
            if (result?.Message?.Value is { } json &&
                QueueEnvelopeJson.Deserialize(json) is { } message)
                remaining.Remove(message.Id);

            if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(10))
                throw new Xunit.Sdk.XunitException(
                    $"Kafka did not make both priority messages visible before the bounded checkpoint; {remaining.Count} remain.");
        }

        return Task.CompletedTask;
    }

    protected override IQueueDriver CreateDriver()
        => new KafkaQueueDriver(
            Environment.GetEnvironmentVariable("NARAVEL_TEST_KAFKA")!,
            "naravel-tests-" + QueuePrefix);

    protected override async Task CleanupAsync()
    {
        var bootstrapServers = Environment.GetEnvironmentVariable("NARAVEL_TEST_KAFKA")!;
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrapServers }).Build();
        try
        {
            await admin.DeleteTopicsAsync(UsedQueueNames.Select(queue => $"netqueue-{queue}"));
            await admin.DeleteTopicsAsync(UsedQueueNames.Select(queue => $"netqueue-{queue}-failed"));
        }
        catch (KafkaException)
        {
        }
    }
}

public sealed class SqliteQueueContext(DbContextOptions<SqliteQueueContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ConfigureQueueJobs();
        var utcTicks = new ValueConverter<DateTimeOffset, long>(
            value => value.UtcTicks,
            ticks => new DateTimeOffset(ticks, TimeSpan.Zero));
        modelBuilder.Entity<JobRecord>().Property(job => job.CreatedAt).HasConversion(utcTicks);
        modelBuilder.Entity<JobRecord>().Property(job => job.AvailableAt).HasConversion(utcTicks);
        modelBuilder.Entity<JobRecord>().Property(job => job.ReservedAt).HasConversion(utcTicks);
        modelBuilder.Entity<JobRecord>().Property(job => job.FailedAt).HasConversion(utcTicks);
    }
}

public sealed class SqliteQueueContextFactory(DbContextOptions<SqliteQueueContext> options)
    : IDbContextFactory<SqliteQueueContext>
{
    public SqliteQueueContext CreateDbContext() => new(options);

    public Task<SqliteQueueContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CreateDbContext());
    }
}
