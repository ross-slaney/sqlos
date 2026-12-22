using Microsoft.Extensions.Options;
using SqlOS.AuthServer.Configuration;
using SqlOS.AuthServer.Interfaces;
using SqlOS.Email.Services;

namespace SqlOS.AuthServer.Services;

/// <summary>Sends sign-in email through the SMTP server in <see cref="SqlOSEmailOtpOptions.Smtp"/>.</summary>
public sealed class SqlOSSmtpAuthEmailSender(IOptions<SqlOSAuthServerOptions> options) : ISqlOSAuthEmailSender
{
    private readonly SqlOSEmailOtpOptions _options = options.Value.EmailOtp;

    public bool IsConfigured => _options.Smtp.IsConfigured && !string.IsNullOrWhiteSpace(_options.FromAddress);

    public Task SendAsync(SqlOSAuthEmailMessage message, CancellationToken cancellationToken = default)
        => IsConfigured
            ? SqlOSSmtpTransport.SendAsync(
                _options.Smtp,
                _options.FromAddress!,
                message.To,
                message.Subject,
                message.HtmlBody,
                message.TextBody,
                cancellationToken)
            : throw new InvalidOperationException("Email OTP delivery is not configured.");
}
