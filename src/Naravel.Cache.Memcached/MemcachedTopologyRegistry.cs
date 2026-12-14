using Aer.Memcached;
using Aer.Memcached.Client.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Naravel.Cache.Memcached;

internal sealed class MemcachedTopologyRegistry : IDisposable, IAsyncDisposable
{
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private bool _disposed;

    public MemcachedTopologyRegistry(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public string NormalizeTopology(MemcachedTopology topology)
    {
        ArgumentNullException.ThrowIfNull(topology);
        var servers = topology.Servers
            .Select(server => $"{server.Address.ToLowerInvariant()}:{server.Port}")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        return string.Join("|", servers) +
            "|auth=" + (topology.Username ?? string.Empty) +
            "|protocol=" + (topology.Protocol ?? "default");
    }

    public Entry GetOrCreate(MemcachedTopology topology)
    {
        var key = NormalizeTopology(topology);
        Entry entry;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(key, out entry!))
            {
                entry = CreateEntry(topology);
                _entries.Add(key, entry);
            }

            Interlocked.Increment(ref entry.ReferenceCount);
        }

        return entry;
    }

    private Entry CreateEntry(MemcachedTopology topology)
    {
        var values = new Dictionary<string, string?>
        {
            ["MemcachedConfiguration:Diagnostics:DisableDiagnostics"] = "true",
            ["MemcachedConfiguration:Diagnostics:EnableTracing"] = "false",
        };
        for (var index = 0; index < topology.Servers.Length; index++)
        {
            values[$"MemcachedConfiguration:Servers:{index}:IpAddress"] = topology.Servers[index].Address;
            values[$"MemcachedConfiguration:Servers:{index}:Port"] = topology.Servers[index].Port.ToString();
        }
        if (!string.IsNullOrWhiteSpace(topology.Username))
        {
            values["MemcachedConfiguration:MemcachedAuth:Username"] = topology.Username;
            values["MemcachedConfiguration:MemcachedAuth:Password"] = topology.Password;
        }
        if (!string.IsNullOrWhiteSpace(topology.Protocol))
        {
            values["MemcachedConfiguration:Protocol"] = topology.Protocol;
        }

        var host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddSingleton(_timeProvider);
                var packageRegistrationStart = services.Count;
                services.AddMemcached(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
                foreach (var registration in services.Skip(packageRegistrationStart)
                    .Where(descriptor => descriptor.ServiceType == typeof(IMemcachedClient)
                        || descriptor.ServiceType == typeof(IExpirationCalculator))
                    .ToArray())
                {
                    services.Remove(registration);
                }
                services.AddSingleton<IExpirationCalculator, MemcachedExpirationCalculator>();
                services.AddSingleton<IMemcachedClient, NaravelMemcachedClient>();
            })
            .Build();
        host.StartAsync().GetAwaiter().GetResult();
        var client = host.Services.GetRequiredService<IMemcachedClient>();
        return new Entry(key: topology.Key, host, client);
    }

    public async ValueTask DisposeAsync()
    {
        Entry[] entries;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            entries = _entries.Values.ToArray();
            _entries.Clear();
        }
        foreach (var entry in entries)
        {
            await entry.DisposeAsync().ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        Entry[] entries;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            entries = _entries.Values.ToArray();
            _entries.Clear();
        }
        foreach (var entry in entries)
        {
            entry.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    internal sealed class Entry(string key, IHost host, IMemcachedClient client) : IAsyncDisposable
    {
        private int _disposeCount;
        public string Key { get; } = key;
        public IMemcachedClient Client { get; } = client;
        public IExpirationCalculator ExpirationCalculator => host.Services.GetRequiredService<IExpirationCalculator>();
        public int ReferenceCount;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposeCount, 1) != 0) return;
            await host.StopAsync().ConfigureAwait(false);
            if (host is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                host.Dispose();
            }
        }
    }
}

internal sealed record MemcachedTopology(
    (string Address, int Port)[] Servers,
    string? Username,
    string? Password,
    string? Protocol)
{
    public string Key { get; init; } = string.Empty;
}
