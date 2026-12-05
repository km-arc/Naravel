using System.Reflection;
using Enyim.Caching;
using Enyim.Caching.Configuration;
using Enyim.Caching.Memcached;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Naravel.Cache.Memcached;

namespace Naravel.Cache.Tests;

public sealed class MemcachedProviderTests
{
    [Fact]
    public async Task Cache_store_uses_typed_client_values_and_prefixes_keys()
    {
        var client = DispatchProxy.Create<IMemcachedClient, MemcachedClientProxy>();
        var proxy = (MemcachedClientProxy)(object)client;
        proxy.ReadValue = "42";
        proxy.HasValue = true;
        var store = new MemcachedCacheStore("memcached", client, "app:tenant");

        await store.SetAsync("answer", 42, TimeSpan.FromMinutes(3));
        var (found, value) = await store.TryGetAsync<int>("answer");

        found.Should().BeTrue();
        value.Should().Be(42);
        proxy.LastKey.Should().Be("app:tenant:answer");
        proxy.LastExpiration.Should().Be(TimeSpan.FromMinutes(3));
    }

    [Fact]
    public async Task Null_ttl_is_passed_as_memcached_no_expiration()
    {
        var client = DispatchProxy.Create<IMemcachedClient, MemcachedClientProxy>();
        var proxy = (MemcachedClientProxy)(object)client;
        var store = new MemcachedCacheStore("memcached", client, "app");

        await store.SetAsync("forever", "value", null);

        proxy.LastExpiration.Should().Be(TimeSpan.Zero);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(-300_000L)]
    public async Task A_ttl_of_zero_or_less_removes_the_key_and_never_sets_it_because_memcached_reads_zero_as_no_expiry(long milliseconds)
    {
        var client = DispatchProxy.Create<IMemcachedClient, MemcachedClientProxy>();
        var proxy = (MemcachedClientProxy)(object)client;
        var store = new MemcachedCacheStore("memcached", client, "app");

        await store.SetAsync("k", "value", TimeSpan.FromMilliseconds(milliseconds));

        proxy.SetCalls.Should().Be(0);
        proxy.LastRemoveKey.Should().Be("app:k");
    }

    [Fact]
    public async Task Zero_ttl_removal_forwards_the_cancellation_token()
    {
        var client = DispatchProxy.Create<IMemcachedClient, MemcachedClientProxy>();
        var proxy = (MemcachedClientProxy)(object)client;
        var store = new MemcachedCacheStore("memcached", client, "app");
        using var cancellation = new CancellationTokenSource();

        await store.SetAsync("k", "value", TimeSpan.Zero, cancellation.Token);

        proxy.LastRemoveCancellationToken.Should().Be(cancellation.Token);
    }

    [Fact]
    public async Task Memcached_ttl_increment_creates_the_bucket_with_expiration()
    {
        var client = DispatchProxy.Create<IMemcachedClient, MemcachedClientProxy>();
        var proxy = (MemcachedClientProxy)(object)client;
        var store = new MemcachedCacheStore("memcached", client, "app");

        (await store.IncrementAsync("rate", 1, TimeSpan.FromSeconds(30))).Should().Be(1);

        proxy.LastAddKey.Should().Be("app:rate");
        proxy.LastAddExpiration.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Memcached_ttl_increment_keeps_the_expiration_when_the_key_expires_between_add_and_increment()
    {
        var client = DispatchProxy.Create<IMemcachedClient, MemcachedClientProxy>();
        var proxy = (MemcachedClientProxy)(object)client;
        proxy.AddResult = false;                                   // the key existed at add time, then expired before the increment
        var store = new MemcachedCacheStore("memcached", client, "app");

        (await store.IncrementAsync("rate", 1, TimeSpan.FromSeconds(30))).Should().Be(1);

        proxy.LastIncrementExpiration.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Memcached_counters_use_the_clients_native_async_operations()
    {
        var client = DispatchProxy.Create<IMemcachedClient, MemcachedClientProxy>();
        var proxy = (MemcachedClientProxy)(object)client;
        proxy.AddResult = false;
        var store = new MemcachedCacheStore("memcached", client, "app");

        (await store.IncrementAsync("counter", 2)).Should().Be(2);
        (await store.DecrementAsync("counter", 1)).Should().Be(0);

        proxy.IncrementAsyncCalls.Should().Be(1);
        proxy.DecrementAsyncCalls.Should().Be(1);
    }

    [Fact]
    public async Task Memcached_clients_are_independent_across_service_providers()
    {
        IMemcachedClient firstClient;
        await using (var firstProvider = BuildMemcachedProvider())
        {
            firstClient = firstProvider.GetRequiredService<IMemcachedClient>();
        }

        await using var secondProvider = BuildMemcachedProvider();

        var secondClient = secondProvider.GetRequiredService<IMemcachedClient>();
        secondProvider.GetRequiredService<IMemcachedClientConfiguration>().Servers
            .Select(server => server.ToString())
            .Should().Equal("127.0.0.1:11211");

        secondClient.Should().NotBeSameAs(firstClient);
        var distributedCache = secondProvider.GetRequiredService<IDistributedCache>();
        distributedCache.Should().NotBeSameAs(firstClient);
        secondProvider.GetRequiredService<IDistributedCache>().Should().BeSameAs(distributedCache);
    }

    [Fact]
    public async Task Flush_is_refused_and_never_asks_the_cluster_to_flush_all()
    {
        var client = DispatchProxy.Create<IMemcachedClient, MemcachedClientProxy>();
        var proxy = (MemcachedClientProxy)(object)client;
        var store = new MemcachedCacheStore("sessions", client, "app");

        Func<Task> flush = async () => await store.FlushAsync();

        (await flush.Should().ThrowExactlyAsync<NotSupportedException>()).Which.Message.Should().Contain("'sessions'").And.Contain("Tags(...).FlushAsync()");
        proxy.FlushAllCalls.Should().Be(0);
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(500L)]
    [InlineData(999L)]
    public async Task Positive_subsecond_ttl_is_rounded_up_to_one_second_instead_of_truncating_to_permanent(long milliseconds)
    {
        var client = DispatchProxy.Create<IMemcachedClient, MemcachedClientProxy>();
        var proxy = (MemcachedClientProxy)(object)client;
        var store = new MemcachedCacheStore("memcached", client, "app");
        var subSecond = TimeSpan.FromMilliseconds(milliseconds);

        await store.SetAsync("short", "value", subSecond);
        proxy.LastExpiration.Should().Be(TimeSpan.FromSeconds(1));

        await store.IncrementAsync("counter-new", 1, subSecond);
        proxy.LastAddExpiration.Should().Be(TimeSpan.FromSeconds(1));

        proxy.AddResult = false;
        await store.IncrementAsync("counter-recreated", 1, subSecond);
        proxy.LastIncrementExpiration.Should().Be(TimeSpan.FromSeconds(1));
    }

    public class MemcachedClientProxy : DispatchProxy
    {
        public object? ReadValue { get; set; }
        public bool HasValue { get; set; }
        public string? LastKey { get; private set; }
        public StoreMode? LastStoreMode { get; private set; }
        public TimeSpan? LastExpiration { get; private set; }
        public string? LastAddKey { get; private set; }
        public TimeSpan? LastAddExpiration { get; private set; }
        public bool AddResult { get; set; } = true;
        public TimeSpan? LastIncrementExpiration { get; private set; }
        public int FlushAllCalls { get; private set; }
        public int IncrementAsyncCalls { get; private set; }
        public int DecrementAsyncCalls { get; private set; }
        public int SetCalls { get; private set; }
        public string? LastRemoveKey { get; private set; }
        public CancellationToken LastRemoveCancellationToken { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "StoreAsync")
            {
                LastStoreMode = (StoreMode)args![0]!;
                LastKey = args[1]?.ToString();
                LastExpiration = args is { Length: > 3 } && args[3] is TimeSpan expiration ? expiration : null;
                if (LastStoreMode == StoreMode.Add)
                {
                    LastAddKey = LastKey;
                    LastAddExpiration = LastExpiration;
                    return Task.FromResult(AddResult);
                }

                SetCalls++;
                return Task.FromResult(true);
            }

            if (targetMethod?.Name == "GetAsync")
            {
                LastKey = args?[0]?.ToString();
                return Task.FromResult(ReadValue);
            }
            if (targetMethod?.Name == "IncrementAsync")
            {
                IncrementAsyncCalls++;
                LastIncrementExpiration = args is { Length: > 3 } && args[3] is TimeSpan validFor ? validFor : null;
                return Task.FromResult((ulong)args![1]!);           // the default value: the key did not exist any more
            }
            if (targetMethod?.Name == "DecrementAsync")
            {
                DecrementAsyncCalls++;
                return Task.FromResult((ulong)args![1]!);
            }
            if (targetMethod?.Name == "GetValueAsync") return Task.FromResult(ReadValue);
            if (targetMethod?.Name == "RemoveAsync")
            {
                LastRemoveKey = args?[0]?.ToString();
                if (args is { Length: > 1 } && args[1] is CancellationToken cancellationToken)
                {
                    LastRemoveCancellationToken = cancellationToken;
                }

                return Task.FromResult(true);
            }
            if (targetMethod?.Name == "FlushAllAsync")
            {
                FlushAllCalls++;
                return Task.CompletedTask;
            }
            throw new NotSupportedException($"Unexpected Memcached call: {targetMethod?.Name}");
        }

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
