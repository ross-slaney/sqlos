using FluentAssertions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MimeKit;
using SqlOS.AuthServer.Configuration;
using SqlOS.AuthServer.Interfaces;
using SqlOS.AuthServer.Services;
using SqlOS.Email.Configuration;
using SqlOS.Email.Contracts;
using SqlOS.Email.Services;
using SqlOS.Tests.Infrastructure;

namespace SqlOS.Tests;

[TestClass]
public sealed class SqlOSSmtpEmailSenderTests
{
    private static readonly SqlOSEmailMessage Message = new("user@example.net", "Héllo", "<p>Hi</p>", "Hi");

    [TestMethod]
    public async Task Send_SignsInAndDeliversBothBodies()
    {
        using var server = new FakeSmtpServer();
        var sender = SenderFor(server, options =>
        {
            options.FromAddress = "Example <hello@example.com>";
            options.Smtp.Username = "user";
            options.Smtp.Password = "password";
        });

        var result = await sender.SendAsync(Message);

        result.ProviderMessageId.Should().Be("0100-message-id");
        server.Commands.Should().Contain(x => x.StartsWith("AUTH PLAIN"));
        server.Commands.Should().Contain(x => x.StartsWith("MAIL FROM:<hello@example.com>"));
        server.Commands.Should().Contain(x => x.StartsWith("RCPT TO:<user@example.net>"));
        using var data = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(server.Data));
        var received = await MimeMessage.LoadAsync(data);
        received.Subject.Should().Be("Héllo");
        received.From.Mailboxes.Single().Name.Should().Be("Example");
        received.HtmlBody!.Trim().Should().Be("<p>Hi</p>");
        received.TextBody!.Trim().Should().Be("Hi");
    }

    [TestMethod]
    public async Task SignInSender_DeliversThroughItsOwnSettings()
    {
        using var server = new FakeSmtpServer();
        var options = new SqlOSAuthServerOptions();
        options.EmailOtp.FromAddress = "hello@example.com";
        server.Configure(options.EmailOtp.Smtp);
        var sender = new SqlOSSmtpAuthEmailSender(Options.Create(options));

        sender.IsConfigured.Should().BeTrue();
        await sender.SendAsync(new SqlOSAuthEmailMessage("user@example.net", "Code", "<p>123456</p>", "123456"));

        server.Data.Should().Contain("123456");
        server.Commands.Should().NotContain(x => x.StartsWith("AUTH"));
    }

    [TestMethod]
    public async Task Send_Succeeds_WhenTheServerHangsUpAfterAccepting()
    {
        using var server = new FakeSmtpServer { HangsUpAfterData = true };

        var result = await SenderFor(server).SendAsync(Message);

        result.ProviderMessageId.Should().Be("0100-message-id");
    }

    [TestMethod]
    public async Task Send_TimesOut_WhenTheServerSaysNothing()
    {
        using var server = new FakeSmtpServer { Silent = true };
        var sender = SenderFor(server, options => options.Smtp.Timeout = TimeSpan.FromMilliseconds(200));

        // Not a cancellation, which the transactional service would let through without recording a failure.
        await sender.Invoking(x => x.SendAsync(Message)).Should().ThrowAsync<TimeoutException>();
    }

    [TestMethod]
    public async Task Send_RefusesAServerWithoutTls_ByDefault()
    {
        using var server = new FakeSmtpServer();
        var sender = SenderFor(server, options => options.Smtp.RequireTls = true);

        await sender.Invoking(x => x.SendAsync(Message)).Should().ThrowAsync<NotSupportedException>();
        server.Data.Should().BeEmpty();
    }

    [DataTestMethod]
    [DataRow("a@example.net, b@example.net")]
    [DataRow("a@example.net\r\nBcc: b@example.net")]
    public async Task Send_RefusesMoreThanOneRecipient(string to)
    {
        using var server = new FakeSmtpServer();

        await SenderFor(server).Invoking(x => x.SendAsync(Message with { To = to })).Should().ThrowAsync<ParseException>();
        server.Commands.Should().BeEmpty();
    }

    [TestMethod]
    public async Task Send_Throws_WhenNotConfigured()
    {
        var transactional = new SqlOSSmtpEmailSender(Options.Create(new SqlOSEmailOptions()));
        var signIn = new SqlOSSmtpAuthEmailSender(Options.Create(new SqlOSAuthServerOptions()));

        await transactional.Invoking(x => x.SendAsync(Message)).Should().ThrowAsync<InvalidOperationException>();
        await signIn.Invoking(x => x.SendAsync(new SqlOSAuthEmailMessage("user@example.net", "Code", "123456")))
            .Should().ThrowAsync<InvalidOperationException>();
    }

    private static SqlOSSmtpEmailSender SenderFor(FakeSmtpServer server, Action<SqlOSEmailOptions>? configure = null)
    {
        var options = new SqlOSEmailOptions { FromAddress = "hello@example.com" };
        server.Configure(options.Smtp);
        configure?.Invoke(options);
        return new SqlOSSmtpEmailSender(Options.Create(options));
    }
}
