namespace Naravel.Cache.Abstractions;

/// <summary>Describes how long a lock provider can guarantee that fencing tokens increase.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> the fencing-token capability of <c>Cache::lock()</c>.</para>
/// <para><b>Why it exists:</b> callers need to distinguish process-local monotonicity from counters that survive only while backend state persists.</para>
/// <para><b>What was intentionally not ported:</b> no provider is described as strongly monotonic across backend failover.</para>
/// </remarks>
public enum FencingGuarantee
{
    /// <summary>The provider cannot guarantee monotonic fencing tokens.</summary>
    None,

    /// <summary>Tokens increase while the current process and its counter state remain alive.</summary>
    MonotonicWithinProcess,

    /// <summary>Tokens increase while the backend counter state persists; backend rollback or failover may regress them.</summary>
    MonotonicWhileCounterPersists
}
