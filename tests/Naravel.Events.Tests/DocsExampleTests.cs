using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Naravel.Events.Testing;
using Naravel.Queue.Extensions;
using Naravel.Queue.Memory;
using Naravel.Tests.Shared;

namespace Naravel.Events.Tests.DocsExample;

// Runs the quickstart and task examples in docs/en/events.md and docs/nuget/Naravel.Events.md.
public sealed record OrderPaid(string OrderId, decimal Total);

public sealed class ReadModel
{
    public List<string> Paid { get; } = [];
}

public sealed class AuditLog
{
    public List<string> Lines { get; } = [];
}

public sealed class WriteAuditLine(AuditLog log) : IEventListener<OrderPaid>
{
    public Task HandleAsync(OrderPaid evt, EventDispatchContext context, CancellationToken cancellationToken = default)
    {
        log.Lines.Add($"audit: order {evt.OrderId} paid, total {evt.Total}");
        return Task.CompletedTask;
    }
}

public sealed class Mailer
{
    public TaskCompletionSource<string> Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class UpdateOrderReadModel(ReadModel readModel) : IEventListener<OrderPaid>
{
    public Task HandleAsync(OrderPaid evt, EventDispatchContext context, CancellationToken cancellationToken = default)
    {
        lock (readModel.Paid) readModel.Paid.Add(evt.OrderId);
        return Task.CompletedTask;
    }
}

public sealed class SendReceipt(Mailer mailer) : IQueuedEventListener<OrderPaid>
{
    public Task HandleAsync(OrderPaid evt, EventDispatchContext context, CancellationToken cancellationToken = default)
    {
        mailer.Sent.TrySetResult(evt.OrderId);
        return Task.CompletedTask;
    }
}

public sealed class RejectFraudulentOrders : IEventListener<OrderPaid>
{
    public Task HandleAsync(OrderPaid evt, EventDispatchContext context, CancellationToken cancellationToken = default)
    {
        if (evt.Total > 100_000m) context.Stop();
        return Task.CompletedTask;
    }
}

public sealed class CheckoutService(IEventDispatcher events)
{
    public Task PayAsync(string id, decimal total, CancellationToken ct = default) =>
        events.DispatchAsync(new OrderPaid(id, total), ct);
}

public sealed class DocsExampleTests
{
    [Fact]
    public async Task The_quickstart_dispatches_to_the_registered_listener()
    {
        var log = new AuditLog();
        var services = new ServiceCollection();
        services.AddSingleton(log);
        services.AddNaravelEvents();
        services.AddScoped<IEventListener<OrderPaid>, WriteAuditLine>();

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IEventDispatcher>()
            .DispatchAsync(new OrderPaid("order-7", 42m));

        log.Lines.Should().ContainSingle().Which.Should().Be("audit: order order-7 paid, total 42");
    }

    [Fact]
    public async Task Inline_listener_runs_before_dispatch_returns_and_queued_listener_runs_on_the_worker()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NaravelQueue:Default"] = "events",
            ["NaravelQueue:Stores:events:Driver"] = "memory",
        }).Build();
        var readModel = new ReadModel();
        var mailer = new Mailer();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(readModel);
        services.AddSingleton(mailer);
        services.AddNaravelEvents();
        services.AddScoped<IEventListener<OrderPaid>, UpdateOrderReadModel>();
        services.AddQueue(configuration).AddMemoryDriver(configuration);
        services.AddNaravelEventsQueue();
        services.AddQueuedEventListener<OrderPaid, SendReceipt>("order-paid.receipt");
        services.AddQueueWorker();

        await using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().ToList();
        foreach (var service in hosted) await service.StartAsync(CancellationToken.None);
        try
        {
            using var scope = provider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IEventDispatcher>().DispatchAsync(new OrderPaid("order-1", 42m));

            readModel.Paid.Should().Contain("order-1");
            var sent = await mailer.Sent.Task.WaitAsync(TimeSpan.FromSeconds(10));
            sent.Should().Be("order-1");
        }
        finally
        {
            foreach (var service in hosted) await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task The_events_queue_quickstart_uses_the_page_configuration_and_runs_on_the_memory_worker()
    {
        var configuration = ReadPageConfiguration();
        configuration["NaravelQueue:Default"].Should().Be("events");
        configuration["NaravelQueue:Stores:events:Driver"].Should().Be("memory");
        var connection = $"events-docs-{Guid.NewGuid():N}";
        configuration["NaravelQueue:Default"] = connection;
        configuration[$"NaravelQueue:Stores:{connection}:Driver"] = "memory";
        var mailer = new Mailer();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(mailer);
        services.AddQueue(configuration).AddMemoryDriver(configuration);
        services.AddNaravelEventsQueue();
        services.AddQueuedEventListener<OrderPaid, SendReceipt>("order-paid.receipt");
        services.AddQueueWorker(options =>
        {
            options.Connection = connection;
            options.Queues = ["default"];
            options.Rest = TimeSpan.FromMilliseconds(10);
        });

        await using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().ToList();
        foreach (var service in hosted) await service.StartAsync(CancellationToken.None);
        try
        {
            using var scope = provider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IEventDispatcher>()
                .DispatchAsync(new OrderPaid("order-2", 42m));

            (await mailer.Sent.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be("order-2");
        }
        finally
        {
            foreach (var service in hosted) await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Stop_skips_the_listeners_registered_after_it()
    {
        var readModel = new ReadModel();
        var services = new ServiceCollection();
        services.AddSingleton(readModel);
        services.AddNaravelEvents();
        services.AddScoped<IEventListener<OrderPaid>, RejectFraudulentOrders>();
        services.AddScoped<IEventListener<OrderPaid>, UpdateOrderReadModel>();

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var events = scope.ServiceProvider.GetRequiredService<IEventDispatcher>();

        await events.DispatchAsync(new OrderPaid("big", 200_000m));
        await events.DispatchAsync(new OrderPaid("small", 5m));

        readModel.Paid.Should().Equal("small");
    }

    [Fact]
    public async Task EventFake_records_the_dispatched_event()
    {
        var events = new EventFake();

        FluentActions.Invoking(() => events.AssertDispatched<OrderPaid>())
            .Should().Throw<InvalidOperationException>()
            .WithMessage("No OrderPaid event was dispatched.");

        await new CheckoutService(events).PayAsync("order-7", 42m);

        events.AssertDispatched<OrderPaid>().OrderId.Should().Be("order-7");
        events.AssertDispatched<OrderPaid>(1);
    }

    private static IConfigurationRoot ReadPageConfiguration()
    {
        using var json = DocSnippets.OpenJsonBlock("Events.Queue");
        using var document = JsonDocument.Parse(json);
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        Flatten(document.RootElement, null);
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        void Flatten(JsonElement element, string? path)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    Flatten(property.Value, path is null ? property.Name : $"{path}:{property.Name}");
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    Flatten(item, $"{path}:{index++}");
                }
            }
            else if (path is not null)
            {
                values[path] = element.ValueKind == JsonValueKind.Null ? null : element.ToString();
            }
        }
    }
}
