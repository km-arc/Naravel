using System.Data.Common;

namespace Naravel.Database;

/// <summary>
/// Owns one real transaction and the pooled connection lease it runs on. Commit, rollback and disposal first end the
/// <paramref name="scope"/> that the transaction's database runs on, so work that outlived the transaction is refused (AD-022).
/// </summary>
internal sealed class DatabaseTransaction(IConnectionLease lease, DbTransaction transaction, LeasedTransactionScope scope, IDatabase database) : IDatabaseTransaction
{
    private int _completed;

    public IDatabase Database => database;

    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        Complete();
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RollBackAsync(CancellationToken cancellationToken = default)
    {
        Complete();
        await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        scope.End();
        if (Interlocked.Exchange(ref _completed, 1) == 0)
        {
#pragma warning disable CA1031 // A broken connection cannot roll back; closing it discards the transaction, and the caller's own exception matters more.
            try
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Intentionally ignored, see the pragma above.
            }
#pragma warning restore CA1031
        }

        try
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception primary)
        {
            try
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception secondary)
            {
                throw new AggregateException("Disposing the database transaction and its connection lease both failed.", primary, secondary);
            }

            throw;
        }

        await lease.DisposeAsync().ConfigureAwait(false);
    }

    private void Complete()
    {
        scope.End();
        if (Interlocked.Exchange(ref _completed, 1) != 0)
        {
            throw new InvalidOperationException("The transaction was already committed or rolled back.");
        }
    }
}
