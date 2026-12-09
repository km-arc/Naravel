namespace Naravel.Queue.Dispatch;

/// <summary>
/// Storage seam for <see cref="Naravel.Queue.Jobs.IUniqueJob"/>. <c>Naravel.Queue</c> does not reference Cache, so the
/// lock itself lives in the optional <c>Naravel.Queue.Coordination</c> package (PDR-012b).
/// </summary>
public interface IUniqueJobGate
{
    /// <summary>
    /// Tries to claim <paramref name="key"/> with the opaque <paramref name="ownerToken"/>.
    /// <paramref name="renewWhileHeld"/> keeps the lease renewed while a worker is processing or retrying the message;
    /// dispatch-time claims stop renewing and therefore retain their configured expiry window.
    /// </summary>
    Task<bool> TryAcquireAsync(string key, string ownerToken, TimeSpan ttl, bool renewWhileHeld, CancellationToken cancellationToken);

    /// <summary>Releases <paramref name="key"/> only if <paramref name="ownerToken"/> still holds it; a stale owner is a no-op.</summary>
    Task ReleaseAsync(string key, string ownerToken, CancellationToken cancellationToken);

    /// <summary>
    /// Releases the key only when the owner still holds it and reports whether the release took effect.
    /// Custom gates that do not implement this optional confirmation fail explicitly.
    /// </summary>
    Task<bool> TryReleaseAsync(string key, string ownerToken, CancellationToken cancellationToken)
        => Task.FromException<bool>(new NotSupportedException(
            "This unique-job gate does not report whether an owner-checked release succeeded."));
}
