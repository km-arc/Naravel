using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Naravel.Queue.Database;
using Naravel.Queue.Dispatch;
using Naravel.Queue.Drivers;
using Naravel.Queue.Extensions;
using Naravel.Queue.Jobs;

namespace Naravel.Queue.Providers.Tests;

/// <summary>PDR-023: a job enqueued through <see cref="DatabaseJobEnqueuer"/> commits or rolls back with the caller's own changes.</summary>
public sealed class TransactionalEnqueueTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "naravel-outbox-" + Guid.NewGuid().ToString("N") + ".db");
    private readonly DbContextOptions<SqliteQueueContext> _options;
    private readonly DatabaseJobEnqueuer _enqueuer = new(new StubFactory(), "database");

    public TransactionalEnqueueTests() =>
        _options = new DbContextOptionsBuilder<SqliteQueueContext>().UseSqlite($"Data Source={_path}").Options;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (System.IO.File.Exists(_path)) System.IO.File.Delete(_path);
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class PlainJob : IJob
    {
        public Task HandleAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class UniquePlainJob : IUniqueJob
    {
        public string UniqueKey => "k";
        public Task HandleAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ConnectedJob(string connection) : Job
    {
        public override string? Connection => connection;
        public override Task HandleAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class StubFactory : IJobMessageFactory
    {
        public QueuedMessage CreateMessage(IJob job, Action<DispatchOptions>? configure = null)
        {
            var options = new DispatchOptions();
            if (job is Job baseJob && baseJob.Connection is not null)
                options.OnConnection(baseJob.Connection);
            configure?.Invoke(options);
            return new QueuedMessage
            {
                JobType = job.GetType().Name,
                Payload = "{}",
                Connection = options.Connection ?? "redis",
                Queue = options.Queue ?? "default",
                MaxAttempts = options.MaxAttempts ?? 3,
                AvailableAt = options.At ?? DateTimeOffset.UtcNow + (options.Delay ?? TimeSpan.Zero),
            };
        }
    }

    private async Task<SqliteQueueContext> OpenAsync()
    {
        var context = new SqliteQueueContext(_options);
        await QueueSchema.EnsureSqliteSchemaAsync(context, new TestEnvironment());
        return context;
    }

    private static Task<int> CountAsync(SqliteQueueContext context) => context.Set<JobRecord>().AsNoTracking().CountAsync();

    [Fact]
    public async Task Nothing_is_stored_until_the_caller_saves()
    {
        await using var db = await OpenAsync();

        var id = _enqueuer.Enqueue(db, new PlainJob());

        id.Should().NotBeNullOrEmpty();
        await using var other = new SqliteQueueContext(_options);
        (await CountAsync(other)).Should().Be(0, "Enqueue performs no I/O");

        await db.SaveChangesAsync();
        (await CountAsync(other)).Should().Be(1);
        (await other.Set<JobRecord>().AsNoTracking().SingleAsync()).Id.Should().Be(id);
    }

    [Fact]
    public async Task A_rolled_back_transaction_leaves_no_job()
    {
        await using var db = await OpenAsync();

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            _enqueuer.Enqueue(db, new PlainJob());
            await db.SaveChangesAsync();
            await transaction.RollbackAsync();
        }

        await using var other = new SqliteQueueContext(_options);
        (await CountAsync(other)).Should().Be(0);
    }

    [Fact]
    public async Task A_committed_transaction_keeps_the_job_and_the_database_driver_can_pop_it()
    {
        await using var db = await OpenAsync();

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            _enqueuer.Enqueue(db, new PlainJob(), o => o.OnQueue("mail").WithMaxAttempts(7));
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        var driver = new DatabaseQueueDriver<SqliteQueueContext>(new SqliteQueueContextFactory(_options));
        var message = await driver.PopAsync("mail");

        message.Should().NotBeNull();
        message!.MaxAttempts.Should().Be(7);
        message.JobType.Should().Be(nameof(PlainJob));
    }

    [Fact]
    public async Task A_delayed_job_is_not_available_before_its_time()
    {
        await using var db = await OpenAsync();
        _enqueuer.Enqueue(db, new PlainJob(), o => o.DelayFor(TimeSpan.FromHours(1)));
        await db.SaveChangesAsync();

        var driver = new DatabaseQueueDriver<SqliteQueueContext>(new SqliteQueueContextFactory(_options));

        (await driver.PopAsync("default")).Should().BeNull();
    }

    [Fact]
    public async Task A_unique_job_is_rejected_because_its_gate_cannot_join_the_transaction()
    {
        await using var db = await OpenAsync();

        var act = () => _enqueuer.Enqueue(db, new UniquePlainJob());

        act.Should().Throw<ArgumentException>().WithMessage("*IUniqueJob*");
        db.ChangeTracker.Entries().Should().BeEmpty();
    }

    [Fact]
    public async Task Enqueue_persists_the_bound_store_and_rejects_connection_overrides()
    {
        await using var db = await OpenAsync();

        _enqueuer.Enqueue(db, new PlainJob());
        db.Set<JobRecord>().Local.Single().Connection.Should().Be("database");
        db.ChangeTracker.Clear();

        var optionOverride = () => _enqueuer.Enqueue(db, new PlainJob(), options => options.OnConnection("redis"));
        optionOverride.Should().Throw<InvalidOperationException>().WithMessage("*bound to Database store*");
        db.ChangeTracker.Entries().Should().BeEmpty();

        var jobOverride = () => _enqueuer.Enqueue(db, new ConnectedJob("redis"));
        jobOverride.Should().Throw<InvalidOperationException>().WithMessage("*bound to Database store*");
        db.ChangeTracker.Entries().Should().BeEmpty();
    }

    [Fact]
    public async Task Default_database_store_is_selected_and_persisted_from_configuration()
    {
        using var provider = CreateEnqueuerProvider(
            defaultStore: "db",
            stores: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["db"] = "database",
                ["redis"] = "redis"
            });
        await StartRegisteredServicesAsync(provider);
        await using var db = await OpenAsync();

        provider.GetRequiredService<DatabaseJobEnqueuer>().Enqueue(db, new PlainJob());

        db.Set<JobRecord>().Local.Single().Connection.Should().Be("db");
    }

    [Fact]
    public async Task Explicit_store_is_selected_when_multiple_database_stores_exist()
    {
        using var provider = CreateEnqueuerProvider(
            defaultStore: "memory",
            stores: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["memory"] = "memory",
                ["primary"] = "database",
                ["archive"] = "database"
            },
            selectedStore: "archive");
        await StartRegisteredServicesAsync(provider);
        await using var db = await OpenAsync();

        provider.GetRequiredService<DatabaseJobEnqueuer>().Enqueue(db, new PlainJob());

        db.Set<JobRecord>().Local.Single().Connection.Should().Be("archive");
    }

    [Fact]
    public async Task Several_database_stores_require_an_explicit_name_at_startup()
    {
        using var provider = CreateEnqueuerProvider(
            defaultStore: "primary",
            stores: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["primary"] = "database",
                ["archive"] = "database"
            });

        Func<Task> start = () => StartRegisteredServicesAsync(provider);

        await start.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Several Database queue stores*pass the intended store name*");
    }

    [Fact]
    public async Task A_non_database_default_fails_at_startup_without_an_explicit_name()
    {
        using var provider = CreateEnqueuerProvider(
            defaultStore: "memory",
            stores: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["memory"] = "memory",
                ["db"] = "database"
            });

        Func<Task> start = () => StartRegisteredServicesAsync(provider);

        await start.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*default queue store is not a configured Database store*");
    }

    [Theory]
    [InlineData("missing", "not configured")]
    [InlineData("memory", "not a Database store")]
    public async Task Missing_or_non_database_explicit_store_fails_at_startup(string selectedStore, string message)
    {
        using var provider = CreateEnqueuerProvider(
            defaultStore: "memory",
            stores: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["memory"] = "memory",
                ["db"] = "database"
            },
            selectedStore: selectedStore);

        Func<Task> start = () => StartRegisteredServicesAsync(provider);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{message}*");
    }

    [Fact]
    public void Null_arguments_are_rejected()
    {
        using var db = new SqliteQueueContext(_options);

        ((Action)(() => _enqueuer.Enqueue(null!, new PlainJob()))).Should().Throw<ArgumentNullException>();
        ((Action)(() => _enqueuer.Enqueue(db, null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => new DatabaseJobEnqueuer(null!, "database"))).Should().Throw<ArgumentNullException>();
    }

    private sealed class UnmappedContext(DbContextOptions<UnmappedContext> options) : DbContext(options);

    [Fact]
    public void A_context_that_does_not_map_the_jobs_table_fails_clearly()
    {
        using var db = new UnmappedContext(new DbContextOptionsBuilder<UnmappedContext>().UseSqlite($"Data Source={_path}").Options);

        var act = () => _enqueuer.Enqueue(db, new PlainJob());

        act.Should().Throw<InvalidOperationException>().WithMessage("*ConfigureQueueJobs*");
    }

    private static ServiceProvider CreateEnqueuerProvider(
        string defaultStore,
        IReadOnlyDictionary<string, string> stores,
        string? selectedStore = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["NaravelQueue:Default"] = defaultStore
        };
        foreach (var (name, driver) in stores)
            settings[$"NaravelQueue:Stores:{name}:Driver"] = driver;

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddQueue(configuration);
        services.AddNaravelDatabaseEnqueuer(selectedStore);
        return services.BuildServiceProvider();
    }

    private static async Task StartRegisteredServicesAsync(IServiceProvider provider)
    {
        foreach (var hostedService in provider.GetServices<IHostedService>())
            await hostedService.StartAsync(CancellationToken.None);
    }
}
