using Aer.ConsistentHash.Abstractions;
using Aer.Memcached;
using Aer.Memcached.Client;
using Aer.Memcached.Client.CacheSync;
using Aer.Memcached.Client.Config;
using Aer.Memcached.Client.Interfaces;
using Aer.Memcached.Client.Serializers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Naravel.Cache.Memcached;

internal sealed class NaravelMemcachedClient : MemcachedClient<Pod>, IAsyncDisposable
{
    private readonly ICommandExecutor<Pod> _commandExecutor;
    private readonly INodeLocator<Pod> _nodeLocator;
    private readonly Pod[] _configuredNodes;

    public NaravelMemcachedClient(
        INodeLocator<Pod> nodeLocator,
        ICommandExecutor<Pod> commandExecutor,
        IExpirationCalculator expirationCalculator,
        ICacheSynchronizer cacheSynchronizer,
        BinarySerializer binarySerializer,
        ILogger<MemcachedClient<Pod>> logger,
        IOptions<MemcachedConfiguration> memcachedConfiguration,
        IOptionsMonitor<MemcachedConfiguration.RuntimeConfiguration> runtimeConfiguration)
        : base(
            nodeLocator,
            commandExecutor,
            expirationCalculator,
            cacheSynchronizer,
            binarySerializer,
            logger,
            memcachedConfiguration,
            runtimeConfiguration)
    {
        _nodeLocator = nodeLocator;
        _commandExecutor = commandExecutor;
        _configuredNodes = memcachedConfiguration.Value.Servers?
            .Select(server => new Pod(server.IpAddress, server.Port))
            .ToArray() ?? [];
    }

    public ValueTask DisposeAsync()
    {
        _commandExecutor.RemoveSocketPoolForNodes(_configuredNodes.Concat(_nodeLocator.GetAllNodes()));
        return ValueTask.CompletedTask;
    }
}
