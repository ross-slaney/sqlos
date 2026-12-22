using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using SqlOS.Email.Configuration;
using SqlOS.Email.Contracts;

namespace SqlOS.Email.Services;

/// <summary>Hands one email to an SMTP server. Sign-in codes and transactional email both go through it.</summary>
internal static class SqlOSSmtpTransport
{
    private const int ImplicitTlsPort = 465;
    private const int ProviderMessageIdMaxLength = 200;

    public static async Task<SqlOSEmailProviderResult> SendAsync(
        SqlOSSmtpOptions options,
        string fromAddress,
        string to,
        string subject,
        string htmlBody,
        string? textBody,
        CancellationToken cancellationToken)
    {
        // Parsing accepts exactly one address, so a recipient can't add another one or a header.
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(fromAddress));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = subject;
        message.Body = new BodyBuilder { HtmlBody = htmlBody, TextBody = textBody }.ToMessageBody();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Timeout);
        try
        {
            using var client = new SmtpClient();
            await client.ConnectAsync(options.Host!, options.Port, SecurityFor(options), timeout.Token);
            if (!string.IsNullOrWhiteSpace(options.Username))
            {
                await client.AuthenticateAsync(options.Username, options.Password ?? string.Empty, timeout.Token);
            }

            var result = await client.SendAsync(new SendRequest(message), timeout.Token);

            // The server has accepted the email. Closing the connection badly must not turn that into a
            // failure, or the caller would send it again.
            try
            {
                await client.DisconnectAsync(true, timeout.Token);
            }
            catch (Exception)
            {
                // Disposing the client closes the connection.
            }

            return new SqlOSEmailProviderResult(MessageIdFrom(result.ResponseText));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The SMTP server did not finish within {options.Timeout.TotalSeconds:0} seconds.");
        }
    }

    /// <summary>
    /// Whether the server refused for now and may accept the same email later: a 4xx reply (RFC 5321, 4.2.1),
    /// which is how Amazon SES answers over its sending limit.
    /// </summary>
    public static bool IsRetryLater(Exception exception)
        => exception is SmtpCommandException command && (int)command.StatusCode is >= 400 and < 500;

    private static SecureSocketOptions SecurityFor(SqlOSSmtpOptions options)
        => !options.RequireTls ? SecureSocketOptions.None
            : options.Port == ImplicitTlsPort ? SecureSocketOptions.SslOnConnect
            : SecureSocketOptions.StartTls;

    // Servers put their id for the email in the reply's text. Amazon SES answers "Ok <id>".
    private static string? MessageIdFrom(string? response)
    {
        var id = response?.Trim() ?? string.Empty;
        if (id.StartsWith("Ok ", StringComparison.OrdinalIgnoreCase))
        {
            id = id[3..].Trim();
        }

        return id.Length == 0 ? null : SqlOSTransactionalEmailService.TrimTo(id, ProviderMessageIdMaxLength);
    }
}
