using System.Net;
using System.Net.Sockets;
using System.Text;
using Accounts.Application.Email;
using Accounts.Domain.Accounts;
using Accounts.Infrastructure.Email;
using FluentAssertions;
using MailKit.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Accounts.Tests.Api;

/// <summary>
/// SMTP with MailKit (<c>Email:Smtp:Security</c>): STARTTLS or implicit TLS, and a real SMTP conversation with an
/// in-process server.
/// </summary>
public sealed class SmtpEmailTests
{
    [Fact]
    public void BrandedCentralNotice_PreservesRequiredContentAndRejectsHeaderInjection()
    {
        var settings = new EmailOptions
        {
            From = "support@example.org", FromName = "Studio",
            SubjectPrefix = "[Studio]", Footer = "Studio support https://example.org/help"
        };
        using var message = SmtpEmailSender.Message(settings, "buyer@example.org", "Membership changed", "Security notice");
        message.Subject.Should().Be("[Studio] Membership changed");
        message.TextBody.Should().StartWith("Security notice").And.EndWith(settings.Footer);
        var validator = new EmailOptionsValidator();
        validator.Validate(null, settings).Succeeded.Should().BeTrue();
        settings.SubjectPrefix = "Studio\r\nCc: elsewhere@example.org";
        validator.Validate(null, settings).Failed.Should().BeTrue();
    }

    [Theory]
    [InlineData(null, 587, SecureSocketOptions.StartTls)]
    [InlineData(null, 465, SecureSocketOptions.SslOnConnect)]
    [InlineData(SmtpSecurity.Auto, 2525, SecureSocketOptions.StartTls)]
    [InlineData(SmtpSecurity.StartTls, 465, SecureSocketOptions.StartTls)]
    [InlineData(SmtpSecurity.Tls, 2465, SecureSocketOptions.SslOnConnect)]
    [InlineData(SmtpSecurity.None, 1025, SecureSocketOptions.None)]
    public void Security_PicksTheConnection(SmtpSecurity? security, int port, SecureSocketOptions expected) =>
        new SmtpOptions { Security = security, Port = port }.SocketOptions.Should().Be(expected);

    private static EmailOptions Bind(Dictionary<string, string?> settings)
    {
        var options = new EmailOptions();
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build().GetSection("Email").Bind(options);
        return options;
    }

    [Fact]
    public void Settings_BindAndValidate()
    {
        var smtp = new Dictionary<string, string?>
        {
            ["Email:Provider"] = "smtp", ["Email:From"] = "no-reply@example.com", ["Email:Smtp:Host"] = "smtp.example.com"
        };
        var validator = new EmailOptionsValidator();

        Bind(new(smtp) { ["Email:Smtp:Security"] = "starttls" }).Smtp.Security.Should().Be(SmtpSecurity.StartTls);
        Bind(new(smtp) { ["Email:Smtp:Security"] = "" }).Smtp.EffectiveSecurity.Should().Be(SmtpSecurity.Auto);
        validator.Validate(null, Bind(new(smtp) { ["Email:Smtp:Security"] = "none" })).Succeeded.Should().BeTrue();
        validator.Validate(null, Bind(new(smtp) { ["Email:From"] = "not an address" })).Failed.Should().BeTrue();
    }

    [Fact]
    public async Task Smtp_SendsAPlainTextMessage_WithAuthentication()
    {
        await using var server = await FakeSmtpServer.StartAsync();
        var sender = new SmtpEmailSender(Options.Create(new EmailOptions
        {
            Provider = EmailProvider.Smtp,
            From = "no-reply@example.com",
            FromName = "Jagveer account",
            Smtp = new SmtpOptions
            {
                Host = "127.0.0.1", Port = server.Port, Username = "accounts", Password = "s3cret", Security = SmtpSecurity.None
            }
        }));

        await sender.SendAccountNotificationAsync(new AccountNotificationEmail(
            "zoë@example.com", NotificationKind.InvitationAccepted, "Zoë's team", null, "Ünal", "unal@example.com", null,
            "member", "http://localhost:8300/w/ws_1/members", new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc)),
            CancellationToken.None);

        server.Commands.Should().Contain("AUTH PLAIN " + Convert.ToBase64String(Encoding.UTF8.GetBytes("\0accounts\0s3cret")));
        server.Commands.Should().Contain(c => c.StartsWith("MAIL FROM:<no-reply@example.com>"));
        server.Commands.Should().Contain(c => c.StartsWith("RCPT TO:<zoë@example.com>"));
        var message = await MimeMessage.LoadAsync(new MemoryStream(server.Data.Single()));
        message.Subject.Should().Be("Ünal joined Zoë's team");
        message.From.Mailboxes.Single().Name.Should().Be("Jagveer account");
        message.TextBody.Should().StartWith("Ünal (unal@example.com) accepted your invitation and joined the team \"Zoë's team\" as a Member");
        message.TextBody.Should().Contain("http://localhost:8300/w/ws_1/members");
    }

    /// <summary>An SMTP server for one plain-text session: EHLO with AUTH and SMTPUTF8, then one message.</summary>
    private sealed class FakeSmtpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Task _session;

        private FakeSmtpServer(TcpListener listener)
        {
            _listener = listener;
            _session = Task.Run(RunAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public List<string> Commands { get; } = [];

        public List<byte[]> Data { get; } = [];

        public static Task<FakeSmtpServer> StartAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return Task.FromResult(new FakeSmtpServer(listener));
        }

        private async Task RunAsync()
        {
            using var client = await _listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var reader = new StreamReader(stream, new UTF8Encoding(false));
            async Task Reply(string text) => await stream.WriteAsync(Encoding.UTF8.GetBytes(text + "\r\n"));

            await Reply("220 localhost ESMTP test");
            while (await reader.ReadLineAsync() is { } line)
            {
                Commands.Add(line);
                var verb = line.Split(' ')[0].ToUpperInvariant();
                switch (verb)
                {
                    case "EHLO":
                        await Reply("250-localhost\r\n250-8BITMIME\r\n250-SMTPUTF8\r\n250 AUTH PLAIN");
                        break;
                    case "AUTH":
                        await Reply("235 2.7.0 Authenticated");
                        break;
                    case "DATA":
                        await Reply("354 Go ahead");
                        var data = new StringBuilder();
                        while (await reader.ReadLineAsync() is { } dataLine && dataLine != ".")
                            data.Append(dataLine.StartsWith("..") ? dataLine[1..] : dataLine).Append("\r\n");
                        Data.Add(Encoding.UTF8.GetBytes(data.ToString()));
                        await Reply("250 2.0.0 Queued");
                        break;
                    case "QUIT":
                        await Reply("221 Bye");
                        return;
                    default:
                        await Reply("250 OK");
                        break;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            try
            {
                await _session.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception) when (!_session.IsCompletedSuccessfully)
            {
                // A session that failed already failed the test's assertions.
            }
        }
    }
}
