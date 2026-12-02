using Microsoft.Extensions.Caching.Memory;
using Naravel.Cache.Stores;
using Naravel.Cache.Tagging;

namespace Naravel.Cache.Tests;

public sealed class TaggedCacheStoreTests
{
    [Fact]
    public async Task Flushing_a_tag_invalidates_entries_with_that_tag_only()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new MemoryCacheStore("memory", cache, "tests");
        var orders = store.Tags("orders");
        var users = store.Tags("users");
        await orders.SetAsync("latest", "o-1", null);
        await users.SetAsync("latest", "u-1", null);

        await orders.FlushAsync();

        (await orders.TryGetAsync<string>("latest")).Found.Should().BeFalse();
        (await users.TryGetAsync<string>("latest")).Value.Should().Be("u-1");
    }

    [Fact]
    public async Task Tag_reads_and_writes_use_a_stable_initial_version_until_flushed()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new MemoryCacheStore("memory", cache, "tests");
        var tagged = store.Tags("orders");

        await Task.WhenAll(Enumerable.Range(0, 32)
            .Select(value => tagged.SetAsync("latest", value, null)));

        var (found, value) = await tagged.TryGetAsync<int>("latest");
        found.Should().BeTrue();
        value.Should().BeInRange(0, 31);
        (await store.TryGetAsync<long>("__naravel_tag_version:orders")).Found.Should().BeFalse();

        await tagged.FlushAsync();

        (await store.TryGetAsync<long>("__naravel_tag_version:orders")).Value.Should().Be(1L);
        (await tagged.TryGetAsync<int>("latest")).Found.Should().BeFalse();
    }

    [Fact]
    public async Task Tags_containing_delimiters_never_collide_with_multi_tag_or_key_boundaries()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new MemoryCacheStore("memory", cache, "tests");
        var combinedTag = store.Tags("x@0:y");
        var splitTags = store.Tags("x", "y");

        await combinedTag.SetAsync("key", "combined", null);
        await splitTags.SetAsync("key", "split", null);
        await store.Tags("x").SetAsync("y@0:key", "in-key", null);

        (await combinedTag.TryGetAsync<string>("key")).Value.Should().Be("combined");
        (await splitTags.TryGetAsync<string>("key")).Value.Should().Be("split");
        (await store.Tags("x").TryGetAsync<string>("y@0:key")).Value.Should().Be("in-key");

        await combinedTag.FlushAsync();

        (await combinedTag.TryGetAsync<string>("key")).Found.Should().BeFalse();
        (await splitTags.TryGetAsync<string>("key")).Value.Should().Be("split");
        (await store.Tags("x").TryGetAsync<string>("y@0:key")).Value.Should().Be("in-key");
    }

    [Fact]
    public async Task Duplicate_or_reordered_tags_share_entries_while_distinct_length_prefixes_stay_isolated()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new MemoryCacheStore("memory", cache, "tests");

        await store.Tags("b", "a", "a").SetAsync("item", "ok", null);
        (await store.Tags("a", "b").TryGetAsync<string>("item")).Value.Should().Be("ok");

        await store.Tags("1:a").SetAsync("k", "single", null);
        (await store.Tags("1", "a").TryGetAsync<string>("k")).Found.Should().BeFalse();
    }
}
