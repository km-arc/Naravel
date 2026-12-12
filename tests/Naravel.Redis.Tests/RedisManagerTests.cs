using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Naravel.Foundation;
using StackExchange.Redis;

namespace Naravel.Redis.Tests;

// A multiplexer counter for lifecycle tests: script evaluations return a successful lock result so lease ownership can be disposed.
public class CountingMultiplexer : DispatchProxy
{
    public int Disposed { get; private set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == nameof(IDisposable.Dispose)) Disposed++;
        if (targetMethod?.Name == nameof(IAsyncDisposable.DisposeAsync)) { Disposed++; return default(ValueTask); }
        if (targetMethod?.Name == nameof(IConnectionMultiplexer.GetDatabase))
            return DispatchProxy.Create<IDatabase, CountingDatabase>();
        return DefaultReturn(targetMethod?.ReturnType);
    }

    internal static object? DefaultReturn(Type? returnType)
    {
        if (returnType == typeof(Task)) return Task.CompletedTask;
        if (returnType is { IsGenericType: true } && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var resultType = returnType.GetGenericArguments()[0];
            var result = resultType.IsValueType ? Activator.CreateInstance(resultType) : null;
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(resultType).Invoke(null, [result]);
        }

        return returnType is { IsValueType: true } && returnType != typeof(void) ? Activator.CreateInstance(returnType) : null;
    }
}

public class CountingDatabase : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == nameof(IDatabase.ScriptEvaluateAsync))
        {
            if (args?[0]?.ToString()?.Contains("local owner =", StringComparison.Ordinal) == true)
                return Task.FromResult(RedisResult.Create(new RedisValue[]
                {
                    (RedisValue)1,
                    (RedisValue)"lease-generation",
                }));
            return Task.FromResult(RedisResult.Create((RedisValue)1));
        }

        return CountingMultiplexer.DefaultReturn(targetMethod?.ReturnType);
    }
}

public sealed class Opener
{
    public List<string> Opened { get; } = new();

    public List<CountingMultiplexer> Created { get; } = new();

    public Task<IConnectionMultiplexer> Open(ConfigurationOptions options)
    {
        var proxy = DispatchProxy.Create<IConnectionMultiplexer, CountingMultiplexer>();
        var endpoint = options.EndPoints.Single().ToString()!.Replace("Unspecified/", string.Empty, StringComparison.Ordinal);
        var connectionString = options.DefaultDatabase is >= 0
            ? $"{endpoint},defaultDatabase={options.DefaultDatabase}"
            : endpoint;
        if (options.Password is { Length: > 0 } password)
        {
            connectionString += $",password={password}";
        }
        lock (Opened)
        {
            Opened.Add(connectionString);
            Created.Add((CountingMultiplexer)(object)proxy);
        }

        return Task.FromResult(proxy);
    }
}

public sealed class RedisManagerTests
{
    private static (ServiceProvider Provider, Opener Opener, IConfigurationRoot Configuration) Build(
        Dictionary<string, string?>? settings = null,
        Func<ConfigurationOptions, Task<IConnectionMultiplexer>>? open = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? new Dictionary<string, string?>
        {
            ["Redis:Default"] = "main",
            ["Redis:Stores:main:ConnectionString"] = "main-host:6379,password=secret-one",
            ["Redis:Stores:other:ConnectionString"] = "other-host:6379"
        }).Build();
        var opener = new Opener();
        var services = new ServiceCollection();
        services.AddSingleton<Func<ConfigurationOptions, Task<IConnectionMultiplexer>>>(open ?? opener.Open);
        services.AddNaravelRedis(configuration);
        return (services.BuildServiceProvider(), opener, configuration);
    }

    [Fact]
    public async Task A_name_opens_one_multiplexer_no_matter_how_often_it_is_asked_for()
    {
        var (provider, opener, _) = Build();
        var redis = provider.GetRequiredService<RedisManager>();

        var first = redis.Connection("main");
        var second = redis.Connection("main");

        second.Should().BeSameAs(first);
        first.Name.Should().Be("main");
        await redis.GetMultiplexerAsync("main");
        opener.Opened.Should().ContainSingle();
    }

    [Fact]
    public async Task DriverAsync_resolves_the_lazy_handle_without_opening_the_multiplexer()
    {
        var attempts = 0;
        var opener = new Opener();
        var (provider, _, _) = Build(open: options =>
        {
            Interlocked.Increment(ref attempts);
            return opener.Open(options);
        });
        await using var serviceProvider = provider;
        var redis = serviceProvider.GetRequiredService<RedisManager>();

        var connection = await redis.DriverAsync("main");

        attempts.Should().Be(0);
        await connection.GetMultiplexerAsync();
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task An_async_connection_attempt_remains_pending_without_blocking_its_caller()
    {
        var pending = new TaskCompletionSource<IConnectionMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var (provider, _, _) = Build(open: _ =>
        {
            Interlocked.Increment(ref attempts);
            return pending.Task;
        });
        var redis = provider.GetRequiredService<RedisManager>();
        var connection = redis.Connection("main");

        var first = connection.GetMultiplexerAsync().AsTask();
        var second = connection.GetMultiplexerAsync().AsTask();

        first.IsCompleted.Should().BeFalse();
        second.IsCompleted.Should().BeFalse();
        attempts.Should().Be(1);
        var multiplexer = DispatchProxy.Create<IConnectionMultiplexer, CountingMultiplexer>();
        pending.SetResult(multiplexer);
        (await first).Should().BeSameAs(multiplexer);
        (await second).Should().BeSameAs(multiplexer);
    }

    [Fact]
    public async Task Cancelling_one_waiter_does_not_cancel_or_reset_the_shared_connection_attempt()
    {
        var pending = new TaskCompletionSource<IConnectionMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var (provider, _, _) = Build(open: _ =>
        {
            Interlocked.Increment(ref attempts);
            return pending.Task;
        });
        await using var serviceProvider = provider;
        var connection = serviceProvider.GetRequiredService<RedisManager>().Connection("main");
        using var cancellation = new CancellationTokenSource();

        var cancelledWaiter = connection.GetMultiplexerAsync(cancellation.Token).AsTask();
        var activeWaiter = connection.GetMultiplexerAsync().AsTask();
        cancellation.Cancel();

        Func<Task> waitForCancelled = async () => await cancelledWaiter;
        await waitForCancelled.Should().ThrowAsync<OperationCanceledException>();
        activeWaiter.IsCompleted.Should().BeFalse();
        attempts.Should().Be(1);

        var multiplexer = DispatchProxy.Create<IConnectionMultiplexer, CountingMultiplexer>();
        pending.SetResult(multiplexer);
        (await activeWaiter).Should().BeSameAs(multiplexer);
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task A_failed_async_connection_attempt_is_retried()
    {
        var attempts = 0;
        var opener = new Opener();
        var (provider, _, _) = Build(open: options =>
            Interlocked.Increment(ref attempts) == 1
                ? Task.FromException<IConnectionMultiplexer>(new TimeoutException("connection failed"))
                : opener.Open(options));
        var redis = provider.GetRequiredService<RedisManager>();
        var connection = redis.Connection("main");

        Func<Task> firstAttempt = async () => await connection.GetMultiplexerAsync();
        await firstAttempt.Should().ThrowAsync<TimeoutException>();
        var multiplexer = await connection.GetMultiplexerAsync();

        attempts.Should().Be(2);
        opener.Created.Should().ContainSingle();
        multiplexer.Should().BeSameAs(opener.Created.Single());
    }

    [Fact]
    public async Task A_cancelled_async_connection_attempt_is_not_cached()
    {
        using var cancelledTokenSource = new CancellationTokenSource();
        cancelledTokenSource.Cancel();
        var attempts = 0;
        var opener = new Opener();
        var (provider, _, _) = Build(open: options =>
            Interlocked.Increment(ref attempts) == 1
                ? Task.FromCanceled<IConnectionMultiplexer>(cancelledTokenSource.Token)
                : opener.Open(options));
        await using var serviceProvider = provider;
        var connection = serviceProvider.GetRequiredService<RedisManager>().Connection("main");

        Func<Task> firstAttempt = async () => await connection.GetMultiplexerAsync();
        await firstAttempt.Should().ThrowAsync<OperationCanceledException>();
        var multiplexer = await connection.GetMultiplexerAsync();

        attempts.Should().Be(2);
        opener.Created.Should().ContainSingle();
        multiplexer.Should().BeSameAs(opener.Created.Single());
    }

    [Fact]
    public async Task A_faulted_connect_after_its_only_waiter_cancels_is_retried_without_an_extra_failure()
    {
        var pending = new TaskCompletionSource<IConnectionMultiplexer>();
        var attempts = 0;
        var multiplexer = DispatchProxy.Create<IConnectionMultiplexer, CountingMultiplexer>();
        using var connection = new RedisConnection(
            "main",
            () => Interlocked.Increment(ref attempts) == 1 ? pending.Task : Task.FromResult(multiplexer));
        using var cancellation = new CancellationTokenSource();
        var abandonedWaiter = connection.GetMultiplexerAsync(cancellation.Token).AsTask();
        var failedConnectionTask = (Task<IConnectionMultiplexer>)typeof(RedisConnection)
            .GetField("_connectionTask", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(connection)!;

        cancellation.Cancel();
        Func<Task> cancelledWait = async () => await abandonedWaiter;
        await cancelledWait.Should().ThrowAsync<OperationCanceledException>();
        pending.SetException(new TimeoutException("late connection failure"));
        Func<Task> failedAttempt = async () => await failedConnectionTask;
        await failedAttempt.Should().ThrowAsync<TimeoutException>();

        var recovered = await connection.GetMultiplexerAsync();

        attempts.Should().Be(2);
        recovered.Should().BeSameAs(multiplexer);
    }

    [Fact]
    public async Task Disposing_during_an_inflight_connect_disposes_the_late_multiplexer_once()
    {
        var pending = new TaskCompletionSource<IConnectionMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (provider, _, _) = Build(open: _ => pending.Task);
        var connection = provider.GetRequiredService<RedisManager>().Connection("main");
        var connecting = connection.GetMultiplexerAsync().AsTask();

        await connection.DisposeAsync();
        var late = DispatchProxy.Create<IConnectionMultiplexer, CountingMultiplexer>();
        pending.SetResult(late);
        Func<Task> wait = async () => await connecting;
        await wait.Should().ThrowAsync<ObjectDisposedException>();

        ((CountingMultiplexer)(object)late).Disposed.Should().Be(1);
        provider.Dispose();
        ((CountingMultiplexer)(object)late).Disposed.Should().Be(1);
    }

    [Fact]
    public async Task A_disposed_connection_does_not_return_its_previously_opened_multiplexer()
    {
        var (provider, opener, _) = Build();
        await using var serviceProvider = provider;
        var connection = serviceProvider.GetRequiredService<RedisManager>().Connection("main");
        await connection.GetMultiplexerAsync();

        await connection.DisposeAsync();

        Func<Task> acquire = async () => await connection.GetMultiplexerAsync();
        await acquire.Should().ThrowAsync<ObjectDisposedException>();
        opener.Created.Should().ContainSingle().Which.Disposed.Should().Be(1);
    }

    [Fact]
    public void The_public_connection_contract_is_async_only()
    {
        typeof(IRedisConnection).GetProperty("Multiplexer").Should().BeNull();
        typeof(IRedisConnection).GetMethod("GetMultiplexerAsync")!.ReturnType.Should().Be(typeof(ValueTask<IConnectionMultiplexer>));
        typeof(IAsyncDisposable).IsAssignableFrom(typeof(IRedisConnection)).Should().BeTrue();
    }

    [Fact]
    public async Task Startup_warmup_opens_configured_connections_when_enabled()
    {
        var (provider, opener, _) = Build();
        var warmup = new RedisConnectionWarmupService(
            provider.GetRequiredService<RedisManager>(),
            provider.GetRequiredService<IOptionsMonitor<RedisOptions>>(),
            NullLogger<RedisConnectionWarmupService>.Instance);

        await warmup.StartAsync(CancellationToken.None);

        opener.Opened.Should().Equal("main-host:6379,password=secret-one", "other-host:6379");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_warmup_failure_is_suppressed_or_fails_fast_as_configured(bool failFast)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Redis:Default"] = "main",
            ["Redis:Stores:main:ConnectionString"] = "main-host:6379",
            ["Redis:ConnectOnStartup"] = "true",
            ["Redis:FailFastOnStartup"] = failFast.ToString()
        };
        var (provider, _, _) = Build(settings, _ => Task.FromException<IConnectionMultiplexer>(new TimeoutException("startup failed")));
        var warmup = new RedisConnectionWarmupService(
            provider.GetRequiredService<RedisManager>(),
            provider.GetRequiredService<IOptionsMonitor<RedisOptions>>(),
            NullLogger<RedisConnectionWarmupService>.Instance);

        if (failFast)
        {
            Func<Task> start = () => warmup.StartAsync(CancellationToken.None);
            await start.Should().ThrowAsync<TimeoutException>().WithMessage("startup failed");
        }
        else
        {
            await warmup.StartAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Startup_warmup_can_be_disabled_and_cancellation_propagates()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Redis:Default"] = "main",
            ["Redis:Stores:main:ConnectionString"] = "main-host:6379",
            ["Redis:ConnectOnStartup"] = "false",
            ["Redis:FailFastOnStartup"] = "true"
        };
        var (provider, opener, _) = Build(settings, _ => throw new InvalidOperationException("must not connect"));
        var warmup = new RedisConnectionWarmupService(
            provider.GetRequiredService<RedisManager>(),
            provider.GetRequiredService<IOptionsMonitor<RedisOptions>>(),
            NullLogger<RedisConnectionWarmupService>.Instance);

        await warmup.StartAsync(CancellationToken.None);
        opener.Opened.Should().BeEmpty();

        settings["Redis:ConnectOnStartup"] = "true";
        var cancelled = Build(settings);
        var cancelledWarmup = new RedisConnectionWarmupService(
            cancelled.Provider.GetRequiredService<RedisManager>(),
            cancelled.Provider.GetRequiredService<IOptionsMonitor<RedisOptions>>(),
            NullLogger<RedisConnectionWarmupService>.Instance);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Func<Task> start = () => cancelledWarmup.StartAsync(cancellation.Token);
        await start.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Startup_warmup_propagates_host_cancellation_when_connect_fails_concurrently()
    {
        using var cancellation = new CancellationTokenSource();
        var settings = new Dictionary<string, string?>
        {
            ["Redis:Default"] = "main",
            ["Redis:Stores:main:ConnectionString"] = "main-host:6379",
            ["Redis:ConnectOnStartup"] = "true"
        };
        var (provider, _, _) = Build(settings, _ =>
        {
            cancellation.Cancel();
            throw new TimeoutException("startup failed");
        });
        var warmup = new RedisConnectionWarmupService(
            provider.GetRequiredService<RedisManager>(),
            provider.GetRequiredService<IOptionsMonitor<RedisOptions>>(),
            NullLogger<RedisConnectionWarmupService>.Instance);

        Func<Task> start = () => warmup.StartAsync(cancellation.Token);

        await start.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Different_names_open_different_multiplexers_and_the_default_is_used_for_null()
    {
        var (provider, opener, _) = Build();
        var redis = provider.GetRequiredService<RedisManager>();

        (await redis.GetMultiplexerAsync("other")).Should().NotBeSameAs(await redis.GetMultiplexerAsync("main"));
        redis.Connection().Name.Should().Be("main");
        provider.GetRequiredService<IRedisConnection>().Should().BeSameAs(redis.Connection("main"));
        opener.Opened.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_same_connection_string_shares_one_multiplexer_and_never_appears_in_the_name()
    {
        var (provider, opener, _) = Build();
        var redis = provider.GetRequiredService<RedisManager>();
        const string text = "shared-host:6379,password=top-secret";

        var first = redis.FromConnectionString(text);
        var second = redis.FromConnectionString(text);
        var third = redis.FromConnectionString("another-host:6379");

        second.Should().BeSameAs(first);
        third.Should().NotBeSameAs(first);
        first.Name.Should().StartWith("implicit-").And.NotContain("top-secret").And.NotContain("shared-host");
        opener.Opened.Should().BeEmpty();
        await first.GetMultiplexerAsync();
        await third.GetMultiplexerAsync();
        opener.Opened.Should().Equal(text, "another-host:6379");
    }

    [Fact]
    public async Task Disposing_the_provider_disposes_every_multiplexer_exactly_once()
    {
        var (provider, opener, _) = Build();
        var redis = provider.GetRequiredService<RedisManager>();
        await redis.GetMultiplexerAsync("main");
        await redis.GetMultiplexerAsync("other");
        var implicitConnection = redis.FromConnectionString("x:6379");
        await redis.GetMultiplexerAsync(implicitConnection.Name);

        provider.Dispose();

        opener.Created.Should().HaveCount(3).And.OnlyContain(multiplexer => multiplexer.Disposed == 1);
    }

    [Fact]
    public void An_unknown_name_fails_with_the_name_and_the_available_names()
    {
        var (provider, _, _) = Build();

        var act = () => provider.GetRequiredService<RedisManager>().Connection("nope");

        act.Should().Throw<DriverNotRegisteredException>().WithMessage("*nope*main*");
    }

    [Fact]
    public async Task A_store_without_a_connection_string_fails_naming_the_store_only()
    {
        var (provider, _, _) = Build(new Dictionary<string, string?> { ["Redis:Default"] = "bad", ["Redis:Stores:bad:Other"] = "x" });

        var act = () => provider.GetRequiredService<RedisManager>().GetMultiplexerAsync("bad");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'bad'*ConnectionString*");
    }

    [Fact]
    public void Extend_adds_a_connection_at_run_time()
    {
        var (provider, _, _) = Build();
        var redis = provider.GetRequiredService<RedisManager>();
        var stub = new StubConnection("late");

        redis.Extend("late", _ => stub);

        redis.Connection("late").Should().BeSameAs(stub);
    }

    [Fact]
    public async Task Changing_a_connection_string_opens_a_new_multiplexer_and_keeps_the_old_one_until_the_manager_is_disposed()
    {
        var (provider, opener, configuration) = Build();
        var redis = provider.GetRequiredService<RedisManager>();
        var old = await redis.GetMultiplexerAsync("main");

        configuration["Redis:Stores:main:ConnectionString"] = "moved-host:6379";
        configuration.Reload();
        var current = await redis.GetMultiplexerAsync("main");

        current.Should().NotBeSameAs(old);
        opener.Opened.Should().Equal("main-host:6379,password=secret-one", "moved-host:6379");
        opener.Created[0].Disposed.Should().Be(0);
        provider.Dispose();
        opener.Created.Should().OnlyContain(multiplexer => multiplexer.Disposed == 1);
    }

    [Fact]
    public async Task Reload_during_connect_disposes_the_late_multiplexer_and_uses_current_settings()
    {
        var pending = new TaskCompletionSource<IConnectionMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = new List<string>();
        var late = DispatchProxy.Create<IConnectionMultiplexer, CountingMultiplexer>();
        var (provider, _, configuration) = Build(open: options =>
        {
            var endpoint = options.EndPoints.Single().ToString()!.Replace("Unspecified/", string.Empty, StringComparison.Ordinal);
            lock (opened) opened.Add(endpoint);
            return endpoint == "main-host:6379"
                ? pending.Task
                : Task.FromResult(DispatchProxy.Create<IConnectionMultiplexer, CountingMultiplexer>());
        });
        var redis = provider.GetRequiredService<RedisManager>();

        var inFlight = redis.GetMultiplexerAsync("main");
        inFlight.IsCompleted.Should().BeFalse();
        configuration["Redis:Stores:main:ConnectionString"] = "moved-host:6379";
        configuration.Reload();

        var current = await redis.GetMultiplexerAsync("main");
        pending.SetResult(late);
        var old = await inFlight;

        opened.Should().Equal("main-host:6379", "moved-host:6379");
        old.Should().BeSameAs(late);
        old.Should().NotBeSameAs(current);
        ((CountingMultiplexer)(object)late).Disposed.Should().Be(0);
        provider.Dispose();
        ((CountingMultiplexer)(object)late).Disposed.Should().Be(1);
        ((CountingMultiplexer)(object)current).Disposed.Should().Be(1);
    }

    [Fact]
    public async Task An_unrelated_configuration_change_keeps_the_open_multiplexers()
    {
        var (provider, opener, configuration) = Build();
        var redis = provider.GetRequiredService<RedisManager>();
        var first = await redis.GetMultiplexerAsync("main");

        configuration["Unrelated:Key"] = "value";
        configuration.Reload();

        (await redis.GetMultiplexerAsync("main")).Should().BeSameAs(first);
        opener.Opened.Should().ContainSingle();
    }

    [Fact]
    public async Task A_store_added_by_configuration_reload_is_registered_but_connects_lazily()
    {
        var (provider, opener, configuration) = Build(new Dictionary<string, string?>
        {
            ["Redis:Default"] = "main",
            ["Redis:Stores:main:ConnectionString"] = "main-host:6379"
        });
        var redis = provider.GetRequiredService<RedisManager>();
        await redis.GetMultiplexerAsync("main");

        configuration["Redis:Stores:late:ConnectionString"] = "late-host:6379";
        configuration.Reload();
        var late = redis.Connection("late");
        opener.Opened.Should().ContainSingle().Which.Should().Be("main-host:6379");

        await late.GetMultiplexerAsync();
        opener.Opened.Should().Equal("main-host:6379", "late-host:6379");
    }

    [Fact]
    public void A_blank_connection_string_is_refused()
    {
        var (provider, _, _) = Build();

        ((Action)(() => provider.GetRequiredService<RedisManager>().FromConnectionString(" "))).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("implicit-main")]
    [InlineData("IMPLICIT-main")]
    public void Configured_stores_starting_with_the_implicit_prefix_are_refused(string storeName)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Redis:Stores:{storeName}:ConnectionString"] = "main-host:6379"
        }).Build();
        var services = new ServiceCollection();

        var act = () => services.AddNaravelRedis(configuration);

        act.Should().Throw<InvalidOperationException>().WithMessage("*implicit-*reserved*");
    }

    [Fact]
    public async Task FromConnectionString_avoids_colliding_with_an_extended_implicit_name()
    {
        const string text = "collision-host:6379,password=secret";
        var baseName = RedisManager.ImplicitPrefix + Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
        var (provider, opener, _) = Build();
        using var _ = provider;
        var redis = provider.GetRequiredService<RedisManager>();
        var custom = new StubConnection(baseName);
        redis.Extend(baseName, _ => custom);

        var resolved = redis.FromConnectionString(text);

        resolved.Should().NotBeSameAs(custom);
        resolved.Name.Should().StartWith(baseName + "-");
        redis.FromConnectionString(text).Should().BeSameAs(resolved);
        await redis.GetMultiplexerAsync(resolved.Name);
        opener.Opened.Should().Equal(text);
    }

    [Fact]
    public async Task Redis_registration_and_reload_fingerprint_do_not_retain_raw_connection_strings()
    {
        var raw = new string("secret-host:6379,password=secret".ToCharArray());
        var (provider, _, _) = Build();
        using var _ = provider;
        var redis = provider.GetRequiredService<RedisManager>();
        var connection = redis.FromConnectionString(raw);
        await connection.GetMultiplexerAsync();
        var registry = provider.GetRequiredService<IDriverRegistry<IRedisConnection>>();
        var entries = registry.GetType().GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(registry)!;
        var pair = ((System.Collections.IEnumerable)entries)
            .Cast<object>()
            .Single(candidate => (string)candidate.GetType().GetProperty("Key")!.GetValue(candidate)! == connection.Name);
        var entry = pair.GetType().GetProperty("Value")!.GetValue(pair)!;
        var factory = (Delegate)entry.GetType().GetProperty("Sync")!.GetValue(entry)!;

        ContainsReference(factory.Target, raw, new HashSet<object>(ReferenceEqualityComparer.Instance), 6).Should().BeFalse();
        var implicitNames = typeof(RedisManager).GetField("_implicitNames", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(redis)!;
        ContainsReference(implicitNames, raw, new HashSet<object>(ReferenceEqualityComparer.Instance), 6).Should().BeFalse();

        var managerBase = typeof(RedisManager).BaseType!;
        var fingerprint = (string)managerBase.GetField("_storesFingerprint", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(redis)!;
        fingerprint.Should().NotContain("main-host:6379,password=secret-one")
            .And.NotContain("main-host:6379")
            .And.NotContain("secret-one");
    }

    private static bool ContainsReference(object? value, string target, HashSet<object> visited, int depth)
    {
        if (value is string text) return string.Equals(text, target, StringComparison.Ordinal);
        if (value is null || depth == 0 || value.GetType().IsPrimitive || value.GetType().IsEnum) return false;
        if (!value.GetType().IsValueType && !visited.Add(value)) return false;

        if (value is System.Collections.IEnumerable enumerable)
        {
            foreach (var item in enumerable)
                if (ContainsReference(item, target, visited, depth - 1)) return true;
        }

        for (var type = value.GetType(); type is not null; type = type.BaseType)
        {
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (field.IsStatic) continue;
                if (ContainsReference(field.GetValue(value), target, visited, depth - 1)) return true;
            }
        }

        return false;
    }

    private sealed class StubConnection(string name) : IRedisConnection
    {
        public string Name => name;

        public ValueTask<IConnectionMultiplexer> GetMultiplexerAsync(CancellationToken ct = default) =>
            ValueTask.FromException<IConnectionMultiplexer>(new NotSupportedException());

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
