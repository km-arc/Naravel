using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Naravel.Cache.Abstractions;
using Naravel.Cache.Memcached;
using Naravel.Cache.RateLimiting;
using Naravel.Cache.Redis;
using Naravel.Cache.Stores;
using Naravel.Cache.Tagging;
using Naravel.Cache.Testing;
using Naravel.Tests.Shared;

namespace Naravel.Cache.Tests;

// Runs the snippets of docs/en/cache.md and docs/nuget/Naravel.Cache.md against the Memory store, lock, and CacheFake.
// The provider pages use the same CacheFake testing pattern; their live-server setup is exercised by provider integration tests.
// If a test here needs a change, keep the linked pages in sync.
public sealed class DocsExampleTests
{
    private static ServiceProvider Build()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Default"] = "memory",
            ["Cache:AppPrefix"] = "orders-api",
            ["Cache:Stores:memory:Driver"] = "memory",
            ["Cache:Stores:memory:Prefix"] = "orders-api:memory",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNaravelCache(configuration);
        services.AddNaravelRateLimiter("memory");
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Basic_operations_and_RememberAsync()
    {
        await using var provider = Build();
        var cache = provider.GetRequiredService<ICacheStore>();

        await cache.SetAsync("k", "v", TimeSpan.FromMinutes(10));
        var (found, value) = await cache.TryGetAsync<string>("k");
        found.Should().BeTrue();
        value.Should().Be("v");

        var loads = 0;
        Func<CancellationToken, Task<string>> load = _ => { loads++; return Task.FromResult("settings"); };
        await cache.RememberAsync("site-settings", TimeSpan.FromMinutes(10), load);
        await cache.RememberAsync("site-settings", TimeSpan.FromMinutes(10), load);
        loads.Should().Be(1);

        (await cache.PullAsync<string>("k")).Should().Be("v");
        (await cache.ExistsAsync("k")).Should().BeFalse();
    }

    [Fact]
    public async Task The_operations_return_what_the_guide_says()
    {
        await using var provider = Build();
        var cache = provider.GetRequiredService<ICacheStore>();
        var ct = CancellationToken.None;

        await cache.SetAsync("greeting", "hello", TimeSpan.FromMinutes(10), ct);
        var (found, value) = await cache.TryGetAsync<string>("greeting", ct);
        found.Should().BeTrue();
        value.Should().Be("hello");
        (await cache.ExistsAsync("greeting", ct)).Should().BeTrue();
        (await cache.RemoveAsync("greeting", ct)).Should().BeTrue();
        (await cache.RemoveAsync("greeting", ct)).Should().BeFalse();

        (await cache.IncrementAsync("visits:home", 1, TimeSpan.FromHours(1), ct)).Should().Be(1);
        (await cache.IncrementAsync("visits:home", 1, TimeSpan.FromHours(1), ct)).Should().Be(2);
        (await cache.IncrementAsync("stock:42", 10, ct)).Should().Be(10);
        (await cache.DecrementAsync("stock:42", 3, ct)).Should().Be(7);

        var loads = 0;
        Func<Task<string>> loadRates = () => { loads++; return Task.FromResult("rates"); };
        (await cache.RememberForeverAsync("exchange-rates", loadRates, ct)).Should().Be("rates");
        (await cache.RememberForeverAsync("exchange-rates", loadRates, ct)).Should().Be("rates");
        loads.Should().Be(1);

        await cache.SetAsync("flash:message", "saved", TimeSpan.FromMinutes(1), ct);
        (await cache.PullAsync<string>("flash:message", ct)).Should().Be("saved");
        (await cache.PullAsync<string>("flash:message", ct)).Should().BeNull();
    }

    [Fact]
    public async Task An_async_only_store_needs_DriverAsync_before_Store_can_return_it()
    {
        await using var provider = Build();
        var manager = provider.GetRequiredService<CacheManager>();
        manager.Extend("remote", async (sp, ct) =>
        {
            await Task.Yield();
            return new MemoryCacheStore("remote", sp.GetRequiredService<IMemoryCache>());
        });

        Action early = () => manager.Store("remote");
        early.Should().Throw<InvalidOperationException>().WithMessage("*Use DriverAsync to create it.*");

        await manager.DriverAsync("remote");
        await manager.Store("remote").SetAsync("k", "v", TimeSpan.FromMinutes(1));
        (await manager.Store("remote").TryGetAsync<string>("k")).Found.Should().BeTrue();
    }

    [Fact]
    public async Task Scopes_isolate_users_and_flushing_a_tag_invalidates_its_entries()
    {
        await using var provider = Build();
        var manager = provider.GetRequiredService<CacheManager>();
        var ttl = TimeSpan.FromMinutes(5);

        await manager.ForUser(7).SetAsync("cart-count", 3, ttl);
        (await manager.ForUser(7).TryGetAsync<int>("cart-count")).Found.Should().BeTrue();
        (await manager.ForUser(8).TryGetAsync<int>("cart-count")).Found.Should().BeFalse();

        var tenant = manager.Scope("tenant:t1");
        await tenant.Tags("orders", "recent").SetAsync("last-order", "o1", ttl);
        (await tenant.Tags("orders", "recent").TryGetAsync<string>("last-order")).Found.Should().BeTrue();

        await tenant.Tags("orders").FlushAsync();
        (await tenant.Tags("orders", "recent").TryGetAsync<string>("last-order")).Found.Should().BeFalse();
    }

    [Fact]
    public async Task Memory_lock_runs_the_callback_and_only_the_owner_token_releases()
    {
        await using var provider = Build();
        var cacheLock = provider.GetRequiredService<LockManager>().Driver("memory");

        var ran = false;
        var acquired = await cacheLock.BlockAsync(
            "process-order:1",
            ttl: TimeSpan.FromSeconds(30),
            wait: TimeSpan.FromSeconds(5),
            callback: async _ => { ran = true; await Task.Yield(); });
        acquired.Should().BeTrue();
        ran.Should().BeTrue();

        var lease = await cacheLock.AcquireAsync("held", TimeSpan.FromSeconds(30));
        lease.Should().NotBeNull();
        (await cacheLock.AcquireAsync("held", TimeSpan.FromSeconds(30))).Should().BeNull();
        (await cacheLock.ReleaseAsync("held", "not-the-token")).Should().BeFalse();
        await lease!.DisposeAsync();
    }

    [Fact]
    public async Task Memory_lock_exposes_a_fencing_token_and_renews_until_disposed()
    {
        await using var provider = Build();
        var cacheLock = provider.GetRequiredService<LockManager>().Driver("memory");

        var lease = await cacheLock.AcquireAsync("import:nightly", TimeSpan.FromMinutes(1), requireFencing: true);
        lease.Should().NotBeNull();
        lease!.FencingToken.Should().BePositive();
        await lease.DisposeAsync();
        var next = await cacheLock.AcquireAsync("import:nightly", TimeSpan.FromMinutes(1));
        next.Should().NotBeNull();
        await next!.DisposeAsync();
    }

    [Fact]
    public async Task Login_throttle_allows_five_then_rejects_and_ClearAsync_resets_the_bucket()
    {
        await using var provider = Build();
        var limiter = provider.GetRequiredService<IRateLimiter>();
        var window = TimeSpan.FromMinutes(1);
        const string subject = "1.2.3.4:user@example.com";

        var decisions = new List<RateLimitDecision>();
        for (var i = 0; i < 7; i++) decisions.Add(await limiter.AttemptAsync("login", subject, 5, window));

        decisions.Take(5).Should().OnlyContain(d => d.Allowed);
        decisions.Skip(5).Should().OnlyContain(d => !d.Allowed);
        decisions.Select(d => d.Remaining).Should().Equal(4, 3, 2, 1, 0, 0, 0);
        decisions[5].RetryAfter.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(window);

        var otherSubject = await limiter.AttemptAsync("login", "someone-else", 5, window);
        otherSubject.Allowed.Should().BeTrue();

        await limiter.ClearAsync("login", subject);
        (await limiter.AttemptAsync("login", subject, 5, window)).Allowed.Should().BeTrue();
    }

    [Fact]
    public async Task CacheFake_records_values_for_assertions()
    {
        var fake = new CacheFake();

        await fake.SetAsync("profile:42", "cached", TimeSpan.FromMinutes(10));

        fake.AssertHas<string>("profile:42").Should().Be("cached");
    }

    [Fact]
    public void Redis_cache_quickstart_binds_the_page_json_without_connecting()
    {
        using var json = DocSnippets.OpenJsonBlock("Cache.Redis");
        var configuration = new ConfigurationBuilder().AddJsonStream(json).Build();
        var services = new ServiceCollection();
        services.AddNaravelCache(configuration).AddNaravelRedisCache(configuration);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<CacheOptions>>().Value;
        var defaultName = options.Default;
        defaultName.Should().Be("redis");
        var store = options.Stores[defaultName];

        configuration["Cache:Default"].Should().Be(defaultName);
        store["Driver"].Should().Be("redis");
        store["ConnectionString"].Should().Be("localhost:6379");
        provider.GetRequiredService<CacheManager>().Store(defaultName).Should().NotBeNull();
    }

    [Fact]
    public async Task Memcached_cache_quickstart_binds_the_page_json_without_connecting()
    {
        using var json = DocSnippets.OpenJsonBlock("Cache.Memcached");
        var configuration = new ConfigurationBuilder().AddJsonStream(json).Build();
        var services = new ServiceCollection();
        services.AddNaravelCache(configuration).AddNaravelMemcachedCache(configuration);

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<CacheOptions>>().Value;
        var defaultName = options.Default;
        defaultName.Should().Be("memcached");
        var store = options.Stores[defaultName];
        var primary = store.GetSection("Servers:primary");

        configuration["Cache:Default"].Should().Be(defaultName);
        store["Driver"].Should().Be("memcached");
        primary["Address"].Should().Be("localhost");
        primary["Port"].Should().Be("11211");
        provider.GetRequiredService<CacheManager>().Store(defaultName).Should().NotBeNull();
    }
}
