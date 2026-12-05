using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Naravel.Foundation;
using StackExchange.Redis;

namespace Naravel.Redis;

/// <summary>Resolves named Redis connections and owns their multiplexers.</summary>
/// <remarks>
/// <para><b>Laravel equivalent:</b> <c>Illuminate\Redis\RedisManager</c> (<c>connection($name)</c>, <c>extend()</c>).</para>
/// <para><b>Why it exists:</b> Cache and Queue each opened their own multiplexers to the same server and one never closed. One asynchronously initialized multiplexer per name,
/// disposed with the manager, removes the duplicate pools and the leak (PDR-010). Runtime <c>Extend</c> and configuration reload come from the base class.</para>
/// <para><b>Ownership:</b> consumers asynchronously borrow the multiplexer and never dispose it.</para>
/// <para><b>Secrets:</b> connection strings and passwords are never logged, named or put in exception messages by Naravel; an implicit connection is named by a hash.</para>
/// <para><b>Not ported on purpose:</b> command forwarding through the manager.</para>
/// </remarks>
public sealed class RedisManager : Manager<IRedisConnection, RedisOptions>
{
    internal const string ImplicitPrefix = "implicit-";

    private readonly IDriverRegistry<IRedisConnection> _registry;
    private readonly IOptionsMonitor<RedisOptions> _options;
    private readonly object _implicitGate = new();
    private readonly object _configuredGate = new();
    private readonly byte[] _implicitKey = RandomNumberGenerator.GetBytes(32);
    private readonly Dictionary<string, string> _implicitNames = new(StringComparer.Ordinal);

    /// <summary>Creates the manager. Normally resolved from DI after <c>AddNaravelRedis</c>.</summary>
    /// <param name="provider">Service provider handed to connection factories.</param>
    /// <param name="registry">The connection registry.</param>
    /// <param name="options">Live Redis options.</param>
    public RedisManager(IServiceProvider provider, IDriverRegistry<IRedisConnection> registry, IOptionsMonitor<RedisOptions> options)
        : base(provider, registry, options)
    {
        _registry = registry;
        _options = options;
    }

    /// <summary>Gets a lazy connection handle by name, or the default one when <paramref name="name"/> is <see langword="null"/>. This does not open a network connection.</summary>
    /// <param name="name">The connection name, or <see langword="null"/> for the default.</param>
    public IRedisConnection Connection(string? name = null)
    {
        EnsureConfiguredConnectionRegistered(name ?? DefaultDriverName);
        return Driver(name);
    }

    /// <summary>
    /// Gets a lazy connection handle for a StackExchange.Redis connection string, sharing one multiplexer among every caller that passes the same string
    /// (identified by a keyed hash; parsed connection options are retained for retry, not the raw string instance). This is how the old <c>ConnectionString</c> keys of Cache and Queue
    /// stop opening several connections to one server.
    /// </summary>
    /// <param name="connectionString">The StackExchange.Redis connection string.</param>
    public IRedisConnection FromConnectionString(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var utf8 = Encoding.UTF8.GetBytes(connectionString);
        var identityKey = Convert.ToHexStringLower(HMACSHA256.HashData(_implicitKey, utf8));
        string? name;
        lock (_implicitGate)
        {
            if (!_implicitNames.TryGetValue(identityKey, out name))
            {
                var options = ConfigurationOptions.Parse(connectionString);
                var baseName = ImplicitPrefix + Convert.ToHexStringLower(SHA256.HashData(utf8));
                var candidate = baseName;
                var suffix = 0;
                while (_registry.IsRegistered(candidate))
                {
                    candidate = $"{baseName}-{++suffix}";
                }

                name = candidate;
                _implicitNames.Add(identityKey, name);
                _registry.Register(name, provider => Open(provider, name, options));
            }
        }

        return Driver(name);
    }

    internal async Task<IConnectionMultiplexer> GetMultiplexerAsync(string? name = null, CancellationToken cancellationToken = default)
    {
        EnsureConfiguredConnectionRegistered(name ?? DefaultDriverName);
        var connection = await DriverAsync(name, cancellationToken).ConfigureAwait(false);
        return await connection.GetMultiplexerAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task WarmUpAsync(CancellationToken cancellationToken)
    {
        foreach (var name in _options.CurrentValue.Stores.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await GetMultiplexerAsync(name, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static IRedisConnection OpenConfigured(IServiceProvider provider, string name) =>
        new RedisConnection(name, async () =>
        {
            var options = provider.GetRequiredService<IOptionsMonitor<RedisOptions>>().CurrentValue;
            if (!options.Stores.TryGetValue(name, out var store) || string.IsNullOrWhiteSpace(store["ConnectionString"]))
            {
                throw new InvalidOperationException($"Redis connection '{name}' requires ConnectionString.");
            }

            var configuration = ConfigurationOptions.Parse(store["ConnectionString"]!);
            return await provider.GetRequiredService<Func<ConfigurationOptions, Task<IConnectionMultiplexer>>>()(configuration)
                .ConfigureAwait(false);
        });

    private void EnsureConfiguredConnectionRegistered(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || _registry.IsRegistered(name))
        {
            return;
        }

        lock (_configuredGate)
        {
            if (!_registry.IsRegistered(name) && _options.CurrentValue.Stores.ContainsKey(name))
            {
                _registry.Register(name, provider => OpenConfigured(provider, name));
            }
        }
    }

    private static IRedisConnection Open(IServiceProvider provider, string name, ConfigurationOptions options) =>
        new RedisConnection(name, () => provider.GetRequiredService<Func<ConfigurationOptions, Task<IConnectionMultiplexer>>>()(options));
}
