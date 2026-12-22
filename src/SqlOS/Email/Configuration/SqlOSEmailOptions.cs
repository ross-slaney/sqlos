namespace SqlOS.Email.Configuration;

public sealed class SqlOSEmailOptions
{
    public string? AzureCommunicationServicesConnectionString { get; set; }

    /// <summary>Sends over SMTP. Set this or the Azure connection string, not both.</summary>
    public SqlOSSmtpOptions Smtp { get; } = new();

    public string? FromAddress { get; set; }
    public TimeSpan DeliveryRetention { get; set; } = TimeSpan.FromDays(90);
    public bool EnableIdempotency { get; set; } = true;
    public bool PersistRenderedHtmlPreview { get; set; }
    public int RenderedTextPreviewMaxLength { get; set; } = 4000;

    public bool IsConfigured =>
        (Smtp.IsConfigured || !string.IsNullOrWhiteSpace(AzureCommunicationServicesConnectionString))
        && !string.IsNullOrWhiteSpace(FromAddress);
}
