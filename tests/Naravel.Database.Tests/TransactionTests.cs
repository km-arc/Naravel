using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Naravel.Database.Testing;

namespace Naravel.Database.Tests;

public sealed class TransactionTests : IAsyncLifetime
{
    private ServiceProvider _provider = null!;
    private IDatabase _db = null!;

    public async Task InitializeAsync()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Default"] = "main",
            ["Database:Connections:main:Driver"] = "sqlite",
            ["Database:Connections:main:Path"] = ":memory:"
        }).Build();
        var services = new ServiceCollection();
        services.AddNaravelDatabase(configuration);
        services.AddNaravelSqliteDatabase(configuration);
        _provider = services.BuildServiceProvider();
        _db = _provider.GetRequiredService<IDatabase>();

        await _db.UnpreparedAsync("create table accounts (id integer primary key, balance integer not null)");
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    private Task<long> CountAsync() => _db.ScalarAsync<long>("select count(*) from accounts");

    private static Task InsertAsync(IDatabase db, long id) =>
        db.StatementAsync("insert into accounts (id, balance) values (?, ?)", [id, 100]);

    [Fact]
    public async Task TransactionAsync_commits_when_the_callback_completes()
    {
        await _db.TransactionAsync(async tx =>
        {
            await InsertAsync(tx, 1);
            await InsertAsync(tx, 2);
        });

        (await CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task TransactionAsync_returns_the_callback_result()
    {
        var result = await _db.TransactionAsync(async tx =>
        {
            await InsertAsync(tx, 1);
            return 42;
        });

        result.Should().Be(42);
        (await CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task TransactionAsync_rolls_back_and_rethrows_when_the_callback_throws()
    {
        var act = () => _db.TransactionAsync(async tx =>
        {
            await InsertAsync(tx, 1);
            throw new InvalidOperationException("boom");
        });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
        (await CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Two_builders_in_one_callback_share_the_connection_and_roll_back_together()
    {
        var act = () => _db.TransactionAsync(async tx =>
        {
            await InsertAsync(tx, 1);
            await InsertAsync(tx, 2);

            // Uncommitted rows are visible to both builders only if they run on the same connection and transaction.
            var first = await tx.Table("accounts").Where("id", 1).FirstAsync();
            var second = await tx.Table("accounts").Where("id", 2).FirstAsync();
            first.Should().NotBeNull();
            second.Should().NotBeNull();

            throw new InvalidOperationException("abort");
        });

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_nested_TransactionAsync_is_a_savepoint_that_rolls_back_alone()
    {
        await _db.TransactionAsync(async tx =>
        {
            await InsertAsync(tx, 1);

            var inner = () => tx.TransactionAsync(async nested =>
            {
                await InsertAsync(nested, 2);
                throw new InvalidOperationException("inner");
            });
            await inner.Should().ThrowAsync<InvalidOperationException>().WithMessage("inner");

            await InsertAsync(tx, 3);
        });

        (await _db.Table("accounts").OrderBy("id").PluckAsync<long>("id")).Should().Equal(1, 3);
    }

    [Fact]
    public async Task A_nested_savepoint_that_succeeds_is_still_undone_when_the_outer_transaction_rolls_back()
    {
        var act = () => _db.TransactionAsync(async tx =>
        {
            await tx.TransactionAsync(nested => InsertAsync(nested, 1));
            throw new InvalidOperationException("outer");
        });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("outer");
        (await CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task TransactionAsync_rolls_back_when_cancelled()
    {
        using var cts = new CancellationTokenSource();

        var act = () => _db.TransactionAsync(async tx =>
        {
            await InsertAsync(tx, 1);
            await cts.CancelAsync();
            cts.Token.ThrowIfCancellationRequested();
        }, cancellationToken: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_deadlock_is_retried_up_to_the_attempt_count()
    {
        var runs = 0;

        await _db.TransactionAsync(async tx =>
        {
            runs++;
            await InsertAsync(tx, 1);
            if (runs < 3) throw new FakeDeadlock();
        }, attempts: 3);

        runs.Should().Be(3);
        (await CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_deadlock_is_rethrown_when_the_attempts_run_out()
    {
        var runs = 0;

        var act = () => _db.TransactionAsync(async tx =>
        {
            runs++;
            await InsertAsync(tx, 1);
            throw new FakeDeadlock();
        }, attempts: 2);

        await act.Should().ThrowAsync<FakeDeadlock>();
        runs.Should().Be(2);
        (await CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Other_exceptions_are_never_retried()
    {
        var runs = 0;

        var act = () => _db.TransactionAsync(async tx =>
        {
            runs++;
            await InsertAsync(tx, 1);
            throw new InvalidOperationException("not a deadlock");
        }, attempts: 5);

        await act.Should().ThrowAsync<InvalidOperationException>();
        runs.Should().Be(1);
    }

    [Fact]
    public async Task The_injected_database_joins_the_transaction_and_rolls_back_with_it()
    {
        var failing = () => _db.TransactionAsync(async tx =>
        {
            await InsertAsync(tx, 1);
            await InsertAsync(_db, 2); // the injected database, not the one passed to the callback
            await _db.Table("accounts").InsertAsync(new Dictionary<string, object?> { ["id"] = 3L, ["balance"] = 100L });
            throw new InvalidOperationException("boom");
        });

        await failing.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
        (await CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task The_injected_database_commits_with_the_transaction()
    {
        await _db.TransactionAsync(async _ =>
        {
            await InsertAsync(_db, 1);
            await InsertAsync(_db, 2);
        });

        (await CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task TransactionAsync_on_the_injected_database_inside_a_callback_is_a_savepoint()
    {
        await _db.TransactionAsync(async tx =>
        {
            await InsertAsync(tx, 1);

            var inner = () => _db.TransactionAsync(async _ =>
            {
                await InsertAsync(_db, 2);
                throw new InvalidOperationException("inner");
            });
            await inner.Should().ThrowAsync<InvalidOperationException>().WithMessage("inner");

            await InsertAsync(_db, 3);
        });

        (await _db.Table("accounts").OrderBy("id").PluckAsync<long>("id")).Should().Equal(1, 3);
    }

    [Fact]
    public async Task The_ambient_transaction_ends_with_the_callback()
    {
        await _db.TransactionAsync(async tx => await InsertAsync(tx, 1));

        // The injected database is no longer inside a transaction: beginning a new one must not be refused as "already inside".
        await using var next = await _db.BeginTransactionAsync();
        await InsertAsync(next.Database, 2);
        await next.CommitAsync();

        (await CountAsync()).Should().Be(2);
    }

    private const string TransactionEnded =
        "The transaction has already ended (it was committed, rolled back or disposed), so its database cannot be used any more. "
        + "Work that should take part in a transaction must be awaited before the TransactionAsync callback returns.";

    [Fact]
    public async Task Work_started_in_the_callback_and_not_awaited_is_refused_after_the_commit()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? detached = null;

        await _db.TransactionAsync(async tx =>
        {
            await InsertAsync(tx, 1);
            // The task captures the callback's ExecutionContext, so it still sees the ambient transaction after the callback returns.
            detached = Task.Run(async () =>
            {
                await release.Task;
                await InsertAsync(_db, 99);
            });
        });

        release.SetResult();
        var late = () => detached!;
        (await late.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be(TransactionEnded);
        (await _db.Table("accounts").PluckAsync<long>("id")).Should().Equal(1);
    }

    [Fact]
    public async Task A_database_kept_from_the_callback_is_refused_after_the_commit()
    {
        IDatabase? kept = null;
        await _db.TransactionAsync(async tx =>
        {
            kept = tx;
            await InsertAsync(tx, 1);
        });

        var query = () => InsertAsync(kept!, 2);
        (await query.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be(TransactionEnded);
        var begin = () => kept!.TransactionAsync(_ => Task.CompletedTask);
        (await begin.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be(TransactionEnded);
        (await CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task The_database_of_a_manual_transaction_is_refused_after_the_commit_and_after_the_rollback()
    {
        await using (var committed = await _db.BeginTransactionAsync())
        {
            await InsertAsync(committed.Database, 1);
            await committed.CommitAsync();
            var afterCommit = () => InsertAsync(committed.Database, 2);
            (await afterCommit.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be(TransactionEnded);
        }

        await using (var rolledBack = await _db.BeginTransactionAsync())
        {
            await rolledBack.RollBackAsync();
            var afterRollback = () => InsertAsync(rolledBack.Database, 3);
            (await afterRollback.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be(TransactionEnded);
        }

        (await CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Work_that_is_awaited_inside_the_callback_still_joins_the_transaction()
    {
        var act = () => _db.TransactionAsync(async tx =>
        {
            await Task.Run(() => InsertAsync(_db, 1));
            await Task.Run(() => InsertAsync(tx, 2));
            throw new InvalidOperationException("boom");
        });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
        (await CountAsync()).Should().Be(0, "both inserts were part of the transaction that rolled back");
    }

    [Fact]
    public async Task A_savepoint_and_a_retry_do_not_end_the_transaction_they_run_in()
    {
        var runs = 0;
        await _db.TransactionAsync(async tx =>
        {
            runs++;
            await tx.TransactionAsync(nested => InsertAsync(nested, 1));
            await _db.TransactionAsync(nested => InsertAsync(nested, 2));
            await InsertAsync(tx, 3);
            if (runs == 1) throw new FakeDeadlock();
        }, attempts: 2);

        runs.Should().Be(2);
        (await _db.Table("accounts").OrderBy("id").PluckAsync<long>("id")).Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task BeginTransactionAsync_commits_on_CommitAsync()
    {
        await using (var tx = await _db.BeginTransactionAsync())
        {
            await InsertAsync(tx.Database, 1);
            await tx.CommitAsync();
        }

        (await CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task BeginTransactionAsync_rolls_back_when_disposed_without_commit()
    {
        await using (var tx = await _db.BeginTransactionAsync())
        {
            await InsertAsync(tx.Database, 1);
        }

        (await CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task BeginTransactionAsync_rolls_back_on_RollBackAsync_and_refuses_a_second_completion()
    {
        await using var tx = await _db.BeginTransactionAsync();
        await InsertAsync(tx.Database, 1);
        await tx.RollBackAsync();

        var again = () => tx.CommitAsync();
        await again.Should().ThrowAsync<InvalidOperationException>();
        (await CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_transaction_database_cannot_switch_connection_or_begin_a_second_real_transaction()
    {
        await using var tx = await _db.BeginTransactionAsync();

        var other = () => tx.Database.Connection("other");
        other.Should().Throw<InvalidOperationException>();

        var begin = () => tx.Database.BeginTransactionAsync();
        await begin.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task DatabaseFake_counts_commits_and_rollbacks_and_retries_deadlocks()
    {
        var fake = new DatabaseFake();

        await fake.TransactionAsync(_ => Task.CompletedTask);
        fake.TransactionsCommitted.Should().Be(1);

        var act = () => fake.TransactionAsync(async _ =>
        {
            await Task.Yield();
            throw new InvalidOperationException("x");
        });
        await act.Should().ThrowAsync<InvalidOperationException>();
        fake.TransactionsRolledBack.Should().Be(1);

        var runs = 0;
        await fake.TransactionAsync(async _ =>
        {
            await Task.Yield();
            if (++runs < 2) throw new FakeDeadlock();
        }, attempts: 2);
        runs.Should().Be(2);
        fake.TransactionsCommitted.Should().Be(2);
        fake.TransactionsRolledBack.Should().Be(2);
    }

    [Fact]
    public async Task DisposeAsync_releases_the_connection_lease_when_provider_transaction_disposal_fails()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var lease = new FaultyLease(connection);
        var providerTx = new FaultyTransaction(connection, disposeError: new InvalidOperationException("tx-dispose-failed"));
        var scope = new LeasedTransactionScope(connection, providerTx, DatabaseDialect.Sqlite);
        var tx = new DatabaseTransaction(lease, providerTx, scope, new DatabaseFake());
        await tx.CommitAsync();

        var act = async () => await tx.DisposeAsync();

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("tx-dispose-failed");
        lease.DisposeCount.Should().Be(1);
    }

    [Fact]
    public async Task DisposeAsync_preserves_both_exceptions_deterministically_when_transaction_and_lease_disposal_fail()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var primary = new InvalidOperationException("tx-dispose-failed");
        var secondary = new IOException("lease-dispose-failed");
        var lease = new FaultyLease(connection, disposeError: secondary);
        var providerTx = new FaultyTransaction(connection, disposeError: primary);
        var scope = new LeasedTransactionScope(connection, providerTx, DatabaseDialect.Sqlite);
        var tx = new DatabaseTransaction(lease, providerTx, scope, new DatabaseFake());
        await tx.CommitAsync();

        var act = async () => await tx.DisposeAsync();

        var error = (await act.Should().ThrowAsync<AggregateException>()).Which;
        lease.DisposeCount.Should().Be(1);
        error.InnerExceptions.Should().Equal(primary, secondary);
    }

    [Fact]
    public async Task Transaction_allows_connection_alias_matching_active_default_connection()
    {
        await _db.TransactionAsync(async tx =>
        {
            await InsertAsync(tx.Connection("main"), 1);
        });

        (await CountAsync()).Should().Be(1);
    }

    private sealed class FaultyLease(DbConnection connection, Exception? disposeError = null) : IConnectionLease
    {
        public int DisposeCount { get; private set; }
        public DbConnection Connection => connection;
        public DbTransaction? Transaction => null;
        public bool OwnsConnection => true;

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return disposeError is null ? ValueTask.CompletedTask : ValueTask.FromException(disposeError);
        }
    }

    private sealed class FaultyTransaction(DbConnection connection, Exception? disposeError = null) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.Serializable;
        protected override DbConnection? DbConnection => connection;
        public override void Commit() { }
        public override void Rollback() { }

        public override ValueTask DisposeAsync() =>
            disposeError is null ? ValueTask.CompletedTask : ValueTask.FromException(disposeError);
    }

    private sealed class FakeDeadlock : DbException
    {
        public override string? SqlState => "40001";
    }
}
