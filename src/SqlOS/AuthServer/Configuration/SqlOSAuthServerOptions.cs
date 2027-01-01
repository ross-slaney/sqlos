using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using SqlOS.AuthServer.Contracts;
using SqlOS.Configuration;

namespace SqlOS.AuthServer.Configuration;

public class SqlOSAuthServerOptions
{
    public string Schema { get; set; } = "dbo";
    public string BasePath { get; set; } = "/sqlos/auth";
    public string Issuer { get; set; } = "https://localhost/sqlos/auth";
    public string? PublicOrigin { get; set; }
    public string DefaultAudience { get; set; } = "sqlos";
    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(10);
    /// <summary>
    /// How long each SqlOS instance caches public signing keys for access-token validation.
    /// In-process key creation, rotation, replacement, and cleanup clear this cache immediately;
    /// an unknown key identifier triggers a single-flight authoritative refresh so tokens issued
    /// after rotation can validate promptly on other instances. Unknown-key refreshes are rate-limited
    /// across identifiers, and retained negative identifiers are bounded until the entry expires.
    /// Set to zero to disable the validation-key cache.
    /// </summary>
    public TimeSpan AccessTokenValidationSigningKeyCacheTtl { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>
    /// Minimum interval between persisted LastSeenAt updates during access-token validation for
    /// the same session or client. Validation still checks the session row on every request so
    /// revocation and absolute expiry remain immediate. Set to zero to write LastSeenAt on every
    /// successful validation.
    /// </summary>
    public TimeSpan AccessTokenValidationLastSeenDebounceInterval { get; set; } = TimeSpan.FromMinutes(1);
    public TimeSpan RefreshTokenLifetime { get; set; } = TimeSpan.FromDays(30);
    public TimeSpan TemporaryTokenLifetime { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan SessionIdleTimeout { get; set; } = TimeSpan.FromDays(7);
    public TimeSpan SessionAbsoluteLifetime { get; set; } = TimeSpan.FromDays(30);
    /// <summary>
    /// Grace window after a refresh token has been rotated during which the
    /// previous refresh token can still be exchanged. Concurrent and near-
    /// concurrent calls within the window receive the same cached access
    /// token plus a fresh sibling refresh token in the same family and with
    /// the same expiry, instead of triggering replay detection. This prevents legitimate concurrent refresh requests
    /// (multiple tabs, parallel SSR calls, mobile retries, multi-instance
    /// load-balanced deployments) from being false-flagged as token theft.
    /// Default 30 seconds matches Okta's default. Set to 0 to disable the
    /// grace window for high-security clients (immediate replay detection
    /// on second use).
    /// </summary>
    public int RefreshTokenGraceWindowSeconds { get; set; } = 30;
    public bool RequireVerifiedEmailForPasswordLogin { get; set; }
    public bool EnableLocalPasswordAuth { get; set; } = true;
    public bool EnableSaml { get; set; } = true;
    public bool EnableScim { get; set; }
    public string ScimBasePath { get; set; } = "/sqlos/scim/v2";
    public int DefaultSigningKeyRotationIntervalDays { get; set; } = 90;
    public int DefaultSigningKeyGraceWindowDays { get; set; } = 7;
    public int DefaultSigningKeyRetiredCleanupDays { get; set; } = 30;
    public SqlOSEmailOtpOptions EmailOtp { get; } = new();
    public SqlOSMagicLinkOptions MagicLink { get; } = new();
    public SqlOSPhoneOtpOptions PhoneOtp { get; } = new();
    public SqlOSMfaOptions Mfa { get; } = new();
    public SqlOSPasswordResetOptions PasswordReset { get; } = new();
    public SqlOSPasswordLoginAbuseOptions PasswordLogin { get; } = new();
    public SqlOSInvitationOptions Invitations { get; } = new();
    public SqlOSSsoPortalOptions SsoPortal { get; } = new();
    public SqlOSDeviceAuthorizationOptions DeviceAuthorization { get; } = new();
    public SqlOSClientRegistrationOptions ClientRegistration { get; } = new();
    public SqlOSResourceIndicatorOptions ResourceIndicators { get; } = new();
    public SqlOSOpenIdProviderOptions OpenIdProvider { get; } = new();
    public SqlOSDashboardOptions Dashboard { get; set; } = new();
    public SqlOSHeadlessAuthOptions Headless { get; } = new();
    public SqlOSAuthPageSeedOptions? AuthPageSeed { get; private set; }
    public SqlOSAuthEmailSeedOptions? AuthEmailSeed { get; private set; }
    public SqlOSMfaSeedOptions? MfaSeed { get; private set; }
    public SqlOSSingleApplicationOptions? SingleApplication { get; private set; }

    /// <summary>The host description, shared by the single-client preset and explicit client registration.</summary>
    public SqlOSApplicationOptions? Application { get; private set; }
    public List<SqlOSClientSeedOptions> ClientSeeds { get; } = [];
    public List<SqlOSOidcConnectionSeedOptions> OidcConnectionSeeds { get; } = [];
    public List<SqlOSOrganizationSeedOptions> OrganizationSeeds { get; } = [];
    public List<SqlOSSamlConnectionSeedOptions> SamlConnectionSeeds { get; } = [];
    public List<SqlOSScimConnectionSeedOptions> ScimConnectionSeeds { get; } = [];
    public List<SqlOSScopeDisplaySeedOptions> ScopeDisplaySeeds { get; } = [];

    public SqlOSAuthServerOptions UseHeadlessAuthPage(Action<SqlOSHeadlessAuthOptions> configure)
    {
        configure(Headless);
        return this;
    }

    public SqlOSAuthServerOptions SeedAuthPage(Action<SqlOSAuthPageSeedOptions> configure)
    {
        var seed = AuthPageSeed ?? new SqlOSAuthPageSeedOptions();
        configure(seed);
        AuthPageSeed = seed;
        return this;
    }

    public SqlOSAuthServerOptions SeedAuthEmails(Action<SqlOSAuthEmailSeedOptions> configure)
    {
        var seed = AuthEmailSeed ?? new SqlOSAuthEmailSeedOptions();
        configure(seed);
        AuthEmailSeed = seed;
        return this;
    }

    public SqlOSAuthServerOptions SeedMfaPolicy(Action<SqlOSMfaSeedOptions> configure)
    {
        var seed = MfaSeed ?? new SqlOSMfaSeedOptions();
        configure(seed);
        MfaSeed = seed;
        return this;
    }

    public SqlOSAuthServerOptions SeedClient(Action<SqlOSClientSeedOptions> configure)
    {
        var seed = new SqlOSClientSeedOptions();
        configure(seed);
        ClientSeeds.Add(seed);
        return this;
    }

    /// <summary>
    /// Seeds an operator-defined display name (and optional description) for a raw OAuth scope
    /// string. Consent screens show the display name; unlisted scopes fall back to the raw scope.
    /// </summary>
    public SqlOSAuthServerOptions SeedScopeDisplayName(string scope, string displayName, string? description = null)
    {
        if (string.IsNullOrWhiteSpace(scope))
        {
            throw new InvalidOperationException("Seeded scope display names require a scope.");
        }

        if (string.IsNullOrWhiteSpace(displayName))
        {
            throw new InvalidOperationException("Seeded scope display names require a display name.");
        }

        ScopeDisplaySeeds.Add(new SqlOSScopeDisplaySeedOptions
        {
            Scope = scope.Trim(),
            DisplayName = displayName.Trim(),
            Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim()
        });
        return this;
    }

    public SqlOSAuthServerOptions SeedMachineClient(string clientId, Action<SqlOSClientSeedOptions, SqlOSMachineClientSeedOptions> configure)
    {
        if (string.IsNullOrWhiteSpace(clientId)) throw new InvalidOperationException("Machine clients require a stable client ID.");
        var machine = new SqlOSMachineClientSeedOptions();
        var client = new SqlOSClientSeedOptions
        {
            ClientId = clientId.Trim(),
            Name = clientId.Trim(),
            ClientType = "confidential",
            RequirePkce = false,
            EnableClientCredentials = true,
            MachineClient = machine
        };
        configure(client, machine);
        ClientSeeds.Add(client);
        return this;
    }

    /// <summary>
    /// Seed a social/OIDC login connection (Google, Microsoft, Apple, or custom). The connection is
    /// reconciled into the database on startup, matched by provider type (and display name for custom
    /// providers). Callback URIs may include the <c>{connectionId}</c> placeholder.
    /// </summary>
    public SqlOSAuthServerOptions SeedOidcConnection(Action<SqlOSOidcConnectionSeedOptions> configure)
    {
        var seed = new SqlOSOidcConnectionSeedOptions();
        configure(seed);
        OidcConnectionSeeds.Add(seed);
        return this;
    }

    /// <summary>Seed a social/OIDC connection with a stable source key.</summary>
    public SqlOSAuthServerOptions SeedOidcConnection(string key, Action<SqlOSOidcConnectionSeedOptions> configure)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Seeded OIDC connections require a stable key.");
        var seed = new SqlOSOidcConnectionSeedOptions { Key = key.Trim() };
        configure(seed);
        OidcConnectionSeeds.Add(seed);
        return this;
    }

    /// <summary>
    /// Seed an organization-scoped SCIM directory sync connection. Seeded connections are reconciled
    /// on startup by stable key; mapping rules are reconciled by source key.
    /// </summary>
    public SqlOSAuthServerOptions SeedScimConnection(string key, Action<SqlOSScimConnectionSeedOptions> configure)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new InvalidOperationException("Seeded SCIM connections require a stable key.");
        }

        var seed = new SqlOSScimConnectionSeedOptions { Key = key.Trim() };
        configure(seed);
        EnableScim = true;
        ScimConnectionSeeds.Add(seed);
        return this;
    }

    /// <summary>
    /// Declare an organization in code. Startup creates it when no organization has this slug,
    /// before the connection seeds run, so they can refer to it with <c>OrganizationSlug</c>.
    /// Each declared domain starts a DNS TXT ownership claim that SqlOS confirms once the
    /// record exists.
    /// </summary>
    public SqlOSAuthServerOptions SeedOrganization(string slug, Action<SqlOSOrganizationSeedOptions>? configure = null)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            throw new InvalidOperationException("Seeded organizations require a slug.");
        }

        var seed = new SqlOSOrganizationSeedOptions { Slug = slug.Trim() };
        configure?.Invoke(seed);
        OrganizationSeeds.Add(seed);
        return this;
    }

    /// <summary>Seed an organization-scoped upstream SAML identity-provider connection.</summary>
    public SqlOSAuthServerOptions SeedSamlConnection(string key, Action<SqlOSSamlConnectionSeedOptions> configure)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new InvalidOperationException("Seeded SAML connections require a stable key.");
        }

        var seed = new SqlOSSamlConnectionSeedOptions { Key = key.Trim() };
        configure(seed);
        EnableSaml = true;
        SamlConnectionSeeds.Add(seed);
        return this;
    }

    /// <summary>
    /// Seed a "Continue with Microsoft" (Microsoft Entra) social login connection. When no callback URIs
    /// are supplied, the SqlOS-owned callback URI (<c>{connectionId}</c> placeholder) is used so the
    /// connection works against the host's own origin.
    /// </summary>
    public SqlOSAuthServerOptions SeedMicrosoftConnection(
        string clientId,
        string clientSecret,
        string? tenant = null,
        params string[] allowedCallbackUris)
        => SeedProviderConnection("microsoft", SqlOSOidcProviderType.Microsoft, "Microsoft", clientId, clientSecret, allowedCallbackUris, scopes: null, storeProviderTokens: false, tenant);

    /// <summary>
    /// Seed a "Continue with Microsoft" connection with the scopes to request (instead of the
    /// <c>openid email profile</c> default) and whether to keep the provider's tokens.
    /// Re-seeding with different scopes updates the stored connection on the next boot.
    /// </summary>
    public SqlOSAuthServerOptions SeedMicrosoftConnection(
        string clientId,
        string clientSecret,
        string? tenant,
        IEnumerable<string> allowedCallbackUris,
        IEnumerable<string>? scopes = null,
        bool storeProviderTokens = false)
        => SeedProviderConnection("microsoft", SqlOSOidcProviderType.Microsoft, "Microsoft", clientId, clientSecret, allowedCallbackUris, scopes, storeProviderTokens, tenant);

    /// <summary>
    /// Seed a "Continue with Google" social login connection.
    /// </summary>
    public SqlOSAuthServerOptions SeedGoogleConnection(
        string clientId,
        string clientSecret,
        params string[] allowedCallbackUris)
        => SeedProviderConnection("google", SqlOSOidcProviderType.Google, "Google", clientId, clientSecret, allowedCallbackUris, scopes: null, storeProviderTokens: false);

    /// <summary>
    /// Seed a "Continue with Google" connection with the scopes to request (instead of the
    /// <c>openid email profile</c> default) and whether to keep the provider's tokens.
    /// Re-seeding with different scopes updates the stored connection on the next boot.
    /// </summary>
    public SqlOSAuthServerOptions SeedGoogleConnection(
        string clientId,
        string clientSecret,
        IEnumerable<string> allowedCallbackUris,
        IEnumerable<string>? scopes = null,
        bool storeProviderTokens = false)
        => SeedProviderConnection("google", SqlOSOidcProviderType.Google, "Google", clientId, clientSecret, allowedCallbackUris, scopes, storeProviderTokens);

    /// <summary>
    /// Seed a "Continue with GitHub" social login connection. GitHub user sign-in is OAuth 2.0
    /// with provider profile/email lookups, not OIDC, but it uses the same persisted social
    /// provider configuration and browser/headless login surface as OIDC providers.
    /// </summary>
    public SqlOSAuthServerOptions SeedGitHubConnection(
        string clientId,
        string clientSecret,
        params string[] allowedCallbackUris)
        => SeedProviderConnection("github", SqlOSOidcProviderType.GitHub, "GitHub", clientId, clientSecret, allowedCallbackUris, scopes: null, storeProviderTokens: false);

    /// <summary>
    /// Seed a "Continue with GitHub" connection with the scopes to request (instead of the
    /// <c>read:user user:email</c> default, for example adding <c>repo</c>) and whether to keep
    /// the provider's tokens so the host can call GitHub's API as the person. Re-seeding with
    /// different scopes updates the stored connection on the next boot.
    /// </summary>
    public SqlOSAuthServerOptions SeedGitHubConnection(
        string clientId,
        string clientSecret,
        IEnumerable<string> allowedCallbackUris,
        IEnumerable<string>? scopes = null,
        bool storeProviderTokens = false)
        => SeedProviderConnection("github", SqlOSOidcProviderType.GitHub, "GitHub", clientId, clientSecret, allowedCallbackUris, scopes, storeProviderTokens);

    private SqlOSAuthServerOptions SeedProviderConnection(
        string key,
        SqlOSOidcProviderType providerType,
        string displayName,
        string clientId,
        string clientSecret,
        IEnumerable<string> allowedCallbackUris,
        IEnumerable<string>? scopes,
        bool storeProviderTokens,
        string? microsoftTenant = null)
        => SeedOidcConnection(oidc =>
        {
            oidc.Key = key;
            oidc.ProviderType = providerType;
            oidc.DisplayName = displayName;
            oidc.ClientId = clientId;
            oidc.ClientSecret = clientSecret;
            oidc.MicrosoftTenant = microsoftTenant;
            oidc.AllowedCallbackUris = allowedCallbackUris
                .Where(static uri => !string.IsNullOrWhiteSpace(uri))
                .Select(static uri => uri.Trim())
                .ToList();
            oidc.Scopes = scopes?
                .Where(static scope => !string.IsNullOrWhiteSpace(scope))
                .Select(static scope => scope.Trim())
                .ToList();
            oidc.StoreProviderTokens = storeProviderTokens;
        });

    public SqlOSAuthServerOptions UseSingleApplication(string name, Action<SqlOSSingleApplicationOptions>? configure = null)
    {
        var application = new SqlOSSingleApplicationOptions { Name = name };
        configure?.Invoke(application);
        return UseSingleApplication(application);
    }

    public SqlOSAuthServerOptions UseSingleApplication(SqlOSSingleApplicationOptions application)
    {
        if (string.IsNullOrWhiteSpace(application.Name))
        {
            throw new InvalidOperationException("Single-application mode requires an application name.");
        }

        SingleApplication = application;
        return ConfigureApplicationCore(application, singleClientDefaults: true);
    }

    /// <summary>Describes the host without seeding a client. Register clients through the existing seeds, API, or dashboard.</summary>
    public SqlOSAuthServerOptions ConfigureApplication(string name, Action<SqlOSApplicationOptions> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);
        var application = new SqlOSApplicationOptions { Name = name };
        configure(application);
        SingleApplication = null;
        return ConfigureApplicationCore(application, singleClientDefaults: false);
    }

    private SqlOSAuthServerOptions ConfigureApplicationCore(SqlOSApplicationOptions application, bool singleClientDefaults)
    {
        Application = application;

        // Single-application mode keeps CIMD and resource indicators off unless the description
        // declares an MCP surface: portable MCP clients (Codex, ChatGPT desktop, Claude) identify
        // themselves with client ID metadata documents and bind tokens to the MCP resource.
        // Declaring `Api` alone changes nothing here; the first-party client simply receives the
        // API audience. DCR stays an explicit opt-in (EnableChatGptCompatibility).
        var hostsMcp = SqlOSSingleApplicationSurfaces.HasMcp(application);
        if (hostsMcp || singleClientDefaults)
        {
            ClientRegistration.Cimd.Enabled = hostsMcp;
            ResourceIndicators.Enabled = hostsMcp;
        }
        if (hostsMcp
            && string.Equals(DefaultAudience, SqlOSSingleApplicationSurfaces.DefaultAudienceSentinel, StringComparison.Ordinal)
            && SqlOSSingleApplicationSurfaces.ResolveMcpAudience(application) is { } mcpAudience)
        {
            // Portable clients that omit `resource` still receive a token usable at the MCP surface.
            DefaultAudience = mcpAudience;
        }

        ApplyApplicationBranding(application);

        foreach (var configure in application.HeadlessConfigurations)
        {
            // `app.Headless(...)` is UseHeadlessAuthPage moved inside the application description.
            UseHeadlessAuthPage(configure);
        }

        return this;
    }

    public SqlOSAuthServerOptions UseSingleApplication(IConfiguration configuration, string sectionName = "SqlOS:Application")
    {
        var section = configuration.GetSection(sectionName);
        if (!section.Exists())
        {
            throw new InvalidOperationException($"Configuration section '{sectionName}' was not found.");
        }

        var application = new SqlOSSingleApplicationOptions
        {
            Name = section["Name"] ?? string.Empty,
            Origin = section["Origin"],
            ClientId = section["ClientId"],
            Audience = section["Audience"],
            Api = section["Api"],
            Mcp = section["Mcp"],
            RedirectPath = section["RedirectPath"] ?? "/auth/callback",
            AllowNativeHeadlessAuth = ReadBool(section, "AllowNativeHeadlessAuth", false),
            EnablePasswordSignup = ReadBool(section, "EnablePasswordSignup", true),
            ConfigureAuthPageBranding = ReadBool(section, "ConfigureAuthPageBranding", true),
            ConfigureEmailBranding = ReadBool(section, "ConfigureEmailBranding", true)
        };

        var redirectUris = section.GetSection("RedirectUris").GetChildren()
            .Select(static child => child.Value)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value!.Trim())
            .ToList();
        application.RedirectUris.AddRange(redirectUris);

        var allowedScopes = section.GetSection("AllowedScopes").GetChildren()
            .Select(static child => child.Value)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value!.Trim())
            .ToList();
        if (allowedScopes.Count > 0)
        {
            application.AllowedScopes = allowedScopes;
        }

        var credentialTypes = section.GetSection("EnabledCredentialTypes").GetChildren()
            .Select(static child => child.Value)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value!.Trim())
            .ToList();
        if (credentialTypes.Count > 0)
        {
            application.EnabledCredentialTypes = credentialTypes;
        }

        return UseSingleApplication(application);
    }

    public SqlOSAuthServerOptions ConfigureClientRegistration(Action<SqlOSClientRegistrationOptions> configure)
    {
        configure(ClientRegistration);
        return this;
    }

    public SqlOSAuthServerOptions ConfigureResourceIndicators(Action<SqlOSResourceIndicatorOptions> configure)
    {
        configure(ResourceIndicators);
        return this;
    }

    public SqlOSAuthServerOptions ConfigureEmailOtp(Action<SqlOSEmailOtpOptions> configure)
    {
        configure(EmailOtp);
        return this;
    }

    public SqlOSAuthServerOptions ConfigureMagicLink(Action<SqlOSMagicLinkOptions> configure)
    {
        configure(MagicLink);
        return this;
    }

    public SqlOSAuthServerOptions ConfigurePhoneOtp(Action<SqlOSPhoneOtpOptions> configure)
    {
        configure(PhoneOtp);
        return this;
    }

    public SqlOSAuthServerOptions ConfigureMfa(Action<SqlOSMfaOptions> configure)
    {
        configure(Mfa);
        return this;
    }

    public SqlOSAuthServerOptions ConfigurePasswordReset(Action<SqlOSPasswordResetOptions> configure)
    {
        configure(PasswordReset);
        return this;
    }

    public SqlOSAuthServerOptions ConfigurePasswordLoginAbuse(Action<SqlOSPasswordLoginAbuseOptions> configure)
    {
        configure(PasswordLogin);
        return this;
    }

    public SqlOSAuthServerOptions ConfigureInvitations(Action<SqlOSInvitationOptions> configure)
    {
        configure(Invitations);
        return this;
    }

    public SqlOSAuthServerOptions ConfigureSsoPortal(Action<SqlOSSsoPortalOptions> configure)
    {
        configure(SsoPortal);
        return this;
    }

    public SqlOSAuthServerOptions ConfigureDeviceAuthorization(Action<SqlOSDeviceAuthorizationOptions> configure)
    {
        configure(DeviceAuthorization);
        return this;
    }

    public SqlOSAuthServerOptions ConfigureOpenIdProvider(Action<SqlOSOpenIdProviderOptions> configure)
    {
        configure(OpenIdProvider);
        return this;
    }

    public SqlOSAuthServerOptions SeedBrowserClient(string clientId, string name, params string[] redirectUris)
    {
        SeedClient(client =>
        {
            client.ClientId = clientId;
            client.Name = name;
            client.RedirectUris = redirectUris
                .Where(static uri => !string.IsNullOrWhiteSpace(uri))
                .Select(static uri => uri.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            client.ClientType = "public_pkce";
            client.RequirePkce = true;
            client.IsFirstParty = true;
        });

        return this;
    }

    public SqlOSAuthServerOptions SeedOwnedWebApp(string clientId, string name, params string[] redirectUris)
        => SeedBrowserClient(clientId, name, redirectUris);

    public SqlOSAuthServerOptions SeedOwnedNativeApp(string clientId, string name, bool allowNativeHeadlessAuth = false, params string[] redirectUris)
        => SeedClient(client =>
        {
            client.ClientId = clientId;
            client.Name = name;
            client.RedirectUris = redirectUris
                .Where(static uri => !string.IsNullOrWhiteSpace(uri))
                .Select(static uri => uri.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            client.ClientType = "public_pkce";
            client.RequirePkce = true;
            client.IsFirstParty = true;
            client.AllowNativeHeadlessAuth = allowNativeHeadlessAuth;
        });

    public SqlOSAuthServerOptions SeedCliClient(
        string clientId,
        string name,
        string? audience = null,
        params string[] allowedScopes)
        => SeedClient(client =>
        {
            client.ClientId = clientId;
            client.Name = name;
            client.Audience = audience;
            client.ClientType = "public_cli";
            client.RequirePkce = true;
            client.IsFirstParty = true;
            client.AllowDeviceAuthorization = true;
            client.AllowedScopes = allowedScopes
                .Where(static scope => !string.IsNullOrWhiteSpace(scope))
                .Select(static scope => scope.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();
        });

    public SqlOSAuthServerOptions SeedDeviceFlowClient(
        string clientId,
        string name,
        string? audience = null,
        params string[] allowedScopes)
        => SeedCliClient(clientId, name, audience, allowedScopes);

    public SqlOSAuthServerOptions EnablePortableMcpClients(Action<SqlOSClientRegistrationOptions>? configure = null)
    {
        ClientRegistration.Cimd.Enabled = true;
        ResourceIndicators.Enabled = true;
        ClientRegistration.Dcr.Enabled = false;
        configure?.Invoke(ClientRegistration);
        return this;
    }

    public SqlOSAuthServerOptions EnableChatGptCompatibility(Action<SqlOSDynamicClientRegistrationOptions>? configure = null)
    {
        ClientRegistration.Dcr.Enabled = true;
        ResourceIndicators.Enabled = true;
        configure?.Invoke(ClientRegistration.Dcr);
        return this;
    }

    public SqlOSAuthServerOptions EnableVsCodeCompatibility(Action<SqlOSDynamicClientRegistrationOptions>? configure = null)
    {
        ClientRegistration.Dcr.Enabled = true;
        ClientRegistration.Dcr.AllowLoopbackRedirectUris = true;
        ResourceIndicators.Enabled = true;
        configure?.Invoke(ClientRegistration.Dcr);
        return this;
    }

    private void ApplyApplicationBranding(SqlOSApplicationOptions application)
    {
        if (application.ConfigureAuthPageBranding && AuthPageSeed == null)
        {
            SeedAuthPage(page =>
            {
                page.PageTitle = $"Sign in to {application.Name.Trim()}";
                page.EnablePasswordSignup = application.EnablePasswordSignup;
                page.EnabledCredentialTypes = application.EnabledCredentialTypes
                    .Where(static value => !string.IsNullOrWhiteSpace(value))
                    .Select(static value => value.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            });
        }

        if (application.BrandConfigurations.Count > 0)
        {
            // `app.Brand(...)` is SeedAuthPage moved inside the application description; it layers
            // on top of the defaults above (or an earlier explicit SeedAuthPage call).
            SeedAuthPage(page =>
            {
                foreach (var configure in application.BrandConfigurations)
                {
                    configure(page);
                }
            });
        }

        if (application.ConfigureEmailBranding && AuthEmailSeed == null)
        {
            SeedAuthEmails(email => email.ApplicationName = application.Name.Trim());
        }
    }

    private static bool ReadBool(IConfigurationSection section, string key, bool defaultValue)
        => bool.TryParse(section[key], out var parsed) ? parsed : defaultValue;
}

public sealed class SqlOSPasswordLoginAbuseOptions
{
    public bool Enabled { get; set; } = true;
    public int MaxFailedAttemptsPerAccount { get; set; } = 5;
    public int MaxFailedAttemptsPerIp { get; set; } = 20;
    public int MaxFailedAttemptsPerClient { get; set; } = 50;
    public int MaxFailedAttemptsPerDevice { get; set; } = 20;
    public TimeSpan FailureWindow { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan LockoutDuration { get; set; } = TimeSpan.FromMinutes(15);
}

public sealed class SqlOSSsoPortalOptions
{
    public TimeSpan DefaultLinkLifetime { get; set; } = TimeSpan.FromDays(7);
    public TimeSpan SessionIdleTimeout { get; set; } = TimeSpan.FromHours(2);
    public string CookieName { get; set; } = "sqlos_sso_portal";
    public bool EnableApi { get; set; } = true;
    public bool UseHostedPortal { get; set; } = true;
    public bool RequireVerifiedDomainForActivation { get; set; } = true;
    public bool AllowLocalhostDomainVerification { get; set; }
    public string? HeadlessApiBasePath { get; set; }
    public Func<SqlOSSsoSetupUiRouteContext, string>? BuildUiUrl { get; set; }
    public string DomainVerificationRecordPrefix { get; set; } = "_sqlos-verify";
    public string DomainVerificationRecordValuePrefix { get; set; } = "sqlos-domain-verification";
    public List<string> ReservedDomainRoots { get; } = [];

    public string ResolveHeadlessApiBasePath(string adminBasePath)
    {
        if (string.IsNullOrWhiteSpace(HeadlessApiBasePath))
        {
            return $"{adminBasePath.TrimEnd('/')}/sso-portal/api/setup";
        }

        var normalized = HeadlessApiBasePath.Trim();
        return normalized.StartsWith("/", StringComparison.Ordinal) ? normalized.TrimEnd('/') : $"/{normalized.TrimEnd('/')}";
    }
}

public sealed record SqlOSSsoSetupUiRouteContext(
    HttpContext HttpContext,
    string SessionId,
    string OrganizationId,
    string View);
