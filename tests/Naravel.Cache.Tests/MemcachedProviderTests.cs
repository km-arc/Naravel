using System.Reflection;
using System.Diagnostics;
using System.Text;
using Aer.Memcached.Client.Commands.Enums;
using Aer.Memcached.Client.Interfaces;
using Aer.Memcached.Client.Models;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Naravel.Cache;
using Naravel.Cache.Memcached;
using Naravel.Cache.Scoping;
using Naravel.Testing;

namespace Naravel.Cache.Tests;

public sealed class MemcachedProviderTests
{
    [Fact]
    public async Task Cache_store_serializes_integral_values_and_prefixes_keys()
    {
        var client = CreateClient(out var proxy);
        var store = new MemcachedCacheStore("memcached", client, "app:tenant");

        await store.SetAsync("answer", 42, TimeSpan.FromMinutes(3));
        var (found, value) = await store.TryGetAsync<int>("answer");

        found.Should().BeTrue();
        value.Should().Be(42);
        proxy.LastKey.Should().Be("app:tenant:answer");
        proxy.LastExpiration.Should().Be(TimeSpan.FromMinutes(3));
        Encoding.UTF8.GetString(proxy.LastValue!).Should().Be("42");
    }

    [Fact]
    public async Task Null_ttl_is_passed_as_memcached_no_expiration()
    {
        var client = CreateClient(out var proxy);
        var store = new MemcachedCacheStore("memcached", client, "app");

        await store.SetAsync("forever", "value", null);

        proxy.LastExpiration.Should().BeNull();
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(-300_000L)]
    public async Task A_ttl_of_zero_or_less_removes_the_key_without_setting_it(long milliseconds)
    {
        var client = CreateClient(out var proxy);
        proxy.Seed("app:k", Encoding.UTF8.GetBytes("existing"));
        var store = new MemcachedCacheStore("memcached", client, "app");

        await store.SetAsync("k", "value", TimeSpan.FromMilliseconds(milliseconds));

        proxy.StoreCalls.Should().Be(0);
        proxy.LastDeletedKey.Should().Be("app:k");
    }

    [Fact]
    public async Task Zero_ttl_removal_forwards_the_cancellation_token()
    {
        var client = CreateClient(out var proxy);
        proxy.Seed("app:k", Encoding.UTF8.GetBytes("existing"));
        var store = new MemcachedCacheStore("memcached", client, "app");
        using var cancellation = new CancellationTokenSource();

        await store.SetAsync("k", "value", TimeSpan.Zero, cancellation.Token);

        proxy.LastGetCancellationToken.Should().Be(cancellation.Token);
    }

    [Fact]
    public async Task Memcached_counter_operations_are_not_supported()
    {
        var client = CreateClient(out var proxy);
        var store = new MemcachedCacheStore("memcached", client, "app");

        Func<Task> increment = () => store.IncrementAsync("counter", 1);
        Func<Task> ttlIncrement = () => store.IncrementAsync("counter", 1, TimeSpan.FromMinutes(1));
        Func<Task> decrement = () => store.DecrementAsync("counter", 1);

        await increment.Should()
            .ThrowAsync<NotSupportedException>()
            .WithMessage("Memcached cache counter operations are not supported. Use a Memory or Redis store.");
        await ttlIncrement.Should()
            .ThrowAsync<NotSupportedException>()
            .WithMessage("Memcached cache counter operations are not supported. Use a Memory or Redis store.");
        await decrement.Should()
            .ThrowAsync<NotSupportedException>()
            .WithMessage("Memcached cache counter operations are not supported. Use a Memory or Redis store.");

        proxy.StoreCalls.Should().Be(0);
    }

    [Fact]
    public async Task Legacy_untyped_counter_is_missing_without_a_native_increment()
    {
        var client = CreateClient(out var proxy);
        proxy.SeedLegacyCounter("app:legacy");
        var store = new MemcachedCacheStore("memcached", client, "app");

        (await store.TryGetAsync<long>("legacy")).Should().Be((false, 0L));
        (await store.ExistsAsync("legacy")).Should().BeFalse();

        proxy.IncrementCalls.Should().Be(0);
    }

    [Fact]
    public async Task Failed_memcached_store_results_are_not_reported_as_success()
    {
        var client = CreateClient(out var proxy);
        proxy.StoreShouldFail = true;
        var store = new MemcachedCacheStore("memcached", client, "app");

        var act = () => store.SetAsync("key", "value", TimeSpan.FromMinutes(1));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Memcached write failed.");
    }

    [Fact]
    public async Task Equal_memcached_topologies_share_a_client_and_different_topologies_are_isolated()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Stores:first:Driver"] = "memcached",
            ["Cache:Stores:first:Servers"] = "127.0.0.1:11211",
            ["Cache:Stores:second:Driver"] = "memcached",
            ["Cache:Stores:second:Servers"] = "127.0.0.1:11211",
            ["Cache:Stores:other:Driver"] = "memcached",
            ["Cache:Stores:other:Servers"] = "127.0.0.1:11212",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNaravelCache(configuration).AddNaravelMemcachedCache(configuration);
        await using var provider = services.BuildServiceProvider();

        var manager = provider.GetRequiredService<CacheManager>();
        var first = manager.Store("first").Should().BeOfType<ScopedCacheStore>().Subject;
        var second = manager.Store("second").Should().BeOfType<ScopedCacheStore>().Subject;
        var other = manager.Store("other").Should().BeOfType<ScopedCacheStore>().Subject;
        var firstInner = typeof(ScopedCacheStore).GetField("_inner", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(first)!;
        var secondInner = typeof(ScopedCacheStore).GetField("_inner", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(second)!;
        var otherInner = typeof(ScopedCacheStore).GetField("_inner", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(other)!;
        var firstClient = typeof(MemcachedCacheStore).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(firstInner);
        var secondClient = typeof(MemcachedCacheStore).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(secondInner);
        var otherClient = typeof(MemcachedCacheStore).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(otherInner);

        secondClient.Should().BeSameAs(firstClient);
        otherClient.Should().NotBeSameAs(firstClient);
    }

    [Fact]
    public async Task Memcached_clients_are_independent_across_service_providers_without_registering_distributed_cache()
    {
        IMemcachedClient firstClient;
        await using (var firstProvider = BuildMemcachedProvider())
        {
            firstClient = firstProvider.GetRequiredService<IMemcachedClient>();
        }

        await using var secondProvider = BuildMemcachedProvider();
        var secondClient = secondProvider.GetRequiredService<IMemcachedClient>();

        secondClient.Should().NotBeSameAs(firstClient);
        secondProvider.GetService<IDistributedCache>().Should().BeNull();
        secondProvider.GetServices<IMemcachedClient>().Should().ContainSingle();
    }

    [Fact]
    public async Task Flush_is_refused()
    {
        var store = new MemcachedCacheStore("sessions", CreateClient(out _), "app");

        var act = () => store.FlushAsync();

        (await act.Should().ThrowExactlyAsync<NotSupportedException>()).Which.Message.Should()
            .Contain("'sessions'").And.Contain("Tags(...).FlushAsync()");
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(500L)]
    [InlineData(999L)]
    public async Task Positive_subsecond_value_ttl_is_rounded_up_to_one_second(long milliseconds)
    {
        var client = CreateClient(out var proxy);
        var store = new MemcachedCacheStore("memcached", client, "app");
        var subSecond = TimeSpan.FromMilliseconds(milliseconds);

        await store.SetAsync("short", "value", subSecond);
        proxy.LastExpiration.Should().Be(TimeSpan.FromSeconds(1));

    }

    [ServiceFact("NARAVEL_TEST_MEMCACHED")]
    public async Task Real_server_subsecond_expiry_boundaries_round_up_and_expire()
    {
        var endpoint = Environment.GetEnvironmentVariable("NARAVEL_TEST_MEMCACHED")!;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Default"] = "memcached",
            ["Cache:AppPrefix"] = "naravel-expiry:" + Guid.NewGuid().ToString("N"),
            ["Cache:Stores:memcached:Driver"] = "memcached",
            ["Cache:Stores:memcached:Servers"] = endpoint,
        }).Build();
        await using var host = await CacheProviderTestHost.StartAsync(services =>
            services.AddNaravelCache(configuration).AddNaravelMemcachedCache(configuration));
        await host.WaitForMemcachedNodesAsync();
        var store = host.Services.GetRequiredService<CacheManager>().Store("memcached");

        var keys = new List<string>();
        foreach (var milliseconds in new[] { 1L, 500L, 999L, 1000L })
        {
            var key = $"ttl-{milliseconds}-" + Guid.NewGuid().ToString("N");
            keys.Add(key);
            await store.SetAsync(key, "present", TimeSpan.FromMilliseconds(milliseconds));
            (await store.TryGetAsync<string>(key)).Should().Be((true, "present"),
                $"a positive {milliseconds}-ms TTL must not become no-expiry");
        }

        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(5))
        {
            var allMissing = true;
            foreach (var key in keys)
                allMissing = allMissing && !(await store.TryGetAsync<string>(key)).Found;
            if (allMissing) break;
            await Task.Yield();
        }

        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [ServiceFact("NARAVEL_TEST_MEMCACHED")]
    public async Task Real_server_set_get_and_numeric_value_round_trip()
    {
        var endpoint = Environment.GetEnvironmentVariable("NARAVEL_TEST_MEMCACHED")!;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Default"] = "memcached",
            ["Cache:AppPrefix"] = "naravel-smoke:" + Guid.NewGuid().ToString("N"),
            ["Cache:Stores:memcached:Driver"] = "memcached",
            ["Cache:Stores:memcached:Servers"] = endpoint,
        }).Build();
        await using var host = await CacheProviderTestHost.StartAsync(services =>
            services.AddNaravelCache(configuration).AddNaravelMemcachedCache(configuration));
        await host.WaitForMemcachedNodesAsync();
        var store = host.Services.GetRequiredService<CacheManager>().Store("memcached");

        var value = Guid.NewGuid().ToString("N");
        var key = "set-get:" + Guid.NewGuid().ToString("N");
        await store.SetAsync(key, value, TimeSpan.FromMinutes(1));
        (await store.TryGetAsync<string>(key)).Should().Be((true, value));

        var numberKey = "number:" + Guid.NewGuid().ToString("N");
        await store.SetAsync(numberKey, 42, TimeSpan.FromMinutes(1));
        (await store.TryGetAsync<int>(numberKey)).Should().Be((true, 42));

        var client = host.Services.GetRequiredService<IMemcachedClient>();
        var legacyPrefix = "naravel-legacy:" + Guid.NewGuid().ToString("N");
        var legacyCounterKey = legacyPrefix + ":counter";
        var legacyCounter = await client.IncrAsync(
            legacyCounterKey,
            1,
            1,
            TimeSpan.FromMinutes(1),
            CancellationToken.None);
        legacyCounter.Success.Should().BeTrue();

        var legacyStore = new MemcachedCacheStore("legacy", client, legacyPrefix);
        (await legacyStore.TryGetAsync<long>("counter")).Should().Be((false, 0L));
        (await legacyStore.ExistsAsync("counter")).Should().BeFalse();
        await legacyStore.RemoveAsync("counter");
    }

    public class MemcachedClientProxy : DispatchProxy
    {
        private readonly Dictionary<string, byte[]> _values = new(StringComparer.Ordinal);
        private readonly HashSet<string> _legacyCounters = new(StringComparer.Ordinal);

        public string? LastKey { get; private set; }
        public TimeSpan? LastExpiration { get; private set; }
        public int StoreCalls { get; private set; }
        public string? LastDeletedKey { get; private set; }
        public CancellationToken LastGetCancellationToken { get; private set; }
        public bool StoreShouldFail { get; set; }
        public int IncrementCalls { get; private set; }

        public byte[]? LastValue { get; private set; }

        public void Seed(string key, byte[] value) => _values[key] = value;
        public void SeedLegacyCounter(string key) => _legacyCounters.Add(key);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var key = args is { Length: > 0 } ? (string)args[0]! : string.Empty;
            switch (targetMethod?.Name)
            {
                case "StoreAsync":
                    StoreCalls++;
                    LastKey = key;
                    LastValue = (byte[])args![1]!;
                    LastExpiration = args[2] is TimeSpan expiration ? expiration : null;
                    if (StoreShouldFail)
                    {
                        return Task.FromResult(MemcachedClientResult.Unsuccessful("test store failure"));
                    }
                    if (args.Length > 4 && args[4] is StoreMode.Add && _values.ContainsKey(key))
                    {
                        return Task.FromResult(MemcachedClientResult.Unsuccessful("key already exists"));
                    }

                    _values[key] = LastValue;
                    _legacyCounters.Remove(key);
                    return Task.FromResult(MemcachedClientResult.Successful);

                case "GetAsync":
                    LastKey = key;
                    LastGetCancellationToken = (CancellationToken)args![1]!;
                    if (_legacyCounters.Contains(key))
                    {
                        return Task.FromResult(MemcachedClientValueResult<byte[]>.Successful(null!, false));
                    }
                    _values.TryGetValue(key, out var stored);
                    return Task.FromResult(MemcachedClientValueResult<byte[]>.Successful(
                        stored ?? Array.Empty<byte>(),
                        stored is null));

                case "DeleteAsync":
                    LastDeletedKey = key;
                    _values.Remove(key);
                    _legacyCounters.Remove(key);
                    return Task.FromResult(MemcachedClientResult.Successful);

                case "IncrAsync":
                    IncrementCalls++;
                    throw new NotSupportedException($"Unexpected Aerx Memcached call: {targetMethod?.Name}");

                case "DecrAsync":
                    throw new NotSupportedException($"Unexpected Aerx Memcached call: {targetMethod?.Name}");

                default:
                    throw new NotSupportedException($"Unexpected Aerx Memcached call: {targetMethod?.Name}");
            }
        }
    }

    private static IMemcachedClient CreateClient(out MemcachedClientProxy proxy)
    {
        var client = DispatchProxy.Create<IMemcachedClient, MemcachedClientProxy>();
        proxy = (MemcachedClientProxy)(object)client;
        return client;
    }

    private static ServiceProvider BuildMemcachedProvider()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Stores:memcached:Driver"] = "memcached",
            ["Cache:Stores:memcached:Servers"] = "127.0.0.1:11211",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNaravelMemcachedCache(configuration);
        return services.BuildServiceProvider();
    }
}
