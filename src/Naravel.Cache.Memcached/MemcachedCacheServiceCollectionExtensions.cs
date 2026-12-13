using Aer.Memcached;
using Aer.Memcached.Client.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Naravel.Cache.Abstractions;
using Naravel.Foundation;

namespace Naravel.Cache.Memcached;

/// <summary>Registration of the Memcached cache-store provider and its explicitly unsupported lock capability.</summary>
public static class MemcachedCacheServiceCollectionExtensions
{
    /// <summary>
    /// Registers configured Memcached stores over one shared server pool.
    /// All Memcached stores must declare the same server list; restart the host to change that list.
    /// </summary>
    /// <remarks>This provider registers Naravel's <see cref="ICacheStore"/> and a lock driver that throws <see cref="NotSupportedException"/> because safe owner-checked release is unavailable; it does not register <c>IDistributedCache</c>.</remarks>
    public static IServiceCollection AddNaravelMemcachedCache(this IServiceCollection services, IConfiguration configuration, string sectionName = "Cache")
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        var memcachedStores = configuration.GetSection($"{sectionName}:Stores").GetChildren()
            .Where(store => string.Equals(store["Driver"], "memcached", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (memcachedStores.Length == 0) return services;

        var serverGroups = memcachedStores
            .Select(store => (Store: store.Key, Servers: ReadServers(store)
                .Distinct()
                .OrderBy(server => server.Address, StringComparer.Ordinal)
                .ThenBy(server => server.Port)
                .ToArray(),
                Username: store["Username"],
                Password: store["Password"],
                Protocol: store["Protocol"]))
            .ToArray();

        foreach (var group in serverGroups)
        {
            if (group.Servers.Length == 0)
            {
                throw new InvalidOperationException($"Memcached store '{group.Store}' must configure at least one server.");
            }
        }

        var primary = serverGroups[0];
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        var clientConfiguration = new Dictionary<string, string?>
        {
            ["MemcachedConfiguration:Diagnostics:DisableDiagnostics"] = "true",
            ["MemcachedConfiguration:Diagnostics:EnableTracing"] = "false",
        };
        for (var index = 0; index < primary.Servers.Length; index++)
        {
            clientConfiguration[$"MemcachedConfiguration:Servers:{index}:IpAddress"] = primary.Servers[index].Address;
            clientConfiguration[$"MemcachedConfiguration:Servers:{index}:Port"] = primary.Servers[index].Port.ToString();
        }
        if (!string.IsNullOrWhiteSpace(primary.Username))
        {
            clientConfiguration["MemcachedConfiguration:MemcachedAuth:Username"] = primary.Username;
            clientConfiguration["MemcachedConfiguration:MemcachedAuth:Password"] = primary.Password;
        }
        if (!string.IsNullOrWhiteSpace(primary.Protocol))
        {
            clientConfiguration["MemcachedConfiguration:Protocol"] = primary.Protocol;
        }

        var packageRegistrationStart = services.Count;
        services.AddMemcached(new ConfigurationBuilder().AddInMemoryCollection(clientConfiguration).Build());
        foreach (var registration in services.Skip(packageRegistrationStart)
            .Where(descriptor => descriptor.ServiceType == typeof(IMemcachedClient)
                || descriptor.ServiceType == typeof(IExpirationCalculator))
            .ToArray())
        {
            services.Remove(registration);
        }
        services.AddSingleton<IExpirationCalculator, MemcachedExpirationCalculator>();
        services.AddSingleton<IMemcachedClient, NaravelMemcachedClient>();

        services.TryAddSingleton<MemcachedTopologyRegistry>();

        foreach (var store in memcachedStores)
        {
            var storeSection = store;
            services.AddNaravelDriver<ICacheLock>(store.Key, _ => new MemcachedLock());
            services.AddNaravelDriver<ICacheStore>(store.Key, provider =>
            {
                var group = serverGroups.Single(candidate => candidate.Store == storeSection.Key);
                var topology = new MemcachedTopology(group.Servers, group.Username, group.Password, group.Protocol);
                if (TopologyFingerprint(topology) == TopologyFingerprint(new MemcachedTopology(
                        primary.Servers,
                        primary.Username,
                        primary.Password,
                        primary.Protocol)))
                {
                    return new MemcachedCacheStore(
                        storeSection.Key,
                        provider.GetRequiredService<IMemcachedClient>(),
                        storeSection["Prefix"] ?? storeSection.Key);
                }
                var entry = provider.GetRequiredService<MemcachedTopologyRegistry>().GetOrCreate(topology);
                return new MemcachedCacheStore(
                    storeSection.Key,
                    entry.Client,
                    storeSection["Prefix"] ?? storeSection.Key);
            });
        }

        var distinctTopologies = serverGroups
            .Select(group => new MemcachedTopology(group.Servers, group.Username, group.Password, group.Protocol))
            .GroupBy(topology => TopologyFingerprint(topology), StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        if (distinctTopologies.Length == 1)
        {
            var topology = distinctTopologies[0];
            services.TryAddSingleton<IMemcachedClient>(provider =>
                provider.GetRequiredService<MemcachedTopologyRegistry>().GetOrCreate(topology).Client);
        }

        return services;
    }

    private static string TopologyFingerprint(MemcachedTopology topology) =>
        string.Join("|",
            topology.Servers
                .Select(server => $"{server.Address.ToLowerInvariant()}:{server.Port}")
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal))
        + "|auth=" + (topology.Username ?? string.Empty)
        + "|protocol=" + (topology.Protocol ?? "default");

    private static IEnumerable<(string Address, int Port)> ReadServers(IConfigurationSection store)
    {
        var children = store.GetSection("Servers").GetChildren().ToArray();
        if (children.Length > 0)
        {
            foreach (var server in children)
            {
                var serverAddress = string.IsNullOrWhiteSpace(server["Address"])
                    ? "127.0.0.1"
                    : server["Address"]!.Trim().ToLowerInvariant();
                var port = ParsePort(server["Port"], store.Key);
                yield return (serverAddress, port);
            }

            yield break;
        }

        var endpoint = store["Servers"];
        if (string.IsNullOrWhiteSpace(endpoint)) yield break;
        var separator = endpoint.LastIndexOf(':');
        if (separator <= 0)
        {
            throw new InvalidOperationException($"Memcached server '{endpoint}' must use the host:port format.");
        }

        var address = endpoint[..separator].Trim().ToLowerInvariant();
        var endpointPort = endpoint[(separator + 1)..];
        if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(endpointPort))
        {
            throw new InvalidOperationException($"Memcached server '{endpoint}' must use the host:port format.");
        }

        yield return (address, ParsePort(endpointPort, store.Key));
    }

    private static int ParsePort(string? value, string storeName)
    {
        if (string.IsNullOrWhiteSpace(value)) return 11211;
        if (!int.TryParse(value, out var port) || port is < 1 or > 65535)
        {
            throw new InvalidOperationException($"Memcached store '{storeName}' has an invalid server port '{value}'.");
        }

        return port;
    }
}
