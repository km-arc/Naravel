using System.Text.Json;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Naravel.Mail;
using Naravel.Mail.Smtp;
using Naravel.Tests.Shared;

namespace Naravel.Mail.Smtp.Tests;

public sealed class DocsExampleTests
{
    private sealed class WelcomeMail : Mailable
    {
        public override MailMessage Build(MailBuilder mail) =>
            mail.Subject("Welcome").Text("Hello").Build();
    }

    [Fact]
    public void The_quickstart_binds_the_page_configuration_without_connecting()
    {
        var configuration = ReadPageConfiguration();
        configuration["Mail:Default"].Should().Be("relay");
        configuration["Mail:From"].Should().Be("app@example.com");
        configuration["Mail:Mailers:relay:Driver"].Should().Be("smtp");
        configuration["Mail:Mailers:relay:Host"].Should().Be("smtp.example.com");
        configuration["Mail:Mailers:relay:Port"].Should().Be("587");
        configuration["Mail:Mailers:relay:Security"].Should().Be("StartTls");
        configuration["Mail:Mailers:relay:Username"].Should().Be("app");
        configuration["Mail:Mailers:relay:Timeout"].Should().Be("30");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNaravelMail(configuration);
        services.AddNaravelMailSmtp(configuration);
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptionsMonitor<MailOptions>>().CurrentValue;
        options.Default.Should().Be("relay");
        options.From.Should().Be("app@example.com");
        provider.GetRequiredService<MailManager>().Driver("relay").Should().BeOfType<SmtpMailTransport>();
    }

    [Fact]
    public void Smtp_security_defaults_to_starttls_and_supports_implicit_tls_and_explicit_cleartext()
    {
        var options = new SmtpMailOptions();
        var implicitTls = new SmtpMailOptions { Security = SmtpSecurity.SslOnConnect, Port = 465 };

        options.Port.Should().Be(587);
        options.Security.Should().Be(SmtpSecurity.StartTls);
        implicitTls.Port.Should().Be(465);
        implicitTls.Security.Should().Be(SmtpSecurity.SslOnConnect);
        SmtpMailTransport.ToSocketOptions(SmtpSecurity.StartTls).Should().Be(MailKit.Security.SecureSocketOptions.StartTls);
        SmtpMailTransport.ToSocketOptions(SmtpSecurity.SslOnConnect).Should().Be(MailKit.Security.SecureSocketOptions.SslOnConnect);
        SmtpMailTransport.ToSocketOptions(SmtpSecurity.None).Should().Be(MailKit.Security.SecureSocketOptions.None);
    }

    [Fact]
    public async Task A_rejected_recipient_reaches_the_caller_as_a_mailkit_exception()
    {
        await using var server = new FakeSmtpServer { RejectRecipientWith = "550 no such user" };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Mail:Default"] = "relay",
            ["Mail:From"] = "app@example.com",
            ["Mail:Mailers:relay:Driver"] = "smtp",
            ["Mail:Mailers:relay:Host"] = "127.0.0.1",
            ["Mail:Mailers:relay:Port"] = server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Mail:Mailers:relay:Security"] = "None"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNaravelMail(configuration);
        services.AddNaravelMailSmtp(configuration);
        await using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IMailer>().To("ghost@example.com").SendAsync(new WelcomeMail());

        await act.Should().ThrowAsync<SmtpCommandException>();
        server.Data.Should().BeEmpty();
    }

    private static IConfigurationRoot ReadPageConfiguration()
    {
        using var json = DocSnippets.OpenJsonBlock("Mail.Smtp");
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
