namespace Naravel.Cache;

/// <summary>The lease was lost while the work it protected was running.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> the failure reported when a cache lock no longer protects a callback.</para>
/// <para><b>Why it exists:</b> callers must not mistake work completed after lease loss for exclusive work.</para>
/// <para><b>What was intentionally not ported:</b> lock names and owner tokens are not included in exception data.</para>
/// </remarks>
public sealed class CacheLockLostException : Exception
{
    /// <summary>Creates the exception without exposing lock identity.</summary>
    /// <param name="message">A non-sensitive description of the lease loss.</param>
    /// <param name="innerException">The renewal or cancellation failure, if any.</param>
    public CacheLockLostException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
