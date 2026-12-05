using StackExchange.Redis;

namespace Naravel.Redis;

internal sealed class RedisConnection(string name, Func<Task<IConnectionMultiplexer>> connect) : IRedisConnection, IDisposable
{
    private readonly object _gate = new();
    private Task<IConnectionMultiplexer>? _connectionTask;
    private IConnectionMultiplexer? _multiplexer;
    private bool _disposed;

    public string Name => name;

    public async ValueTask<IConnectionMultiplexer> GetMultiplexerAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Task<IConnectionMultiplexer> task;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connectionTask is { } previous && (previous.IsFaulted || previous.IsCanceled))
            {
                _connectionTask = null;
            }

            task = _connectionTask ?? StartConnectionLocked();
        }

        try
        {
            var multiplexer = await task.WaitAsync(ct).ConfigureAwait(false);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return multiplexer;
            }
        }
        catch when (task.IsFaulted || task.IsCanceled)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_connectionTask, task))
                {
                    _connectionTask = null;
                }
            }

            throw;
        }
    }

    private Task<IConnectionMultiplexer> StartConnectionLocked()
    {
        var task = ConnectAndTrackAsync();
        _connectionTask = task;
        _ = task.ContinueWith(
            static (completed, state) => ((RedisConnection)state!).ClearFaultedConnection(completed),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    private void ClearFaultedConnection(Task<IConnectionMultiplexer> task)
    {
        if (!task.IsFaulted && !task.IsCanceled)
        {
            return;
        }

        _ = task.Exception;
        lock (_gate)
        {
            if (ReferenceEquals(_connectionTask, task))
            {
                _connectionTask = null;
            }
        }
    }

    private async Task<IConnectionMultiplexer> ConnectAndTrackAsync()
    {
        var multiplexer = await connect().ConfigureAwait(false);
        lock (_gate)
        {
            if (_disposed)
            {
                multiplexer.Dispose();
                throw new ObjectDisposedException(nameof(RedisConnection));
            }

            _multiplexer = multiplexer;
        }

        return multiplexer;
    }

    public void Dispose()
    {
        IConnectionMultiplexer? multiplexer;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            multiplexer = _multiplexer;
            _multiplexer = null;
        }

        multiplexer?.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
