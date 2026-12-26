using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Naravel.Queue.Drivers;
using Naravel.Queue.Serialization;

namespace Naravel.Queue.File;

/// <summary>
/// Durable queue backed by plain JSON files on disk - no external service required, survives
/// process restarts, and can be inspected/debugged just by looking at the folder. Writes are atomic,
/// and malformed completed records are isolated in a size-limited quarantine for operator action.
///
/// Layout under the configured Path:
///   {queue}/pending/{sortKey}_{id}.json   - waiting to be picked up
///   {queue}/reserved/{sortKey}_{id}.json  - currently being processed by a worker
///   {queue}/failed/{id}.json              - exhausted all attempts
///   {queue}/quarantine/                   - corrupt records held for operator action
///
/// The queue name is the folder name, so it must be portable: ASCII letters and digits, '_' and '-', with '.' allowed only
/// between two other characters (for example <c>emails</c>, <c>high-priority</c>, <c>mail.high</c>). Any other name is
/// rejected with an <see cref="ArgumentException"/> before the file system is touched; a name is never altered, so no
/// name turns into another name and no name can leave the configured Path (the names <c>.</c> and <c>..</c>,
/// path separators, drive or stream markers such as ':' and control characters are all outside that set).
/// The Windows device names (<c>con</c>, <c>prn</c>, <c>aux</c>, <c>nul</c>, <c>com0</c> to <c>com9</c>, <c>lpt0</c> to <c>lpt9</c>), in any letter case and
/// with or without an extension such as <c>nul.high</c>, are rejected on every host, so a name that works on Linux also works on Windows.
/// Two names that differ only by letter case still share one folder on a file system that ignores case; that is documented, not prevented.
///
/// Reservation uses File.Move (pending -> reserved), which is effectively atomic on a single
/// volume, so two workers racing for the same file will not both succeed.
///
/// Fencing: each reservation stamps the message with a fresh <c>ReservationId</c> that is stored in the reserved file.
/// Ack/Release/Fail only act on a reserved file whose token still matches (a reclaim clears it), so a worker whose
/// reservation expired cannot delete or re-queue the copy another worker now owns. Messages without a token keep the
/// previous unfenced behaviour.
/// </summary>
public class FileQueueDriver : IQueueDriver
{
    private readonly string _basePath;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _visibilityTimeout;
    private readonly long _quarantineMaxBytes;
    private readonly TimeSpan _quarantineRetention;
    private readonly ILogger<FileQueueDriver> _logger;
    private const long DefaultQuarantineMaxBytes = 100L * 1024 * 1024;
    private static readonly TimeSpan DefaultQuarantineRetention = TimeSpan.FromDays(30);
    private const int QuarantineLockRetries = 150;
    private static readonly TimeSpan QuarantineLockRetryDelay = TimeSpan.FromMilliseconds(20);
    private const int QueueLockRetries = 300;
    private static readonly TimeSpan QueueLockRetryDelay = TimeSpan.FromMilliseconds(10);

    /// <summary>Gets how long a reserved job stays invisible before another worker may reclaim it.</summary>
    public TimeSpan? VisibilityTimeout => _visibilityTimeout;

    /// <summary>Creates a driver that keeps its queues as files under <paramref name="basePath"/> (created if missing).</summary>
    /// <param name="basePath">The directory that holds the queue folders.</param>
    /// <param name="timeProvider">The clock used for availability, retries and reservation timestamps.</param>
    /// <param name="visibilityTimeout">The reservation timeout; five minutes when omitted. It must be greater than zero: with zero or a
    /// negative value every reservation would count as expired at once, and a second worker could take a job while the first still runs it.</param>
    /// <remarks>
    /// Direct construction uses a 100 MiB per-queue quarantine cap and 30-day retention.
    /// <see cref="ServiceCollectionExtensions.AddFileDriver"/> reads overrides from the store configuration.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="visibilityTimeout"/> is zero or negative. Nothing is created on disk.</exception>
    public FileQueueDriver(string basePath, TimeSpan? visibilityTimeout = null, TimeProvider? timeProvider = null)
        : this(
            basePath,
            visibilityTimeout,
            timeProvider,
            DefaultQuarantineMaxBytes,
            DefaultQuarantineRetention,
            null)
    {
    }

    internal FileQueueDriver(
        string basePath,
        TimeSpan? visibilityTimeout,
        TimeProvider? timeProvider,
        long quarantineMaxBytes,
        TimeSpan quarantineRetention,
        ILogger<FileQueueDriver>? logger)
    {
        var timeout = visibilityTimeout ?? TimeSpan.FromMinutes(5);
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(visibilityTimeout), visibilityTimeout, "The visibility timeout must be greater than zero.");
        if (quarantineMaxBytes <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(quarantineMaxBytes), quarantineMaxBytes, "The quarantine size limit must be greater than zero.");
        if (quarantineRetention <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(quarantineRetention), quarantineRetention, "The quarantine retention must be greater than zero.");

        _basePath = basePath;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _visibilityTimeout = timeout;
        _quarantineMaxBytes = quarantineMaxBytes;
        _quarantineRetention = quarantineRetention;
        _logger = logger ?? NullLogger<FileQueueDriver>.Instance;
        Directory.CreateDirectory(_basePath);
    }

    private string Dir(string queue, string sub)
    {
        var dir = Path.Combine(_basePath, QueueFolder(queue), sub);
        Directory.CreateDirectory(dir);
        return dir;
    }

    // Write to a ".tmp" sibling (ignored by the "*.json" scans) and rename, so a reader can never observe a
    // half-written message.
    private async Task WriteAtomicAsync(string path, string content, CancellationToken cancellationToken)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await System.IO.File.WriteAllTextAsync(tmp, content, cancellationToken);
            await RetryTransientAsync(() => System.IO.File.Move(tmp, path, overwrite: true), cancellationToken);
        }
        catch
        {
            try { System.IO.File.Delete(tmp); } catch { /* best effort: do not leave a stray .tmp behind */ }
            throw;
        }
    }

    private async Task ReplaceAtomicAsync(string path, string content, CancellationToken cancellationToken)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await System.IO.File.WriteAllTextAsync(tmp, content, cancellationToken);
            await RetryTransientAsync(() => System.IO.File.Replace(tmp, path, null), cancellationToken);
        }
        catch
        {
            try { System.IO.File.Delete(tmp); } catch { /* best effort: do not leave a stray .tmp behind */ }
            throw;
        }
    }

    // Windows reports a file that another worker currently has open (or is deleting) as a sharing violation
    // (IOException) or, for overwrite/delete, as UnauthorizedAccessException. Both are transient contention between
    // workers sharing the folder, so replace/delete retries briefly with a growing back-off instead of failing the job.
    private const int TransientRetries = 8;

    private async Task RetryTransientAsync(Action action, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { action(); return; }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < TransientRetries)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(5 * (attempt + 1)), _timeProvider, cancellationToken);
            }
        }
    }

    private Task DeleteWithRetryAsync(string file, CancellationToken cancellationToken)
        => RetryTransientAsync(() => System.IO.File.Delete(file), cancellationToken);

    // The folder of a queue is its name, unchanged, or the call fails: stripping characters would let "a/b" and "ab" share
    // a folder, and ".." would still point above the base path.
    private static string QueueFolder(string queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        if (IsPortableQueueName(queue)) return queue;
        throw new ArgumentException(
            $"Queue name '{queue}' is not valid for the file driver. Use ASCII letters, digits, '_' and '-', and '.' only between two other characters, and not a Windows device name such as con, nul, aux, com1 or lpt1.",
            nameof(queue));
    }

    private static bool IsPortableQueueName(string name)
    {
        if (name.Length == 0 || name[0] == '.' || name[^1] == '.') return false;
        var previousWasDot = false;
        foreach (var c in name)
        {
            var isDot = c == '.';
            if (isDot && previousWasDot) return false;
            if (!isDot && !char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-') return false;
            previousWasDot = isDot;
        }
        return !IsWindowsDeviceName(name);
    }

    // Windows treats these as devices and not as folders, in any letter case and also when an extension follows ("nul.high" is "nul"), so a queue with such a
    // name would work on Linux and macOS and fail or misbehave on Windows. The rule is the same on every host, so that what works in development works in
    // production. Microsoft lists COM1-COM9 and LPT1-LPT9; COM0 and LPT0 are rejected as well because some Windows versions reserve them. The superscript
    // digits that Windows also reserves are not ASCII and are already outside the grammar.
    private static bool IsWindowsDeviceName(string name)
    {
        var dot = name.IndexOf('.');
        var stem = dot < 0 ? name.AsSpan() : name.AsSpan(0, dot);
        if (stem.Length == 3)
            return stem.Equals("con", StringComparison.OrdinalIgnoreCase) || stem.Equals("prn", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("aux", StringComparison.OrdinalIgnoreCase) || stem.Equals("nul", StringComparison.OrdinalIgnoreCase);
        return stem.Length == 4 && char.IsAsciiDigit(stem[3])
            && (stem[..3].Equals("com", StringComparison.OrdinalIgnoreCase) || stem[..3].Equals("lpt", StringComparison.OrdinalIgnoreCase));
    }

    // Sort key packs priority (descending) and availability time (ascending) into the filename so a
    // plain alphabetical directory listing already gives us the correct pop order.
    private static string SortKey(QueuedMessage m) => $"{9 - Math.Clamp(m.Priority, 0, 9)}_{m.AvailableAt.UtcTicks:D20}";

    private static string PendingFileName(QueuedMessage m) => $"{SortKey(m)}_{m.Id}.json";

    /// <inheritdoc />
    public async Task PushAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await WithGateAsync(message.Queue, async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = _timeProvider.GetUtcNow();
            if (message.CreatedAt == default) message.CreatedAt = now;
            if (message.AvailableAt == default) message.AvailableAt = now;

            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(Dir(message.Queue, "pending"), PendingFileName(message));
            await WriteAtomicAsync(path, QueueEnvelopeJson.Serialize(message), cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <summary>Lists quarantined file names for an operator without exposing their contents.</summary>
    /// <param name="queue">The queue whose quarantine folder to list.</param>
    /// <param name="cancellationToken">A token that cancels the listing or its quarantine maintenance lock wait.</param>
    /// <returns>Quarantine file names in ordinal order; expired files are removed before the list is returned.</returns>
    /// <remarks>
    /// This file-driver-specific operation exists for recovering corrupt on-disk records. It returns names only;
    /// quarantined contents are never read as queue jobs. Retention cleanup is lazy and runs during quarantine
    /// operations and this listing, not on a background timer.
    /// </remarks>
    public Task<IReadOnlyList<string>> ListQuarantinedAsync(string queue, CancellationToken cancellationToken = default)
        => TraceQuarantineOperationAsync(
            "list",
            () => WithGateAsync(queue, async () =>
                await WithQuarantineLockAsync(queue, async () =>
                {
                    var directory = QuarantineDir(queue);
                    if (!Directory.Exists(directory)) return (IReadOnlyList<string>)Array.Empty<string>();

                    await PruneExpiredQuarantineAsync(directory, cancellationToken);
                    return Directory.EnumerateFiles(directory, "*.quarantine")
                        .Select(Path.GetFileName)
                        .Where(name => name is not null)
                        .Cast<string>()
                        .OrderBy(name => name, StringComparer.Ordinal)
                        .ToArray();
                }, cancellationToken), cancellationToken),
            _ => "success");

    /// <summary>Moves a valid quarantined envelope back to its original pending file atomically.</summary>
    /// <param name="queue">The queue to return the record to.</param>
    /// <param name="quarantinedFileName">A file name returned by <see cref="ListQuarantinedAsync"/>.</param>
    /// <param name="cancellationToken">A token that cancels the operation or its quarantine maintenance lock wait.</param>
    /// <returns><see langword="true"/> when the file was requeued; <see langword="false"/> if it is missing or expired.</returns>
    /// <exception cref="ArgumentException"><paramref name="quarantinedFileName"/> is not a quarantine file name.</exception>
    /// <exception cref="InvalidDataException">The file does not contain a valid envelope for this queue.</exception>
    public Task<bool> RequeueQuarantinedAsync(
        string queue,
        string quarantinedFileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(quarantinedFileName);
        if (!string.Equals(Path.GetFileName(quarantinedFileName), quarantinedFileName, StringComparison.Ordinal) ||
            !TryParseQuarantineFileName(quarantinedFileName, out var originalFileName, out _))
            throw new ArgumentException("The value must be a quarantine file name returned by this driver.", nameof(quarantinedFileName));

        return TraceQuarantineOperationAsync(
            "requeue",
            () => WithGateAsync(queue, async () =>
                await WithQuarantineLockAsync(queue, async () =>
                {
                    var directory = QuarantineDir(queue);
                    if (!Directory.Exists(directory)) return false;
                    await PruneExpiredQuarantineAsync(directory, cancellationToken);
                    var quarantinedPath = Path.Combine(directory, quarantinedFileName);
                    if (!System.IO.File.Exists(quarantinedPath)) return false;

                    QueuedMessage? message;
                    try
                    {
                        var json = await System.IO.File.ReadAllTextAsync(quarantinedPath, cancellationToken);
                        message = QueueEnvelopeJson.Deserialize(json);
                    }
                    catch (JsonException ex)
                    {
                        throw new InvalidDataException("The quarantined file does not contain a valid queue envelope.", ex);
                    }

                    if (GetInvalidEnvelopeReason(message, queue, originalFileName) is not null)
                        throw new InvalidDataException("The quarantined file does not contain a valid queue envelope for this queue.");

                    message!.ReservedAt = null;
                    message.ReservationId = null;
                    var pendingPath = Path.Combine(Dir(queue, "pending"), PendingFileName(message));
                    await WriteAtomicAsync(quarantinedPath, QueueEnvelopeJson.Serialize(message), cancellationToken);
                    System.IO.File.Move(quarantinedPath, pendingPath);
                    return true;
                }, cancellationToken), cancellationToken),
            requeued => requeued ? "success" : "not_found");
    }

    /// <summary>Deletes quarantined files for an operator and returns the number removed.</summary>
    /// <param name="queue">The queue whose quarantine folder to purge.</param>
    /// <param name="cancellationToken">A token that cancels the operation or its quarantine maintenance lock wait.</param>
    /// <returns>The number of quarantined files deleted.</returns>
    public Task<int> PurgeQuarantineAsync(string queue, CancellationToken cancellationToken = default)
        => TraceQuarantineOperationAsync(
            "purge",
            () => WithGateAsync(queue, async () =>
                await WithQuarantineLockAsync(queue, async () =>
                {
                    var directory = QuarantineDir(queue);
                    if (!Directory.Exists(directory)) return 0;

                    var purged = 0;
                    foreach (var file in Directory.EnumerateFiles(directory, "*.quarantine"))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await DeleteWithRetryAsync(file, cancellationToken);
                        purged++;
                    }

                    return purged;
                }, cancellationToken), cancellationToken),
            _ => "success");

    private static string QuarantineFileName(string originalFileName, long utcTicks, long collision)
        => $"{originalFileName}.{utcTicks:D20}.{collision:D4}.quarantine";

    private static bool TryParseQuarantineFileName(
        string fileName,
        out string originalFileName,
        out DateTimeOffset quarantinedAt)
    {
        originalFileName = string.Empty;
        quarantinedAt = default;
        const string extension = ".quarantine";
        if (fileName.Length <= extension.Length + 2 || !fileName.EndsWith(extension, StringComparison.Ordinal)) return false;

        var collisionSeparator = fileName.LastIndexOf('.', fileName.Length - extension.Length - 1);
        if (collisionSeparator <= 0) return false;
        var ticksSeparator = fileName.LastIndexOf('.', collisionSeparator - 1);
        if (ticksSeparator <= 0) return false;

        var ticksText = fileName.AsSpan(ticksSeparator + 1, collisionSeparator - ticksSeparator - 1);
        var collisionText = fileName.AsSpan(collisionSeparator + 1, fileName.Length - extension.Length - collisionSeparator - 1);
        if (!long.TryParse(ticksText, NumberStyles.None, CultureInfo.InvariantCulture, out var utcTicks) ||
            !long.TryParse(collisionText, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return false;

        try { quarantinedAt = new DateTimeOffset(utcTicks, TimeSpan.Zero); }
        catch (ArgumentOutOfRangeException) { return false; }

        originalFileName = fileName[..ticksSeparator];
        return string.Equals(Path.GetFileName(originalFileName), originalFileName, StringComparison.Ordinal)
            && originalFileName.EndsWith(".json", StringComparison.Ordinal);
    }

    private static string? GetInvalidEnvelopeReason(QueuedMessage? message, string queue, string fileName)
    {
        if (message is null) return "null-envelope";
        if (string.IsNullOrWhiteSpace(message.Id) || string.IsNullOrWhiteSpace(message.JobType) || message.Payload is null)
            return "invalid-envelope";
        if (!string.Equals(message.Queue, queue, StringComparison.Ordinal))
            return "queue-mismatch";
        if (!string.Equals(Path.GetFileName(fileName), PendingFileName(message), StringComparison.Ordinal))
            return "filename-mismatch";
        return null;
    }

    private string QuarantineDir(string queue)
        => Path.Combine(_basePath, QueueFolder(queue), "quarantine");

    private async Task<T> TraceQuarantineOperationAsync<T>(
        string operation,
        Func<Task<T>> action,
        Func<T, string> result)
    {
        using var activity = FileQueueTelemetry.ActivitySource.StartActivity("queue.file.quarantine");
        activity?.SetTag("operation", operation);
        var outcome = "error";
        try
        {
            var value = await action();
            outcome = result(value);
            return value;
        }
        catch
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            throw;
        }
        finally
        {
            activity?.SetTag("result", outcome);
            FileQueueTelemetry.Operations.Add(
                1,
                new KeyValuePair<string, object?>("operation", operation),
                new KeyValuePair<string, object?>("result", outcome));
        }
    }

    private async Task<T> WithQuarantineLockAsync<T>(
        string queue,
        Func<Task<T>> action,
        CancellationToken cancellationToken)
    {
        var queueDirectory = Path.Combine(_basePath, QueueFolder(queue));
        Directory.CreateDirectory(queueDirectory);
        var lockPath = Path.Combine(queueDirectory, ".quarantine.lock");
        await using var lockFile = await AcquireQuarantineLockAsync(lockPath, cancellationToken);
        return await action();
    }

    private async Task<FileStream> AcquireQuarantineLockAsync(string lockPath, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.Asynchronous);
            }
            catch (IOException) when (attempt < QuarantineLockRetries)
            {
                await Task.Delay(QuarantineLockRetryDelay, _timeProvider, cancellationToken);
            }
            catch (IOException ex)
            {
                throw new IOException("Could not acquire the file queue quarantine maintenance lock.", ex);
            }
        }
    }

    private async Task<bool> QuarantineFileAsync(
        string queue,
        string sourcePath,
        string reason,
        CancellationToken cancellationToken)
        => await TraceQuarantineOperationAsync(
            "quarantine",
            () => WithQuarantineLockAsync(queue, async () =>
            {
                var directory = QuarantineDir(queue);
                Directory.CreateDirectory(directory);
                await PruneExpiredQuarantineAsync(directory, cancellationToken);
                if (!System.IO.File.Exists(sourcePath)) return false;

                var originalFileName = Path.GetFileName(sourcePath);
                var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
                string destination;
                for (long collision = 0; ; collision++)
                {
                    var destinationName = QuarantineFileName(originalFileName, nowTicks, collision);
                    destination = Path.Combine(directory, destinationName);
                    if (System.IO.File.Exists(destination)) continue;

                    try
                    {
                        System.IO.File.Move(sourcePath, destination);
                        break;
                    }
                    catch (IOException) when (System.IO.File.Exists(destination)) { }
                    catch (IOException) when (!System.IO.File.Exists(sourcePath)) { return false; }
                }

                _logger.LogWarning(
                    "Naravel.Queue.File: A corrupt queue record was moved to quarantine. Reason {Reason}.",
                    reason);
                await EnforceQuarantineSizeLimitAsync(directory, destination, cancellationToken);
                return true;
            }, cancellationToken),
            moved => moved ? "moved" : "not_found");

    private async Task PruneExpiredQuarantineAsync(string directory, CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var file in Directory.EnumerateFiles(directory, "*.quarantine"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryParseQuarantineFileName(Path.GetFileName(file), out _, out var quarantinedAt) ||
                now - quarantinedAt >= _quarantineRetention)
                await DeleteWithRetryAsync(file, cancellationToken);
        }
    }

    private async Task EnforceQuarantineSizeLimitAsync(
        string directory,
        string protectedFile,
        CancellationToken cancellationToken)
    {
        var entries = Directory.EnumerateFiles(directory, "*.quarantine")
            .Select(file =>
            {
                var name = Path.GetFileName(file);
                var date = TryParseQuarantineFileName(name, out _, out var quarantinedAt)
                    ? quarantinedAt
                    : DateTimeOffset.MinValue;
                return (File: file, Length: new FileInfo(file).Length, QuarantinedAt: date);
            })
            .OrderBy(entry => entry.QuarantinedAt)
            .ThenBy(entry => entry.File, StringComparer.Ordinal)
            .ToArray();

        long totalBytes = 0;
        foreach (var entry in entries)
            totalBytes = entry.Length > long.MaxValue - totalBytes ? long.MaxValue : totalBytes + entry.Length;

        foreach (var entry in entries)
        {
            if (totalBytes <= _quarantineMaxBytes) break;
            // Preserve the record that triggered this pass even when it alone exceeds the configured cap.
            if (string.Equals(entry.File, protectedFile, StringComparison.OrdinalIgnoreCase)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            await DeleteWithRetryAsync(entry.File, cancellationToken);
            totalBytes -= entry.Length;
        }
    }

    // Workers inside one process serialize their reserve/reclaim/settle steps per queue folder. Windows reports file moves,
    // deletes and timestamp reads that overlap with another worker's as sharing violations, access-denied or a missing
    // file (GetLastWriteTimeUtc then returns year 1601, which looks like an expired reservation), and CI showed that this
    // delivered messages more than once. The lock makes the in-process case exact; the file moves below still arbitrate
    // between separate processes.
    private sealed class QueueGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int References;
    }

    private static readonly object QueueGateRegistry = new();
    private static readonly Dictionary<string, QueueGate> QueueGates = new(StringComparer.OrdinalIgnoreCase);

    private QueueGate EnterGate(string queue)
    {
        var key = Path.GetFullPath(Path.Combine(_basePath, QueueFolder(queue)));
        lock (QueueGateRegistry)
        {
            if (!QueueGates.TryGetValue(key, out var gate))
            {
                gate = new QueueGate();
                QueueGates.Add(key, gate);
            }
            gate.References++;
            return gate;
        }
    }

    private void LeaveGate(QueueGate gate, bool releaseSemaphore)
    {
        if (releaseSemaphore) gate.Semaphore.Release();
        lock (QueueGateRegistry)
        {
            gate.References--;
            if (gate.References == 0)
            {
                foreach (var entry in QueueGates)
                {
                    if (ReferenceEquals(entry.Value, gate))
                    {
                        QueueGates.Remove(entry.Key);
                        break;
                    }
                }
            }
        }
    }

    internal static int GateCountForTests(string pathPrefix)
    {
        lock (QueueGateRegistry)
        {
            return QueueGates.Keys.Count(key => key.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase));
        }
    }

    private async Task<FileStream> AcquireQueueFileLockAsync(string queue, CancellationToken cancellationToken)
    {
        var queueRoot = Path.Combine(_basePath, QueueFolder(queue));
        Directory.CreateDirectory(queueRoot);
        var lockPath = Path.Combine(queueRoot, ".naravel-queue.lock");
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.Asynchronous);
            }
            catch (IOException) when (attempt < QueueLockRetries)
            {
                await Task.Delay(QueueLockRetryDelay, _timeProvider, cancellationToken);
            }
        }
    }

    private async Task<T> WithGateAsync<T>(string queue, Func<Task<T>> action, CancellationToken cancellationToken)
    {
        var gate = EnterGate(queue);
        var acquired = false;
        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken);
            acquired = true;
            await using var fileLock = await AcquireQueueFileLockAsync(queue, cancellationToken);
            return await action();
        }
        finally { LeaveGate(gate, acquired); }
    }

    /// <inheritdoc />
    public Task<QueuedMessage?> PopAsync(string queue, CancellationToken cancellationToken = default)
        => WithGateAsync(queue, () => PopCoreAsync(queue, cancellationToken), cancellationToken);

    private async Task<QueuedMessage?> PopCoreAsync(string queue, CancellationToken cancellationToken)
    {
        var pendingDir = Dir(queue, "pending");
        var reservedDir = Dir(queue, "reserved");
        var now = _timeProvider.GetUtcNow();

        await ReclaimStaleReservationsAsync(queue, pendingDir, reservedDir, now, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(pendingDir, "*.json").OrderBy(f => f, StringComparer.Ordinal); }
        catch (DirectoryNotFoundException) { return null; }

        foreach (var file in files)
        {
            QueuedMessage? message;
            string? invalidReason = null;
            try
            {
                var json = await System.IO.File.ReadAllTextAsync(file, cancellationToken);
                try { message = QueueEnvelopeJson.Deserialize(json); }
                catch (JsonException) { message = null; invalidReason = "invalid-json"; }
            }
            catch (IOException) { continue; }        // file vanished / being written - try the next one
            catch (UnauthorizedAccessException) { continue; } // Windows: file held by another worker mid-move/delete

            invalidReason ??= GetInvalidEnvelopeReason(message, queue, file);
            if (invalidReason is not null)
            {
                await QuarantineFileAsync(queue, file, invalidReason, cancellationToken);
                continue;
            }

            if (message!.AvailableAt > now) continue; // not due yet - files are sorted, but priorities can interleave availability times

            var dest = Path.Combine(reservedDir, Path.GetFileName(file));
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Rename keeps the old last-write time, so refresh it first: the reservation age used by
                // ReclaimStaleReservations must start NOW, or a message that waited a long time in pending could be
                // "reclaimed" by another worker the instant it is reserved.
                System.IO.File.SetLastWriteTimeUtc(file, now.UtcDateTime);
                System.IO.File.Move(file, dest);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue; // another worker grabbed it first (Windows may report that as access denied)
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                message.ReservedAt = now;
                message.ReservationId = Guid.NewGuid().ToString("N");
                await WriteAtomicAsync(dest, QueueEnvelopeJson.Serialize(message), cancellationToken);
            }
            catch (Exception)
            {
                try
                {
                    if (System.IO.File.Exists(dest) && !System.IO.File.Exists(file))
                        System.IO.File.Move(dest, file);
                }
                catch (Exception rollbackEx)
                {
                    throw new IOException("The file queue reservation write failed and the pending file could not be restored.", rollbackEx);
                }
                throw;
            }
            return message;
        }

        return null;
    }

    // A reserved file whose stored ReservedAt plus the visibility timeout is at or before the injected clock
    // belongs to a worker that most likely crashed: move it back to pending so it is retried instead of being stuck forever.
    private async Task ReclaimStaleReservationsAsync(
        string queue,
        string pendingDir,
        string reservedDir,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        foreach (var file in Directory.EnumerateFiles(reservedDir, "*.json"))
        {
            FileStream stream;
            try
            {
                stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete, 4096, FileOptions.Asynchronous);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            QueuedMessage? message = null;
            string? invalidReason = null;
            await using (stream)
            {
                using (var reader = new StreamReader(stream, leaveOpen: true))
                {
                    var json = await reader.ReadToEndAsync(cancellationToken);
                    try { message = QueueEnvelopeJson.Deserialize(json); }
                    catch (JsonException) { invalidReason = "invalid-json"; }
                }

                invalidReason ??= GetInvalidEnvelopeReason(message, queue, file);
                if (invalidReason is null
                    && (message!.ReservedAt is not { } reservedAt
                        || reservedAt + _visibilityTimeout > now))
                {
                    continue;
                }
                if (invalidReason is null)
                {
                    message!.Attempts++;
                    message.ReservedAt = null;
                    message.ReservationId = null;
                    await ReplaceAtomicAsync(file, QueueEnvelopeJson.Serialize(message), cancellationToken);
                }
            }

            if (invalidReason is not null)
            {
                await QuarantineFileAsync(queue, file, invalidReason, cancellationToken);
                continue;
            }

            try { System.IO.File.Move(file, Path.Combine(pendingDir, Path.GetFileName(file))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* another worker reclaimed or finished it - fine */ }
        }
    }

    /// <inheritdoc />
    public Task AckAsync(QueuedMessage message, CancellationToken cancellationToken = default)
        => TryAckAsync(message, cancellationToken);

    /// <inheritdoc />
    public Task<bool> TryAckAsync(QueuedMessage message, CancellationToken cancellationToken = default)
        => WithGateAsync(message.Queue, () => AckCoreAsync(message, cancellationToken), cancellationToken);

    private async Task<bool> AckCoreAsync(QueuedMessage message, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(message.ReservationId)) return false;
        var file = await FindOwnedReservedFileAsync(message, cancellationToken);
        if (file is null) return false;
        await DeleteWithRetryAsync(file, cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public Task ReleaseAsync(QueuedMessage message, TimeSpan delay, CancellationToken cancellationToken = default)
        => _ = TryReleaseAsync(message, delay, cancellationToken);

    /// <inheritdoc />
    public Task<bool> TryReleaseAsync(QueuedMessage message, TimeSpan delay, CancellationToken cancellationToken = default)
        => WithGateAsync(message.Queue, () => ReleaseCoreAsync(message, delay, cancellationToken), cancellationToken);

    private async Task<bool> ReleaseCoreAsync(QueuedMessage message, TimeSpan delay, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(message.ReservationId)) return false;
        var reservedFile = await FindOwnedReservedFileAsync(message, cancellationToken);
        if (reservedFile is null) return false;

        message.ReservedAt = null;
        message.AvailableAt = _timeProvider.GetUtcNow() + delay;

        var newPath = Path.Combine(Dir(message.Queue, "pending"), PendingFileName(message));
        await WriteAtomicAsync(newPath, SerializeWithoutReservation(message), cancellationToken);
        if (reservedFile != null) await DeleteWithRetryAsync(reservedFile, cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public async Task FailAsync(QueuedMessage message, CancellationToken cancellationToken = default)
        => await TryFailAsync(message, cancellationToken);

    /// <inheritdoc />
    public Task<bool> TryFailAsync(QueuedMessage message, CancellationToken cancellationToken = default)
        => WithGateAsync(message.Queue, () => FailCoreAsync(message, cancellationToken), cancellationToken);

    private async Task<bool> FailCoreAsync(QueuedMessage message, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(message.ReservationId)) return false;
        var reservedFile = await FindOwnedReservedFileAsync(message, cancellationToken);
        if (reservedFile is null) return false; // expired or replaced reservation

        var failedPath = Path.Combine(Dir(message.Queue, "failed"), $"{message.Id}.json");
        await WriteAtomicAsync(failedPath, SerializeWithoutReservation(message), cancellationToken);
        if (reservedFile != null) await DeleteWithRetryAsync(reservedFile, cancellationToken);
        return true;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The folder is listed synchronously, and the operating system cannot interrupt a listing that has begun. A token that is already
    /// cancelled returns a cancelled task before any folder is made or read; a token cancelled during the listing is noticed after the
    /// file that is being read, so a very large folder stops early and no size is returned.
    /// </remarks>
    public Task<QueueSizes> GetSizesAsync(string queue, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<QueueSizes>(cancellationToken);

        try
        {
            var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
            long ready = 0;
            long delayed = 0;
            long reserved = 0;
            foreach (var file in Directory.EnumerateFiles(Dir(queue, "pending"), "*.json"))
            {
                if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<QueueSizes>(cancellationToken);

                var name = Path.GetFileNameWithoutExtension(file);
                var firstSeparator = name.IndexOf('_');
                var secondSeparator = firstSeparator < 0 ? -1 : name.IndexOf('_', firstSeparator + 1);
                if (firstSeparator < 1 || secondSeparator <= firstSeparator + 1 ||
                    !long.TryParse(name.AsSpan(firstSeparator + 1, secondSeparator - firstSeparator - 1),
                        NumberStyles.None, CultureInfo.InvariantCulture, out var availableTicks))
                    throw new InvalidDataException("A pending queue file has an invalid availability key.");

                if (availableTicks <= nowTicks) ready++;
                else delayed++;
            }

            foreach (var _ in Directory.EnumerateFiles(Dir(queue, "reserved"), "*.json"))
            {
                if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<QueueSizes>(cancellationToken);
                reserved++;
            }

            return Task.FromResult(new QueueSizes(ready, delayed, reserved));
        }
        catch (DirectoryNotFoundException) { return Task.FromResult(new QueueSizes(0, 0, 0)); }
    }

    /// <inheritdoc />
    public async Task<long> SizeAsync(string queue, CancellationToken cancellationToken = default)
    {
        var sizes = await GetSizesAsync(queue, cancellationToken);
        return sizes.Ready + sizes.Delayed;
    }

    private string? FindReservedFile(QueuedMessage message)
        => Directory.EnumerateFiles(Dir(message.Queue, "reserved"), $"*_{message.Id}.json").FirstOrDefault();

    // The stored envelope must not carry the old token, but the caller's object keeps it so a stale worker stays fenced.
    private static string SerializeWithoutReservation(QueuedMessage message)
    {
        var reservationId = message.ReservationId;
        message.ReservationId = null;
        try { return QueueEnvelopeJson.Serialize(message); }
        finally { message.ReservationId = reservationId; }
    }

    // The cross-process queue lock makes this token check and its following file operation one critical section.
    private async Task<string?> FindOwnedReservedFileAsync(QueuedMessage message, CancellationToken cancellationToken)
    {
        var file = FindReservedFile(message);
        if (file is null || string.IsNullOrEmpty(message.ReservationId)) return null;

        try
        {
            var json = await System.IO.File.ReadAllTextAsync(file, cancellationToken);
            var stored = QueueEnvelopeJson.Deserialize(json);
            return stored?.ReservedAt is { } reservedAt
                && reservedAt + _visibilityTimeout > _timeProvider.GetUtcNow()
                && string.Equals(stored.ReservationId, message.ReservationId, StringComparison.Ordinal)
                ? file
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; } // being reclaimed or replaced right now: not ours
        catch (JsonException) { return null; }
    }
}
