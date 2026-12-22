using Microsoft.Extensions.Options;
using SqlOS.Email.Configuration;
using SqlOS.Email.Contracts;
using SqlOS.Email.Interfaces;

namespace SqlOS.Email.Services;

/// <summary>Sends transactional email through the SMTP server in <see cref="SqlOSEmailOptions.Smtp"/>.</summary>
public sealed class SqlOSSmtpEmailSender(IOptions<SqlOSEmailOptions> options) : ISqlOSEmailSender
{
    private readonly SqlOSEmailOptions _options = options.Value;

    public bool IsConfigured => _options.Smtp.IsConfigured && !string.IsNullOrWhiteSpace(_options.FromAddress);

    public Task<SqlOSEmailProviderResult> SendAsync(
        SqlOSEmailMessage message,
        CancellationToken cancellationToken = default)
        => IsConfigured
            ? SqlOSSmtpTransport.SendAsync(
                _options.Smtp,
                _options.FromAddress!,
                message.To,
                message.Subject,
                message.HtmlBody,
                message.TextBody,
                cancellationToken)
            : throw new InvalidOperationException("Transactional email delivery is not configured.");
}
