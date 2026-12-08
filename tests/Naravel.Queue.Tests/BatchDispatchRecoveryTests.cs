using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Naravel.Queue.Batching;
using Naravel.Queue.Dispatch;
using Naravel.Queue.Drivers;
using Naravel.Queue.Extensions;
using Naravel.Queue.Jobs;
using Naravel.Queue.Memory;
using Naravel.Queue.Serialization;

namespace Naravel.Queue.Tests;

public sealed class BatchDispatchRecoveryTests
{
    [Fact]
    public async Task Partial_dispatch_is_reconciled_without_republishing_completed_members()
    {
        var driver = new RecordingDriver(failOnPush: 2);
        using var services = CreateServices(driver);
        var repository = new InMemoryBatchRepository();
        var dispatcher = CreateDispatcher(services, repository);

        Func<Task> dispatch = () => dispatcher.BatchAsync(
            new IJob[] { new RecordingJob(), new RecordingJob() },
            options => options.OnQueue("batch-recovery"));
        var exception = await dispatch.Should().ThrowAsync<PartialBatchDispatchException>();

        var batchId = exception.Which.BatchId;
        exception.Which.Members.Select(member => member.Status)
            .Should().Equal(BatchDispatchStatus.Dispatched, BatchDispatchStatus.Dispatching);
        exception.Which.Members.Select(member => member.JobId)
            .Should().Equal($"{batchId}-0", $"{batchId}-1");

        await repository.ReconcileAsync(
            batchId,
            fencingToken: null,
            dispatcher.PublishAsync,
            CancellationToken.None);
        await repository.ReconcileAsync(
            batchId,
            fencingToken: null,
            dispatcher.PublishAsync,
            CancellationToken.None);

        var batch = (await repository.GetAsync(batchId, CancellationToken.None))!;
        batch.DispatchStatus.Should().Be(BatchDispatchStatus.Dispatched);
        batch.DispatchMembers.Select(member => member.Status)
            .Should().OnlyContain(status => status == BatchDispatchStatus.Dispatched);
        driver.Attempts.Select(message => message.Id)
            .Should().Equal($"{batchId}-0", $"{batchId}-1", $"{batchId}-1");
        driver.Attempts.Should().OnlyContain(message => message.BatchId == batchId);
    }

    [Fact]
    public async Task Unique_batch_member_reconciliation_reuses_the_persisted_owner_token()
    {
        var driver = new RecordingDriver();
        using var services = CreateServices(driver);
        var gate = new RecordingUniqueGate();
        var dispatcher = CreateDispatcher(services, new InMemoryBatchRepository(), gate);
        var message = dispatcher.CreateMessage(new UniqueRecordingJob());
        message.Id = "batch-unique-0";
        message.BatchId = "batch-unique";

        (await dispatcher.PublishAsync(message, CancellationToken.None)).Should().BeTrue();
        (await dispatcher.PublishAsync(message, CancellationToken.None)).Should().BeTrue();

        gate.OwnerTokens.Should().HaveCount(2).And.OnlyContain(token => token == message.UniqueOwnerToken);
        driver.Attempts.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_stale_fencing_token_cannot_mark_a_member_dispatched()
    {
        var repository = new InMemoryBatchRepository();
        var batch = new QueueBatch { TotalJobs = 1 };
        var message = new QueuedMessage
        {
            Id = $"{batch.Id}-0",
            BatchId = batch.Id,
            Queue = "batch-fencing",
            JobType = "test",
            Payload = "{}"
        };
        await repository.RegisterDispatchAsync(
            batch,
            new BatchOptions(),
            new[] { message },
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        var firstPublishStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPublish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleReconciliation = repository.ReconcileAsync(batch.Id, 1, async (_, cancellationToken) =>
        {
            firstPublishStarted.TrySetResult(true);
            await releaseFirstPublish.Task.WaitAsync(cancellationToken);
            return true;
        }, CancellationToken.None);
        await firstPublishStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await repository.ReconcileAsync(batch.Id, 2, (_, _) => Task.FromResult(true), CancellationToken.None);
        releaseFirstPublish.TrySetResult(true);

        Func<Task> staleAction = () => staleReconciliation;
        await staleAction.Should().ThrowAsync<OperationCanceledException>();
        (await repository.GetAsync(batch.Id, CancellationToken.None))!.DispatchStatus.Should().Be(BatchDispatchStatus.Dispatched);
    }

    [Fact]
    public async Task Reconciliation_cancellation_is_not_reported_as_partial_dispatch()
    {
        var repository = new InMemoryBatchRepository();
        var batch = new QueueBatch { TotalJobs = 1 };
        var message = new QueuedMessage
        {
            Id = $"{batch.Id}-0",
            BatchId = batch.Id,
            Queue = "batch-cancellation",
            JobType = "test",
            Payload = "{}"
        };
        await repository.RegisterDispatchAsync(
            batch,
            new BatchOptions(),
            new[] { message },
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Func<Task> reconcile = () => repository.ReconcileAsync(
            batch.Id,
            null,
            (_, _) => throw new OperationCanceledException(),
            CancellationToken.None);

        await reconcile.Should().ThrowAsync<OperationCanceledException>();
        (await repository.GetAsync(batch.Id, CancellationToken.None))!.DispatchStatus.Should().Be(BatchDispatchStatus.Dispatching);
    }

    [Fact]
    public async Task Concurrent_reconcilers_share_one_batch_lease()
    {
        var repository = new InMemoryBatchRepository();
        var batch = new QueueBatch { TotalJobs = 1 };
        var message = new QueuedMessage
        {
            Id = $"{batch.Id}-0",
            BatchId = batch.Id,
            Queue = "batch-reconcile",
            JobType = "test",
            Payload = "{}"
        };
        await repository.RegisterDispatchAsync(
            batch,
            new BatchOptions(),
            new[] { message },
            DateTimeOffset.UtcNow.AddMinutes(-1),
            CancellationToken.None);

        var dispatchLock = new SharedBatchDispatchLock();
        var publisher = new BlockingBatchMemberDispatcher();
        using var firstServices = CreateReconcilerServices(repository, dispatchLock, publisher);
        using var secondServices = CreateReconcilerServices(repository, dispatchLock, publisher);
        var first = firstServices.GetRequiredService<IHostedService>();
        var second = secondServices.GetRequiredService<IHostedService>();

        await first.StartAsync(CancellationToken.None);
        await second.StartAsync(CancellationToken.None);
        try
        {
            await publisher.Published.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await dispatchLock.SecondAttempt.Task.WaitAsync(TimeSpan.FromSeconds(5));
            publisher.MaximumConcurrent.Should().Be(1);
            publisher.Calls.Should().Be(1);
        }
        finally
        {
            await first.StopAsync(CancellationToken.None);
            await second.StopAsync(CancellationToken.None);
        }
    }

    private static ServiceProvider CreateServices(RecordingDriver driver)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NaravelQueue:Default"] = "batch-tests",
            ["NaravelQueue:Stores:batch-tests:Driver"] = "memory"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddQueue(configuration).AddMemoryDriver(configuration);
        var provider = services.BuildServiceProvider();
        provider.GetRequiredService<QueueManager>().Extend("batch-tests", _ => driver);
        return provider;
    }

    private static JobDispatcher CreateDispatcher(
        ServiceProvider services,
        IBatchRepository repository,
        IUniqueJobGate? uniqueGate = null)
        => new(
            services.GetRequiredService<QueueManager>(),
            services.GetRequiredService<IJobSerializer>(),
            services.GetRequiredService<IJobTypeRegistry>(),
            repository,
            uniqueGate);

    private static ServiceProvider CreateReconcilerServices(
        IBatchRepository repository,
        IBatchDispatchLock dispatchLock,
        IBatchMemberDispatcher publisher)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(repository);
        services.AddSingleton(dispatchLock);
        services.AddSingleton(publisher);
        services.AddQueueBatchReconciler(options =>
        {
            options.DispatchingThreshold = TimeSpan.FromMilliseconds(10);
            options.PollInterval = TimeSpan.FromMilliseconds(10);
            options.LockLeaseDuration = TimeSpan.FromMinutes(1);
        });
        return services.BuildServiceProvider();
    }

    private sealed class RecordingDriver(int? failOnPush = null) : IQueueDriver
    {
        private int _pushCount;
        public List<QueuedMessage> Attempts { get; } = new();

        public Task PushAsync(QueuedMessage message, CancellationToken cancellationToken = default)
        {
            var count = Interlocked.Increment(ref _pushCount);
            lock (Attempts) Attempts.Add(message);
            if (count == failOnPush) throw new IOException("injected queue publication failure");
            return Task.CompletedTask;
        }

        public Task<QueuedMessage?> PopAsync(string queue, CancellationToken cancellationToken = default)
            => Task.FromResult<QueuedMessage?>(null);

        public Task AckAsync(QueuedMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ReleaseAsync(QueuedMessage message, TimeSpan delay, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task FailAsync(QueuedMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<QueueSizes> GetSizesAsync(string queue, CancellationToken cancellationToken = default)
            => Task.FromResult(new QueueSizes(0, 0, 0));
        public Task<long> SizeAsync(string queue, CancellationToken cancellationToken = default) => Task.FromResult(0L);
    }

    private sealed class UniqueRecordingJob : Job, IUniqueJob
    {
        public string UniqueKey => "batch-unique";
        public override Task HandleAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingUniqueGate : IUniqueJobGate
    {
        public List<string> OwnerTokens { get; } = new();
        private string? _owner;

        public Task<bool> TryAcquireAsync(
            string key,
            string ownerToken,
            TimeSpan ttl,
            bool renewWhileHeld,
            CancellationToken cancellationToken)
        {
            OwnerTokens.Add(ownerToken);
            if (_owner is null)
                _owner = ownerToken;
            return Task.FromResult(_owner == ownerToken);
        }

        public Task ReleaseAsync(string key, string ownerToken, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class BlockingBatchMemberDispatcher : IBatchMemberDispatcher
    {
        private int _active;
        private int _maximumConcurrent;
        private int _calls;

        public TaskCompletionSource<bool> Published { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls => Volatile.Read(ref _calls);
        public int MaximumConcurrent => Volatile.Read(ref _maximumConcurrent);

        public async Task<bool> PublishAsync(QueuedMessage message, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            var active = Interlocked.Increment(ref _active);
            UpdateMaximum(active);
            try
            {
                Published.TrySetResult(true);
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
                return true;
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        private void UpdateMaximum(int active)
        {
            while (true)
            {
                var current = Volatile.Read(ref _maximumConcurrent);
                if (current >= active || Interlocked.CompareExchange(ref _maximumConcurrent, active, current) == current)
                    return;
            }
        }
    }

    private sealed class SharedBatchDispatchLock : IBatchDispatchLock
    {
        private readonly SemaphoreSlim _semaphore = new(1, 1);
        private int _attempts;

        public TaskCompletionSource<bool> SecondAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IBatchDispatchLease?> TryAcquireAsync(string batchId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _attempts) >= 2)
                SecondAttempt.TrySetResult(true);
            return Task.FromResult<IBatchDispatchLease?>(
                _semaphore.Wait(0) ? new Lease(_semaphore) : null);
        }

        private sealed class Lease(SemaphoreSlim semaphore) : IBatchDispatchLease
        {
            private int _disposed;
            public string OwnerToken { get; } = Guid.NewGuid().ToString("N");
            public long? FencingToken => null;
            public CancellationToken CancellationToken => CancellationToken.None;

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0) semaphore.Release();
                return ValueTask.CompletedTask;
            }
        }
    }
}
