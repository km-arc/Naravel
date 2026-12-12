using Naravel.Cache;

namespace Naravel.Cache.Abstractions;

/// <summary>A renewable, token-owned lock provided by a named cache backend.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> the lock contract behind <c>Cache::lock()</c>.</para>
/// <para><b>Why it exists:</b> it atomically binds an owner to a lease and, when supported, a fencing token.</para>
/// <para><b>What was intentionally not ported:</b> force release; lock ownership must not be bypassed by ordinary callers.</para>
/// </remarks>
public interface ICacheLock
{
    /// <summary>Attempts to acquire a renewing lease, or returns null when another owner holds the lock.</summary>
    /// <param name="name">The lock name.</param>
    /// <param name="ttl">The backend lease duration. The returned lease renews at approximately one third of this duration.</param>
    /// <param name="ownerToken">An optional stable acquisition identity used for idempotent reacquisition. A null value generates a random identity.</param>
    /// <param name="requireFencing">When true, acquisition fails if the provider cannot issue fencing tokens.</param>
    /// <param name="cancellationToken">Cancels acquisition; it does not cancel the returned lease.</param>
    /// <returns>The held lease, or null when a different owner already holds it.</returns>
    /// <exception cref="NotSupportedException">Fencing was required but is not supported.</exception>
    Task<CacheLockLease?> AcquireAsync(
        string name,
        TimeSpan ttl,
        string? ownerToken = null,
        bool requireFencing = false,
        CancellationToken cancellationToken = default);

    /// <summary>Releases a lock only when <paramref name="ownerToken"/> is the generation-specific token returned by its lease.</summary>
    Task<bool> ReleaseAsync(string name, string ownerToken, CancellationToken cancellationToken = default);

    /// <summary>Renews a lock only when <paramref name="ownerToken"/> is the generation-specific token returned by its lease.</summary>
    Task<bool> RenewAsync(string name, string ownerToken, TimeSpan ttl, CancellationToken cancellationToken = default);

    /// <summary>The strongest fencing guarantee this provider can make.</summary>
    FencingGuarantee FencingGuarantee =>
        SupportsFencing
            ? global::Naravel.Cache.Abstractions.FencingGuarantee.MonotonicWithinProcess
            : global::Naravel.Cache.Abstractions.FencingGuarantee.None;

    /// <summary>Compatibility capability indicating whether this provider issues fencing tokens.</summary>
    bool SupportsFencing { get; }

    /// <summary>
    /// Whether the lock is visible to every process that uses the same backend or only to this process (the memory driver).
    /// Code that must hold across several instances, such as <c>OnOneServer</c> in <c>Naravel.Scheduling</c>, refuses a driver that is not shared. The default is <c>true</c>.
    /// </summary>
    bool IsShared => true;
}
