namespace SqlOS.Email.Configuration;

/// <summary>
/// The mail server that sends email over SMTP. Any provider with an SMTP login works, such as Amazon SES,
/// Postmark or a mail server of your own.
/// </summary>
public sealed class SqlOSSmtpOptions
{
    public string? Host { get; set; }

    /// <summary>587 upgrades the connection with STARTTLS. 465 uses TLS from the start.</summary>
    public int Port { get; set; } = 587;

    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>
    /// Whether the connection must be encrypted. Turn it off only for a local test server such as Mailpit.
    /// A username and password are never accepted without it.
    /// </summary>
    public bool RequireTls { get; set; } = true;

    /// <summary>The longest one email may take, from connecting to the server's answer.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Host);
}
