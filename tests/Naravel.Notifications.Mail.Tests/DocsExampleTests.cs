using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Naravel.Mail;
using Naravel.Mail.Transports;
using Naravel.Notifications;
using Naravel.Notifications.Mail;
using Naravel.Tests.Shared;

namespace Naravel.Notifications.Mail.Tests;

public sealed class DocsExampleTests
{
    [Fact]
    public async Task The_quickstart_configuration_binds_and_delivers_through_the_array_mailer()
    {
        using var json = DocSnippets.OpenJsonBlock("Notifications.Mail");
        using var document = JsonDocument.Parse(json);
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        Flatten(document.RootElement, null);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNaravelNotifications();
        services.AddNaravelMail(configuration);
        services.AddMailNotificationChannel<InvoiceReady>(
            c => c.GetRecipient<User>().Email,
            n => new InvoiceMail(n));

        await using var provider = services.BuildServiceProvider();

        configuration["Mail:Default"].Should().Be("array");
        configuration["Mail:From"].Should().Be("app@example.com");
        await provider.GetRequiredService<INotificationSender>().SendAsync(
            new User("ada@example.com"), new InvoiceReady(7), ["mail"]);

        var transport = (ArrayMailTransport)await provider.GetRequiredService<MailManager>().DriverAsync("array");
        transport.Sent.Should().ContainSingle();
        transport.Sent[0].To.Should().Equal("ada@example.com");

        void Flatten(JsonElement element, string? path)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                    Flatten(property.Value, path is null ? property.Name : $"{path}:{property.Name}");
            }
            else
            {
                values[path!] = element.ValueKind switch
                {
                    JsonValueKind.String => element.GetString(),
                    JsonValueKind.Number => element.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Null => null,
                    _ => element.GetRawText()
                };
            }
        }
    }
}
