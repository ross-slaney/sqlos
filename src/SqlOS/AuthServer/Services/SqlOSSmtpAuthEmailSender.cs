using Microsoft.Extensions.Options;
using SqlOS.AuthServer.Configuration;
using SqlOS.AuthServer.Interfaces;
using SqlOS.Email.Services;

namespace SqlOS.AuthServer.Services;

/// <summary>Sends sign-in email through the SMTP server in <see cref="SqlOSEmailOtpOptions.Smtp"/>.</summary>
public sealed class SqlOSSmtpAuthEmailSender(IOptions<SqlOSAuthServerOptions> options) : ISqlOSAuthEmailSender
{
    private readonly SqlOSEmailOtpOptions _options = options.Value.EmailOtp;

    /// <summary>The built-in sender the options ask for: SMTP when it is set, otherwise Azure.</summary>
    internal static ISqlOSAuthEmailSender BuiltInFor(IOptions<SqlOSAuthServerOptions> options)
        => options.Value.EmailOtp.Smtp.IsConfigured
            ? new SqlOSSmtpAuthEmailSender(options)
            : new SqlOSAcsAuthEmailSender(options);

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
