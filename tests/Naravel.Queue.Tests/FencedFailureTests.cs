using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Naravel.Queue.Drivers;
using Naravel.Queue.Dispatch;
using Naravel.Queue.Extensions;
using Naravel.Queue.Events;
using Naravel.Queue.Failed;
using Naravel.Queue.Jobs;

namespace Naravel.Queue.Tests;

/// <summary>
/// R07.T10 / D-28: a worker that outlived its visibility timeout must not leave a failed-job record, run the
/// <c>failed</c> handler or count a failure for a job another worker now owns.
/// </summary>
public class FencedFailureTests
{
    private sealed class UniqueJob : Job, IUniqueJob
    {
        public string UniqueKey => "fenced-terminal-test";
        public override Task HandleAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TerminalDriver(QueuedMessage message, List<string> operations, bool acknowledge) : IQueueDriver
    {
        private int _popped;
        public Task PushAsync(QueuedMessage queued, CancellationToken ct = default) => Task.CompletedTask;
        public Task<QueuedMessage?> PopAsync(string queue, CancellationToken ct = default)
            => Task.FromResult<QueuedMessage?>(Interlocked.Exchange(ref _popped, 1) == 0 ? message : null);
        public Task AckAsync(QueuedMessage queued, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> TryAckAsync(QueuedMessage queued, CancellationToken ct = default)
        {
            operations.Add("ack");
            return Task.FromResult(acknowledge);
        }
        public Task ReleaseAsync(QueuedMessage queued, TimeSpan delay, CancellationToken ct = default) => Task.CompletedTask;
        public Task FailAsync(QueuedMessage queued, CancellationToken ct = default) => Task.CompletedTask;
        public Task<QueueSizes> GetSizesAsync(string queue, CancellationToken ct = default)
            => Task.FromResult(new QueueSizes(0, 0, 0));
        public Task<long> SizeAsync(string queue, CancellationToken ct = default) => Task.FromResult(0L);
    }

    private sealed class RecordingUniqueGate(List<string> operations) : IUniqueJobGate
    {
        public string? AcquiredOwnerToken { get; private set; }
        public string? ReleasedOwnerToken { get; private set; }
        public Task<bool> TryAcquireAsync(string key, string ownerToken, TimeSpan ttl, bool renewWhileHeld, CancellationToken cancellationToken)
        {
            AcquiredOwnerToken = ownerToken;
            return Task.FromResult(true);
        }

        public Task ReleaseAsync(string key, string ownerToken, CancellationToken cancellationToken)
        {
            ReleasedOwnerToken = ownerToken;
            operations.Add("release");
            return Task.CompletedTask;
        }
    }

    private sealed class FencedOutDriver(QueuedMessage message) : IQueueDriver
    {
        private int _popped;
        public int TryFailCalls;
        public Task PushAsync(QueuedMessage m, CancellationToken ct = default) => Task.CompletedTask;
        public Task<QueuedMessage?> PopAsync(string queue, CancellationToken ct = default)
            => Task.FromResult<QueuedMessage?>(Interlocked.Exchange(ref _popped, 1) == 0 ? message : null);
        public Task AckAsync(QueuedMessage m, CancellationToken ct = default) => Task.CompletedTask;
        public Task ReleaseAsync(QueuedMessage m, TimeSpan delay, CancellationToken ct = default) => Task.CompletedTask;
        public Task FailAsync(QueuedMessage m, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> TryFailAsync(QueuedMessage m, CancellationToken ct = default)
        {
            Interlocked.Increment(ref TryFailCalls);
            return Task.FromResult(false); // the reservation now belongs to another worker
        }
        public Task<QueueSizes> GetSizesAsync(string queue, CancellationToken ct = default)
            => Task.FromResult(new QueueSizes(0, 0, 0));
        public Task<long> SizeAsync(string queue, CancellationToken ct = default) => Task.FromResult(0L);
    }

    private sealed class StaleReleaseDriver(QueuedMessage message) : IQueueDriver
    {
        private int _popped;
        public int TryReleaseCalls;
        public Task PushAsync(QueuedMessage m, CancellationToken ct = default) => Task.CompletedTask;
        public Task<QueuedMessage?> PopAsync(string queue, CancellationToken ct = default)
            => Task.FromResult<QueuedMessage?>(Interlocked.Exchange(ref _popped, 1) == 0 ? message : null);
        public Task AckAsync(QueuedMessage m, CancellationToken ct = default) => Task.CompletedTask;
        public Task ReleaseAsync(QueuedMessage m, TimeSpan delay, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> TryReleaseAsync(QueuedMessage m, TimeSpan delay, CancellationToken ct = default)
        {
            Interlocked.Increment(ref TryReleaseCalls);
            return Task.FromResult(false);
        }
        public Task FailAsync(QueuedMessage m, CancellationToken ct = default) => Task.CompletedTask;
        public Task<QueueSizes> GetSizesAsync(string queue, CancellationToken ct = default)
            => Task.FromResult(new QueueSizes(0, 0, 0));
        public Task<long> SizeAsync(string queue, CancellationToken ct = default) => Task.FromResult(0L);
    }

    private sealed class RetryNotificationCounter : IQueueEventListener
    {
        public int RetryCalls;
        public Task OnRetryingAsync(QueuedMessage message, Exception exception, TimeSpan delay, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref RetryCalls);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_fenced_out_worker_leaves_no_failed_job_record_and_does_not_run_the_failed_handler()
    {
        var id = "fenced-" + Guid.NewGuid().ToString("N");
        var job = new AlwaysFailingJob { RunId = id };
        var message = new QueuedMessage
        {
            Queue = "q",
            Connection = "fenced",
            JobType = typeof(AlwaysFailingJob).FullName!,
            Payload = JsonSerializer.Serialize(job),
            Attempts = job.MaxAttempts,
            MaxAttempts = job.MaxAttempts,
        };
        var driver = new FencedOutDriver(message);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NaravelQueue:Default"] = "fenced",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddQueue(config);
        services.AddJob<AlwaysFailingJob>();
        services.AddQueueWorker(o =>
        {
            o.Connection = "fenced";
            o.Queues = new[] { "q" };
            o.StopWhenEmpty = true;
            o.Rest = TimeSpan.FromMilliseconds(5);
        });
        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<QueueManager>().Extend("fenced", _ => driver);
        var worker = provider.GetServices<IHostedService>().Single();

        await worker.StartAsync(CancellationToken.None);
        if (worker is BackgroundService { ExecuteTask: { } task }) await task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync(CancellationToken.None);

        driver.TryFailCalls.Should().Be(1);
        (await provider.GetRequiredService<IFailedJobStore>().ListAsync(CancellationToken.None)).Should().BeEmpty();
        Recorder.Count(id, "failed").Should().Be(0);
        Recorder.Count(id, "attempt").Should().Be(0);
    }

    [Fact]
    public async Task A_stale_retry_release_does_not_report_or_notify_a_retry()
    {
        var id = "stale-release-" + Guid.NewGuid().ToString("N");
        var job = new AlwaysFailingJob { RunId = id };
        var message = new QueuedMessage
        {
            Queue = "q",
            Connection = "stale-release",
            JobType = typeof(AlwaysFailingJob).FullName!,
            Payload = JsonSerializer.Serialize(job),
            Attempts = 0,
            MaxAttempts = job.MaxAttempts,
            ReservationId = Guid.NewGuid().ToString("N")
        };
        var driver = new StaleReleaseDriver(message);
        var listener = new RetryNotificationCounter();

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NaravelQueue:Default"] = "stale-release",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddQueue(config);
        services.AddJob<AlwaysFailingJob>();
        services.AddSingleton<IQueueEventListener>(listener);
        services.AddQueueWorker(o =>
        {
            o.Connection = "stale-release";
            o.Queues = new[] { "q" };
            o.StopWhenEmpty = true;
        });
        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<QueueManager>().Extend("stale-release", _ => driver);
        var worker = provider.GetServices<IHostedService>().Single();

        await worker.StartAsync(CancellationToken.None);
        if (worker is BackgroundService { ExecuteTask: { } task }) await task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync(CancellationToken.None);

        driver.TryReleaseCalls.Should().Be(1);
        listener.RetryCalls.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unique_lock_is_released_only_after_terminal_acknowledgement_is_confirmed(bool acknowledge)
    {
        var operations = new List<string>();
        var ownerToken = Guid.NewGuid().ToString("N");
        var job = new UniqueJob();
        var message = new QueuedMessage
        {
            Queue = "q",
            Connection = "unique-terminal",
            JobType = typeof(UniqueJob).FullName!,
            Payload = JsonSerializer.Serialize(job),
            UniqueOwnerToken = ownerToken,
            ReservationId = Guid.NewGuid().ToString("N")
        };
        var driver = new TerminalDriver(message, operations, acknowledge);
        var gate = new RecordingUniqueGate(operations);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NaravelQueue:Default"] = "unique-terminal",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddQueue(config);
        services.AddJob<UniqueJob>();
        services.AddSingleton<IUniqueJobGate>(gate);
        services.AddQueueWorker(options =>
        {
            options.Connection = "unique-terminal";
            options.Queues = new[] { "q" };
            options.StopWhenEmpty = true;
            options.Rest = TimeSpan.FromMilliseconds(5);
        });
        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<QueueManager>().Extend("unique-terminal", _ => driver);
        var worker = provider.GetServices<IHostedService>().Single();

        await worker.StartAsync(CancellationToken.None);
        if (worker is BackgroundService { ExecuteTask: { } task }) await task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync(CancellationToken.None);

        gate.AcquiredOwnerToken.Should().Be(ownerToken);
        gate.ReleasedOwnerToken.Should().Be(acknowledge ? ownerToken : null);
        operations.Should().Equal(acknowledge ? new[] { "ack", "release" } : new[] { "ack" });
    }
}
