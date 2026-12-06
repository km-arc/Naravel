using System.Reflection;
using System.Globalization;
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
    public async Task Memcached_ttl_increment_creates_the_bucket_with_expiration()
    {
        var client = CreateClient(out var proxy);
        var store = new MemcachedCacheStore("memcached", client, "app");

        (await store.IncrementAsync("rate", 1, TimeSpan.FromSeconds(30))).Should().Be(1);

        proxy.StoreCalls.Should().Be(1);
        proxy.LastKey.Should().Be("app:rate");
        proxy.LastExpiration.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Memcached_ttl_increment_updates_existing_counter_atomically()
    {
        var client = CreateClient(out var proxy);
        var store = new MemcachedCacheStore("memcached", client, "app");

        (await store.IncrementAsync("rate", 2, TimeSpan.FromSeconds(30))).Should().Be(2);
        (await store.IncrementAsync("rate", 3, TimeSpan.FromSeconds(30))).Should().Be(5);

        proxy.StoreCalls.Should().Be(2);
        proxy.LastExpiration.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Memcached_counters_use_native_async_operations_and_decrement_floors_at_zero()
    {
        var client = CreateClient(out var proxy);
        var store = new MemcachedCacheStore("memcached", client, "app");

        (await store.IncrementAsync("counter", 2)).Should().Be(2);
        proxy.StoreCalls.Should().Be(0, "the native increment initializes a missing counter atomically");
        (await store.DecrementAsync("counter", 1)).Should().Be(1);
        (await store.DecrementAsync("counter", 3)).Should().Be(0);
        proxy.StoreCalls.Should().Be(0, "the native decrement initializes a missing counter atomically");
    }

    [Fact]
    public async Task Memcached_increment_retries_one_unsuccessful_native_result()
    {
        var client = CreateClient(out var proxy);
        proxy.IncrementNodeFailuresRemaining = 1;
        var store = new MemcachedCacheStore("memcached", client, "app");

        (await store.IncrementAsync("counter", 2)).Should().Be(2);
        proxy.IncrementCalls.Should().Be(2);
    }

    [Fact]
    public async Task Memcached_increment_throws_when_result_exceeds_signed_counter_range()
    {
        var client = CreateClient(out var proxy);
        proxy.Seed("app:overflow", Encoding.UTF8.GetBytes(long.MaxValue.ToString(CultureInfo.InvariantCulture)));
        var store = new MemcachedCacheStore("memcached", client, "app");

        var act = () => store.IncrementAsync("overflow", 1);

        await act.Should().ThrowAsync<OverflowException>();
        proxy.StoreCalls.Should().Be(0);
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
    public async Task Positive_subsecond_ttl_is_rounded_up_to_one_second(long milliseconds)
    {
        var client = CreateClient(out var proxy);
        var store = new MemcachedCacheStore("memcached", client, "app");
        var subSecond = TimeSpan.FromMilliseconds(milliseconds);

        await store.SetAsync("short", "value", subSecond);
        proxy.LastExpiration.Should().Be(TimeSpan.FromSeconds(1));

        (await store.IncrementAsync("counter-new", 1, subSecond)).Should().Be(1);
        proxy.LastExpiration.Should().Be(TimeSpan.FromSeconds(1));

        (await store.IncrementAsync("counter-new", 1, subSecond)).Should().Be(2);
        proxy.LastIncrementExpiration.Should().BeNull();
    }

    [ServiceFact("NARAVEL_TEST_MEMCACHED")]
    public async Task Real_server_set_get_counters_and_overflow()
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

        var counterKey = "counter:" + Guid.NewGuid().ToString("N");
        (await store.IncrementAsync(counterKey, 2)).Should().Be(2);
        (await store.DecrementAsync(counterKey, 1)).Should().Be(1);
        (await store.DecrementAsync(counterKey, 3)).Should().Be(0);

        await store.SetAsync("overflow:" + key, long.MaxValue, TimeSpan.FromMinutes(1));
        var act = () => store.IncrementAsync("overflow:" + key, 1);
        await act.Should().ThrowAsync<OverflowException>();
    }

    public class MemcachedClientProxy : DispatchProxy
    {
        private readonly Dictionary<string, byte[]> _values = new(StringComparer.Ordinal);

        public string? LastKey { get; private set; }
        public TimeSpan? LastExpiration { get; private set; }
        public TimeSpan? LastIncrementExpiration { get; private set; }
        public int StoreCalls { get; private set; }
        public string? LastDeletedKey { get; private set; }
        public CancellationToken LastGetCancellationToken { get; private set; }
        public bool StoreShouldFail { get; set; }
        public int IncrementFailuresRemaining { get; set; }
        public int IncrementNodeFailuresRemaining { get; set; }
        public int IncrementCalls { get; private set; }

        public byte[]? LastValue { get; private set; }

        public void Seed(string key, byte[] value) => _values[key] = value;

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
                    return Task.FromResult(MemcachedClientResult.Successful);

                case "GetAsync":
                    LastKey = key;
                    LastGetCancellationToken = (CancellationToken)args![1]!;
                    _values.TryGetValue(key, out var stored);
                    return Task.FromResult(MemcachedClientValueResult<byte[]>.Successful(
                        stored ?? Array.Empty<byte>(),
                        stored is null));

                case "DeleteAsync":
                    LastDeletedKey = key;
                    _values.Remove(key);
                    return Task.FromResult(MemcachedClientResult.Successful);

                case "IncrAsync":
                    IncrementCalls++;
                    LastKey = key;
                    LastIncrementExpiration = args![3] is TimeSpan incrementExpiration ? incrementExpiration : null;
                    if (IncrementFailuresRemaining > 0)
                    {
                        IncrementFailuresRemaining--;
                        return Task.FromResult(MemcachedClientValueResult<ulong>.Unsuccessful("transient test failure"));
                    }
                    if (IncrementNodeFailuresRemaining > 0)
                    {
                        IncrementNodeFailuresRemaining--;
                        return Task.FromResult(MemcachedClientValueResult<ulong>.Unsuccessful("Memcached node for key test is not found"));
                    }
                    var incremented = Mutate(key, (ulong)args[1]!, (ulong)args[2]!, increment: true);
                    return Task.FromResult(MemcachedClientValueResult<ulong>.Successful(incremented, false));

                case "DecrAsync":
                    LastKey = key;
                    var decremented = Mutate(key, (ulong)args![1]!, (ulong)args[2]!, increment: false);
                    return Task.FromResult(MemcachedClientValueResult<ulong>.Successful(decremented, false));

                default:
                    throw new NotSupportedException($"Unexpected Aerx Memcached call: {targetMethod?.Name}");
            }
        }

        private ulong Mutate(string key, ulong delta, ulong defaultValue, bool increment)
        {
            var exists = _values.TryGetValue(key, out var stored);
            var current = exists
                ? ulong.Parse(Encoding.UTF8.GetString(stored!), CultureInfo.InvariantCulture)
                : defaultValue;
            var next = !exists
                ? defaultValue
                : increment ? checked(current + delta) : current > delta ? current - delta : 0;
            _values[key] = Encoding.UTF8.GetBytes(next.ToString(CultureInfo.InvariantCulture));
            return next;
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
