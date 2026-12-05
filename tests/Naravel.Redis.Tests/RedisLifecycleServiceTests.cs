using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Naravel.Redis;
using Naravel.Testing;
using StackExchange.Redis;

namespace Naravel.Redis.Tests;

public sealed class RedisLifecycleServiceTests
{
    [ServiceFact("NARAVEL_TEST_REDIS")]
    public async Task GetMultiplexerAsync_connects_to_the_configured_real_server()
    {
        await using var provider = BuildProvider(TestEndpoint);
        var connection = provider.GetRequiredService<RedisManager>().Connection("service");

        var multiplexer = await connection.GetMultiplexerAsync();

        multiplexer.IsConnected.Should().BeTrue();
    }

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public async Task A_failed_connection_retries_after_the_same_endpoint_becomes_reachable()
    {
        var (host, port) = ParseEndpoint(TestEndpoint);
        var unavailablePort = GetAvailablePort();
        var connectionString = $"127.0.0.1:{unavailablePort},abortConnect=true,connectTimeout=500,connectRetry=0,syncTimeout=1000";
        await using var provider = BuildProvider(connectionString);
        var connection = provider.GetRequiredService<RedisManager>().Connection("service");

        Func<Task> firstAttempt = async () => await connection.GetMultiplexerAsync();
        await firstAttempt.Should().ThrowAsync<RedisConnectionException>();

        var proxy = await TcpRedisProxy.StartAsync(unavailablePort, host, port);
        try
        {
            var recovered = await connection.GetMultiplexerAsync();
            recovered.IsConnected.Should().BeTrue();
        }
        finally
        {
            await connection.DisposeAsync();
            await proxy.DisposeAsync();
        }
    }

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public async Task Concurrent_first_calls_share_one_real_multiplexer()
    {
        await using var provider = BuildProvider(TestEndpoint);
        var connection = provider.GetRequiredService<RedisManager>().Connection("service");

        var multiplexers = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => connection.GetMultiplexerAsync().AsTask()));

        multiplexers.Should().OnlyContain(multiplexer => ReferenceEquals(multiplexer, multiplexers[0]));
        multiplexers[0].IsConnected.Should().BeTrue();
    }

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public async Task Disposing_during_a_gated_real_connect_disposes_the_late_multiplexer()
    {
        var connectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IConnectionMultiplexer? created = null;
        var provider = BuildProvider(TestEndpoint, async options =>
        {
            connectStarted.TrySetResult();
            await allowConnect.Task;
            created = await ConnectionMultiplexer.ConnectAsync(options);
            return created;
        });
        var connection = provider.GetRequiredService<RedisManager>().Connection("service");

        try
        {
            var acquisition = connection.GetMultiplexerAsync().AsTask();
            await connectStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await connection.DisposeAsync();
            allowConnect.TrySetResult();

            Func<Task> wait = async () => await acquisition;
            await wait.Should().ThrowAsync<ObjectDisposedException>();
            created.Should().NotBeNull();
            created!.IsConnected.Should().BeFalse();
        }
        finally
        {
            allowConnect.TrySetResult();
            await provider.DisposeAsync();
        }
    }

    [ServiceFact("NARAVEL_TEST_REDIS")]
    public async Task FromConnectionString_does_not_connect_until_first_use()
    {
        var attempts = 0;
        await using var provider = BuildProvider(TestEndpoint, async options =>
        {
            Interlocked.Increment(ref attempts);
            return await ConnectionMultiplexer.ConnectAsync(options);
        });
        var connection = provider.GetRequiredService<RedisManager>().FromConnectionString(TestEndpoint);

        attempts.Should().Be(0);
        (await connection.GetMultiplexerAsync()).IsConnected.Should().BeTrue();
        attempts.Should().Be(1);
    }

    private static string TestEndpoint =>
        Environment.GetEnvironmentVariable("NARAVEL_TEST_REDIS")
        ?? throw new InvalidOperationException("NARAVEL_TEST_REDIS is required for this integration test.");

    private static ServiceProvider BuildProvider(
        string connectionString,
        Func<ConfigurationOptions, Task<IConnectionMultiplexer>>? opener = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Redis:Default"] = "service",
            ["Redis:ConnectOnStartup"] = "false",
            ["Redis:Stores:service:ConnectionString"] = connectionString,
        }).Build();
        var services = new ServiceCollection();
        if (opener is not null)
        {
            services.AddSingleton(opener);
        }

        services.AddNaravelRedis(configuration);
        return services.BuildServiceProvider();
    }

    private static (string Host, int Port) ParseEndpoint(string value)
    {
        var options = ConfigurationOptions.Parse(value);
        var endpoint = options.EndPoints.Should().ContainSingle().Subject;
        return endpoint switch
        {
            DnsEndPoint dns => (dns.Host, dns.Port),
            IPEndPoint ip => (ip.Address.ToString(), ip.Port),
            _ => throw new InvalidOperationException($"Unsupported Redis test endpoint type '{endpoint.GetType().Name}'."),
        };
    }

    private static int GetAvailablePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class TcpRedisProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly string _targetHost;
        private readonly int _targetPort;
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<TcpClient, byte> _clients = new();
        private readonly ConcurrentBag<Task> _relays = new();
        private readonly Task _acceptLoop;

        private TcpRedisProxy(int port, string targetHost, int targetPort)
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _targetHost = targetHost;
            _targetPort = targetPort;
            _listener.Start();
            _acceptLoop = AcceptClientsAsync();
        }

        public static Task<TcpRedisProxy> StartAsync(int port, string targetHost, int targetPort) =>
            Task.FromResult(new TcpRedisProxy(port, targetHost, targetPort));

        private async Task AcceptClientsAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    return;
                }
                catch (SocketException) when (_stop.IsCancellationRequested)
                {
                    return;
                }

                _clients.TryAdd(client, 0);
                _relays.Add(RelayClientAsync(client, _stop.Token));
            }
        }

        private async Task RelayClientAsync(TcpClient client, CancellationToken cancellationToken)
        {
            try
            {
                using (client)
                using (var upstream = new TcpClient())
                {
                    await upstream.ConnectAsync(_targetHost, _targetPort, cancellationToken);
                    using var link = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var upload = CopyAsync(client.GetStream(), upstream.GetStream(), link.Token);
                    var download = CopyAsync(upstream.GetStream(), client.GetStream(), link.Token);
                    await Task.WhenAny(upload, download);
                    link.Cancel();
                    await Task.WhenAll(upload, download);
                }
            }
            catch (Exception exception) when (exception is IOException or SocketException
                or ObjectDisposedException or OperationCanceledException)
            {
            }
            finally
            {
                _clients.TryRemove(client, out _);
            }
        }

        private static async Task CopyAsync(NetworkStream source, NetworkStream destination, CancellationToken cancellationToken)
        {
            try
            {
                await source.CopyToAsync(destination, cancellationToken);
            }
            catch (IOException)
            {
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            foreach (var client in _clients.Keys)
            {
                client.Dispose();
            }

            await _acceptLoop;
            await Task.WhenAll(_relays.ToArray());
            _stop.Dispose();
        }
    }
}
