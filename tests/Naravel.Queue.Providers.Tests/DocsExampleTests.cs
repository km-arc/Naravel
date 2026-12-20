using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Naravel.Queue;
using Naravel.Queue.Database;
using Naravel.Queue.Extensions;
using Naravel.Queue.Kafka;
using Naravel.Queue.Options;
using Naravel.Queue.RabbitMQ;
using Naravel.Queue.Redis;
using Naravel.Tests.Shared;

namespace Naravel.Queue.Providers.Tests;

public sealed class DocsExampleTests
{
    private sealed class QueueDocsDbContext(DbContextOptions<QueueDocsDbContext> options) : DbContext(options)
    {
    }

    private static IConfigurationRoot ReadPage(string packageName)
    {
        using var json = DocSnippets.OpenJsonBlock(packageName);
        return new ConfigurationBuilder().AddJsonStream(json).Build();
    }

    [Fact]
    public async Task Database_quickstart_binds_its_page_json_without_opening_a_connection()
    {
        var configuration = ReadPage("Queue.Database");

        var services = new ServiceCollection();
        services.AddDbContextFactory<QueueDocsDbContext>(options => options.UseSqlite("Data Source=:memory:"));
        services.AddQueue(configuration);
        services.AddDatabaseDriver<QueueDocsDbContext>(configuration);

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<QueueOptions>>().Value;
        var defaultName = options.Default;
        defaultName.Should().Be("db");
        options.Stores[defaultName]["Driver"].Should().Be("database");
        var manager = provider.GetRequiredService<QueueManager>();
        manager.DefaultConnectionName.Should().Be(defaultName);
        var driver = manager.Connection().Should().BeOfType<DatabaseQueueDriver<QueueDocsDbContext>>().Subject;
        driver.VisibilityTimeout.Should().Be(TimeSpan.FromSeconds(300));
    }

    [Fact]
    public async Task Redis_quickstart_binds_its_page_json_without_opening_a_connection()
    {
        var configuration = ReadPage("Queue.Redis");
        var services = new ServiceCollection();
        services.AddQueue(configuration).AddRedisDriver(configuration);

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<QueueOptions>>().Value;
        var defaultName = options.Default;
        defaultName.Should().Be("redis");
        var store = options.Stores[defaultName];
        store["Driver"].Should().Be("redis");
        store["ConnectionString"].Should().Be("localhost:6379");
        var visibilityTimeout = store["VisibilityTimeoutSeconds"];
        visibilityTimeout.Should().Be("300");
        var manager = provider.GetRequiredService<QueueManager>();
        manager.DefaultConnectionName.Should().Be(defaultName);
        var driver = manager.Connection().Should().BeOfType<RedisQueueDriver>().Subject;
        driver.VisibilityTimeout.Should().Be(TimeSpan.FromSeconds(double.Parse(visibilityTimeout!)));
    }

    [Fact]
    public async Task RabbitMq_quickstart_binds_its_page_json_without_opening_a_connection()
    {
        var configuration = ReadPage("Queue.RabbitMQ");
        var services = new ServiceCollection();
        services.AddQueue(configuration).AddRabbitMqDriver(configuration);

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<QueueOptions>>().Value;
        var defaultName = options.Default;
        defaultName.Should().Be("rabbit");
        var store = options.Stores[defaultName];
        store["Driver"].Should().Be("rabbitmq");
        store["HostName"].Should().Be("localhost");
        store["Port"].Should().Be("5672");
        var manager = provider.GetRequiredService<QueueManager>();
        manager.DefaultConnectionName.Should().Be(defaultName);
        manager.Connection().Should().BeOfType<RabbitMqQueueDriver>();
    }

    [Fact]
    public async Task Kafka_quickstart_binds_its_page_json_without_opening_a_broker()
    {
        var configuration = ReadPage("Queue.Kafka");
        configuration["NaravelQueue:Stores:kafka:BootstrapServers"].Should().Be("localhost:9092");
        var services = new ServiceCollection();
        services.AddQueue(configuration).AddKafkaDriver(configuration);

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<QueueOptions>>().Value;
        var defaultName = options.Default;
        defaultName.Should().Be("kafka");
        var store = options.Stores[defaultName];
        store["Driver"].Should().Be("kafka");
        store["BootstrapServers"].Should().Be("localhost:9092");
        store["GroupId"].Should().Be("netqueue-workers");
        var manager = provider.GetRequiredService<QueueManager>();
        manager.DefaultConnectionName.Should().Be(defaultName);
        manager.Connection().Should().BeOfType<KafkaQueueDriver>();
    }
}
