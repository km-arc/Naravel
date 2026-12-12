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

    /// <summary>
    /// Tries to acquire a dispatch-time claim and returns the generation-specific token needed to release it,
    /// or <see langword="null"/> when the claim is unavailable.
    /// </summary>
    /// <remarks>The default keeps compatibility with gates whose acquisition identity is also their release token.</remarks>
    /// <param name="key">The unique-job key.</param>
    /// <param name="ownerToken">The stable acquisition identity persisted with the queued message.</param>
    /// <param name="ttl">The maximum lifetime of the dispatch-time claim.</param>
    /// <param name="cancellationToken">Cancels the acquisition.</param>
    /// <returns>The generation-specific release token, or <see langword="null"/> when another owner holds the key.</returns>
    async Task<string?> TryAcquireForDispatchAsync(
        string key,
        string ownerToken,
        TimeSpan ttl,
        CancellationToken cancellationToken)
        => await TryAcquireAsync(key, ownerToken, ttl, renewWhileHeld: false, cancellationToken).ConfigureAwait(false)
            ? ownerToken
            : null;

    /// <summary>
    /// Releases <paramref name="key"/> only if <paramref name="ownerToken"/> still identifies its current owner;
    /// for a dispatch-time claim, pass the token returned by <see cref="TryAcquireForDispatchAsync"/>.
    /// </summary>
    Task ReleaseAsync(string key, string ownerToken, CancellationToken cancellationToken);

    /// <summary>
    /// Releases the key only when the owner still holds it and reports whether the release took effect.
    /// Custom gates that do not implement this optional confirmation fail explicitly.
    /// </summary>
    Task<bool> TryReleaseAsync(string key, string ownerToken, CancellationToken cancellationToken)
        => Task.FromException<bool>(new NotSupportedException(
            "This unique-job gate does not report whether an owner-checked release succeeded."));
}
