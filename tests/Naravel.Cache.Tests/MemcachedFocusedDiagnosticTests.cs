using System.Collections;
using System.Reflection;
using Enyim.Caching;
using Enyim.Caching.Configuration;
using Enyim.Caching.Memcached;
using Enyim.Caching.Memcached.Results;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Naravel.Cache;
using Naravel.Cache.Memcached;
using Naravel.Testing;
using Xunit.Abstractions;

namespace Naravel.Cache.Tests;

public sealed class MemcachedFocusedDiagnosticTests(ITestOutputHelper output)
{
    [ServiceFact("NARAVEL_TEST_MEMCACHED")]
    public async Task Minimal_real_server_set_then_get()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Default"] = "memcached",
            ["Cache:AppPrefix"] = "naravel-diagnostic:" + Guid.NewGuid().ToString("N"),
            ["Cache:Stores:memcached:Driver"] = "memcached",
            ["Cache:Stores:memcached:Servers"] = Environment.GetEnvironmentVariable("NARAVEL_TEST_MEMCACHED"),
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNaravelCache(configuration).AddNaravelMemcachedCache(configuration);
        services.RemoveAll<IMemcachedClient>();
        services.AddSingleton<ProbeMemcachedClient>(provider =>
            new ProbeMemcachedClient(provider.GetRequiredService<IMemcachedClientConfiguration>()));
        services.AddSingleton<IMemcachedClient>(provider => provider.GetRequiredService<ProbeMemcachedClient>());
        await using var provider = services.BuildServiceProvider();

        var client = provider.GetRequiredService<ProbeMemcachedClient>();
        var clientConfiguration = provider.GetRequiredService<IMemcachedClientConfiguration>();
        var configuredServers = string.Join(",", clientConfiguration.Servers);
        var optionServers = string.Join(",", provider.GetRequiredService<IOptions<MemcachedClientOptions>>().Value.Servers
            .Select(server => $"{server.Address}:{server.Port}"));
        output.WriteLine($"clientServerCount={clientConfiguration.Servers.Count}; clientServers={configuredServers}");
        output.WriteLine($"optionServerCount={provider.GetRequiredService<IOptions<MemcachedClientOptions>>().Value.Servers.Count}; optionServers={optionServers}");
        DumpClientGraph(client);

        try
        {
            var store = provider.GetRequiredService<CacheManager>().Store("memcached");
            var value = Guid.NewGuid().ToString("N");
            var key = "set-get:" + Guid.NewGuid().ToString("N");
            await store.SetAsync(key, value, TimeSpan.FromMinutes(1));
            output.WriteLine($"storeResult={Describe(client.LastStoreResult)}");
            var managerKeyRead = await client.GetAsync("memcached:" + key);
            output.WriteLine($"managerKeyReadFound={managerKeyRead is not null}; type={managerKeyRead?.GetType().FullName ?? "(null)"}");

            var directKey = "direct-set-get:" + Guid.NewGuid().ToString("N");
            var directStoreSucceeded = await client.StoreAsync(StoreMode.Set, directKey, value, TimeSpan.FromMinutes(1));
            output.WriteLine($"directStoreResult={Describe(client.LastStoreResult)}");
            var directRead = await client.GetAsync(directKey);
            output.WriteLine($"directStoreSucceeded={directStoreSucceeded}; directReadFound={directRead is not null}; type={directRead?.GetType().FullName ?? "(null)"}");

            (await store.TryGetAsync<string>(key)).Should().Be((true, value));
        }
        catch (Exception exception)
        {
            output.WriteLine(exception.ToString());
            throw;
        }
    }

    private void DumpClientGraph(object root)
    {
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        Dump(root, 0, visited);
    }

    private void Dump(object? value, int depth, HashSet<object> visited)
    {
        if (value is null)
        {
            output.WriteLine($"depth={depth} null");
            return;
        }

        var type = value.GetType();
        output.WriteLine($"depth={depth} type={type.FullName}");
        if (depth >= 3 || type.IsPrimitive || type.IsEnum || value is string || value is IEnumerable
            || type.Namespace is null || !type.Namespace.StartsWith("Enyim.Caching", StringComparison.Ordinal)
            || !visited.Add(value))
        {
            return;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                var fieldValue = field.GetValue(value);
                output.WriteLine($"depth={depth} field={current.Name}.{field.Name} null={fieldValue is null} type={fieldValue?.GetType().FullName ?? "(null)"}");
                if (fieldValue is not null)
                {
                    Dump(fieldValue, depth + 1, visited);
                }
            }
        }
    }

    private static string Describe(IOperationResult? result) => result is null
        ? "not-called"
        : $"success={result.Success};status={result.StatusCode};message={result.Message};exception={result.Exception?.GetType().Name ?? "none"};inner={DescribeInner(result.InnerResult)}";

    private static string DescribeInner(IOperationResult? result) => result is null
        ? "none"
        : $"success={result.Success};status={result.StatusCode};message={result.Message};exception={result.Exception?.GetType().Name ?? "none"}";

    private sealed class ProbeMemcachedClient(IMemcachedClientConfiguration configuration)
        : MemcachedClient(Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, configuration)
    {
        public IStoreOperationResult? LastStoreResult { get; private set; }

        protected override async Task<IStoreOperationResult> PerformStoreAsync(
            StoreMode mode,
            string key,
            object value,
            uint expires,
            ulong cas = 0,
            CancellationToken cancellationToken = default)
        {
            var result = await base.PerformStoreAsync(mode, key, value, expires, cas, cancellationToken).ConfigureAwait(false);
            LastStoreResult = result;
            return result;
        }
    }
}
