using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Naravel.Mail;
using Naravel.Mail.Queue;
using Naravel.Mail.Transports;
using Naravel.Queue.Extensions;
using Naravel.Queue.Memory;
using Naravel.Tests.Shared;

namespace Naravel.Mail.Queue.Tests;

public sealed class DocsExampleTests
{
    [Fact]
    public async Task The_quickstart_uses_the_page_configuration_and_delivers_through_the_memory_worker()
    {
        var configuration = ReadPageConfiguration();
        configuration["NaravelQueue:Default"].Should().Be("mail");
        configuration["NaravelQueue:Stores:mail:Driver"].Should().Be("memory");
        configuration["Mail:Default"].Should().Be("array");
        configuration["Mail:From"].Should().Be("app@example.com");
        configuration["Mail:Mailers:array:Driver"].Should().Be("array");
        var connection = $"mail-docs-{Guid.NewGuid():N}";
        configuration["NaravelQueue:Default"] = connection;
        configuration[$"NaravelQueue:Stores:{connection}:Driver"] = "memory";

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddQueue(configuration).AddMemoryDriver(configuration);
        services.AddNaravelMail(configuration);
        services.AddNaravelMailQueue();
        services.AddQueueWorker(options =>
        {
            options.Connection = connection;
            options.Queues = ["default"];
            options.Rest = TimeSpan.FromMilliseconds(10);
        });
        await using var provider = services.BuildServiceProvider();
        var placement = provider.GetRequiredService<IOptions<MailQueueOptions>>().Value;
        placement.Connection.Should().BeNull();
        placement.Queue.Should().BeNull();
        var workers = provider.GetServices<IHostedService>().ToArray();
        foreach (var worker in workers) await worker.StartAsync(CancellationToken.None);

        try
        {
            var manager = provider.GetRequiredService<MailManager>();
            await manager.Mailer("array").To("ada@example.com").QueueAsync(new WelcomeMail());

            var transport = (ArrayMailTransport)await manager.DriverAsync("array");
            (await WaitUntilAsync(() => transport.Sent.Count == 1)).Should().BeTrue();
            transport.Sent.Should().ContainSingle().Which.Subject.Should().Be("Welcome");
            transport.Sent[0].To.Should().Equal("ada@example.com");
        }
        finally
        {
            foreach (var worker in workers) await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task QueueAsync_without_the_adapter_throws_the_documented_installation_message()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Mail:From"] = "app@example.com" })
            .Build();
        var services = new ServiceCollection();
        services.AddNaravelMail(configuration);
        await using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IMailer>().To("ada@example.com").QueueAsync(new WelcomeMail());

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("No mail queue adapter is registered. Install Naravel.Mail.Queue and call services.AddNaravelMailQueue(), or use SendAsync.");
    }

    [Fact]
    public void Queue_placement_options_are_bound_by_the_registration_method()
    {
        var services = new ServiceCollection();
        services.AddNaravelMailQueue(options =>
        {
            options.Connection = "mail";
            options.Queue = "outbound";
        });
        using var provider = services.BuildServiceProvider();
        var placement = provider.GetRequiredService<IOptions<MailQueueOptions>>().Value;

        placement.Connection.Should().Be("mail");
        placement.Queue.Should().Be("outbound");
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }

        return condition();
    }

    private static IConfigurationRoot ReadPageConfiguration()
    {
        using var json = DocSnippets.OpenJsonBlock("Mail.Queue");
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
