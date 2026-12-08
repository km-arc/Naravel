using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Naravel.Cache;
using Naravel.Cache.Stores;
using Naravel.Cache.Tagging;

namespace Naravel.Cache.Tests;

public sealed class CacheStoreTests
{
    [Fact]
    public async Task Set_get_remember_pull_and_remove_work()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new MemoryCacheStore("memory", cache, "tests");
        var factoryCalls = 0;

        await store.SetAsync("answer", 42, TimeSpan.FromMinutes(1));
        (await store.TryGetAsync<int>("answer")).Should().Be((true, 42));
        (await store.RememberAsync("answer", TimeSpan.FromMinutes(1), () =>
        {
            factoryCalls++;
            return Task.FromResult(0);
        })).Should().Be(42);
        factoryCalls.Should().Be(0);
        (await store.PullAsync<int>("answer")).Should().Be(42);
        (await store.ExistsAsync("answer")).Should().BeFalse();
    }

    [Fact]
    public async Task Counters_are_atomic_and_flush_only_the_store_prefix()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new MemoryCacheStore("memory", cache, "tenant-a");
        var other = new MemoryCacheStore("other", cache, "tenant-b");
        await store.SetAsync("counter", 1L, null);
        await other.SetAsync("counter", 9L, null);

        await store.IncrementAsync("counter", 2);
        await store.DecrementAsync("counter", 1);
        (await store.TryGetAsync<long>("counter")).Value.Should().Be(2);

        await store.FlushAsync();
        (await store.ExistsAsync("counter")).Should().BeFalse();
        (await other.TryGetAsync<long>("counter")).Value.Should().Be(9);
    }

    [Fact]
    public async Task Memory_increment_with_expiry_is_atomic_and_expires_from_first_increment()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new MemoryCacheStore("memory", cache);
        var increments = await Task.WhenAll(Enumerable.Range(0, 64)
            .Select(_ => store.IncrementAsync("window", 1, TimeSpan.FromMilliseconds(400))));

        increments.Distinct().Should().HaveCount(64);
        increments.Max().Should().Be(64);
        await Task.Delay(450);
        (await store.ExistsAsync("window")).Should().BeFalse();
    }

    [Fact]
    public async Task Memory_increment_expiry_uses_the_injected_time_provider()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new MemoryCacheStore("memory", cache, timeProvider: timeProvider);

        (await store.IncrementAsync("window", 1, TimeSpan.FromSeconds(5))).Should().Be(1);
        timeProvider.Advance(TimeSpan.FromSeconds(6));

        (await store.ExistsAsync("window")).Should().BeFalse();
        (await store.IncrementAsync("window", 1, TimeSpan.FromSeconds(5))).Should().Be(1);
    }

    [Fact]
    public async Task Setting_a_value_replaces_increment_expiry_metadata()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new MemoryCacheStore("memory", cache, timeProvider: timeProvider);
        await store.IncrementAsync("window", 1, TimeSpan.FromSeconds(5));

        await store.SetAsync("window", "permanent", null);
        timeProvider.Advance(TimeSpan.FromSeconds(6));

        (await store.TryGetAsync<string>("window")).Should().Be((true, "permanent"));
    }

    [Fact]
    public async Task Cache_registration_uses_a_host_supplied_time_provider()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddNaravelCache(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<CacheManager>().Store();

        (await store.IncrementAsync("window", 1, TimeSpan.FromSeconds(5))).Should().Be(1);
        timeProvider.Advance(TimeSpan.FromSeconds(6));

        (await store.ExistsAsync("window")).Should().BeFalse();
        (await store.IncrementAsync("window", 1, TimeSpan.FromSeconds(5))).Should().Be(1);
    }

    [Fact]
    public async Task Tagged_and_scoped_decorators_compose_and_flush_by_version()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var backing = new MemoryCacheStore("memory", cache);
        var userA = new Naravel.Cache.Scoping.ScopedCacheStore(backing, "app:user:a");
        var userB = new Naravel.Cache.Scoping.ScopedCacheStore(backing, "app:user:b");
        var taggedA = userA.Tags("orders", "recent");
        var taggedB = userB.Tags("orders", "recent");
        await taggedA.SetAsync("last", "a", null);
        await taggedB.SetAsync("last", "b", null);

        await userA.Tags("orders").FlushAsync();

        (await taggedA.TryGetAsync<string>("last")).Found.Should().BeFalse();
        (await taggedB.TryGetAsync<string>("last")).Value.Should().Be("b");
    }

    [Fact]
    public async Task Pre_cancelled_operations_throw_before_touching_the_store()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var store = new MemoryCacheStore("memory", cache);

        var act = () => store.ExistsAsync("key", cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Increments_stay_exact_across_many_distinct_keys_that_share_a_gate()
    {
        // The store serialises an increment with one of a fixed set of gates chosen by key hash instead of keeping a lock per key,
        // so thousands of keys (one per client address and window, say) share gates. They must neither lose updates nor deadlock.
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new MemoryCacheStore("memory", cache, "gates");
        const int keys = 5000;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < keys; i++)
            {
                await store.IncrementAsync($"window:{i}", 1, TimeSpan.FromMinutes(1));
                await store.IncrementAsync("hot", 1, TimeSpan.FromMinutes(1));
            }
        })));

        (await store.TryGetAsync<long>("hot")).Should().Be((true, 8L * keys));
        (await store.TryGetAsync<long>("window:0")).Should().Be((true, 8L));
        (await store.TryGetAsync<long>($"window:{keys - 1}")).Should().Be((true, 8L));
    }

    [Fact]
    public async Task RememberAsync_rejects_null_factory_even_on_cache_hit()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new MemoryCacheStore("memory", cache, "tests");
        await store.SetAsync("answer", 42, TimeSpan.FromMinutes(1));

        var act = () => store.RememberAsync<int>("answer", TimeSpan.FromMinutes(1), (Func<Task<int>>)null!);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }
}
