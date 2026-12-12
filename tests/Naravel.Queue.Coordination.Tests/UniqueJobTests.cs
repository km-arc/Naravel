using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Naravel.Cache;
using Naravel.Cache.Abstractions;
using Naravel.Cache.Locks;
using Naravel.Cache.Redis;
using Naravel.Queue.Batching;
using Naravel.Queue.Dispatch;
using Naravel.Queue.Extensions;
using Naravel.Queue.Jobs;
using Naravel.Queue.Testing;
using Naravel.Queue.Tests;
using Naravel.Testing;

namespace Naravel.Queue.Coordination.Tests;

/// <summary>
/// PDR-012b / R08.T02b: <see cref="IUniqueJob"/> through a real worker. Memory-backed Cache proves behavior inside one process;
/// the env-gated Redis test proves that a second worker process-equivalent is rejected too.
/// </summary>
public class UniqueJobTests
{
    private static string NewId() => Guid.NewGuid().ToString("N");

    public class UniqueJobUnderTest : Job, IUniqueJob
    {
        public string RunId { get; set; } = "";
        public string Key { get; set; } = "";

        /// <summary><c>ok</c>, <c>fail</c> (fails permanently) or <c>fail-once</c> (fails the first attempt, then succeeds after the backoff).</summary>
        public string Mode { get; set; } = "ok";
        public int RunMilliseconds { get; set; } = 200;
        public bool UntilProcessing { get; set; }

        public string UniqueKey => Key;
        public TimeSpan UniqueFor => TimeSpan.FromSeconds(30);
        public bool UniqueUntilProcessing => UntilProcessing;

        public override int MaxAttempts => Mode == "fail" ? 1 : 3;
        public override TimeSpan[] Backoff => new[] { TimeSpan.FromMilliseconds(400) };

        public override async Task HandleAsync(JobContext context, CancellationToken cancellationToken)
        {
            Recorder.Add(RunId, "start");
            if (Mode == "fail" || (Mode == "fail-once" && context.Attempt == 1))
                throw new InvalidOperationException("boom");
            await Task.Delay(RunMilliseconds, cancellationToken);
            Recorder.Add(RunId, "run");
        }
    }

    private sealed class ContendedUniqueJob : Job, IUniqueJob
    {
        private static readonly ConcurrentDictionary<string, TaskCompletionSource> StartedJobs = new(StringComparer.Ordinal);

        public string RunId { get; set; } = "";
        public string UniqueKey => "contended";
        public TimeSpan UniqueFor => TimeSpan.FromMinutes(1);
        public bool UniqueUntilProcessing => true;

        public static TaskCompletionSource RegisterStart(string runId)
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            StartedJobs[runId] = signal;
            return signal;
        }

        public override Task HandleAsync(JobContext context, CancellationToken cancellationToken)
        {
            if (StartedJobs.TryRemove(RunId, out var signal))
                signal.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class ContendedUniqueJobGate : IUniqueJobGate
    {
        public TaskCompletionSource WorkerAcquireAttempted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? DispatchOwnerToken { get; private set; }
        public string? ReleaseOwnerToken { get; private set; }
        public string? CurrentOwnerToken { get; private set; }

        public Task<string?> TryAcquireForDispatchAsync(
            string key,
            string ownerToken,
            TimeSpan ttl,
            CancellationToken cancellationToken)
        {
            DispatchOwnerToken = ownerToken;
            CurrentOwnerToken = ownerToken;
            return Task.FromResult<string?>(ownerToken);
        }

        public Task<bool> TryAcquireAsync(
            string key,
            string ownerToken,
            TimeSpan ttl,
            bool renewWhileHeld,
            CancellationToken cancellationToken)
        {
            if (!renewWhileHeld) return Task.FromResult(true);

            CurrentOwnerToken = "newer-dispatch-owner";
            WorkerAcquireAttempted.TrySetResult();
            return Task.FromResult(false);
        }

        public Task ReleaseAsync(string key, string ownerToken, CancellationToken cancellationToken)
        {
            ReleaseOwnerToken = ownerToken;
            if (string.Equals(CurrentOwnerToken, ownerToken, StringComparison.Ordinal))
                CurrentOwnerToken = null;
            return Task.CompletedTask;
        }

        public Task<bool> TryReleaseAsync(string key, string ownerToken, CancellationToken cancellationToken)
        {
            var wasOwner = string.Equals(CurrentOwnerToken, ownerToken, StringComparison.Ordinal);
            ReleaseOwnerToken = ownerToken;
            if (wasOwner) CurrentOwnerToken = null;
            return Task.FromResult(wasOwner);
        }
    }

    private static void AddMemoryCoordination(IServiceCollection services)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Default"] = "memory",
        }).Build();
        services.AddNaravelCache(config);
        services.AddQueueCoordination();
        services.AddJob<UniqueJobUnderTest>();
    }

    private static QueueTestHost NewHost() => new(concurrency: 2, configureServices: AddMemoryCoordination);

    [Fact]
    public async Task A_duplicate_dispatch_is_rejected_with_null_while_the_first_is_pending_and_the_key_frees_afterwards()
    {
        await using var host = NewHost();
        var key = NewId();
        var first = NewId();
        var duplicate = NewId();

        (await host.TryDispatch(new UniqueJobUnderTest { RunId = first, Key = key })).Should().NotBeNull();
        (await host.TryDispatch(new UniqueJobUnderTest { RunId = duplicate, Key = key })).Should().BeNull("the first dispatch still holds the key");

        (await Wait.Until(() => Recorder.Count(first, "run") == 1)).Should().BeTrue();
        Recorder.Count(duplicate, "start").Should().Be(0, "a rejected dispatch never reaches the queue");

        var again = NewId();
        (await Wait.UntilAsync(async () => await host.TryDispatch(new UniqueJobUnderTest { RunId = again, Key = key }) is not null))
            .Should().BeTrue("the worker releases the key once the first job finished");
        (await Wait.Until(() => Recorder.Count(again, "run") == 1)).Should().BeTrue();
    }

    [Fact]
    public async Task Different_keys_do_not_block_each_other()
    {
        await using var host = NewHost();
        var a = NewId();
        var b = NewId();

        (await host.TryDispatch(new UniqueJobUnderTest { RunId = a, Key = NewId() })).Should().NotBeNull();
        (await host.TryDispatch(new UniqueJobUnderTest { RunId = b, Key = NewId() })).Should().NotBeNull();

        (await Wait.Until(() => Recorder.Count(a, "run") == 1 && Recorder.Count(b, "run") == 1)).Should().BeTrue();
    }

    [Fact]
    public async Task UntilProcessing_frees_the_key_as_soon_as_the_job_starts()
    {
        await using var host = NewHost();
        var key = NewId();
        var running = NewId();
        var next = NewId();

        await host.Dispatch(new UniqueJobUnderTest { RunId = running, Key = key, UntilProcessing = true, RunMilliseconds = 1500 });
        (await Wait.Until(() => Recorder.Count(running, "start") == 1)).Should().BeTrue();

        (await host.TryDispatch(new UniqueJobUnderTest { RunId = next, Key = key, UntilProcessing = true, RunMilliseconds = 10 }))
            .Should().NotBeNull("the first job is already running, so a new one may queue");
    }

    [Fact]
    public async Task UntilProcessing_runs_after_a_new_owner_takes_over_and_does_not_release_that_owner()
    {
        var gate = new ContendedUniqueJobGate();
        var runId = NewId();
        var started = ContendedUniqueJob.RegisterStart(runId);
        await using var host = new QueueTestHost(configureServices: services =>
        {
            AddMemoryCoordination(services);
            services.AddSingleton<IUniqueJobGate>(gate);
            services.AddJob<ContendedUniqueJob>();
        });

        await host.Dispatch(new ContendedUniqueJob { RunId = runId });
        await gate.WorkerAcquireAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        gate.DispatchOwnerToken.Should().NotBeNull();
        gate.ReleaseOwnerToken.Should().Be(gate.DispatchOwnerToken);
        gate.CurrentOwnerToken.Should().Be("newer-dispatch-owner");
    }

    [Fact]
    public async Task The_key_stays_locked_while_a_failed_job_waits_for_its_retry()
    {
        await using var host = NewHost();
        var key = NewId();
        var id = NewId();

        await host.Dispatch(new UniqueJobUnderTest { RunId = id, Key = key, Mode = "fail-once", RunMilliseconds = 10 });
        (await Wait.Until(() => Recorder.Count(id, "start") == 1)).Should().BeTrue();

        (await host.TryDispatch(new UniqueJobUnderTest { RunId = NewId(), Key = key }))
            .Should().BeNull("the job is only waiting to be retried, it is not finished");

        (await Wait.Until(() => Recorder.Count(id, "run") == 1, timeoutMs: 5000)).Should().BeTrue("the retry succeeds after the backoff");
    }

    [Fact]
    public async Task The_key_is_freed_when_a_job_fails_permanently()
    {
        await using var host = NewHost();
        var key = NewId();
        var id = NewId();

        await host.Dispatch(new UniqueJobUnderTest { RunId = id, Key = key, Mode = "fail" });
        (await Wait.Until(() => Recorder.Count(id, "start") == 1)).Should().BeTrue();

        (await Wait.UntilAsync(async () => await host.TryDispatch(new UniqueJobUnderTest { RunId = NewId(), Key = key, RunMilliseconds = 10 }) is not null))
            .Should().BeTrue("a permanently failed job must not block its key forever");
    }

    [Fact]
    public async Task Dispatching_a_unique_job_without_a_gate_throws_instead_of_ignoring_uniqueness()
    {
        await using var host = new QueueTestHost(configureServices: services => services.AddJob<UniqueJobUnderTest>());

        var act = () => host.Dispatch(new UniqueJobUnderTest { RunId = NewId(), Key = NewId() });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*AddQueueCoordination*");
    }

    [Fact]
    public async Task Unique_jobs_cannot_join_a_chain_but_can_be_batch_members()
    {
        await using var host = NewHost();
        var unique = new UniqueJobUnderTest { RunId = NewId(), Key = NewId() };

        FluentActions.Invoking(() => host.Dispatcher.Chain(unique)).Should().Throw<ArgumentException>().WithMessage("*IUniqueJob*");
        var batch = await host.Dispatcher.BatchAsync(new[] { unique }, options => options.OnQueue("q"));

        (await Wait.UntilAsync(async () =>
            (await host.Services.GetRequiredService<IBatchRepository>().GetAsync(batch.Id, CancellationToken.None))?.CompletedJobs == 1))
            .Should().BeTrue("the unique batch member should execute and settle");
        batch.DispatchStatus.Should().Be(BatchDispatchStatus.Dispatched);
    }

    [Fact]
    public async Task QueueFake_mimics_the_rejection_and_supports_AssertNotDispatched()
    {
        var fake = new QueueFake();
        var key = NewId();

        (await fake.DispatchAsync(new UniqueJobUnderTest { Key = key })).Should().NotBeNull();
        (await fake.DispatchAsync(new UniqueJobUnderTest { Key = key })).Should().BeNull();

        fake.AssertDispatchedCount<UniqueJobUnderTest>(1);
        fake.AssertNotDispatched<OtherJob>();
        FluentActions.Invoking(() => fake.AssertNotDispatched<UniqueJobUnderTest>()).Should().Throw<InvalidOperationException>();

        fake.Reset();
        (await fake.DispatchAsync(new UniqueJobUnderTest { Key = key })).Should().NotBeNull("Reset clears the fake's unique keys");

        fake.Reset();
        await fake.BatchAsync(new IJob[] { new UniqueJobUnderTest { Key = key } });
        (await fake.DispatchAsync(new UniqueJobUnderTest { Key = key })).Should().BeNull("the fake records a unique batch member as holding its key");
    }

    [Fact]
    public async Task Stale_unique_owner_release_or_modify_cannot_change_a_new_owner()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2025, 1, 2, 0, 0, 0, TimeSpan.Zero));
        var lockProvider = new MemoryLock("unique-stale-" + Guid.NewGuid().ToString("N"), time);
        var services = new ServiceCollection();
        services.AddSingleton<ICacheLock>(lockProvider);
        services.AddQueueCoordination();
        await using var provider = services.BuildServiceProvider();
        var gate = provider.GetRequiredService<IUniqueJobGate>();

        var oldLeaseToken = await gate.TryAcquireForDispatchAsync("invoice", "owner-a", TimeSpan.FromSeconds(2), CancellationToken.None);
        oldLeaseToken.Should().NotBeNull();
        time.Advance(TimeSpan.FromSeconds(2));
        var currentLeaseToken = await gate.TryAcquireForDispatchAsync("invoice", "owner-b", TimeSpan.FromSeconds(30), CancellationToken.None);
        currentLeaseToken.Should().NotBeNull();

        (await gate.TryReleaseAsync("invoice", oldLeaseToken!, CancellationToken.None)).Should().BeFalse();
        (await gate.TryAcquireAsync("invoice", "owner-c", TimeSpan.FromSeconds(30), renewWhileHeld: false, CancellationToken.None))
            .Should().BeFalse("owner-b still owns the unique key");
        (await gate.TryReleaseAsync("invoice", currentLeaseToken!, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task Barrier_held_stale_release_finishes_after_a_new_owner_acquires()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2025, 1, 2, 0, 0, 0, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lockProvider = new BlockingReleaseLock(
            new MemoryLock("unique-barrier-" + Guid.NewGuid().ToString("N"), time),
            entered,
            allowRelease.Task);
        var services = new ServiceCollection();
        services.AddSingleton<ICacheLock>(lockProvider);
        services.AddQueueCoordination();
        await using var provider = services.BuildServiceProvider();
        var gate = provider.GetRequiredService<IUniqueJobGate>();

        var oldLeaseToken = await gate.TryAcquireForDispatchAsync("job", "owner-a", TimeSpan.FromSeconds(1), CancellationToken.None);
        oldLeaseToken.Should().NotBeNull();
        time.Advance(TimeSpan.FromSeconds(1));
        var staleRelease = gate.TryReleaseAsync("job", oldLeaseToken!, CancellationToken.None);
        await entered.Task;

        var currentLeaseToken = await gate.TryAcquireForDispatchAsync("job", "owner-b", TimeSpan.FromSeconds(30), CancellationToken.None);
        currentLeaseToken.Should().NotBeNull();
        allowRelease.TrySetResult();

        (await staleRelease).Should().BeFalse();
        (await gate.TryAcquireAsync("job", "owner-c", TimeSpan.FromSeconds(30), renewWhileHeld: false, CancellationToken.None))
            .Should().BeFalse();
        (await gate.TryReleaseAsync("job", currentLeaseToken!, CancellationToken.None)).Should().BeTrue();
    }

    private sealed class BlockingReleaseLock(
        ICacheLock inner,
        TaskCompletionSource entered,
        Task allow) : ICacheLock
    {
        public bool IsShared => inner.IsShared;
        public bool SupportsFencing => inner.SupportsFencing;
        public FencingGuarantee FencingGuarantee => inner.FencingGuarantee;

        public Task<CacheLockLease?> AcquireAsync(
            string name,
            TimeSpan ttl,
            string? ownerToken = null,
            bool requireFencing = false,
            CancellationToken cancellationToken = default) =>
            inner.AcquireAsync(name, ttl, ownerToken, requireFencing, cancellationToken);

        public async Task<bool> ReleaseAsync(
            string name,
            string ownerToken,
            CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await allow.WaitAsync(cancellationToken);
            return await inner.ReleaseAsync(name, ownerToken, cancellationToken);
        }

        public Task<bool> RenewAsync(
            string name,
            string ownerToken,
            TimeSpan ttl,
            CancellationToken cancellationToken = default) =>
            inner.RenewAsync(name, ownerToken, ttl, cancellationToken);
    }

    private sealed class OtherJob : IJob
    {
        public Task HandleAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public async Task Redis_gate_rejects_a_duplicate_dispatched_from_another_worker()
    {
        var redis = Environment.GetEnvironmentVariable("NARAVEL_TEST_REDIS")!;
        void AddRedisCoordination(IServiceCollection services)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Cache:Default"] = "shared",
                ["Cache:Stores:shared:Driver"] = "redis",
                ["Cache:Stores:shared:ConnectionString"] = redis,
            }).Build();
            services.AddNaravelCache(config);
            services.AddNaravelRedisCache(config);
            services.AddQueueCoordination();
            services.AddJob<UniqueJobUnderTest>();
        }

        // Two hosts = two separate cache clients; only Redis connects them.
        await using var workerA = new QueueTestHost(configureServices: AddRedisCoordination);
        await using var workerB = new QueueTestHost(configureServices: AddRedisCoordination);
        var key = NewId();
        var a = NewId();

        (await workerA.TryDispatch(new UniqueJobUnderTest { RunId = a, Key = key, RunMilliseconds = 1500 })).Should().NotBeNull();
        (await workerB.TryDispatch(new UniqueJobUnderTest { RunId = NewId(), Key = key })).Should().BeNull("the key is held in Redis, visible to both");

        (await Wait.Until(() => Recorder.Count(a, "run") == 1, timeoutMs: 15000)).Should().BeTrue();
        (await Wait.UntilAsync(async () => await workerB.TryDispatch(new UniqueJobUnderTest { RunId = NewId(), Key = key, RunMilliseconds = 10 }) is not null, timeoutMs: 15000))
            .Should().BeTrue("the key is released in Redis after the job finished");
    }
}
