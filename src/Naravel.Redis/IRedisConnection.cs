using StackExchange.Redis;

namespace Naravel.Redis;

/// <summary>A named Redis connection that asynchronously provides the real StackExchange.Redis multiplexer.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> <c>Illuminate\Redis\Connections\Connection</c>, returned by <c>Redis::connection('cache')</c>.</para>
/// <para><b>Why it exists:</b> the manager hands out the real <see cref="IConnectionMultiplexer"/> and never wraps commands, so every client capability stays available (PDR-010).</para>
/// <para><b>Ownership:</b> the manager owns the multiplexer and disposes it when the manager is disposed. Callers must <b>not</b> dispose the returned multiplexer.</para>
/// <para><b>Not ported on purpose:</b> Laravel's command forwarding (<c>Redis::get()</c>).</para>
/// </remarks>
public interface IRedisConnection : IAsyncDisposable
{
    /// <summary>The connection name from configuration, or a generated <c>implicit-...</c> name for a connection made from a connection string.</summary>
    string Name { get; }

    /// <summary>Gets the shared multiplexer, opening it asynchronously on first use. Never dispose the returned multiplexer.</summary>
    /// <param name="ct">Cancels this caller's wait; it does not cancel a connection attempt shared by other callers.</param>
    /// <returns>The shared multiplexer.</returns>
    ValueTask<IConnectionMultiplexer> GetMultiplexerAsync(CancellationToken ct = default);
}
