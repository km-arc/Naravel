using Naravel.Queue.Batching;
using Naravel.Queue.Jobs;

namespace Naravel.Queue.Dispatch;

/// <summary>Entry point for pushing jobs onto queues. Equivalent to Laravel's Bus/Queue facade.</summary>
public interface IJobDispatcher
{
    /// <summary>
    /// Dispatch a single job. Returns the generated message id, or <see langword="null"/> when the job is an
    /// <see cref="IUniqueJob"/> and an identical one is already pending or running (the dispatch was rejected, nothing was queued).
    /// </summary>
    Task<string?> DispatchAsync(IJob job, Action<DispatchOptions>? configure = null, CancellationToken cancellationToken = default);

    /// <summary>Build a chain of jobs that run one after another, only continuing if the previous one succeeds.</summary>
    JobChain Chain(params IJob[] jobs);

    /// <summary>
    /// Internal: dispatch the head of a chain, encoding the rest so the worker can continue it after success.
    /// Also used by the worker itself to push the next link once the current one completes.
    /// </summary>
    Task<string> DispatchChainAsync(IReadOnlyList<IJob> remainingJobs, Action<DispatchOptions>? configure, CancellationToken cancellationToken);

    /// <summary>
    /// Dispatch many jobs as a batch and get notified when all of them finish. Unique jobs are supported when queue coordination is registered.
    /// Note: the completion callback only fires while the dispatching process is alive
    /// (it is tracked in-memory) - for cross-process batches, poll <see cref="IBatchRepository"/> instead.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="jobs"/> is empty. A batch with no job would never receive a completion
    /// signal, so nothing is registered and nothing is pushed.</exception>
    Task<QueueBatch> BatchAsync(
        IEnumerable<IJob> jobs,
        Action<DispatchOptions>? configure = null,
        Action<BatchOptions>? batchConfigure = null,
        CancellationToken cancellationToken = default);
}
