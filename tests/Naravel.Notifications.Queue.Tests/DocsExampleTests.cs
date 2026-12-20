using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Naravel.Queue.Extensions;
using Naravel.Queue.Memory;
using Naravel.Tests.Shared;

namespace Naravel.Notifications.Queue.Tests;

public sealed class DocsExampleTests
{
    [Fact]
    public async Task The_quickstart_configuration_binds_and_the_memory_worker_runs_the_handler()
    {
        using var json = DocSnippets.OpenJsonBlock("Notifications.Queue");
        using var document = JsonDocument.Parse(json);
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        Flatten(document.RootElement, null);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddQueue(configuration).AddMemoryDriver(configuration);
        services.AddNaravelNotificationQueue();

        QueuePayload? received = null;
        services.AddQueuedNotification<QueuePayload>("invoice.ready", (payload, _, _) =>
        {
            received = payload;
            return Task.CompletedTask;
        });
        services.AddQueueWorker(options =>
        {
            options.Connection = "notify-docs";
            options.Queues = ["default"];
            options.Rest = TimeSpan.FromMilliseconds(10);
        });

        await using var provider = services.BuildServiceProvider();
        var workers = provider.GetServices<IHostedService>().ToArray();
        foreach (var worker in workers)
            await worker.StartAsync(CancellationToken.None);

        configuration["NaravelQueue:Default"].Should().Be("notify-docs");
        configuration["NaravelQueue:Stores:notify-docs:Driver"].Should().Be("memory");
        try
        {
            await provider.GetRequiredService<INotificationQueue>().QueueAsync("invoice.ready", new QueuePayload(7));
            for (var i = 0; i < 100 && received is null; i++)
                await Task.Delay(10);
            received.Should().Be(new QueuePayload(7));
        }
        finally
        {
            foreach (var worker in workers)
                await worker.StopAsync(CancellationToken.None);
        }

        void Flatten(JsonElement element, string? path)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                    Flatten(property.Value, path is null ? property.Name : $"{path}:{property.Name}");
            }
            else
            {
                values[path!] = element.GetRawText().Trim('"');
            }
        }
    }

    public sealed record QueuePayload(int InvoiceId);
}
