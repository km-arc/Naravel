using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Naravel.Queue.Database;
using Naravel.Queue.Drivers;

namespace Naravel.Queue.Providers.Tests;

/// <summary>
/// R07.T08: the shipped SQLite script and the opt-in schema helper. These tests never call
/// <c>Database.EnsureCreated()</c>: every table comes from <see cref="QueueSchema"/>.
/// </summary>
public sealed class DatabaseSchemaTests : IDisposable
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), "naravel-schema-" + Guid.NewGuid().ToString("N") + ".db");
    private readonly DbContextOptions<SqliteQueueContext> _options;

    public DatabaseSchemaTests()
    {
        _options = new DbContextOptionsBuilder<SqliteQueueContext>()
            .UseSqlite($"Data Source={_databasePath}")
            .Options;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (System.IO.File.Exists(_databasePath)) System.IO.File.Delete(_databasePath);
    }

    private sealed class TestEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Naravel.Queue.Providers.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static async Task<List<string>> TableNamesAsync(SqliteQueueContext context)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'";
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) names.Add(reader.GetString(0));
        return names;
    }

    private static async Task<HashSet<string>> ColumnNamesAsync(SqliteQueueContext context, string table)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\")";
        var names = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) names.Add(reader.GetString(1));
        return names;
    }

    private static async Task<HashSet<string>> IndexNamesAsync(SqliteQueueContext context, string table)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA index_list(\"{table}\")";
        var names = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) names.Add(reader.GetString(1));
        return names;
    }

    private static async Task<HashSet<string>> ForeignKeyTargetsAsync(SqliteQueueContext context, string table)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA foreign_key_list(\"{table}\")";
        var targets = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) targets.Add(reader.GetString(2));
        return targets;
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Test")]
    [InlineData("Testing")]
    public async Task Helper_creates_the_schema_in_development_and_test_and_is_idempotent(string environmentName)
    {
        await using var context = new SqliteQueueContext(_options);
        var environment = new TestEnvironment(environmentName);

        await QueueSchema.EnsureSqliteSchemaAsync(context, environment);
        await QueueSchema.EnsureSqliteSchemaAsync(context, environment);

        (await TableNamesAsync(context)).Should().BeEquivalentTo(
            "QueueJobs", "QueueFailedJobs", "QueueBatches", "QueueBatchesMembers");
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("")]
    public async Task Helper_refuses_every_other_environment_and_creates_nothing(string environmentName)
    {
        await using var context = new SqliteQueueContext(_options);

        var act = () => QueueSchema.EnsureSqliteSchemaAsync(context, new TestEnvironment(environmentName));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Development or Test*");
        (await TableNamesAsync(context)).Should().BeEmpty();
    }

    [Fact]
    public async Task Schema_is_not_created_unless_the_application_asks_for_it()
    {
        // Building the context and the driver must never create tables on their own.
        var driver = new DatabaseQueueDriver<SqliteQueueContext>(new SqliteQueueContextFactory(_options));

        var act = () => driver.PushAsync(new QueuedMessage { Queue = "q", JobType = "job", Payload = "{}" });

        // EF wraps the provider error (DbUpdateException -> SqliteException), so look at the whole exception text.
        (await act.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain("no such table");
    }

    [Fact]
    public async Task Script_columns_match_what_the_model_maps()
    {
        await using var context = new SqliteQueueContext(_options);
        await QueueSchema.EnsureSqliteSchemaAsync(context, new TestEnvironment("Development"));

        foreach (var entityType in new[]
                 {
                     typeof(JobRecord),
                     typeof(FailedJobRecord),
                     typeof(QueueBatchRecord),
                     typeof(QueueBatchMemberRecord)
                 })
        {
            var entity = context.Model.FindEntityType(entityType)!;
            var table = entity.GetTableName()!;
            var store = StoreObjectIdentifier.Table(table, entity.GetSchema());
            var mapped = entity.GetProperties().Select(property => property.GetColumnName(store)!).ToHashSet(StringComparer.Ordinal);

            (await ColumnNamesAsync(context, table)).Should().BeEquivalentTo(mapped, $"the script must create exactly the columns mapped for {table}");
        }
    }

    [Fact]
    public async Task Script_supports_the_driver_and_the_failed_and_batch_tables()
    {
        await using (var context = new SqliteQueueContext(_options))
            await QueueSchema.EnsureSqliteSchemaAsync(context, new TestEnvironment("Development"));

        var driver = new DatabaseQueueDriver<SqliteQueueContext>(new SqliteQueueContextFactory(_options));
        var message = new QueuedMessage { Queue = "schema", JobType = "job", Payload = "{}", MaxAttempts = 2 };
        await driver.PushAsync(message);
        var popped = await driver.PopAsync("schema");
        popped!.Id.Should().Be(message.Id);
        await driver.AckAsync(popped);
        (await driver.PopAsync("schema")).Should().BeNull();

        var failing = new QueuedMessage { Queue = "schema", JobType = "job", Payload = "{}" };
        await driver.PushAsync(failing);
        await driver.FailAsync((await driver.PopAsync("schema"))!);

        await using var verify = new SqliteQueueContext(_options);
        verify.Set<FailedJobRecord>().Add(new FailedJobRecord
        {
            Id = "failed-1", Envelope = "{}", Error = "boom", FailedAt = DateTimeOffset.UtcNow
        });
        verify.Set<QueueBatchRecord>().Add(new QueueBatchRecord
        {
            Id = "batch-1", TotalJobs = 3, AllowFailures = true,
            ThenCallbacks = "[]", CatchCallbacks = "[]", FinallyCallbacks = "[]"
        });
        await verify.SaveChangesAsync();

        (await verify.Set<FailedJobRecord>().SingleAsync()).Error.Should().Be("boom");
        (await verify.Set<QueueBatchRecord>().SingleAsync()).AllowFailures.Should().BeTrue();
        (await verify.Set<JobRecord>().SingleAsync(job => job.Id == failing.Id)).FailedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_030_schema_migrates_in_place_and_the_040_driver_reclaims_legacy_reservations()
    {
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var availableAt = createdAt;
        var reservedAt = createdAt.AddSeconds(1);

        // Recreate the 0.3.0 default schema. ReservationId existed already; the expiry
        // and unique-owner columns and the batch-member table did not.
        await using (var legacy = new SqliteQueueContext(_options))
        {
            await legacy.Database.ExecuteSqlRawAsync("""
                CREATE TABLE "QueueJobs" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_QueueJobs" PRIMARY KEY,
                    "Queue" TEXT NOT NULL,
                    "Connection" TEXT NULL,
                    "JobType" TEXT NOT NULL,
                    "Payload" TEXT NOT NULL,
                    "Attempts" INTEGER NOT NULL,
                    "MaxAttempts" INTEGER NOT NULL,
                    "Priority" INTEGER NOT NULL,
                    "CreatedAt" INTEGER NOT NULL,
                    "AvailableAt" INTEGER NOT NULL,
                    "ReservedAt" INTEGER NULL,
                    "ReservationId" TEXT NULL,
                    "FailedAt" INTEGER NULL,
                    "Error" TEXT NULL,
                    "ChainedJobPayload" TEXT NULL,
                    "BatchId" TEXT NULL,
                    "TraceParent" TEXT NULL,
                    "TraceState" TEXT NULL
                )
                """);
            await legacy.Database.ExecuteSqlRawAsync("""
                CREATE INDEX "IX_QueueJobs_Polling"
                ON "QueueJobs" ("Queue", "ReservedAt", "FailedAt", "AvailableAt")
                """);
            await legacy.Database.ExecuteSqlRawAsync("""
                CREATE TABLE "QueueBatches" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_QueueBatches" PRIMARY KEY
                )
                """);
            await legacy.Database.ExecuteSqlRawAsync("""
                INSERT INTO "QueueJobs" (
                    "Id", "Queue", "JobType", "Payload", "Attempts", "MaxAttempts",
                    "Priority", "CreatedAt", "AvailableAt", "ReservedAt", "ReservationId"
                ) VALUES ({0}, {1}, {2}, {3}, {4}, {5}, {6}, {7}, {8}, {9}, {10})
                """,
                "legacy-reserved",
                "migration",
                "test-job",
                "{}",
                0,
                3,
                0,
                createdAt.UtcTicks,
                availableAt.UtcTicks,
                reservedAt.UtcTicks,
                "legacy-reservation");

            var legacyColumns = await ColumnNamesAsync(legacy, "QueueJobs");
            legacyColumns.Should().Contain("ReservationId")
                .And.NotContain("ReservationExpiresAtTicks")
                .And.NotContain("UniqueOwnerToken");
        }

        // Apply the one-time 0.3.0 -> 0.4.0 SQLite migration from the guide.
        await using (var migration = new SqliteQueueContext(_options))
        {
            await migration.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "QueueJobs" ADD COLUMN "ReservationExpiresAtTicks" INTEGER NULL""");
            await migration.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "QueueJobs" ADD COLUMN "UniqueOwnerToken" TEXT NULL""");
            await migration.Database.ExecuteSqlRawAsync("""
                UPDATE "QueueJobs"
                SET "UniqueOwnerToken" = "Id"
                WHERE "UniqueOwnerToken" IS NULL
                """);
            await migration.Database.ExecuteSqlRawAsync("""DROP INDEX IF EXISTS "IX_QueueJobs_Polling" """);
            await migration.Database.ExecuteSqlRawAsync("""
                CREATE INDEX "IX_QueueJobs_Polling"
                ON "QueueJobs" ("Queue", "ReservationExpiresAtTicks", "FailedAt", "AvailableAt")
                """);
            await migration.Database.ExecuteSqlRawAsync("""
                CREATE TABLE "QueueBatchesMembers" (
                    "BatchId" TEXT NOT NULL,
                    "Index" INTEGER NOT NULL,
                    "JobId" TEXT NOT NULL,
                    "Envelope" TEXT NOT NULL,
                    "Status" INTEGER NOT NULL,
                    "DispatchStartedAt" TEXT NOT NULL,
                    "FencingToken" INTEGER NULL,
                    CONSTRAINT "PK_QueueBatchesMembers" PRIMARY KEY ("BatchId", "Index"),
                    CONSTRAINT "FK_QueueBatchesMembers_QueueBatches_BatchId"
                        FOREIGN KEY ("BatchId") REFERENCES "QueueBatches" ("Id") ON DELETE CASCADE
                )
                """);
            await migration.Database.ExecuteSqlRawAsync("""
                CREATE UNIQUE INDEX "IX_QueueBatchesMembers_JobId"
                ON "QueueBatchesMembers" ("JobId")
                """);

            var job = await migration.Set<JobRecord>().AsNoTracking()
                .SingleAsync(record => record.Id == "legacy-reserved");
            job.ReservationId.Should().Be("legacy-reservation", "the old column is retained");
            job.ReservationExpiresAtTicks.Should().BeNull();
            job.UniqueOwnerToken.Should().Be(job.Id, "0.3.0 used the message id as its unique-job owner token");

            foreach (var entityType in new[] { typeof(JobRecord), typeof(QueueBatchMemberRecord) })
            {
                var entity = migration.Model.FindEntityType(entityType)!;
                var table = entity.GetTableName()!;
                var store = StoreObjectIdentifier.Table(table, entity.GetSchema());
                var mapped = entity.GetProperties()
                    .Select(property => property.GetColumnName(store)!)
                    .ToHashSet(StringComparer.Ordinal);

                (await ColumnNamesAsync(migration, table)).Should().BeEquivalentTo(
                    mapped, $"the upgrade SQL must create every mapped column for {table}");
            }

            (await TableNamesAsync(migration)).Should().Contain("QueueBatchesMembers");
            (await IndexNamesAsync(migration, "QueueJobs")).Should().Contain("IX_QueueJobs_Polling");
            (await IndexNamesAsync(migration, "QueueBatchesMembers"))
                .Should().Contain("IX_QueueBatchesMembers_JobId");
            (await ForeignKeyTargetsAsync(migration, "QueueBatchesMembers"))
                .Should().Contain("QueueBatches");
        }

        // The 0.4.0 Database driver deliberately treats the old active reservation
        // (ReservedAt != null, expiry == null) as stale. It must not preserve it as live.
        var driver = new DatabaseQueueDriver<SqliteQueueContext>(new SqliteQueueContextFactory(_options));
        var reclaimed = (await driver.PopAsync("migration"))!;

        reclaimed.Should().NotBeNull();
        reclaimed.Id.Should().Be("legacy-reserved");
        reclaimed.Attempts.Should().Be(1);
        reclaimed.ReservationId.Should().NotBeNullOrWhiteSpace().And.NotBe("legacy-reservation");
        reclaimed.UniqueOwnerToken.Should().Be("legacy-reserved");
        (await driver.TryAckAsync(reclaimed)).Should().BeTrue();
    }

    [Fact]
    public void Script_is_also_available_as_a_plain_file_next_to_the_source()
    {
        QueueSchema.SqliteScript.Should().Contain("CREATE TABLE IF NOT EXISTS \"QueueJobs\"")
            .And.Contain("CREATE TABLE IF NOT EXISTS \"QueueFailedJobs\"")
            .And.Contain("CREATE TABLE IF NOT EXISTS \"QueueBatches\"")
            .And.Contain("CREATE TABLE IF NOT EXISTS \"QueueBatchesMembers\"");
    }
}
