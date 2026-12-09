using Naravel.Cache;
using Naravel.Cache.Abstractions;
using Naravel.Cache.Diagnostics;

namespace Naravel.Cache.Memcached;

internal sealed class MemcachedLock : ICacheLock
{
    public bool IsShared => true;

    public FencingGuarantee FencingGuarantee => FencingGuarantee.None;

    public bool SupportsFencing => FencingGuarantee != FencingGuarantee.None;

    public Task<CacheLockLease?> AcquireAsync(
        string name,
        TimeSpan ttl,
        string? ownerToken = null,
        bool requireFencing = false,
        CancellationToken cancellationToken = default)
    {
        using var activity = CacheTelemetry.StartLockActivity("acquire");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (requireFencing)
                throw new NotSupportedException("Memcached locks do not support fencing.");

            throw Unsupported();
        }
        catch
        {
            RecordFailure(activity, "acquire");
            throw;
        }
    }

    public Task<bool> ReleaseAsync(string name, string ownerToken, CancellationToken cancellationToken = default)
    {
        using var activity = CacheTelemetry.StartLockActivity("release");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Unsupported();
        }
        catch
        {
            RecordFailure(activity, "release");
            throw;
        }
    }

    public Task<bool> RenewAsync(string name, string ownerToken, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        using var activity = CacheTelemetry.StartLockActivity("renew");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Unsupported();
        }
        catch
        {
            RecordFailure(activity, "renew");
            throw;
        }
    }

    private static NotSupportedException Unsupported() =>
        new("Memcached locks are unavailable because this provider cannot safely compare and delete lock owners.");

    private static void RecordFailure(System.Diagnostics.Activity? activity, string operation)
    {
        activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
        activity?.SetTag("naravel.cache.outcome", "failure");
        CacheTelemetry.RecordLockOperation(operation, "failure");
    }
}
