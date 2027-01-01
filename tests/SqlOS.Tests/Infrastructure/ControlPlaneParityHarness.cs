using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SqlOS.AuthServer.Configuration;
using SqlOS.AuthServer.Contracts;
using SqlOS.AuthServer.Models;
using SqlOS.AuthServer.Services;
using SqlOS.Extensions;

namespace SqlOS.Tests.Infrastructure;

internal static class DashboardAdminContracts
{
    public const string Clients = "/sqlos/admin/auth/api/clients";
    public static string ClientCredentials(string clientId)
        => $"/sqlos/admin/auth/api/clients/{clientId}/credentials";
    public const string OidcConnections = "/sqlos/admin/auth/api/oidc-connections";
    public const string MfaSettings = "/sqlos/admin/auth/api/settings/mfa";
    public const string AuthPageSettings = "/sqlos/admin/auth/api/settings/auth-page";
    public const string AuthEmailSettings = "/sqlos/admin/auth/api/settings/email";
    public const string MachineClients = "/sqlos/admin/auth/api/machine-clients";
    public static string OrganizationScimConnections(string organizationId)
        => $"/sqlos/admin/auth/api/organizations/{organizationId}/scim-connections";
    public static string OrganizationDomains(string organizationId)
        => $"/sqlos/admin/auth/api/organizations/{organizationId}/domains";
    public static string OrganizationDomainVerify(string organizationId, string domainId)
        => $"{OrganizationDomains(organizationId)}/{Uri.EscapeDataString(domainId)}/verify";
    public static string OrganizationDomainRevoke(string organizationId, string domainId)
        => $"{OrganizationDomains(organizationId)}/{Uri.EscapeDataString(domainId)}/revoke";
    public static string ScimConnection(string connectionId)
        => $"/sqlos/admin/auth/api/scim-connections/{Uri.EscapeDataString(connectionId)}";
    public static string ScimConnectionMappings(string connectionId)
        => $"{ScimConnection(connectionId)}/mappings";
    public static string ScimConnectionDisable(string connectionId)
        => $"{ScimConnection(connectionId)}/disable";
    public static string ScimConnectionEnable(string connectionId)
        => $"{ScimConnection(connectionId)}/enable";
    public static string MachineClientRevoke(string clientId)
        => $"{MachineClients}/{Uri.EscapeDataString(clientId)}/revoke";
    public static string MachineClientEmergencyDisable(string clientId)
        => $"{MachineClients}/{Uri.EscapeDataString(clientId)}/emergency-disable";
    public static string MachineClientEmergencyEnable(string clientId)
        => $"{MachineClients}/{Uri.EscapeDataString(clientId)}/emergency-enable";
    public const string ScopeDisplayNames = "/sqlos/admin/auth/api/scope-display-names";
}

internal sealed record ParityProjection(
    string Capability,
    IReadOnlyDictionary<string, string?> Configuration,
    string Owner,
    bool IsEditable,
    bool IsEnabled,
    bool SecretIsRedacted);

/// <summary>
/// Small production-backed host used by three-control-plane parity tests. It deliberately calls
/// real startup reconcilers, public administration services, and the same HTTP routes used by
/// the dashboard; it does not reimplement configuration behavior for tests.
/// </summary>
internal sealed class ControlPlaneParityHarness : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly IServiceScope _scope;
    private readonly SqlOS.Fga.Interfaces.ISqlOSFgaAuthService? _fga;

    private ControlPlaneParityHarness(WebApplication app, IServiceScope scope)
    {
        _app = app;
        _scope = scope;
        Client = app.GetTestClient();
        Context = scope.ServiceProvider.GetRequiredService<TestSqlOSInMemoryDbContext>();
        Options = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<SqlOSAuthServerOptions>>().Value;
        Admin = scope.ServiceProvider.GetRequiredService<SqlOSAdminService>();
        ClientAuthentication = scope.ServiceProvider.GetRequiredService<SqlOSClientAuthenticationService>();
        Settings = scope.ServiceProvider.GetRequiredService<SqlOSSettingsService>();
        Oidc = scope.ServiceProvider.GetRequiredService<SqlOSOidcAuthService>();
        Scim = scope.ServiceProvider.GetRequiredService<SqlOSScimService>();
        Domains = scope.ServiceProvider.GetRequiredService<SqlOSOrganizationDomainService>();
        Machines = scope.ServiceProvider.GetRequiredService<SqlOSMachineClientAdminService>();
        ClientCredentials = scope.ServiceProvider.GetRequiredService<SqlOSClientCredentialsService>();
        Crypto = scope.ServiceProvider.GetRequiredService<SqlOSCryptoService>();
        Consent = scope.ServiceProvider.GetRequiredService<SqlOSConsentService>();
        AuthorizationServer = scope.ServiceProvider.GetRequiredService<SqlOSAuthorizationServerService>();
        Authorization = AuthorizationServer;
        Auth = scope.ServiceProvider.GetRequiredService<SqlOSAuthService>();
        _fga = scope.ServiceProvider.GetService<SqlOS.Fga.Interfaces.ISqlOSFgaAuthService>();
        FgaOptions = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<SqlOS.Fga.Configuration.SqlOSFgaOptions>>().Value;
    }

    public SqlOS.Fga.Configuration.SqlOSFgaOptions FgaOptions { get; }
    public HttpClient Client { get; }
    public TestSqlOSInMemoryDbContext Context { get; }
    public SqlOSAuthServerOptions Options { get; }
    public SqlOSAdminService Admin { get; }
    public SqlOSClientAuthenticationService ClientAuthentication { get; }
    public SqlOSSettingsService Settings { get; }
    public SqlOSOidcAuthService Oidc { get; }
    public SqlOSScimService Scim { get; }
    public SqlOSOrganizationDomainService Domains { get; }
    public SqlOSMachineClientAdminService Machines { get; }
    public SqlOSClientCredentialsService ClientCredentials { get; }
    public SqlOSCryptoService Crypto { get; }
    public SqlOSConsentService Consent { get; }
    public SqlOSAuthorizationServerService AuthorizationServer { get; }
    public SqlOSAuthorizationServerService Authorization { get; }
    public SqlOSAuthService Auth { get; }
    public SqlOS.Fga.Interfaces.ISqlOSFgaAuthService Fga
        => _fga ?? throw new InvalidOperationException("ISqlOSFgaAuthService is not registered when Fga.Enabled is false.");

    public static Task<ControlPlaneParityHarness> CreateAuthOnlyAsync(
        Action<SqlOSAuthServerOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null)
        => CreateCoreAsync(
            options =>
            {
                options.Fga.Enabled = false;
                configure?.Invoke(options.AuthServer);
            },
            configureServices);

    public static async Task<ControlPlaneParityHarness> CreateAsync(
        Action<SqlOSAuthServerOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null)
        => await CreateCoreAsync(options => configure?.Invoke(options.AuthServer), configureServices);

    private static async Task<ControlPlaneParityHarness> CreateCoreAsync(
        Action<SqlOS.Configuration.SqlOSOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        var databaseName = $"parity-{Guid.NewGuid():N}";
        builder.Services.AddDbContext<TestSqlOSInMemoryDbContext>(database => database.UseInMemoryDatabase(databaseName));
        builder.Services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.Issuer = "https://auth.parity.test/sqlos/auth";
            options.AuthServer.PublicOrigin = "https://auth.parity.test";
            options.AuthServer.EnableScim = true;
            configure?.Invoke(options);
        });
        builder.Services.RemoveAll<IHostedService>();
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        await app.StartAsync();
        var scope = app.Services.CreateScope();
        return new ControlPlaneParityHarness(app, scope);
    }

    public async Task ReconcileStartupAsync()
    {
        await Settings.EnsureDefaultMfaSettingsAsync();
        await Settings.UpsertSeededMfaSettingsAsync();
        await Settings.EnsureDefaultAuthPageSettingsAsync();
        await Settings.UpsertSeededAuthPageSettingsAsync();
        await Settings.UpsertSeededAuthEmailSettingsAsync();
        await Admin.UpsertSeededOrganizationsAsync();
        await Domains.ReconcileSeededDomainsAsync();
        await Admin.UpsertSeededClientsAsync();
        await Admin.UpsertSeededScopeDisplayNamesAsync();
        await Machines.UpsertSeededMachineClientsAsync();
        await Admin.UpsertSeededOidcConnectionsAsync();
        await Admin.UpsertSeededScimConnectionsAsync();
    }

    public async Task<JsonElement> PostDashboardAsync(string route, object payload)
    {
        using var response = await Client.PostAsJsonAsync(route, payload);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).Clone();
    }

    public async Task<JsonElement> PutDashboardAsync(string route, object payload)
    {
        using var response = await Client.PutAsJsonAsync(route, payload);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).Clone();
    }

    public async Task<ParityProjection> ProjectClientAsync(string clientId)
    {
        var item = await Context.Set<SqlOSClientApplication>().AsNoTracking().SingleAsync(x => x.ClientId == clientId);
        var now = DateTime.UtcNow;
        var activeCredentialCount = await Context.Set<SqlOSClientCredential>().AsNoTracking()
            .CountAsync(x => x.ClientApplicationId == item.Id
                && x.RevokedAt == null
                && (x.ExpiresAt == null || x.ExpiresAt > now));
        var response = await Client.GetFromJsonAsync<JsonElement>($"{DashboardAdminContracts.Clients}?search={Uri.EscapeDataString(clientId)}&page=1&pageSize=10");
        var dashboardItem = response.GetProperty("data").EnumerateArray().Single(x => x.GetProperty("clientId").GetString() == clientId);
        return new ParityProjection("oauth_client", new Dictionary<string, string?>
        {
            ["clientId"] = item.ClientId,
            ["name"] = item.Name,
            ["audience"] = item.Audience,
            ["redirectUris"] = CanonicalJsonArray(item.RedirectUrisJson),
            ["scopes"] = CanonicalJsonArray(item.AllowedScopesJson),
            ["pkce"] = item.RequirePkce.ToString(),
            ["clientType"] = item.ClientType,
            ["tokenEndpointAuthMethod"] = item.TokenEndpointAuthMethod,
            ["activeCredentialCount"] = activeCredentialCount.ToString()
        }, item.ConfigurationOwner, ReadEditable(dashboardItem), item.IsActive, true);
    }

    public async Task<ParityProjection> ProjectOidcAsync(string displayName)
    {
        var item = await Context.Set<SqlOSOidcConnection>().AsNoTracking().SingleAsync(x => x.DisplayName == displayName);
        var response = await Client.GetFromJsonAsync<JsonElement>(DashboardAdminContracts.OidcConnections);
        var dashboardItem = response.GetProperty("data").EnumerateArray().Single(x => x.GetProperty("displayName").GetString() == displayName);
        return new ParityProjection("oidc_connection", new Dictionary<string, string?>
        {
            ["displayName"] = item.DisplayName,
            ["provider"] = item.ProviderType.ToString(),
            ["clientId"] = item.ClientId,
            ["discoveryUrl"] = item.DiscoveryUrl,
            ["callbacks"] = CanonicalJsonArray(item.AllowedCallbackUrisJson),
            ["scopes"] = CanonicalJsonArray(item.ScopesJson),
            ["storeProviderTokens"] = item.StoreProviderTokens.ToString(),
            ["dashboardStoreProviderTokens"] = dashboardItem.GetProperty("storeProviderTokens").GetBoolean().ToString()
        }, item.ConfigurationOwner, ReadEditable(dashboardItem), item.IsEnabled,
            !string.IsNullOrWhiteSpace(item.ClientSecretEncrypted));
    }

    public async Task<ParityProjection> ProjectScimAsync(string organizationId)
    {
        var item = await Context.Set<SqlOSScimConnection>().AsNoTracking().Include(x => x.Organization).SingleAsync(x => x.OrganizationId == organizationId);
        var response = await Client.GetFromJsonAsync<JsonElement>(DashboardAdminContracts.OrganizationScimConnections(organizationId));
        var dashboardItem = response.GetProperty("data").EnumerateArray().Single(x => x.GetProperty("id").GetString() == item.Id);
        return new ParityProjection("scim_connection", new Dictionary<string, string?>
        {
            ["organization"] = item.Organization?.Slug,
            ["displayName"] = item.DisplayName,
            ["grantBoundaryResourceId"] = item.GrantBoundaryResourceId,
            ["dashboardGrantBoundaryResourceId"] = dashboardItem.GetProperty("grantBoundaryResourceId").GetString(),
            ["dashboardGrantBoundaryStatus"] = dashboardItem.GetProperty("grantBoundary").GetProperty("status").GetString()
        }, item.ConfigurationOwner, ReadEditable(dashboardItem), item.IsEnabled,
            item.TokenHash != null && item.TokenPrefix != null);
    }

    public async Task<ParityProjection> ProjectMachineClientAsync(string clientId)
    {
        var client = await Context.Set<SqlOSClientApplication>().AsNoTracking().SingleAsync(x => x.ClientId == clientId);
        var response = await Client.GetFromJsonAsync<JsonElement>(DashboardAdminContracts.MachineClients);
        var dashboardItem = response.GetProperty("data").EnumerateArray().Single(x => x.GetProperty("clientId").GetString() == clientId);
        if (!FgaOptions.Enabled)
        {
            var metadata = SqlOSMachineClientAdminService.ReadAuthOnlyMetadata(client.MetadataJson);
            return new ParityProjection("machine_client", new Dictionary<string, string?>
            {
                ["clientId"] = client.ClientId,
                ["displayName"] = client.Name,
                ["audience"] = client.Audience,
                ["scopes"] = CanonicalJsonArray(client.AllowedScopesJson),
                ["organization"] = metadata.OrganizationId,
                ["grantCount"] = "0",
                ["emergencyDisabled"] = (client.DisabledAt != null
                    && string.Equals(client.DisabledReason, SqlOSMachineClientAdminService.EmergencyDisabledReason, StringComparison.Ordinal)).ToString()
            }, client.ConfigurationOwner, ReadEditable(dashboardItem),
                client.IsActive && client.DisabledAt == null && (metadata.ExpiresAt == null || metadata.ExpiresAt > DateTime.UtcNow),
                true);
        }

        var account = await Context.Set<SqlOS.Fga.Models.SqlOSFgaServiceAccount>().AsNoTracking()
            .Include(x => x.Subject)
            .SingleAsync(x => x.ClientId == clientId);
        var grantCount = await Context.Set<SqlOS.Fga.Models.SqlOSFgaGrant>().AsNoTracking()
            .CountAsync(x => x.SubjectId == account.SubjectId);
        return new ParityProjection("machine_client", new Dictionary<string, string?>
        {
            ["clientId"] = client.ClientId,
            ["displayName"] = account.Subject!.DisplayName,
            ["audience"] = client.Audience,
            ["scopes"] = CanonicalJsonArray(client.AllowedScopesJson),
            ["organization"] = account.Subject.OrganizationId,
            ["grantCount"] = grantCount.ToString(),
            ["emergencyDisabled"] = (client.DisabledAt != null
                && string.Equals(client.DisabledReason, SqlOSMachineClientAdminService.EmergencyDisabledReason, StringComparison.Ordinal)).ToString()
        }, account.ConfigurationOwner, ReadEditable(dashboardItem),
            client.IsActive && client.DisabledAt == null && (account.ExpiresAt == null || account.ExpiresAt > DateTime.UtcNow),
            true);
    }

    public async Task<ParityProjection> ProjectMfaAsync()
    {
        var item = await Context.Set<SqlOSMfaSettings>().AsNoTracking().SingleAsync(x => x.Id == "default");
        var dashboardItem = await Client.GetFromJsonAsync<JsonElement>(DashboardAdminContracts.MfaSettings);
        return new ParityProjection("mfa_settings", new Dictionary<string, string?>
        {
            ["totp"] = item.TotpEnabled.ToString(),
            ["selfEnrollment"] = item.UserSelfEnrollmentEnabled.ToString(),
            ["recoveryCodes"] = item.RecoveryCodesEnabled.ToString(),
            ["requireAll"] = item.RequireForAllUsers.ToString(),
            ["requirePrivileged"] = item.RequireForOwnersAndAdmins.ToString(),
            ["roles"] = CanonicalJsonArray(item.RequiredRolesJson),
            ["factors"] = CanonicalJsonArray(item.AvailableFactorsJson)
        }, item.ConfigurationOwner, ReadEditable(dashboardItem), item.Enabled, true);
    }

    public async Task<ParityProjection> ProjectAuthPageAsync()
    {
        var item = await Context.Set<SqlOSAuthPageSettings>().AsNoTracking().SingleAsync(x => x.Id == "default");
        var dashboardItem = await Client.GetFromJsonAsync<JsonElement>(DashboardAdminContracts.AuthPageSettings);
        return new ParityProjection("auth_page_settings", new Dictionary<string, string?>
        {
            ["primaryColor"] = item.PrimaryColor,
            ["accentColor"] = item.AccentColor,
            ["backgroundColor"] = item.BackgroundColor,
            ["layout"] = item.Layout,
            ["pageTitle"] = item.PageTitle,
            ["pageSubtitle"] = item.PageSubtitle,
            ["enablePasswordSignup"] = item.EnablePasswordSignup.ToString(),
            ["credentialTypes"] = CanonicalJsonArray(item.EnabledCredentialTypesJson),
            ["hasLogo"] = (!string.IsNullOrWhiteSpace(item.LogoBase64)).ToString()
        }, item.AuthPageConfigurationOwner, ReadEditable(dashboardItem), true, true);
    }

    public async Task<ParityProjection> ProjectAuthEmailAsync()
    {
        var item = await Context.Set<SqlOSAuthPageSettings>().AsNoTracking().SingleAsync(x => x.Id == "default");
        var dashboardItem = await Client.GetFromJsonAsync<JsonElement>(DashboardAdminContracts.AuthEmailSettings);
        return new ParityProjection("auth_email_settings", new Dictionary<string, string?>
        {
            ["applicationName"] = item.EmailApplicationName,
            ["primaryColor"] = item.EmailPrimaryColor,
            ["accentColor"] = item.EmailAccentColor,
            ["backgroundColor"] = item.EmailBackgroundColor,
            ["hasLogo"] = (!string.IsNullOrWhiteSpace(item.EmailLogoBase64)).ToString()
        }, item.EmailConfigurationOwner, ReadEditable(dashboardItem), true, true);
    }

    public async Task<ParityProjection> ProjectScopeDisplayNameAsync(string scope)
    {
        var item = await Context.Set<SqlOSScopeDisplayName>().AsNoTracking().SingleAsync(x => x.Scope == scope);
        var response = await Client.GetFromJsonAsync<JsonElement>(DashboardAdminContracts.ScopeDisplayNames);
        var dashboardItem = response.GetProperty("data").EnumerateArray()
            .Single(x => x.GetProperty("scope").GetString() == scope);
        return new ParityProjection("scope_display_name", new Dictionary<string, string?>
        {
            ["scope"] = item.Scope,
            ["displayName"] = item.DisplayName,
            ["description"] = item.Description
        }, item.ConfigurationOwner, ReadEditable(dashboardItem), true, true);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        _scope.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private static string CanonicalJsonArray(string json)
        => JsonSerializer.Serialize((JsonSerializer.Deserialize<string[]>(json) ?? []).Order(StringComparer.Ordinal));

    private static bool ReadEditable(JsonElement item)
        => item.GetProperty("ownership").GetProperty("isEditable").GetBoolean();
}
