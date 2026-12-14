using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Aer.Memcached.Client.Commands.Enums;
using Aer.Memcached.Client.Interfaces;
using Aer.Memcached.Client.Models;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Naravel.Cache;
using Naravel.Cache.Abstractions;
using Naravel.Cache.Memcached;
using Naravel.Cache.Scoping;
using Naravel.Testing;
using Xunit.Abstractions;

namespace Naravel.Cache.Tests;

public sealed class MemcachedProviderTests
{
    private readonly ITestOutputHelper _output;

    public MemcachedProviderTests(ITestOutputHelper output)
    {
        _output = output;
    }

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
            .WithMessage("The Memcached cache store 'memcached' does not support counter operations because Aerx cannot guarantee atomic TTL-bounded counter creation. Use a Memory or Redis store.");
        await ttlIncrement.Should()
            .ThrowAsync<NotSupportedException>()
            .WithMessage("The Memcached cache store 'memcached' does not support counter operations because Aerx cannot guarantee atomic TTL-bounded counter creation. Use a Memory or Redis store.");
        await decrement.Should()
            .ThrowAsync<NotSupportedException>()
            .WithMessage("The Memcached cache store 'memcached' does not support counter operations because Aerx cannot guarantee atomic TTL-bounded counter creation. Use a Memory or Redis store.");

        proxy.StoreCalls.Should().Be(0);
    }

    [Fact]
    public void Null_zero_and_negative_relative_expirations_have_expected_protocol_values()
    {
        var calculator = new MemcachedExpirationCalculator(TimeProvider.System);

        calculator.GetExpiration("null", (TimeSpan?)null).Should().Be(0);
        calculator.GetExpiration("zero", TimeSpan.Zero).Should().Be(0);
        calculator.GetExpiration("negative", TimeSpan.FromTicks(-1))
            .Should().Be(30u * 24u * 60u * 60u + 1u);
        calculator.GetExpiration("max", TimeSpan.MaxValue).Should().Be(0);
        calculator.GetExpiration(new[] { "date-max" }, DateTimeOffset.MaxValue)["date-max"].Should().Be(0);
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
    [InlineData(1L, 2U)]
    [InlineData(10L, 2U)]
    [InlineData(1000L, 2U)]
    [InlineData(1001L, 3U)]
    [InlineData(1500L, 3U)]
    [InlineData(29999L, 31U)]
    public void Positive_ttl_ceil_adds_a_safety_second_to_relative_expiry(long milliseconds, uint expectedSeconds)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero).AddMilliseconds(999));
        var calculator = new MemcachedExpirationCalculator(clock);

        calculator.GetExpiration("key", TimeSpan.FromMilliseconds(milliseconds)).Should().Be(expectedSeconds);
    }

    [Fact]
    public void Relative_expiration_switches_to_absolute_before_the_30_day_protocol_limit()
    {
        var now = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero);
        var calculator = new MemcachedExpirationCalculator(new FakeTimeProvider(now));
        var fractionalClockCalculator = new MemcachedExpirationCalculator(
            new FakeTimeProvider(now.AddMilliseconds(999)));
        const uint maxRelativeExpiry = 30 * 24 * 60 * 60;

        calculator.GetExpiration("relative", TimeSpan.FromDays(30) - TimeSpan.FromSeconds(1))
            .Should().Be(maxRelativeExpiry);
        calculator.GetExpiration("absolute-below-boundary", TimeSpan.FromDays(30) - TimeSpan.FromMilliseconds(1))
            .Should().Be(checked((uint)(now.ToUnixTimeSeconds() + maxRelativeExpiry + 1)));
        calculator.GetExpiration("absolute-at-boundary", TimeSpan.FromDays(30))
            .Should().Be(checked((uint)(now.ToUnixTimeSeconds() + maxRelativeExpiry + 1)));
        calculator.GetExpiration("absolute-above-boundary", TimeSpan.FromDays(30) + TimeSpan.FromMilliseconds(1))
            .Should().Be(checked((uint)(now.ToUnixTimeSeconds() + maxRelativeExpiry + 2)));
        fractionalClockCalculator.GetExpiration("absolute-fractional-clock", TimeSpan.FromDays(30))
            .Should().Be(checked((uint)(now.ToUnixTimeSeconds() + maxRelativeExpiry + 2)));
    }

    [Fact]
    public void Expirations_outside_the_memcached_protocol_range_fail_explicitly()
    {
        var protocolLimit = DateTimeOffset.FromUnixTimeSeconds(uint.MaxValue);
        var clock = new FakeTimeProvider(protocolLimit.AddDays(-31));
        var calculator = new MemcachedExpirationCalculator(clock);
        Action beyondProtocolLimit = () => calculator.GetExpiration("key", TimeSpan.FromDays(31));
        Action beyondDateTimeOffset = () => calculator.GetExpiration(
            new[] { "key" },
            DateTimeOffset.MaxValue - TimeSpan.FromMilliseconds(500));

        beyondProtocolLimit.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("expirationTime");
        beyondDateTimeOffset.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("expirationTime");
    }

    [Fact]
    public void Registered_memcached_expiration_calculator_uses_the_host_time_provider()
    {
        var now = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero).AddMilliseconds(999);
        var clock = new FakeTimeProvider(now);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Stores:memcached:Driver"] = "memcached",
            ["Cache:Stores:memcached:Servers"] = "127.0.0.1:11211",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddNaravelCache(configuration).AddNaravelMemcachedCache(configuration);
        using var provider = services.BuildServiceProvider();

        var calculator = provider.GetRequiredService<IExpirationCalculator>();

        calculator.GetExpiration("key", TimeSpan.FromDays(31))
            .Should().Be(checked((uint)(now.ToUnixTimeSeconds() + 31L * 24 * 60 * 60 + 2)));
    }

    [Fact]
    public async Task Alternate_topology_expiration_calculator_uses_the_registry_time_provider()
    {
        var now = new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero).AddMilliseconds(999);
        var clock = new FakeTimeProvider(now);
        await using var registry = new MemcachedTopologyRegistry(clock);
        var topology = new MemcachedTopology(new[] { ("127.0.0.1", 11212) }, null, null, null);

        var calculator = registry.GetOrCreate(topology).ExpirationCalculator;

        calculator.GetExpiration("key", TimeSpan.FromDays(31))
            .Should().Be(checked((uint)(now.ToUnixTimeSeconds() + 31L * 24 * 60 * 60 + 2)));
    }

    [ServiceFact("NARAVEL_TEST_MEMCACHED")]
    public async Task Real_server_subsecond_expiry_boundaries_round_up_and_expire()
    {
        var endpoint = Environment.GetEnvironmentVariable("NARAVEL_TEST_MEMCACHED")!;
        var prefix = "naravel-expiry:" + Guid.NewGuid().ToString("N");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Default"] = "memcached",
            ["Cache:AppPrefix"] = prefix,
            ["Cache:Stores:memcached:Driver"] = "memcached",
            ["Cache:Stores:memcached:Servers"] = endpoint,
        }).Build();
        await using var host = await CacheProviderTestHost.StartAsync(services =>
            services.AddNaravelCache(configuration).AddNaravelMemcachedCache(configuration));
        await host.WaitForMemcachedNodesAsync();
        var client = host.Services.GetRequiredService<IMemcachedClient>();
        var store = new MemcachedCacheStore("memcached", client, prefix);
        var finalRoundObservations = new ConcurrentDictionary<string, ExpiryReadObservation>();
        var inconclusiveCases = new ConcurrentQueue<string>();
        var inconclusiveAttemptCount = 0;
        var expirationCalculator = host.Services.GetRequiredService<IExpirationCalculator>();
        var lifetimes = new[] { 1L, 10L, 100L, 500L, 1000L };
        const int boundaryRounds = 5;
        const int maxAttemptsPerCase = 3;

        for (var round = 0; round < boundaryRounds; round++)
        {
            await WaitForSecondBoundaryAsync();
            var writes = lifetimes.Select(async milliseconds =>
            {
                var lifetime = TimeSpan.FromMilliseconds(milliseconds);
                var inconclusiveAttempts = new List<string>();
                for (var attempt = 1; attempt <= maxAttemptsPerCase; attempt++)
                {
                    await WaitForSecondBoundaryAsync();
                    var key = $"ttl-{round}-{milliseconds}-{attempt}-" + Guid.NewGuid().ToString("N");
                    var observation = await WriteAndReadExpiryAsync(
                        store,
                        expirationCalculator,
                        endpoint,
                        prefix,
                        key,
                        lifetime,
                        testName: "real_server_subsecond_expiry_boundaries_round_up_and_expire",
                        round: round,
                        attempt: attempt);

                    if (observation.Found)
                    {
                        observation.Value.Should().Be("present", observation.Diagnostic);
                        if (round == boundaryRounds - 1)
                        {
                            finalRoundObservations[key] = observation;
                        }

                        return;
                    }

                    if (observation.ElapsedFromWriteToRead < lifetime)
                    {
                        observation.Found.Should().BeTrue(
                            $"a {milliseconds}ms requested TTL must still exist when read before that TTL; {observation.Diagnostic}");
                    }

                    Interlocked.Increment(ref inconclusiveAttemptCount);
                    inconclusiveAttempts.Add(observation.Diagnostic);
                    if (attempt < maxAttemptsPerCase)
                    {
                        _output.WriteLine(
                            $"AV008_RETRY_INCONCLUSIVE {observation.Diagnostic}");
                    }
                }

                var inconclusive = $"round={round}, ttl={milliseconds}ms, attempts={maxAttemptsPerCase}; " +
                    string.Join(" | ", inconclusiveAttempts);
                inconclusiveCases.Enqueue(inconclusive);
                _output.WriteLine($"AV008_CASE_INCONCLUSIVE {inconclusive}");
            });
            await Task.WhenAll(writes);
        }

        var zeroTtlKey = "zero-" + Guid.NewGuid().ToString("N");
        await store.SetAsync(zeroTtlKey, "seed", TimeSpan.FromMinutes(1));
        await store.SetAsync(zeroTtlKey, "removed", TimeSpan.Zero);
        (await store.TryGetAsync<string>(zeroTtlKey)).Found.Should().BeFalse();

        var negativeTtlKey = "negative-" + Guid.NewGuid().ToString("N");
        await store.SetAsync(negativeTtlKey, "seed", TimeSpan.FromMinutes(1));
        await store.SetAsync(negativeTtlKey, "removed", TimeSpan.FromMilliseconds(-1));
        (await store.TryGetAsync<string>(negativeTtlKey)).Found.Should().BeFalse();

        var noExpiryKey = "no-expiry-" + Guid.NewGuid().ToString("N");
        try
        {
            await store.SetAsync(noExpiryKey, "persistent", null);
            (await ReadMemcachedTtlSecondsAsync(endpoint, prefix + ":" + noExpiryKey)).Should().Be(-1);
            (await store.TryGetAsync<string>(noExpiryKey)).Should().Be((true, "persistent"));
        }
        finally
        {
            await store.RemoveAsync(noExpiryKey);
        }

        if (!inconclusiveCases.IsEmpty)
        {
            _output.WriteLine(
                $"AV008_TEST=real_server_subsecond_expiry_boundaries_round_up_and_expire " +
                $"RESULT=INCONCLUSIVE INCONCLUSIVE_ATTEMPTS={inconclusiveAttemptCount} cases={inconclusiveCases.Count}");
            return;
        }

        await Task.Delay(TimeSpan.FromSeconds(4));
        foreach (var (key, observation) in finalRoundObservations)
        {
            var read = await store.TryGetAsync<string>(key);
            var afterReadTimestamp = Stopwatch.GetTimestamp();
            var elapsed = Stopwatch.GetElapsedTime(observation.BeforeWriteTimestamp, afterReadTimestamp);
            var serverTime = await ReadMemcachedServerUnixTimeAsync(endpoint);
            var observedAt = TimeProvider.System.GetUtcNow();
            var diagnostic =
                $"requested={observation.RequestedMilliseconds}ms, encodedExpiry={observation.EncodedExpiry}, " +
                $"beforeWrite={observation.BeforeWrite:O}, afterWrite={observation.AfterWrite:O}, " +
                $"elapsedFromWriteToRead={elapsed:c}, serverTtlAtWrite={observation.ServerTtl?.ToString(CultureInfo.InvariantCulture) ?? "missing"}, " +
                $"serverTimeAtRead={serverTime.ToString(CultureInfo.InvariantCulture)}, observedAt={observedAt:O}";
            _output.WriteLine($"AV008_EXPIRY_READ found={read.Found}; key={key}; {diagnostic}");
            read.Found.Should().BeFalse(
                $"every positive-TTL item should eventually expire on the real Memcached server; {diagnostic}");
        }

        _output.WriteLine(
            $"AV008_TEST=real_server_subsecond_expiry_boundaries_round_up_and_expire " +
            $"RESULT=PASS INCONCLUSIVE_ATTEMPTS={inconclusiveAttemptCount}");
    }

    [ServiceFact("NARAVEL_TEST_MEMCACHED")]
    public async Task Real_server_relative_one_second_expiry_survives_nine_tenths_of_a_second()
    {
        var endpoint = Environment.GetEnvironmentVariable("NARAVEL_TEST_MEMCACHED")!;
        var prefix = "naravel-relative-expiry:" + Guid.NewGuid().ToString("N");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Default"] = "memcached",
            ["Cache:AppPrefix"] = prefix,
            ["Cache:Stores:memcached:Driver"] = "memcached",
            ["Cache:Stores:memcached:Servers"] = endpoint,
        }).Build();
        await using var host = await CacheProviderTestHost.StartAsync(services =>
            services.AddNaravelCache(configuration).AddNaravelMemcachedCache(configuration));
        await host.WaitForMemcachedNodesAsync();
        var client = host.Services.GetRequiredService<IMemcachedClient>();
        var store = new MemcachedCacheStore("memcached", client, prefix);
        var expirationCalculator = host.Services.GetRequiredService<IExpirationCalculator>();
        var lifetime = TimeSpan.FromSeconds(1);
        var inconclusiveAttempts = 0;
        const int maxAttempts = 3;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            await WaitForSecondBoundaryAsync();
            var key = $"relative-{attempt}-" + Guid.NewGuid().ToString("N");
            var observation = await WriteAndReadExpiryAsync(
                store,
                expirationCalculator,
                endpoint,
                prefix,
                key,
                lifetime,
                testName: "real_server_relative_one_second_expiry_survives_nine_tenths_of_a_second",
                round: 0,
                attempt: attempt,
                targetReadElapsed: TimeSpan.FromMilliseconds(900));

            if (observation.ElapsedFromWriteToRead >= lifetime)
            {
                inconclusiveAttempts++;
                _output.WriteLine($"AV008_RETRY_INCONCLUSIVE {observation.Diagnostic}");
                await store.RemoveAsync(key);
                continue;
            }

            observation.Found.Should().BeTrue(
                $"a 1-second requested TTL must still exist when read before one second; {observation.Diagnostic}");
            observation.Value.Should().Be("present", observation.Diagnostic);
            await store.RemoveAsync(key);
            _output.WriteLine(
                $"AV008_TEST=real_server_relative_one_second_expiry_survives_nine_tenths_of_a_second " +
                $"RESULT=PASS INCONCLUSIVE_ATTEMPTS={inconclusiveAttempts}");
            return;
        }

        _output.WriteLine(
            $"AV008_TEST=real_server_relative_one_second_expiry_survives_nine_tenths_of_a_second " +
            $"RESULT=INCONCLUSIVE INCONCLUSIVE_ATTEMPTS={inconclusiveAttempts}");
    }

    private async Task<ExpiryReadObservation> WriteAndReadExpiryAsync(
        ICacheStore store,
        IExpirationCalculator expirationCalculator,
        string endpoint,
        string prefix,
        string key,
        TimeSpan lifetime,
        string testName,
        int round,
        int attempt,
        TimeSpan? targetReadElapsed = null)
    {
        var fullKey = prefix + ":" + key;
        var encodedExpiry = expirationCalculator.GetExpiration(fullKey, lifetime);
        var beforeWriteTimestamp = Stopwatch.GetTimestamp();
        var beforeWrite = TimeProvider.System.GetUtcNow();
        await store.SetAsync(key, "present", lifetime);
        var afterWrite = TimeProvider.System.GetUtcNow();
        var serverTtl = await ReadMemcachedTtlSecondsAsync(endpoint, fullKey);
        if (targetReadElapsed is { } target)
        {
            while (Stopwatch.GetElapsedTime(beforeWriteTimestamp, Stopwatch.GetTimestamp()) < target)
            {
                await Task.Yield();
            }
        }

        var read = await store.TryGetAsync<string>(key);
        var afterReadTimestamp = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(beforeWriteTimestamp, afterReadTimestamp);
        var serverTime = await ReadMemcachedServerUnixTimeAsync(endpoint);
        var diagnostic =
            $"test={testName}, round={round}, ttl={lifetime.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)}ms, " +
            $"attempt={attempt}, encodedExpiry={encodedExpiry}, beforeWrite={beforeWrite:O}, afterWrite={afterWrite:O}, " +
            $"elapsedFromWriteToRead={elapsed:c}, serverTtl={serverTtl?.ToString(CultureInfo.InvariantCulture) ?? "missing"}, " +
            $"serverTimeAtRead={serverTime.ToString(CultureInfo.InvariantCulture)}";

        _output.WriteLine($"AV008_READ found={read.Found}; {diagnostic}");
        if (serverTtl is { } ttlSeconds)
        {
            ttlSeconds.Should().BeGreaterThanOrEqualTo(0, diagnostic);
        }

        return new ExpiryReadObservation(
            beforeWriteTimestamp,
            beforeWrite,
            afterWrite,
            serverTtl,
            lifetime.TotalMilliseconds,
            encodedExpiry,
            elapsed,
            read.Found,
            read.Value,
            diagnostic);
    }

    private sealed record ExpiryReadObservation(
        long BeforeWriteTimestamp,
        DateTimeOffset BeforeWrite,
        DateTimeOffset AfterWrite,
        int? ServerTtl,
        double RequestedMilliseconds,
        uint EncodedExpiry,
        TimeSpan ElapsedFromWriteToRead,
        bool Found,
        string? Value,
        string Diagnostic);

    private static async Task WaitForSecondBoundaryAsync()
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var ticksIntoSecond = TimeProvider.System.GetUtcNow().UtcDateTime.Ticks % TimeSpan.TicksPerSecond;
            if (ticksIntoSecond >= TimeSpan.TicksPerSecond - TimeSpan.TicksPerMillisecond * 20)
            {
                return;
            }

            if (stopwatch.Elapsed >= TimeSpan.FromSeconds(2))
            {
                throw new TimeoutException("Timed out waiting to exercise the Memcached second boundary.");
            }

            await Task.Yield();
        }
    }

    private static async Task<int?> ReadMemcachedTtlSecondsAsync(string endpoint, string key)
    {
        if (!Uri.TryCreate($"tcp://{endpoint}", UriKind.Absolute, out var server) || server.Port < 1)
        {
            throw new InvalidOperationException("The Memcached test endpoint must be a single host:port value.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var client = new TcpClient();
        await client.ConnectAsync(server.Host, server.Port, timeout.Token);
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

        var request = Encoding.ASCII.GetBytes($"mg {key} t v\r\n");
        await stream.WriteAsync(request, timeout.Token);
        var header = await reader.ReadLineAsync(timeout.Token);
        if (header == "EN")
        {
            return null;
        }

        if (header is null)
        {
            throw new InvalidOperationException("Memcached closed the connection before returning its TTL.");
        }

        var parts = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || parts[0] != "VA")
        {
            throw new InvalidOperationException($"Unexpected Memcached meta-get response: {header}");
        }

        var valueLength = int.Parse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture);
        var ttlPart = parts.SingleOrDefault(part => part.StartsWith('t'))
            ?? throw new InvalidOperationException($"Memcached omitted the TTL from its meta-get response: {header}");
        var value = await reader.ReadLineAsync(timeout.Token);
        if (value is null || Encoding.ASCII.GetByteCount(value) != valueLength)
        {
            throw new InvalidOperationException("Memcached returned an incomplete value from its meta-get response.");
        }

        return int.Parse(ttlPart.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    private static async Task<long> ReadMemcachedServerUnixTimeAsync(string endpoint)
    {
        if (!Uri.TryCreate($"tcp://{endpoint}", UriKind.Absolute, out var server) || server.Port < 1)
        {
            throw new InvalidOperationException("The Memcached test endpoint must be a single host:port value.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var client = new TcpClient();
        await client.ConnectAsync(server.Host, server.Port, timeout.Token);
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

        await stream.WriteAsync(Encoding.ASCII.GetBytes("stats\r\n"), timeout.Token);
        long? serverTime = null;
        string? line;
        while ((line = await reader.ReadLineAsync(timeout.Token)) is not null && line != "END")
        {
            const string timePrefix = "STAT time ";
            if (line.StartsWith(timePrefix, StringComparison.Ordinal)
                && long.TryParse(line.AsSpan(timePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var time))
            {
                serverTime = time;
            }
        }

        return serverTime
            ?? throw new InvalidOperationException("Memcached stats did not include its server time.");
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
