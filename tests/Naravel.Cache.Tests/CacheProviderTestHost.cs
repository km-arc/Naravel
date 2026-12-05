using Aer.ConsistentHash.Abstractions;
using Aer.Memcached;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Naravel.Cache.Tests;

internal sealed class CacheProviderTestHost(IHost host) : IAsyncDisposable
{
    public IServiceProvider Services => host.Services;

    public static async Task<CacheProviderTestHost> StartAsync(Action<IServiceCollection> configureServices)
    {
        ArgumentNullException.ThrowIfNull(configureServices);
        var host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                configureServices(services);
            })
            .Build();
        await host.StartAsync();
        return new CacheProviderTestHost(host);
    }

    public async Task WaitForMemcachedNodesAsync(CancellationToken cancellationToken = default)
    {
        var locator = Services.GetRequiredService<INodeLocator<Pod>>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            while (locator.GetAllNodes() is not { Length: > 0 })
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out waiting for the Memcached node locator to populate.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await host.StopAsync().ConfigureAwait(false);
        if (host is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else
        {
            host.Dispose();
        }
    }
}
