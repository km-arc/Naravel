using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Naravel.Database.EntityFrameworkCore;
using Naravel.Tests.Shared;

namespace Naravel.Database.EntityFrameworkCore.Tests;

public sealed class DocsExampleTests
{
    public sealed class Account
    {
        public int Id { get; set; }

        public long Balance { get; set; }
    }

    public sealed class Charge
    {
        public int Id { get; set; }

        public int AccountId { get; set; }

        public long Amount { get; set; }
    }

    public sealed class AccountsDb(DbContextOptions<AccountsDb> options) : DbContext(options)
    {
        public DbSet<Account> Accounts => Set<Account>();

        public DbSet<Charge> Charges => Set<Charge>();
    }

    private static async Task<(SqliteConnection Connection, AccountsDb Context)> CreateDatabaseAsync(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        var context = new AccountsDb(new DbContextOptionsBuilder<AccountsDb>().UseSqlite(connection).Options);
        await context.Database.EnsureCreatedAsync();
        context.Accounts.Add(new Account { Id = 1, Balance = 500 });
        await context.SaveChangesAsync();
        return (connection, context);
    }

    [Fact]
    public void The_quickstart_json_configures_the_page_connection_without_opening_it()
    {
        using var json = DocSnippets.OpenJsonBlock("Database.EntityFrameworkCore");
        var configuration = new ConfigurationBuilder().AddJsonStream(json).Build();
        var pageValue = configuration["ConnectionStrings:Accounts"];

        pageValue.Should().NotBeNullOrWhiteSpace("the page JSON must configure ConnectionStrings:Accounts");
        configuration.GetConnectionString("Accounts").Should().Be(pageValue);

        var services = new ServiceCollection();
        services.AddDbContext<AccountsDb>(options => options.UseSqlite(configuration.GetConnectionString("Accounts")));
        using var provider = services.BuildServiceProvider();
        using var db = provider.GetRequiredService<AccountsDb>();
        db.Database.GetDbConnection().ConnectionString.Should().Be(pageValue);
        db.Database.GetDbConnection().State.Should().Be(System.Data.ConnectionState.Closed);
    }

    [Fact]
    public async Task The_quickstart_binds_the_connection_string_and_commits_the_builder_and_EF_writes_together()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Accounts"] = "Data Source=:memory:",
        }).Build();
        var (connection, db) = await CreateDatabaseAsync(configuration.GetConnectionString("Accounts")!);
        await using (connection)
        await using (db)
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var changed = await db.Query("Accounts")
                .Where("Id", 1)
                .Where("Balance", ">=", 125)
                .DecrementAsync("Balance", 125);
            changed.Should().Be(1);

            db.Charges.Add(new Charge { AccountId = 1, Amount = 125 });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();

            (await db.Accounts.AsNoTracking().SingleAsync()).Balance.Should().Be(375);
            (await db.Charges.AsNoTracking().Select(charge => charge.Amount).SingleAsync()).Should().Be(125);
        }
    }

    [Fact]
    public async Task Using_runs_raw_queries_on_the_context_connection()
    {
        var (connection, db) = await CreateDatabaseAsync("Data Source=:memory:");
        await using (connection)
        await using (db)
        {
            var borrowed = new Naravel.Database.Testing.DatabaseFake().Using(db);

            (await borrowed.ScalarAsync<long>("select count(*) from Accounts")).Should().Be(1);
        }
    }

    [Fact]
    public async Task DbContext_Query_runs_the_query_builder_on_the_context_connection()
    {
        var (connection, db) = await CreateDatabaseAsync("Data Source=:memory:");
        await using (connection)
        await using (db)
        {
            var rows = await db.Query("Accounts").Where("Balance", ">=", 100).GetAsync();

            rows.Should().ContainSingle();
            rows[0]["Balance"].Should().Be(500L);
        }
    }

    [Fact]
    public async Task A_borrowed_database_does_not_start_its_own_transaction()
    {
        var (connection, db) = await CreateDatabaseAsync("Data Source=:memory:");
        await using (connection)
        await using (db)
        {
            var borrowed = new Naravel.Database.Testing.DatabaseFake().Using(db);
            Action begin = () => borrowed.BeginTransactionAsync();

            begin.Should().Throw<InvalidOperationException>()
                .WithMessage("A database borrowed from a DbContext does not start transactions: neither side commits a transaction it did not begin. " +
                             "Start it on the DbContext (context.Database.BeginTransactionAsync); the query builder joins it automatically.");
        }
    }
}
