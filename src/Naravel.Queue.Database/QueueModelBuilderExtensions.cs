using Microsoft.EntityFrameworkCore;

namespace Naravel.Queue.Database;

/// <summary>Extension methods that map the queue tables onto an EF Core model.</summary>
public static class QueueModelBuilderExtensions
{
    /// <summary>
    /// Call from your DbContext's OnModelCreating to map the jobs table:
    /// <code>modelBuilder.ConfigureQueueJobs();</code>
    /// Then add <c>public DbSet&lt;JobRecord&gt; QueueJobs => Set&lt;JobRecord&gt;();</c> to your context
    /// and create/apply a migration.
    /// </summary>
    public static ModelBuilder ConfigureQueueJobs(this ModelBuilder modelBuilder, string tableName = "QueueJobs")
    {
        modelBuilder.Entity<JobRecord>(b =>
        {
            b.ToTable(tableName);
            b.HasKey(j => j.Id);
            b.Property(j => j.Id).HasMaxLength(64);
            b.Property(j => j.Queue).HasMaxLength(128).IsRequired();
            b.Property(j => j.Connection).HasMaxLength(128);
            b.Property(j => j.ReservationId).HasMaxLength(64);
            b.Property(j => j.UniqueOwnerToken).HasMaxLength(64);
            b.Property(j => j.TraceParent).HasMaxLength(128);
            b.Property(j => j.TraceState).HasMaxLength(512);
            b.Property(j => j.JobType).IsRequired();
            b.Property(j => j.Payload).IsRequired();
            b.HasIndex(j => new { j.Queue, j.ReservationExpiresAtTicks, j.FailedAt, j.AvailableAt })
                .HasDatabaseName($"IX_{tableName}_Polling");
        });
        modelBuilder.ConfigureQueueFailedJobs();
        modelBuilder.ConfigureQueueBatches();
        return modelBuilder;
    }

    /// <summary>Maps <see cref="FailedJobRecord"/> to the failed-jobs table, using the given table name.</summary>
    public static ModelBuilder ConfigureQueueFailedJobs(this ModelBuilder modelBuilder, string tableName = "QueueFailedJobs")
    {
        modelBuilder.Entity<FailedJobRecord>(b =>
        {
            b.ToTable(tableName);
            b.HasKey(record => record.Id);
            b.Property(record => record.Id).HasMaxLength(128);
            b.Property(record => record.Envelope).IsRequired();
            b.Property(record => record.Error).IsRequired();
            b.HasIndex(record => record.FailedAt).HasDatabaseName($"IX_{tableName}_FailedAt");
        });
        return modelBuilder;
    }

    /// <summary>Maps <see cref="QueueBatchRecord"/> and its dispatch members to their batch tables.</summary>
    /// <param name="modelBuilder">The model builder to configure.</param>
    /// <param name="tableName">The batch table name; member rows use the same name followed by <c>Members</c>.</param>
    public static ModelBuilder ConfigureQueueBatches(this ModelBuilder modelBuilder, string tableName = "QueueBatches")
    {
        modelBuilder.Entity<QueueBatchRecord>(b =>
        {
            b.ToTable(tableName);
            b.HasKey(batch => batch.Id);
            b.Property(batch => batch.Id).HasMaxLength(128);
            b.Property(batch => batch.ThenCallbacks).IsRequired();
            b.Property(batch => batch.CatchCallbacks).IsRequired();
            b.Property(batch => batch.FinallyCallbacks).IsRequired();
        });
        modelBuilder.Entity<QueueBatchMemberRecord>(b =>
        {
            b.ToTable($"{tableName}Members");
            b.HasKey(member => new { member.BatchId, member.Index });
            b.Property(member => member.BatchId).HasMaxLength(128);
            b.Property(member => member.JobId).HasMaxLength(128).IsRequired();
            b.Property(member => member.Envelope).IsRequired();
            b.HasIndex(member => member.JobId).IsUnique().HasDatabaseName($"IX_{tableName}Members_JobId");
            b.HasOne<QueueBatchRecord>()
                .WithMany()
                .HasForeignKey(member => member.BatchId)
                .OnDelete(DeleteBehavior.Cascade);
        });
        return modelBuilder;
    }
}
