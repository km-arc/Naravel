using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Naravel.Cache;
using Naravel.Cache.RateLimiting;
using Naravel.Cache.Redis;
using Naravel.Testing;

namespace Naravel.Cache.Tests;

/// <summary>
/// The cache-backed rate limiter against a real Redis server (CI "services" job; skipped unless NARAVEL_TEST_REDIS is set).
/// Two independent service providers sharing one backend stand for two replicas of an application: they must share one limit.
/// </summary>
public abstract class RateLimiterServerTests
{
    protected abstract string Driver { get; }
    protected abstract string EnvironmentVariable { get; }

    private protected async Task<CacheProviderTestHost> Replica(string prefix)
    {
        var endpoint = Environment.GetEnvironmentVariable(EnvironmentVariable)!;
        var values = new Dictionary<string, string?>
        {
            ["Cache:Default"] = "shared",
            ["Cache:AppPrefix"] = prefix,
            ["Cache:Stores:shared:Driver"] = Driver,
            ["Cache:Stores:shared:Prefix"] = "rl",
            ["Cache:Stores:shared:ConnectionString"] = endpoint,
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var host = await CacheProviderTestHost.StartAsync(services =>
        {
            var cache = services.AddNaravelCache(configuration);
            cache.AddNaravelRedisCache(configuration);
            cache.AddNaravelRateLimiter("shared");
        });
        return host;
    }

    protected static string NewPrefix() => "rl-test:" + Guid.NewGuid().ToString("N");

    protected async Task Two_replicas_share_one_limit_under_concurrency()
    {
        var prefix = NewPrefix();
        await using var a = await Replica(prefix);
        await using var b = await Replica(prefix);
        var limiters = new[]
        {
            a.Services.GetRequiredService<IRateLimiter>(),
            b.Services.GetRequiredService<IRateLimiter>(),
        };

        var decisions = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(i => Task.Run(() => limiters[i % 2].AttemptAsync("burst", "subject", 10, TimeSpan.FromMinutes(1)))));

        decisions.Count(d => d.Allowed).Should().Be(10, "both replicas count against the same atomic backend counter");
        decisions.Should().OnlyContain(
            d => d.RetryAfter > TimeSpan.Zero && d.RetryAfter <= TimeSpan.FromMinutes(1),
            "every decision carries a usable retry-after even while the first attempt is still writing the start of the window");
    }

    protected async Task The_window_expires_on_the_server_and_a_new_one_starts()
    {
        await using var replica = await Replica(NewPrefix());
        var limiter = replica.Services.GetRequiredService<IRateLimiter>();
        var window = TimeSpan.FromSeconds(2);

        (await limiter.AttemptAsync("login", "u", 1, window)).Allowed.Should().BeTrue();
        var rejected = await limiter.AttemptAsync("login", "u", 1, window);
        rejected.Allowed.Should().BeFalse();
        rejected.RetryAfter.Should().BePositive();

        await Task.Delay(TimeSpan.FromSeconds(3.2));

        (await limiter.AttemptAsync("login", "u", 1, window)).Allowed.Should().BeTrue("the counter expired on the server instead of living forever");
    }

    // Every attempt, rejected ones included, now increments the counter. The window must still end at the time the first attempt fixed:
    // if the server let an increment of an existing counter move its expiry, a caller that keeps trying would keep the window open for ever.
    // The server may notice an expired Memcached item up to a second late, hence the margins: the window ends 3 s after the first attempt,
    // a window slid forward by the attempt at 2 s would last until 5 s, and the last attempt is made at 4.4 s.
    protected async Task Attempts_inside_the_window_do_not_extend_it_on_the_server()
    {
        await using var replica = await Replica(NewPrefix());
        var limiter = replica.Services.GetRequiredService<IRateLimiter>();
        var window = TimeSpan.FromSeconds(3);
        var clock = Stopwatch.StartNew();

        (await limiter.AttemptAsync("slide", "u", 1, window)).Allowed.Should().BeTrue();
        await DelayUntil(clock, TimeSpan.FromSeconds(2));
        (await limiter.AttemptAsync("slide", "u", 1, window)).Allowed.Should().BeFalse();
        await DelayUntil(clock, TimeSpan.FromSeconds(4.4));

        (await limiter.AttemptAsync("slide", "u", 1, window)).Allowed.Should().BeTrue("a rejected attempt must not move the end of the window");
    }

    private static Task DelayUntil(Stopwatch clock, TimeSpan moment)
    {
        var left = moment - clock.Elapsed;
        return left > TimeSpan.Zero ? Task.Delay(left) : Task.CompletedTask;
    }

    protected async Task Clear_on_one_replica_resets_the_bucket_for_the_other()
    {
        var prefix = NewPrefix();
        await using var a = await Replica(prefix);
        await using var b = await Replica(prefix);
        var first = a.Services.GetRequiredService<IRateLimiter>();
        var second = b.Services.GetRequiredService<IRateLimiter>();

        (await first.AttemptAsync("login", "u", 1, TimeSpan.FromMinutes(1))).Allowed.Should().BeTrue();
        (await second.AttemptAsync("login", "u", 1, TimeSpan.FromMinutes(1))).Allowed.Should().BeFalse();

        await first.ClearAsync("login", "u");

        (await second.AttemptAsync("login", "u", 1, TimeSpan.FromMinutes(1))).Allowed.Should().BeTrue();
    }

    protected async Task Subjects_and_limiters_are_isolated_on_the_server()
    {
        await using var replica = await Replica(NewPrefix());
        var limiter = replica.Services.GetRequiredService<IRateLimiter>();

        (await limiter.AttemptAsync("login", "u1", 1, TimeSpan.FromMinutes(1))).Allowed.Should().BeTrue();
        (await limiter.AttemptAsync("login", "u2", 1, TimeSpan.FromMinutes(1))).Allowed.Should().BeTrue();
        (await limiter.AttemptAsync("upload", "u1", 1, TimeSpan.FromMinutes(1))).Allowed.Should().BeTrue();
        (await limiter.AttemptAsync("login", "u1", 1, TimeSpan.FromMinutes(1))).Allowed.Should().BeFalse();
    }
}

public sealed class RedisRateLimiterServerTests : RateLimiterServerTests
{
    protected override string Driver => "redis";
    protected override string EnvironmentVariable => "NARAVEL_TEST_REDIS";

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public Task Replicas_share_one_limit() => Two_replicas_share_one_limit_under_concurrency();

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public Task Window_expires() => The_window_expires_on_the_server_and_a_new_one_starts();

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public Task Clear_is_shared() => Clear_on_one_replica_resets_the_bucket_for_the_other();

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public Task Attempts_do_not_extend_the_window() => Attempts_inside_the_window_do_not_extend_it_on_the_server();

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public Task Isolation() => Subjects_and_limiters_are_isolated_on_the_server();
}
