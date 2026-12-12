using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlOS.AuthServer.Contracts;
using SqlOS.AuthServer.Extensions;
using SqlOS.AuthServer.Interfaces;
using SqlOS.AuthServer.Services;
using SqlOS.Email.Contracts;
using SqlOS.Email.Interfaces;
using SqlOS.Email.Services;
using SqlOS.Extensions;
using SqlOS.Fga.Interfaces;
using SqlOS.Fga.Models;
using SqlOS.IntegrationTests.Infrastructure;
using SqlOS.Services;

namespace SqlOS.IntegrationTests;

[TestClass]
public sealed class AuthOnlyIntegrationTests
{
    private const string Origin = "https://authonly.integration.test";
    private const string ApiAudience = $"{Origin}/api";
    private const string BrowserClientId = "authonly-web";
    private const string RedirectUri = $"{Origin}/auth/callback";
    private const string CodeMachineSecret = "authonly-seeded-machine-secret-with-256-bits-entropy-12345";

    [TestMethod]
    public async Task AuthOnlyHost_OnFreshRealSqlDatabase_CreatesZeroFgaTablesOrFunctions_AndRunsFullAuthMachineEmailAndDashboardLifecycle()
    {
        var databaseName = $"SqlOSAuthOnly_{Guid.NewGuid():N}"[..30];
        await TestDatabase.CreateDatabaseAsync(AspireFixture.SqlConnectionString, databaseName);
        var connectionString = TestDatabase.CreateIsolatedConnectionString(AspireFixture.SqlConnectionString, databaseName);

        var emails = new TestAuthEmailSender { IsConfigured = true };
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseTestServer();
        builder.AddSqlOS<AuthOnlyIntegrationDbContext>(
            db => db.UseTestProvider(connectionString),
            options =>
            {
                options.Fga.Enabled = false;
                options.ConfigureApplication("AuthOnly App", app =>
                {
                    app.Origin = Origin;
                    app.Api = "/api";
                    app.Headless("/auth/login");
                });
                options.AuthServer.SeedClient(client =>
                {
                    client.ClientId = BrowserClientId;
                    client.Name = "AuthOnly Web";
                    client.Audience = ApiAudience;
                    client.RedirectUris = [RedirectUri];
                    client.ClientType = "public_pkce";
                    client.RequirePkce = true;
                    client.IsFirstParty = true;
                    client.AllowedScopes = ["openid", "profile", "email"];
                });
                options.AuthServer.SeedMachineClient("seeded-sync-worker", (client, machine) =>
                {
                    client.Name = "Seeded Sync Worker";
                    client.Audience = ApiAudience;
                    client.AllowedScopes = ["jobs.run"];
                    machine.SecretResolver = () => CodeMachineSecret;
                });
                options.AuthServer.SeedAuthPage(page =>
                {
                    page.EnabledCredentialTypes = ["password"];
                    page.EnablePasswordSignup = true;
                });
            });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IDataProtectionProvider>(AspireFixture.DataProtectionProvider);
        builder.Services.RemoveAll<ISqlOSAuthEmailSender>();
        builder.Services.AddSingleton<ISqlOSAuthEmailSender>(emails);
        builder.Services.RemoveAll<ISqlOSEmailSender>();
        builder.Services.AddSingleton<ISqlOSEmailSender>(emails);
        builder.Services.RemoveAll<IHostedService>();

        var app = builder.Build();
        app.MapGet("/api/me", (HttpContext http) =>
        {
            var validated = http.GetSqlOSValidatedToken();
            return validated == null
                ? Results.Unauthorized()
                : Results.Ok(new
                {
                    userId = validated.UserId,
                    organizationId = validated.OrganizationId,
                    clientId = validated.ClientId,
                    audience = validated.Audience,
                    scope = validated.Scope
                });
        }).RequireAuthorization();

        try
        {
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AuthOnlyIntegrationDbContext>();
                db.Model.FindEntityType(typeof(SqlOSFgaResource)).Should().BeNull();
                db.Model.FindEntityType(typeof(SqlOSFgaServiceAccount)).Should().BeNull();

                await db.Database.EnsureCreatedAsync();
                await scope.ServiceProvider.GetRequiredService<SqlOSBootstrapper>().InitializeAsync();

                // 1. Confirm ZERO SqlOSFga* or SqlOSFgaPage_* tables and ZERO FGA functions exist in information_schema.
                var tables = await ListTablesAsync(db);
                tables.Should().Contain(t => string.Equals(t, "SqlOSUsers", StringComparison.OrdinalIgnoreCase));
                tables.Should().Contain(t => string.Equals(t, "SqlOSOrganizations", StringComparison.OrdinalIgnoreCase));
                tables.Should().Contain(t => string.Equals(t, "SqlOSClientApplications", StringComparison.OrdinalIgnoreCase));
                tables.Should().Contain(t => string.Equals(t, "SqlOSClientCredentials", StringComparison.OrdinalIgnoreCase));
                tables.Should().Contain(t => string.Equals(t, "SqlOSEmailTemplates", StringComparison.OrdinalIgnoreCase));
                tables.Should().Contain(t => string.Equals(t, "AuthOnlyChecklistItems", StringComparison.OrdinalIgnoreCase));
                tables.Should().NotContain(
                    t => t.Contains("SqlOSFga", StringComparison.OrdinalIgnoreCase),
                    "AuthN-only mode must create zero SqlOSFga* or SqlOSFgaPage_* tables");

                var routines = await ListRoutinesAsync(db);
                routines.Should().NotContain(
                    r => r.Equals("fn_IsResourceAccessible", StringComparison.OrdinalIgnoreCase)
                        || r.Equals("fn_ResourceAncestors", StringComparison.OrdinalIgnoreCase)
                        || r.Equals("fn_PageNodes", StringComparison.OrdinalIgnoreCase),
                    "AuthN-only mode must create zero FGA SQL functions");

                // Application entity saves work cleanly even if the entity implements ISqlOSResourceEntity.
                db.Items.Add(new AuthOnlyChecklistItem
                {
                    Id = "item_1",
                    ResourceId = "item::1",
                    Title = "Verify zero FGA tables"
                });
                await db.SaveChangesAsync();
                (await db.Items.CountAsync()).Should().Be(1);
            }

            await app.StartAsync();
            using var http = app.GetTestClient();
            http.BaseAddress = new Uri(Origin);

            // 2. Full Headless OIDC PKCE signup -> code exchange -> protected API JWT validation -> refresh rotation -> login.
            var (signupRequestId, signupVerifier) = await StartHeadlessPkceAsync(http);
            var userEmail = $"founder-{Guid.NewGuid():N}@acme.test";

            using var identifyResp = await http.PostAsJsonAsync("/sqlos/auth/headless/identify", new
            {
                requestId = signupRequestId,
                email = userEmail
            });
            identifyResp.StatusCode.Should().Be(HttpStatusCode.OK);

            using var signupResp = await http.PostAsJsonAsync("/sqlos/auth/headless/signup", new
            {
                requestId = signupRequestId,
                displayName = "Ada Lovelace",
                email = userEmail,
                password = "P@ssword123!Strong",
                organizationName = "Acme Robotics"
            });
            signupResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var signupBody = await signupResp.Content.ReadFromJsonAsync<JsonElement>();
            signupBody.GetProperty("type").GetString().Should().Be("redirect");
            var signupCode = ExtractQueryParameter(signupBody.GetProperty("redirectUrl").GetString()!, "code");

            var tokens = await ExchangeAuthorizationCodeAsync(http, signupCode, signupVerifier);
            var accessToken = tokens.GetProperty("access_token").GetString()!;
            var refreshToken = tokens.GetProperty("refresh_token").GetString()!;
            tokens.GetProperty("id_token").GetString().Should().NotBeNullOrWhiteSpace();

            using var meReq = new HttpRequestMessage(HttpMethod.Get, "/api/me");
            meReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var meResp = await http.SendAsync(meReq);
            meResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var meJson = await meResp.Content.ReadFromJsonAsync<JsonElement>();
            var signedUpUserId = meJson.GetProperty("userId").GetString()!;
            var signedUpOrgId = meJson.GetProperty("organizationId").GetString()!;
            signedUpUserId.Should().NotBeNullOrWhiteSpace();
            signedUpOrgId.Should().NotBeNullOrWhiteSpace();

            // Refresh token rotation
            using var refreshResp = await http.PostAsync("/sqlos/auth/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = BrowserClientId,
                ["refresh_token"] = refreshToken
            }));
            refreshResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var refreshed = await refreshResp.Content.ReadFromJsonAsync<JsonElement>();
            var rotatedAccessToken = refreshed.GetProperty("access_token").GetString()!;

            using var meAfterRefreshReq = new HttpRequestMessage(HttpMethod.Get, "/api/me");
            meAfterRefreshReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rotatedAccessToken);
            using var meAfterRefreshResp = await http.SendAsync(meAfterRefreshReq);
            meAfterRefreshResp.StatusCode.Should().Be(HttpStatusCode.OK);

            // Headless PKCE password login for the existing user
            var (loginRequestId, loginVerifier) = await StartHeadlessPkceAsync(http);
            using var loginResp = await http.PostAsJsonAsync("/sqlos/auth/headless/password/login", new
            {
                requestId = loginRequestId,
                email = userEmail,
                password = "P@ssword123!Strong"
            });
            loginResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var loginBody = await loginResp.Content.ReadFromJsonAsync<JsonElement>();
            loginBody.GetProperty("type").GetString().Should().Be("redirect");
            var loginCode = ExtractQueryParameter(loginBody.GetProperty("redirectUrl").GetString()!, "code");
            var loginTokens = await ExchangeAuthorizationCodeAsync(http, loginCode, loginVerifier);
            loginTokens.GetProperty("access_token").GetString().Should().NotBeNullOrWhiteSpace();

            // 3. Organizations & Memberships via admin API
            using var createOrgResp = await http.PostAsJsonAsync("/sqlos/admin/auth/api/organizations", new
            {
                name = "Secondary Division",
                slug = $"division-{Guid.NewGuid():N}"[..24]
            });
            createOrgResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var secondaryOrgId = (await createOrgResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

            using var createMembershipResp = await http.PostAsJsonAsync("/sqlos/admin/auth/api/memberships", new
            {
                organizationId = secondaryOrgId,
                userId = signedUpUserId,
                role = "admin"
            });
            createMembershipResp.StatusCode.Should().Be(HttpStatusCode.OK);

            // 4. Machine Clients: code-seeded + dashboard-created, client_credentials token minting, rotation, and database-clock revocation
            var seededMachineToken = await ExchangeClientCredentialsAsync(http, "seeded-sync-worker", CodeMachineSecret, ApiAudience, "jobs.run");
            using var seededMachineMeReq = new HttpRequestMessage(HttpMethod.Get, "/api/me");
            seededMachineMeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", seededMachineToken);
            using var seededMachineMeResp = await http.SendAsync(seededMachineMeReq);
            seededMachineMeResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var seededMachineMe = await seededMachineMeResp.Content.ReadFromJsonAsync<JsonElement>();
            seededMachineMe.GetProperty("clientId").GetString().Should().Be("seeded-sync-worker");

            using var createMachineResp = await http.PostAsJsonAsync("/sqlos/admin/auth/api/machine-clients", new
            {
                clientId = "billing-worker",
                displayName = "Billing Worker",
                description = "Mints M2M billing tokens",
                audience = ApiAudience,
                scopes = new[] { "billing.sync" },
                organizationId = secondaryOrgId,
                expiresAt = (DateTime?)null,
                grants = Array.Empty<object>()
            });
            createMachineResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var createdMachineBody = await createMachineResp.Content.ReadFromJsonAsync<JsonElement>();
            var machineSecret = createdMachineBody.GetProperty("clientSecret").GetString()!;

            var machineToken = await ExchangeClientCredentialsAsync(http, "billing-worker", machineSecret, ApiAudience, "billing.sync");
            using var machineMeReq = new HttpRequestMessage(HttpMethod.Get, "/api/me");
            machineMeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", machineToken);
            using var machineMeResp = await http.SendAsync(machineMeReq);
            machineMeResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var machineMe = await machineMeResp.Content.ReadFromJsonAsync<JsonElement>();
            machineMe.GetProperty("clientId").GetString().Should().Be("billing-worker");
            machineMe.GetProperty("organizationId").GetString().Should().Be(secondaryOrgId);

            // Rotate secret
            using var rotateMachineResp = await http.PostAsync("/sqlos/admin/auth/api/machine-clients/billing-worker/rotate", null);
            rotateMachineResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var rotatedSecret = (await rotateMachineResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("clientSecret").GetString()!;
            var rotatedMachineToken = await ExchangeClientCredentialsAsync(http, "billing-worker", rotatedSecret, ApiAudience, "billing.sync");

            // Revoke machine client and verify previously minted token stops validating immediately
            using var revokeMachineResp = await http.PostAsync("/sqlos/admin/auth/api/machine-clients/billing-worker/revoke", null);
            revokeMachineResp.StatusCode.Should().Be(HttpStatusCode.OK);

            using var revokedMeReq = new HttpRequestMessage(HttpMethod.Get, "/api/me");
            revokedMeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rotatedMachineToken);
            using var revokedMeResp = await http.SendAsync(revokedMeReq);
            revokedMeResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            // 5. Transactional Email Templates
            var templatesResp = await http.GetAsync("/sqlos/admin/email/api/templates");
            templatesResp.StatusCode.Should().Be(HttpStatusCode.OK);

            await using (var emailScope = app.Services.CreateAsyncScope())
            {
                var emailAdmin = emailScope.ServiceProvider.GetRequiredService<SqlOSEmailAdminService>();
                await emailAdmin.CreateTemplateAsync(new SqlOSCreateEmailTemplateRequest(
                    "welcome-notice",
                    "Welcome Notice",
                    "Welcome {name}",
                    "<p>Hello {name}</p>",
                    "Hello {name}"));

                var transactional = emailScope.ServiceProvider.GetRequiredService<ISqlOSTransactionalEmailService>();
                var sent = await transactional.SendAsync(new SqlOSSendEmailRequest(
                    "welcome-notice",
                    userEmail,
                    new Dictionary<string, object?> { ["name"] = "Ada" }));
                sent.Status.Should().Be("queued");
            }

            emails.Messages.Should().Contain(m => m.To == userEmail && m.Subject == "Welcome Ada");

            // 6. /sqlos Dashboard Shell & Admin Endpoints
            using var shellResp = await http.GetAsync("/sqlos/");
            shellResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var shellHtml = await shellResp.Content.ReadAsStringAsync();
            shellHtml.Should().Contain("\"fgaEnabled\":false");
            shellHtml.Should().Contain("id=\"nav-group-fga\" hidden>");
            shellHtml.Should().NotContain("/admin/fga/app.js");

            var overview = await http.GetFromJsonAsync<JsonElement>("/sqlos/admin/auth/api/stats");
            overview.GetProperty("fgaEnabled").GetBoolean().Should().BeFalse();
            overview.GetProperty("users").GetInt32().Should().BeGreaterThanOrEqualTo(1);
            overview.GetProperty("organizations").GetInt32().Should().BeGreaterThanOrEqualTo(2);

            foreach (var endpoint in new[]
            {
                "/sqlos/admin/auth/api/users",
                "/sqlos/admin/auth/api/organizations",
                "/sqlos/admin/auth/api/memberships",
                "/sqlos/admin/auth/api/clients",
                "/sqlos/admin/auth/api/machine-clients",
                "/sqlos/admin/auth/api/sessions",
                "/sqlos/admin/audit/api/events",
                "/sqlos/admin/email/api/messages"
            })
            {
                using var adminResp = await http.GetAsync(endpoint);
                adminResp.StatusCode.Should().Be(HttpStatusCode.OK, $"AuthN admin endpoint {endpoint} must succeed when FGA is disabled");
            }

            (await http.GetAsync("/sqlos/admin/fga/api/stats")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await http.GetAsync("/sqlos/admin/fga/resources")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            await TestDatabase.DropDatabaseAsync(AspireFixture.SqlConnectionString, databaseName);
        }
    }

    [TestMethod]
    public async Task SharedDbContextType_WithFgaDisabled_DoesNotCollideWithSharedFgaEnabledModel_AndCreatesZeroFgaTables()
    {
        // AspireFixture.SharedContext uses TestSqlOSDbContext with FGA enabled.
        AspireFixture.SharedContext.Model.FindEntityType(typeof(SqlOSFgaResource)).Should().NotBeNull();

        var databaseName = $"SqlOSSharedCtx_{Guid.NewGuid():N}"[..30];
        await TestDatabase.CreateDatabaseAsync(AspireFixture.SqlConnectionString, databaseName);
        var connectionString = TestDatabase.CreateIsolatedConnectionString(AspireFixture.SqlConnectionString, databaseName);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<TestSqlOSDbContext>(db => db.UseTestProvider(connectionString));
        builder.Services.AddSqlOS<TestSqlOSDbContext>(options =>
        {
            options.Fga.Enabled = false;
            options.UseSingleApplication("Shared Context App", app =>
            {
                app.Origin = Origin;
                app.Api = "/api";
            });
        });
        builder.Services.AddSingleton<IDataProtectionProvider>(AspireFixture.DataProtectionProvider);
        builder.Services.RemoveAll<IHostedService>();

        var app = builder.Build();
        try
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TestSqlOSDbContext>();
            db.Model.FindEntityType(typeof(SqlOSFgaResource)).Should().BeNull();
            AspireFixture.SharedContext.Model.FindEntityType(typeof(SqlOSFgaResource)).Should().NotBeNull();

            await db.Database.EnsureCreatedAsync();
            await scope.ServiceProvider.GetRequiredService<SqlOSBootstrapper>().InitializeAsync();

            var tables = await ListTablesAsync(db);
            tables.Should().NotContain(t => t.Contains("SqlOSFga", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await app.DisposeAsync();
            await TestDatabase.DropDatabaseAsync(AspireFixture.SqlConnectionString, databaseName);
        }
    }

    private static async Task<(string RequestId, string CodeVerifier)> StartHeadlessPkceAsync(HttpClient http)
    {
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var authorizeUrl = QueryHelpers.AddQueryString("/sqlos/auth/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = BrowserClientId,
            ["redirect_uri"] = RedirectUri,
            ["scope"] = "openid profile email",
            ["state"] = Guid.NewGuid().ToString("N"),
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["resource"] = ApiAudience
        });
        using var authorizeResp = await http.GetAsync(authorizeUrl);
        authorizeResp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var location = authorizeResp.Headers.Location!.ToString();
        var requestId = ExtractQueryParameter(location, "request");
        requestId.Should().NotBeNullOrWhiteSpace();
        return (requestId, verifier);
    }

    private static async Task<JsonElement> ExchangeAuthorizationCodeAsync(HttpClient http, string code, string codeVerifier)
    {
        using var response = await http.PostAsync("/sqlos/auth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = BrowserClientId,
            ["redirect_uri"] = RedirectUri,
            ["code"] = code,
            ["code_verifier"] = codeVerifier,
            ["resource"] = ApiAudience
        }));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).Clone();
    }

    private static async Task<string> ExchangeClientCredentialsAsync(
        HttpClient http,
        string clientId,
        string clientSecret,
        string resource,
        string scope)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/sqlos/auth/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["resource"] = resource,
                ["scope"] = scope
            })
        };
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(clientId)}:{Uri.EscapeDataString(clientSecret)}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        using var response = await http.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!;
    }

    private static string ExtractQueryParameter(string url, string key)
    {
        var uri = Uri.TryCreate(url, UriKind.Absolute, out var absolute)
            ? absolute
            : new Uri(new Uri(Origin), url);
        return QueryHelpers.ParseQuery(uri.Query)[key].ToString();
    }

    private static async Task<List<string>> ListTablesAsync(DbContext context)
        => await context.Database
            .SqlQueryRaw<string>(
                TestDatabase.IsPostgreSql
                    ? "SELECT table_name AS \"Value\" FROM information_schema.tables WHERE table_type = 'BASE TABLE'"
                    : "SELECT table_name AS [Value] FROM information_schema.tables WHERE table_type = 'BASE TABLE'")
            .ToListAsync();

    private static async Task<List<string>> ListRoutinesAsync(DbContext context)
        => await context.Database
            .SqlQueryRaw<string>(
                TestDatabase.IsPostgreSql
                    ? "SELECT routine_name AS \"Value\" FROM information_schema.routines"
                    : "SELECT routine_name AS [Value] FROM information_schema.routines")
            .ToListAsync();

    public sealed class AuthOnlyIntegrationDbContext(DbContextOptions<AuthOnlyIntegrationDbContext> options)
        : SqlOSDbContext<AuthOnlyIntegrationDbContext>(options)
    {
        public DbSet<AuthOnlyChecklistItem> Items => Set<AuthOnlyChecklistItem>();

        protected override void OnApplicationModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<AuthOnlyChecklistItem>(entity =>
            {
                entity.ToTable("AuthOnlyChecklistItems");
                entity.HasKey(x => x.Id);
                entity.Property(x => x.Title).HasMaxLength(200).IsRequired();
                entity.HasIndex(x => new { x.Title, x.Id });
            });
        }
    }

    public sealed class AuthOnlyChecklistItem : ISqlOSResourceEntity
    {
        public string Id { get; set; } = string.Empty;
        public string ResourceId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string ResourceTypeId => "item";
        public string ResourceName => Title;
        public string? ParentResourceId => "root";
        public string? ResourceDescription => null;
        public bool ResourceIsActive => true;
    }
}
