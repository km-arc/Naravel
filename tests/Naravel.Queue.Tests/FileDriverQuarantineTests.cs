using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Naravel.Queue;
using Naravel.Queue.Drivers;
using Naravel.Queue.Extensions;
using Naravel.Queue.File;

namespace Naravel.Queue.Tests;

public sealed class FileDriverQuarantineTests : IDisposable
{
    private readonly string _basePath = Path.Combine(Path.GetTempPath(), "naravel-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private ServiceProvider? _provider;

    public void Dispose()
    {
        _provider?.Dispose();
        if (Directory.Exists(_basePath)) Directory.Delete(_basePath, recursive: true);
    }

    [Fact]
    public async Task Corrupt_and_null_pending_records_are_quarantined_once_and_logs_exclude_payloads()
    {
        var logs = new CapturingLoggerProvider();
        var driver = CreateDriver(loggerProvider: logs);
        await PushAsync(driver, "pending", "sensitive-payload");
        await PushAsync(driver, "pending", "sensitive-payload");
        var pendingFiles = PendingFiles("pending").OrderBy(file => file, StringComparer.Ordinal).ToArray();
        pendingFiles.Should().HaveCount(2);
        await System.IO.File.WriteAllTextAsync(pendingFiles[0], "{");
        await System.IO.File.WriteAllTextAsync(pendingFiles[1], "null");

        (await driver.PopAsync("pending")).Should().BeNull();
        var quarantined = await driver.ListQuarantinedAsync("pending");
        quarantined.Should().HaveCount(2);
        (await driver.PopAsync("pending")).Should().BeNull();
        (await driver.ListQuarantinedAsync("pending")).Should().HaveCount(2);

        Directory.EnumerateFiles(Path.Combine(_basePath, "pending", "pending"), "*.json").Should().BeEmpty();
        logs.Messages.Should().HaveCount(2);
        logs.Messages.Should().OnlyContain(message => !message.Contains("sensitive-payload", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Quarantine_collision_uses_a_unique_name_without_replacing_the_existing_file()
    {
        var driver = CreateDriver();
        await PushAsync(driver, "collision", "payload");
        var pendingFile = PendingFiles("collision").Single();
        var quarantineDirectory = Path.Combine(_basePath, "collision", "quarantine");
        Directory.CreateDirectory(quarantineDirectory);
        var collisionName = $"{Path.GetFileName(pendingFile)}.{_clock.GetUtcNow().UtcTicks:D20}.0000.quarantine";
        var collisionPath = Path.Combine(quarantineDirectory, collisionName);
        await System.IO.File.WriteAllTextAsync(collisionPath, "preserve");
        await System.IO.File.WriteAllTextAsync(pendingFile, "broken");

        (await driver.PopAsync("collision")).Should().BeNull();

        (await System.IO.File.ReadAllTextAsync(collisionPath)).Should().Be("preserve");
        var quarantined = await driver.ListQuarantinedAsync("collision");
        quarantined.Should().Contain($"{Path.GetFileName(pendingFile)}.{_clock.GetUtcNow().UtcTicks:D20}.0001.quarantine");
    }

    [Fact]
    public async Task A_partially_written_temporary_file_is_not_read_or_quarantined()
    {
        var driver = CreateDriver();
        var pendingDirectory = Path.Combine(_basePath, "partial", "pending");
        Directory.CreateDirectory(pendingDirectory);
        var partial = Path.Combine(pendingDirectory, "0_00000000000000000000_incomplete.json.writer.tmp");
        await System.IO.File.WriteAllTextAsync(partial, "{\"Payload\":");

        (await driver.PopAsync("partial")).Should().BeNull();

        System.IO.File.Exists(partial).Should().BeTrue();
        (await driver.ListQuarantinedAsync("partial")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_corrupt_reserved_file_is_quarantined_and_reclaim_continues_to_the_next_record()
    {
        var driver = CreateDriver(visibilityTimeoutSeconds: "1");
        await PushAsync(driver, "reserved", "bad-payload", "first");
        var valid = await PushAsync(driver, "reserved", "good-payload", "second");
        var crashed = (await driver.PopAsync("reserved"))!;
        crashed.Id.Should().Be("first");

        var reservedFile = Directory.EnumerateFiles(Path.Combine(_basePath, "reserved", "reserved"), "*.json").Single();
        await System.IO.File.WriteAllTextAsync(reservedFile, "null");
        System.IO.File.SetLastWriteTimeUtc(reservedFile, _clock.GetUtcNow().AddSeconds(-2).UtcDateTime);

        var delivered = await driver.PopAsync("reserved");

        delivered!.Id.Should().Be(valid.Id);
        (await driver.ListQuarantinedAsync("reserved")).Should().ContainSingle();
    }

    [Fact]
    public async Task Requeue_moves_a_repaired_envelope_back_to_its_original_pending_name()
    {
        var driver = CreateDriver();
        var message = await PushAsync(driver, "requeue", "safe-payload");
        var pendingFile = PendingFiles("requeue").Single();
        var validJson = await System.IO.File.ReadAllTextAsync(pendingFile);
        await System.IO.File.WriteAllTextAsync(pendingFile, "broken");

        (await driver.PopAsync("requeue")).Should().BeNull();
        var quarantined = (await driver.ListQuarantinedAsync("requeue")).Single();
        var quarantinePath = Path.Combine(_basePath, "requeue", "quarantine", quarantined);
        await System.IO.File.WriteAllTextAsync(quarantinePath, validJson);

        (await driver.RequeueQuarantinedAsync("requeue", quarantined)).Should().BeTrue();
        Directory.EnumerateFiles(Path.Combine(_basePath, "requeue", "pending"), "*.json")
            .Select(Path.GetFileName).Should().Contain(Path.GetFileName(pendingFile));
        (await driver.PopAsync("requeue"))!.Id.Should().Be(message.Id);
        (await driver.RequeueQuarantinedAsync("requeue", quarantined)).Should().BeFalse();
    }

    [Fact]
    public async Task Purge_removes_quarantined_files_and_returns_the_number_removed()
    {
        var driver = CreateDriver();
        await PushAsync(driver, "purge", "one");
        await PushAsync(driver, "purge", "two");
        foreach (var file in PendingFiles("purge"))
            await System.IO.File.WriteAllTextAsync(file, "broken");
        (await driver.PopAsync("purge")).Should().BeNull();

        (await driver.PurgeQuarantineAsync("purge")).Should().Be(2);
        (await driver.ListQuarantinedAsync("purge")).Should().BeEmpty();
    }

    [Fact]
    public async Task Quarantine_operator_cancels_while_waiting_for_the_maintenance_lock()
    {
        var queueDirectory = Path.Combine(_basePath, "locked");
        Directory.CreateDirectory(queueDirectory);
        await using var heldLock = new FileStream(
            Path.Combine(queueDirectory, ".quarantine.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None);
        var driver = new FileQueueDriver(_basePath);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        Func<Task> list = async () => await driver.ListQuarantinedAsync("locked", cancellation.Token);

        await list.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Retention_removes_expired_quarantine_files_on_the_next_operator_operation()
    {
        var driver = CreateDriver(quarantineRetentionDays: "1");
        await PushAsync(driver, "retention", "payload");
        await System.IO.File.WriteAllTextAsync(PendingFiles("retention").Single(), "broken");
        (await driver.PopAsync("retention")).Should().BeNull();
        (await driver.ListQuarantinedAsync("retention")).Should().ContainSingle();

        _clock.Advance(TimeSpan.FromDays(1));

        (await driver.ListQuarantinedAsync("retention")).Should().BeEmpty();
    }

    [Fact]
    public async Task Size_limit_evicts_oldest_files_until_the_new_record_fits()
    {
        var driver = CreateDriver(quarantineMaxBytes: "8");
        await PushAsync(driver, "limit", "first", "first");
        await PushAsync(driver, "limit", "second", "second");
        var files = PendingFiles("limit");
        await System.IO.File.WriteAllTextAsync(files.Single(file => Path.GetFileName(file).EndsWith("_first.json", StringComparison.Ordinal)), "badone");
        await System.IO.File.WriteAllTextAsync(files.Single(file => Path.GetFileName(file).EndsWith("_second.json", StringComparison.Ordinal)), "badtwo");

        (await driver.PopAsync("limit")).Should().BeNull();

        var quarantined = await driver.ListQuarantinedAsync("limit");
        quarantined.Should().ContainSingle();
        var kept = await System.IO.File.ReadAllTextAsync(Path.Combine(_basePath, "limit", "quarantine", quarantined[0]));
        kept.Should().Be("badtwo");
    }

    [Fact]
    public async Task A_single_quarantined_record_larger_than_the_cap_is_preserved_alone()
    {
        var driver = CreateDriver(quarantineMaxBytes: "3");
        await PushAsync(driver, "oversized", "payload");
        await System.IO.File.WriteAllTextAsync(PendingFiles("oversized").Single(), "too-large");

        (await driver.PopAsync("oversized")).Should().BeNull();

        var quarantined = await driver.ListQuarantinedAsync("oversized");
        quarantined.Should().ContainSingle();
        (await System.IO.File.ReadAllTextAsync(Path.Combine(_basePath, "oversized", "quarantine", quarantined[0])))
            .Should().Be("too-large");
    }

    [Fact]
    public async Task Quarantine_metrics_and_spans_use_bounded_operation_and_result_tags()
    {
        var measurements = new ConcurrentQueue<(string Operation, string Result, int TagCount)>();
        var activities = new ConcurrentQueue<Activity>();
        using var meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Naravel.Queue.File" &&
                    instrument.Name == "naravel.queue.file.quarantine.operations")
                    listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var values = tags.ToArray();
            measurements.Enqueue((
                values.Single(tag => tag.Key == "operation").Value!.ToString()!,
                values.Single(tag => tag.Key == "result").Value!.ToString()!,
                values.Length));
        });
        meterListener.Start();

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Naravel.Queue.File",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activities.Enqueue
        };
        ActivitySource.AddActivityListener(activityListener);

        var driver = CreateDriver();
        var message = await PushAsync(driver, "telemetry", "secret-value");
        var pending = PendingFiles("telemetry").Single();
        var json = await System.IO.File.ReadAllTextAsync(pending);
        await System.IO.File.WriteAllTextAsync(pending, "broken");
        (await driver.PopAsync("telemetry")).Should().BeNull();
        var quarantined = (await driver.ListQuarantinedAsync("telemetry")).Single();
        await System.IO.File.WriteAllTextAsync(Path.Combine(_basePath, "telemetry", "quarantine", quarantined), json);
        (await driver.RequeueQuarantinedAsync("telemetry", quarantined)).Should().BeTrue();
        (await driver.PopAsync("telemetry"))!.Id.Should().Be(message.Id);
        await PushAsync(driver, "telemetry", "another-secret");
        var secondPending = PendingFiles("telemetry").Single();
        await System.IO.File.WriteAllTextAsync(secondPending, "broken");
        (await driver.PopAsync("telemetry")).Should().BeNull();
        (await driver.PurgeQuarantineAsync("telemetry")).Should().Be(1);

        measurements.Select(measurement => measurement.Operation)
            .Should().Contain(new[] { "quarantine", "list", "requeue", "purge" });
        measurements.Should().OnlyContain(measurement => measurement.TagCount == 2);
        activities.SelectMany(activity => activity.TagObjects).Select(tag => tag.Value?.ToString())
            .Should().NotContain(new[] { "secret-value", "another-secret", "telemetry" });
        activities.SelectMany(activity => activity.TagObjects).Where(tag => tag.Key == "operation")
            .Select(tag => tag.Value?.ToString()).Should().Contain(new[] { "quarantine", "list", "requeue", "purge" });
    }

    [Theory]
    [InlineData("QuarantineMaxBytes", "0")]
    [InlineData("QuarantineMaxBytes", "-1")]
    [InlineData("QuarantineRetentionDays", "0")]
    [InlineData("QuarantineRetentionDays", "-1")]
    public void Non_positive_quarantine_configuration_is_rejected_before_creating_the_queue_path(string key, string value)
    {
        var resolve = () => CreateDriver(setting: key, settingValue: value);

        resolve.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(key).And.Contain("disk");
        Directory.Exists(_basePath).Should().BeFalse();
    }

    private FileQueueDriver CreateDriver(
        string? quarantineMaxBytes = null,
        string? quarantineRetentionDays = null,
        string? visibilityTimeoutSeconds = null,
        ILoggerProvider? loggerProvider = null,
        string? setting = null,
        string? settingValue = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["NaravelQueue:Default"] = "disk",
            ["NaravelQueue:Stores:disk:Driver"] = "file",
            ["NaravelQueue:Stores:disk:Path"] = _basePath,
        };
        if (quarantineMaxBytes is not null) settings["NaravelQueue:Stores:disk:QuarantineMaxBytes"] = quarantineMaxBytes;
        if (quarantineRetentionDays is not null) settings["NaravelQueue:Stores:disk:QuarantineRetentionDays"] = quarantineRetentionDays;
        if (visibilityTimeoutSeconds is not null) settings["NaravelQueue:Stores:disk:VisibilityTimeoutSeconds"] = visibilityTimeoutSeconds;
        if (setting is not null) settings[$"NaravelQueue:Stores:disk:{setting}"] = settingValue;

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddLogging(builder =>
        {
            if (loggerProvider is not null) builder.AddProvider(loggerProvider);
        });
        services.AddQueue(configuration).AddFileDriver(configuration);
        _provider = services.BuildServiceProvider();
        return (FileQueueDriver)_provider.GetRequiredService<QueueManager>().Connection("disk");
    }

    private async Task<QueuedMessage> PushAsync(FileQueueDriver driver, string queue, string payload, string? id = null)
    {
        var message = new QueuedMessage
        {
            Id = id ?? Guid.NewGuid().ToString("N"),
            Queue = queue,
            JobType = "test",
            Payload = payload,
        };
        await driver.PushAsync(message);
        return message;
    }

    private string[] PendingFiles(string queue)
        => Directory.EnumerateFiles(Path.Combine(_basePath, queue, "pending"), "*.json").ToArray();

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public string[] Messages => _messages.ToArray();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_messages);
        public void Dispose() { }

        private sealed class CapturingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Warning) messages.Enqueue(formatter(state, exception));
            }
        }
    }
}
