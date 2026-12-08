using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Naravel.Queue.Batching;
using Naravel.Queue.Drivers;
using Naravel.Queue.Serialization;
using StackExchange.Redis;

namespace Naravel.Queue.Redis;

/// <summary>Redis-backed persistent batch state and typed callback registrations.</summary>
/// <remarks><b>Laravel equivalent:</b> queue batch repository. It exists for cross-process state and stores callback aliases rather than delegates or CLR type names.</remarks>
public sealed class RedisBatchRepository : IPrunableBatchRepository
{
    private readonly Func<CancellationToken, Task<IConnectionMultiplexer>> _getMultiplexer;
    private readonly RedisKey _prefix;
    private readonly RedisKey _index;
    private readonly BatchCallbackRegistry _callbacks;

    /// <summary>Initializes a new instance of the <see cref="RedisBatchRepository"/> class that stores batch state under keys starting with <paramref name="keyPrefix"/>.</summary>
    public RedisBatchRepository(IConnectionMultiplexer multiplexer, BatchCallbackRegistry callbacks, string keyPrefix = "netqueue:batches")
    {
        ArgumentNullException.ThrowIfNull(multiplexer);
        _getMultiplexer = _ => Task.FromResult(multiplexer);
        _prefix = keyPrefix;
        _index = $"{keyPrefix}:index";
        _callbacks = callbacks;
    }

    internal RedisBatchRepository(
        Func<CancellationToken, Task<IConnectionMultiplexer>> getMultiplexer,
        BatchCallbackRegistry callbacks,
        string keyPrefix)
    {
        ArgumentNullException.ThrowIfNull(getMultiplexer);
        _getMultiplexer = getMultiplexer;
        _prefix = keyPrefix;
        _index = $"{keyPrefix}:index";
        _callbacks = callbacks;
    }

    private async Task<IDatabase> GetDatabaseAsync(CancellationToken cancellationToken) =>
        (await _getMultiplexer(cancellationToken).ConfigureAwait(false)).GetDatabase();

    private RedisKey BatchKey(string id) => $"{_prefix}:{id}";

    private const string RegisterScript = """
        redis.call('HSET', KEYS[1],
            'TotalJobs', ARGV[2],
            'CompletedJobs', '0',
            'FailedJobs', '0',
            'CancelledJobs', '0',
            'AllowFailures', ARGV[3],
            'IsCancelled', '0',
            'ThenCallbacks', ARGV[4],
            'CatchCallbacks', ARGV[5],
            'FinallyCallbacks', ARGV[6],
            'ThenCallbacksCompleted', '0',
            'CatchCallbacksCompleted', '0',
            'FinallyCallbacksCompleted', '0')
        redis.call('SADD', KEYS[2], ARGV[1])
        return 1
        """;

    private const string RegisterDispatchScript = """
        local fields = {
            'TotalJobs', ARGV[2],
            'CompletedJobs', '0',
            'FailedJobs', '0',
            'CancelledJobs', '0',
            'AllowFailures', ARGV[3],
            'IsCancelled', '0',
            'ThenCallbacks', ARGV[4],
            'CatchCallbacks', ARGV[5],
            'FinallyCallbacks', ARGV[6],
            'ThenCallbacksCompleted', '0',
            'CatchCallbacksCompleted', '0',
            'FinallyCallbacksCompleted', '0',
            'DispatchStatus', 'Dispatching',
            'DispatchStartedAt', ARGV[7]
        }
        for i = 8, #ARGV, 2 do
            table.insert(fields, ARGV[i])
            table.insert(fields, ARGV[i + 1])
        end
        redis.call('HSET', KEYS[1], unpack(fields))
        redis.call('SADD', KEYS[2], ARGV[1])
        return 1
        """;

    private const string AdvanceFenceScript = """
        if redis.call('EXISTS', KEYS[1]) == 0 then return -1 end
        local current = tonumber(redis.call('HGET', KEYS[1], 'FenceToken') or '-1')
        local requested = tonumber(ARGV[1])
        if current > requested then return 0 end
        redis.call('HSET', KEYS[1], 'FenceToken', ARGV[1])
        return 1
        """;

    private const string MarkMemberDispatchedScript = """
        if redis.call('EXISTS', KEYS[1]) == 0 then return 0 end
        if ARGV[2] ~= '' and tonumber(redis.call('HGET', KEYS[1], 'FenceToken') or '-1') ~= tonumber(ARGV[2]) then return -1 end
        local field = 'Member:' .. ARGV[1] .. ':Status'
        if redis.call('HGET', KEYS[1], field) ~= '0' then return 0 end
        redis.call('HSET', KEYS[1], field, '1')
        return 1
        """;

    private const string MarkBatchDispatchedScript = """
        if redis.call('EXISTS', KEYS[1]) == 0 then return 0 end
        if ARGV[1] ~= '' and tonumber(redis.call('HGET', KEYS[1], 'FenceToken') or '-1') ~= tonumber(ARGV[1]) then return -1 end
        local total = tonumber(redis.call('HGET', KEYS[1], 'TotalJobs') or '0')
        for i = 0, total - 1 do
            if redis.call('HGET', KEYS[1], 'Member:' .. i .. ':Status') == '0' then return 0 end
        end
        redis.call('HSET', KEYS[1], 'DispatchStatus', 'Dispatched')
        return 1
        """;

    private const string SettleMemberScript = """
        if redis.call('EXISTS', KEYS[1]) == 0 then return 0 end
        local field = 'Member:' .. ARGV[1] .. ':Status'
        local current = redis.call('HGET', KEYS[1], field)
        if not current or current == '2' or current == '3' or current == '4' then return 0 end
        redis.call('HSET', KEYS[1], field, ARGV[2])
        redis.call('HINCRBY', KEYS[1], ARGV[3], 1)
        if ARGV[2] == '3' and redis.call('HGET', KEYS[1], 'AllowFailures') ~= '1' then
            redis.call('HSET', KEYS[1], 'IsCancelled', '1')
        end
        return 1
        """;

    // KEYS[1] = the batch hash. Returns 1 when it deleted the hash, 0 when the batch must stay, 2 when there is no hash at all (an index member whose
    // hash is gone). A batch is deleted only when every job is counted and every callback group that applies to it has run: the finally group, and
    // the catch group when a job failed, or else the then group (skipped for a cancelled batch). That is the rule of InvokeTerminalCallbacksAsync.
    private const string PruneScript = """
        if redis.call('EXISTS', KEYS[1]) == 0 then return 2 end
        local v = redis.call('HMGET', KEYS[1], 'TotalJobs', 'CompletedJobs', 'FailedJobs', 'CancelledJobs', 'IsCancelled',
            'ThenCallbacksCompleted', 'CatchCallbacksCompleted', 'FinallyCallbacksCompleted')
        local total = tonumber(v[1])
        if not total then return 0 end
        local failed = tonumber(v[3]) or 0
        if (tonumber(v[2]) or 0) + failed + (tonumber(v[4]) or 0) < total then return 0 end
        if v[8] ~= '1' then return 0 end
        if failed > 0 then
            if v[7] ~= '1' then return 0 end
        elseif v[5] ~= '1' and v[6] ~= '1' then
            return 0
        end
        redis.call('DEL', KEYS[1])
        return 1
        """;

    private const string IncrementScript = """
        local total = tonumber(redis.call('HGET', KEYS[1], 'TotalJobs'))
        if not total then return 0 end
        local finished = tonumber(redis.call('HGET', KEYS[1], 'CompletedJobs'))
            + tonumber(redis.call('HGET', KEYS[1], 'FailedJobs'))
            + tonumber(redis.call('HGET', KEYS[1], 'CancelledJobs'))
        if finished >= total then return 0 end
        redis.call('HINCRBY', KEYS[1], ARGV[1], 1)
        if ARGV[1] == 'FailedJobs' and redis.call('HGET', KEYS[1], 'AllowFailures') ~= '1' then
            redis.call('HSET', KEYS[1], 'IsCancelled', '1')
        end
        return 1
        """;

    /// <inheritdoc />
    public async Task RegisterAsync(QueueBatch batch, BatchOptions options, CancellationToken cancellationToken)
    {
        EnsurePersistable(options);
        cancellationToken.ThrowIfCancellationRequested();
        var database = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        batch.AllowFailures = options.AllowFailures;
        await database.ScriptEvaluateAsync(
            RegisterScript,
            [BatchKey(batch.Id), _index],
            [
                batch.Id,
                batch.TotalJobs,
                options.AllowFailures ? "1" : "0",
                QueueEnvelopeJson.SerializeCallbacks(options.ThenCallbacks),
                QueueEnvelopeJson.SerializeCallbacks(options.CatchCallbacks),
                QueueEnvelopeJson.SerializeCallbacks(options.FinallyCallbacks)
            ]);
    }

    /// <inheritdoc />
    public async Task RegisterDispatchAsync(
        QueueBatch batch,
        BatchOptions options,
        IReadOnlyList<QueuedMessage> messages,
        DateTimeOffset dispatchStartedAt,
        CancellationToken cancellationToken)
    {
        EnsurePersistable(options);
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count != batch.TotalJobs)
            throw new ArgumentException("The persisted batch member count must equal TotalJobs.", nameof(messages));
        cancellationToken.ThrowIfCancellationRequested();

        var args = new List<RedisValue>
        {
            batch.Id,
            batch.TotalJobs,
            options.AllowFailures ? "1" : "0",
            QueueEnvelopeJson.SerializeCallbacks(options.ThenCallbacks),
            QueueEnvelopeJson.SerializeCallbacks(options.CatchCallbacks),
            QueueEnvelopeJson.SerializeCallbacks(options.FinallyCallbacks),
            dispatchStartedAt.UtcDateTime.Ticks.ToString(CultureInfo.InvariantCulture)
        };
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var members = new List<BatchDispatchMember>(messages.Count);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (!string.Equals(message.BatchId, batch.Id, StringComparison.Ordinal))
                throw new ArgumentException("Every persisted batch message must carry the batch id.", nameof(messages));
            if (!ids.Add(message.Id))
                throw new ArgumentException("Batch member ids must be unique.", nameof(messages));

            var prefix = $"Member:{index}:";
            args.Add(prefix + "Envelope");
            args.Add(QueueEnvelopeJson.Serialize(message));
            args.Add(prefix + "JobId");
            args.Add(message.Id);
            args.Add(prefix + "Status");
            args.Add("0");
            args.Add(prefix + "DispatchStartedAt");
            args.Add(dispatchStartedAt.UtcDateTime.Ticks.ToString(CultureInfo.InvariantCulture));
            members.Add(new BatchDispatchMember(index, message.Id, BatchDispatchStatus.Dispatching));
        }

        var database = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        await database.ScriptEvaluateAsync(RegisterDispatchScript, [BatchKey(batch.Id), _index], args.ToArray());
        batch.AllowFailures = options.AllowFailures;
        batch.DispatchStartedAt = dispatchStartedAt;
        batch.DispatchStatus = BatchDispatchStatus.Dispatching;
        batch.DispatchMembers = members;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetDispatchingBatchIdsAsync(
        DateTimeOffset dispatchStartedBefore,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var database = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        var batchIds = await database.SetMembersAsync(_index).ConfigureAwait(false);
        var cutoff = dispatchStartedBefore.UtcDateTime.Ticks;
        var candidates = new List<string>();
        foreach (var value in batchIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = (string)value!;
            var fields = await database.HashGetAsync(BatchKey(id), ["DispatchStatus", "DispatchStartedAt"]).ConfigureAwait(false);
            if (fields.Length != 2 || fields[0] != "Dispatching" || !long.TryParse((string?)fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var startedAt))
                continue;
            if (startedAt <= cutoff) candidates.Add(id);
        }
        return candidates;
    }

    /// <inheritdoc />
    public async Task ReconcileAsync(
        string batchId,
        long? fencingToken,
        Func<QueuedMessage, CancellationToken, Task<bool>> publishMemberAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publishMemberAsync);
        cancellationToken.ThrowIfCancellationRequested();
        var database = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        if (fencingToken.HasValue)
        {
            var fenceResult = (int)await database.ScriptEvaluateAsync(
                AdvanceFenceScript, [BatchKey(batchId)], [fencingToken.Value.ToString(CultureInfo.InvariantCulture)]);
            if (fenceResult == -1) return;
            if (fenceResult == 0)
                throw new OperationCanceledException("The batch dispatch fencing token is stale.", cancellationToken);
        }

        var fields = await database.HashGetAllAsync(BatchKey(batchId)).ConfigureAwait(false);
        var values = fields.ToDictionary(entry => (string)entry.Name!, entry => entry.Value, StringComparer.Ordinal);
        if (!values.TryGetValue("TotalJobs", out var totalValue)) return;
        var total = int.Parse((string)totalValue!, CultureInfo.InvariantCulture);
        for (var index = 0; index < total; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var prefix = $"Member:{index}:";
            if (!values.TryGetValue(prefix + "Status", out var statusValue) || statusValue != "0")
                continue;
            if (!values.TryGetValue(prefix + "Envelope", out var envelopeValue))
                throw await CreatePartialExceptionAsync(batchId, cancellationToken).ConfigureAwait(false);

            QueuedMessage? message;
            try { message = QueueEnvelopeJson.Deserialize((string)envelopeValue!); }
            catch (Exception) { throw await CreatePartialExceptionAsync(batchId, CancellationToken.None).ConfigureAwait(false); }
            if (message is null)
                throw await CreatePartialExceptionAsync(batchId, cancellationToken).ConfigureAwait(false);

            bool published;
            try { published = await publishMemberAsync(message, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { throw await CreatePartialExceptionAsync(batchId, CancellationToken.None).ConfigureAwait(false); }
            if (!published)
                throw await CreatePartialExceptionAsync(batchId, cancellationToken).ConfigureAwait(false);

            var result = (int)await database.ScriptEvaluateAsync(
                MarkMemberDispatchedScript,
                [BatchKey(batchId)],
                [
                    index.ToString(CultureInfo.InvariantCulture),
                    fencingToken?.ToString(CultureInfo.InvariantCulture) ?? string.Empty
                ]).ConfigureAwait(false);
            if (result == -1)
                throw new OperationCanceledException("The batch dispatch lease was fenced by a newer owner.", cancellationToken);
        }

        var marked = (int)await database.ScriptEvaluateAsync(
            MarkBatchDispatchedScript,
            [BatchKey(batchId)],
            [fencingToken?.ToString(CultureInfo.InvariantCulture) ?? string.Empty]).ConfigureAwait(false);
        if (marked == -1)
            throw new OperationCanceledException("The batch dispatch lease was fenced by a newer owner.", cancellationToken);
    }

    /// <inheritdoc />
    public async Task<QueueBatch?> GetAsync(string batchId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var database = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        var entries = await database.HashGetAllAsync(BatchKey(batchId));
        if (entries.Length == 0) return null;
        var values = entries.ToDictionary(entry => (string)entry.Name!, entry => entry.Value);
        var members = new List<BatchDispatchMember>();
        var total = ReadInt(values, "TotalJobs");
        for (var index = 0; index < total; index++)
        {
            var prefix = $"Member:{index}:";
            if (!values.TryGetValue(prefix + "Status", out var statusValue)
                || !values.TryGetValue(prefix + "JobId", out var jobIdValue))
                continue;
            members.Add(new BatchDispatchMember(
                index,
                (string)jobIdValue!,
                (BatchDispatchStatus)ReadIntValue(statusValue)));
        }

        return new QueueBatch
        {
            Id = batchId,
            TotalJobs = total,
            CompletedJobs = ReadInt(values, "CompletedJobs"),
            FailedJobs = ReadInt(values, "FailedJobs"),
            CancelledJobs = ReadInt(values, "CancelledJobs"),
            AllowFailures = ReadBool(values, "AllowFailures"),
            IsCancelled = ReadBool(values, "IsCancelled"),
            DispatchStatus = members.Any(member => member.Status == BatchDispatchStatus.Dispatching)
                ? BatchDispatchStatus.Dispatching
                : BatchDispatchStatus.Dispatched,
            DispatchStartedAt = values.TryGetValue("DispatchStartedAt", out var startedAt)
                && long.TryParse((string?)startedAt, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)
                    ? new DateTimeOffset(ticks, TimeSpan.Zero)
                    : default,
            DispatchMembers = members
        };
    }

    /// <inheritdoc />
    public async Task<bool> IsCancelledAsync(string batchId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var database = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        var value = await database.HashGetAsync(BatchKey(batchId), "IsCancelled");
        return value == "1";
    }

    /// <inheritdoc />
    public async Task CancelAsync(string batchId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var database = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        await database.HashSetAsync(BatchKey(batchId), "IsCancelled", "1");
    }

    /// <inheritdoc />
    public Task MarkJobCompletedAsync(string batchId, CancellationToken cancellationToken)
        => IncrementAsync(batchId, "CompletedJobs", cancellationToken);

    /// <inheritdoc />
    public Task MarkJobCompletedAsync(string batchId, string jobId, CancellationToken cancellationToken)
        => SettleMemberAsync(batchId, jobId, BatchDispatchStatus.Completed, cancellationToken);

    /// <inheritdoc />
    public Task MarkJobFailedAsync(string batchId, Exception exception, CancellationToken cancellationToken)
        => IncrementAsync(batchId, "FailedJobs", cancellationToken);

    /// <inheritdoc />
    public Task MarkJobFailedAsync(string batchId, string jobId, Exception exception, CancellationToken cancellationToken)
        => SettleMemberAsync(batchId, jobId, BatchDispatchStatus.Failed, cancellationToken);

    /// <inheritdoc />
    public Task MarkJobCancelledAsync(string batchId, CancellationToken cancellationToken)
        => IncrementAsync(batchId, "CancelledJobs", cancellationToken);

    /// <inheritdoc />
    public Task MarkJobCancelledAsync(string batchId, string jobId, CancellationToken cancellationToken)
        => SettleMemberAsync(batchId, jobId, BatchDispatchStatus.Cancelled, cancellationToken);

    /// <inheritdoc />
    public async Task ResumePendingCallbacksAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var database = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        var batchIds = await database.SetMembersAsync(_index);
        foreach (var batchId in batchIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entries = await database.HashGetAllAsync(BatchKey((string)batchId!));
            if (entries.Length == 0) continue;
            var values = entries.ToDictionary(entry => (string)entry.Name!, entry => entry.Value);
            var finished = ReadInt(values, "CompletedJobs") + ReadInt(values, "FailedJobs") + ReadInt(values, "CancelledJobs") >= ReadInt(values, "TotalJobs");
            if (finished) await InvokeTerminalCallbacksAsync((string)batchId!, values, cancellationToken);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads the index once, as <see cref="ResumePendingCallbacksAsync"/> does, and for each batch runs one Lua script that checks the batch and deletes its hash in the same step,
    /// then removes the index entry; an index entry whose hash is already gone is removed too and is not counted. The token is checked before each batch and not between its
    /// two commands, so a cancellation cannot leave a batch half removed; if the process stops between them, the next call removes the leftover index entry.
    /// </remarks>
    public async Task<int> PruneFinishedAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var database = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        var batchIds = await database.SetMembersAsync(_index);
        var deleted = 0;
        foreach (var batchId in batchIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = (int)await database.ScriptEvaluateAsync(PruneScript, [BatchKey((string)batchId!)]);
            if (result == 0) continue;
            await database.SetRemoveAsync(_index, batchId);
            if (result == 1) deleted++;
        }

        return deleted;
    }

    private async Task IncrementAsync(string batchId, string field, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var database = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        var result = await database.ScriptEvaluateAsync(IncrementScript, [BatchKey(batchId)], [field]);
        if ((int)result != 1) return;
        var entries = await database.HashGetAllAsync(BatchKey(batchId));
        if (entries.Length == 0) return;
        var values = entries.ToDictionary(entry => (string)entry.Name!, entry => entry.Value);
        var finished = ReadInt(values, "CompletedJobs") + ReadInt(values, "FailedJobs") + ReadInt(values, "CancelledJobs") >= ReadInt(values, "TotalJobs");
        if (finished) await InvokeTerminalCallbacksAsync(batchId, values, cancellationToken);
    }

    private async Task SettleMemberAsync(
        string batchId,
        string jobId,
        BatchDispatchStatus status,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var database = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        var entries = await database.HashGetAllAsync(BatchKey(batchId)).ConfigureAwait(false);
        var jobEntry = entries.FirstOrDefault(entry => entry.Value == jobId
            && ((string)entry.Name!).StartsWith("Member:", StringComparison.Ordinal)
            && ((string)entry.Name!).EndsWith(":JobId", StringComparison.Ordinal));
        if (jobEntry.Name.IsNull) return;
        var name = (string)jobEntry.Name!;
        var memberIndex = name.Substring("Member:".Length, name.Length - "Member:".Length - ":JobId".Length);
        var statusCode = ((int)status).ToString(CultureInfo.InvariantCulture);
        var countField = status switch
        {
            BatchDispatchStatus.Completed => "CompletedJobs",
            BatchDispatchStatus.Failed => "FailedJobs",
            BatchDispatchStatus.Cancelled => "CancelledJobs",
            _ => throw new ArgumentOutOfRangeException(nameof(status))
        };
        var updated = (int)await database.ScriptEvaluateAsync(
            SettleMemberScript,
            [BatchKey(batchId)],
            [memberIndex, statusCode, countField]).ConfigureAwait(false);
        if (updated != 1) return;

        entries = await database.HashGetAllAsync(BatchKey(batchId)).ConfigureAwait(false);
        var values = entries.ToDictionary(entry => (string)entry.Name!, entry => entry.Value);
        var finished = ReadInt(values, "CompletedJobs") + ReadInt(values, "FailedJobs") + ReadInt(values, "CancelledJobs")
            >= ReadInt(values, "TotalJobs");
        if (finished) await InvokeTerminalCallbacksAsync(batchId, values, cancellationToken);
    }

    private async Task<PartialBatchDispatchException> CreatePartialExceptionAsync(string batchId, CancellationToken cancellationToken)
    {
        var batch = await GetAsync(batchId, cancellationToken).ConfigureAwait(false);
        return new PartialBatchDispatchException(batchId, batch?.DispatchMembers ?? Array.Empty<BatchDispatchMember>());
    }

    private async Task InvokeTerminalCallbacksAsync(string id, Dictionary<string, RedisValue> values, CancellationToken cancellationToken)
    {
        var batch = new QueueBatch
        {
            Id = id,
            TotalJobs = ReadInt(values, "TotalJobs"),
            CompletedJobs = ReadInt(values, "CompletedJobs"),
            FailedJobs = ReadInt(values, "FailedJobs"),
            CancelledJobs = ReadInt(values, "CancelledJobs"),
            AllowFailures = ReadBool(values, "AllowFailures"),
            IsCancelled = ReadBool(values, "IsCancelled")
        };

        if (batch.FailedJobs == 0 && !batch.IsCancelled && !ReadBool(values, "ThenCallbacksCompleted"))
        {
            await InvokeGroupAsync(id, values, "ThenCallbacks", "ThenCallbacksCompleted", batch, cancellationToken);
            values["ThenCallbacksCompleted"] = "1";
        }
        if (batch.FailedJobs > 0 && !ReadBool(values, "CatchCallbacksCompleted"))
        {
            await InvokeGroupAsync(id, values, "CatchCallbacks", "CatchCallbacksCompleted", batch, cancellationToken);
            values["CatchCallbacksCompleted"] = "1";
        }
        if (!ReadBool(values, "FinallyCallbacksCompleted"))
            await InvokeGroupAsync(id, values, "FinallyCallbacks", "FinallyCallbacksCompleted", batch, cancellationToken);
    }

    private async Task InvokeGroupAsync(
        string id,
        Dictionary<string, RedisValue> values,
        string callbacksField,
        string completedField,
        QueueBatch batch,
        CancellationToken cancellationToken)
    {
        var callbacks = QueueEnvelopeJson.DeserializeCallbacks((string)values[callbacksField]!);
        await _callbacks.InvokeAsync(callbacks, batch, cancellationToken);
        var database = await GetDatabaseAsync(cancellationToken).ConfigureAwait(false);
        await database.HashSetAsync(BatchKey(id), completedField, "1");
    }

    private static int ReadInt(IReadOnlyDictionary<string, RedisValue> values, string field)
        => ReadIntValue(values[field]);

    private static int ReadIntValue(RedisValue value)
        => int.Parse((string)value!, CultureInfo.InvariantCulture);

    private static bool ReadBool(IReadOnlyDictionary<string, RedisValue> values, string field)
        => values.TryGetValue(field, out var value) && value == "1";

    private static void EnsurePersistable(BatchOptions options)
    {
        if (options.OnCompleted is not null || options.OnJobFailed is not null)
            throw new InvalidOperationException("Persistent batch repositories require alias-registered Then, Catch, and Finally callbacks; delegates are not persisted.");
    }
}

/// <summary>Dependency injection registration for the Redis batch repository.</summary>
public static class RedisBatchRepositoryServiceCollectionExtensions
{
    /// <summary>Uses the selected Redis queue connection for persistent batch state.</summary>
    public static IServiceCollection AddRedisBatchRepository(
        this IServiceCollection services,
        string? connectionName = null,
        string keyPrefix = "netqueue:batches")
    {
        services.Replace(ServiceDescriptor.Singleton<IBatchRepository>(sp =>
        {
            var driver = sp.GetRequiredService<QueueManager>().Connection(connectionName) as RedisQueueDriver
                ?? throw new InvalidOperationException("The selected queue connection does not use the Redis driver.");
            return new RedisBatchRepository(driver.GetMultiplexerAsync, sp.GetRequiredService<BatchCallbackRegistry>(), keyPrefix);
        }));
        return services;
    }
}