using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlOS.AuthServer.Configuration;
using SqlOS.AuthServer.Contracts;
using SqlOS.AuthServer.Models;
using SqlOS.AuthServer.Services;
using SqlOS.Configuration;
using SqlOS.Extensions;
using SqlOS.Fga.Extensions;
using SqlOS.Fga.Interfaces;
using SqlOS.Fga.Models;
using SqlOS.Fga.Paging;
using SqlOS.Fga.Services;
using SqlOS.Tests.Infrastructure;

namespace SqlOS.Tests;

[TestClass]
public sealed class SqlOSAuthOnlyModeTests
{
    [TestMethod]
    public void FgaEnabled_DefaultsToTrue()
    {
        var options = new SqlOSOptions();
        options.Fga.Enabled.Should().BeTrue();
    }

    [TestMethod]
    public async Task AddSqlOS_WithFgaDisabled_ExcludesAllFgaEntitiesPageOrdersAndServices_WhileParallelFgaHostKeepsThem()
    {
        var authOnlyTask = BuildSqlOSDbContextHostAsync(fgaEnabled: false);
        var fullStackTask = BuildSqlOSDbContextHostAsync(fgaEnabled: true);
        var hosts = await Task.WhenAll(authOnlyTask, fullStackTask);
        await using var authOnly = hosts[0];
        await using var fullStack = hosts[1];

        using var authOnlyScope = authOnly.Services.CreateScope();
        using var fullStackScope = fullStack.Services.CreateScope();

        var authOnlyDb = authOnlyScope.ServiceProvider.GetRequiredService<AuthOnlyDerivedDbContext>();
        var fullStackDb = fullStackScope.ServiceProvider.GetRequiredService<AuthOnlyDerivedDbContext>();

        var authOnlyEntities = authOnlyDb.Model.GetEntityTypes().Select(e => e.Name).ToList();
        authOnlyEntities.Should().NotContain(name => name.Contains("SqlOSFga", StringComparison.Ordinal));
        authOnlyDb.Model.FindEntityType(typeof(SqlOSFgaResource)).Should().BeNull();
        authOnlyDb.Model.FindEntityType(typeof(SqlOSFgaServiceAccount)).Should().BeNull();
        SqlOSFgaPageOrders.All(authOnlyDb.Model).Should().BeEmpty();

        var fullStackEntities = fullStackDb.Model.GetEntityTypes().Select(e => e.Name).ToList();
        fullStackEntities.Should().Contain(name => name.Contains("SqlOSFgaResource", StringComparison.Ordinal));
        fullStackDb.Model.FindEntityType(typeof(SqlOSFgaResource)).Should().NotBeNull();
        fullStackDb.Model.FindEntityType(typeof(SqlOSFgaServiceAccount)).Should().NotBeNull();
        SqlOSFgaPageOrders.All(fullStackDb.Model).Should().NotBeEmpty();

        authOnlyScope.ServiceProvider.GetService<ISqlOSFgaAuthService>().Should().BeNull();
        authOnlyScope.ServiceProvider.GetService<ISqlOSFgaSubjectService>().Should().BeNull();
        authOnlyScope.ServiceProvider.GetService<ISqlOSFgaDbContext>().Should().BeNull();
        authOnlyScope.ServiceProvider.GetService<SqlOSFgaSchemaInitializer>().Should().BeNull();
        authOnlyScope.ServiceProvider.GetService<SqlOSFgaFunctionInitializer>().Should().BeNull();
        authOnlyScope.ServiceProvider.GetService<SqlOSFgaSeedService>().Should().BeNull();
        authOnlyScope.ServiceProvider.GetService<SqlOSCustomRoleService>().Should().BeNull();

        fullStackScope.ServiceProvider.GetService<ISqlOSFgaAuthService>().Should().NotBeNull();
        fullStackScope.ServiceProvider.GetService<ISqlOSFgaDbContext>().Should().NotBeNull();

        // Saving an application entity that implements ISqlOSResourceEntity succeeds without FGA sync or page orders.
        authOnlyDb.Documents.Add(new AuthOnlyDocument
        {
            Id = "doc_1",
            ResourceId = "doc::1",
            Title = "Architecture Decision"
        });
        await authOnlyDb.SaveChangesAsync();
        (await authOnlyDb.Documents.CountAsync()).Should().Be(1);

        // Calling ToPageAsync when FGA is disabled fails closed with an actionable message.
        await FluentActions.Invoking(() => authOnlyDb.Documents.OrderBy(d => d.Title).ToPageAsync("usr_1", "doc.read", 10))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Fga.Enabled = true*");
    }

    [TestMethod]
    public void AddSqlOS_WithFgaDisabled_RejectsFgaSpecificSeeds_AndSkipsFgaHierarchyDepthValidation()
    {
        var validServices = new ServiceCollection();
        validServices.AddDbContext<TestSqlOSInMemoryDbContext>(db => db.UseInMemoryDatabase(Guid.NewGuid().ToString("N")));
        Action allowZeroDepthWhenDisabled = () => validServices.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.Fga.Enabled = false;
            options.Fga.MaxResourceHierarchyDepth = 0;
        });
        allowZeroDepthWhenDisabled.Should().NotThrow();

        AssertInvalidAuthOnlyConfiguration(
            options =>
            {
                options.Fga.Enabled = false;
                options.Fga.Seed(seed => seed.ResourceType("workspace", "Workspace"));
            },
            "Fga.Seed cannot be configured when Fga.Enabled is false.");

        AssertInvalidAuthOnlyConfiguration(
            options =>
            {
                options.Fga.Enabled = false;
                options.UseSingleApplication("Acme", app =>
                {
                    app.Origin = "https://acme.example.test";
                    app.Authorization(fga => fga.ResourceType("workspace", "Workspace"));
                });
            },
            "Fga.Seed cannot be configured when Fga.Enabled is false.");

        AssertInvalidAuthOnlyConfiguration(
            options =>
            {
                options.Fga.Enabled = false;
                options.AuthServer.SeedMachineClient("worker", (client, machine) =>
                {
                    client.Audience = "https://api.example.test";
                    client.AllowedScopes = ["jobs.run"];
                    machine.SecretResolver = () => new string('s', 64);
                    machine.Grant("res_1", "role_1");
                });
            },
            "Machine-client FGA grants cannot be configured when Fga.Enabled is false.");

        AssertInvalidAuthOnlyConfiguration(
            options =>
            {
                options.Fga.Enabled = false;
                options.AuthServer.SeedClient(client =>
                {
                    client.ClientId = "portal";
                    client.Name = "Portal";
                    client.RedirectUris = ["https://portal.example.test/callback"];
                    client.AccessMode = SqlOSApplicationAccessModes.SelectedUsersGroupsRoles;
                    client.AssignGroup("eng", "grp_eng");
                });
            },
            "Application access assignments for FGA groups or agents require Fga.Enabled = true.");

        AssertInvalidAuthOnlyConfiguration(
            options =>
            {
                options.Fga.Enabled = false;
                options.AuthServer.SeedScimConnection("entra", scim =>
                {
                    scim.OrganizationSlug = "acme";
                    scim.Token = new string('t', 48);
                    scim.GrantBoundaryResourceId = "org::acme";
                });
            },
            "SCIM FGA grant boundaries and group mappings require Fga.Enabled = true.");
    }

    [TestMethod]
    public async Task MachineClients_WithFgaDisabled_ShareThreeControlPlaneParity_MintAndValidateTokens_RotateRevokeAndDeleteOrganization()
    {
        const string codeSecret = "code-authonly-machine-secret-with-256-bits-entropy-12345";
        const string audience = "https://api.parity.test/jobs";

        await using var code = await ControlPlaneParityHarness.CreateAuthOnlyAsync(options =>
            options.SeedMachineClient("parity-worker", (client, machine) =>
            {
                client.Name = "Parity worker";
                client.Audience = audience;
                client.AllowedScopes = ["jobs.run"];
                machine.SecretResolver = () => codeSecret;
            }));
        await using var service = await ControlPlaneParityHarness.CreateAuthOnlyAsync();
        await using var dashboard = await ControlPlaneParityHarness.CreateAuthOnlyAsync();

        code.Context.Model.FindEntityType(typeof(SqlOSFgaServiceAccount)).Should().BeNull();
        service.Context.Model.FindEntityType(typeof(SqlOSFgaServiceAccount)).Should().BeNull();
        dashboard.Context.Model.FindEntityType(typeof(SqlOSFgaServiceAccount)).Should().BeNull();

        await code.ReconcileStartupAsync();
        var serviceCreated = await service.Machines.CreateAsync(new SqlOSCreateMachineClientRequest(
            "parity-worker", "Parity worker", null, audience, ["jobs.run"], null, null, []));
        var dashboardCreated = await dashboard.PostDashboardAsync(DashboardAdminContracts.MachineClients, new
        {
            clientId = "parity-worker",
            displayName = "Parity worker",
            description = (string?)null,
            audience,
            scopes = new[] { "jobs.run" },
            organizationId = (string?)null,
            expiresAt = (DateTime?)null,
            grants = Array.Empty<object>()
        });
        var dashboardSecret = dashboardCreated.GetProperty("clientSecret").GetString()!;

        var projections = new[]
        {
            await code.ProjectMachineClientAsync("parity-worker"),
            await service.ProjectMachineClientAsync("parity-worker"),
            await dashboard.ProjectMachineClientAsync("parity-worker")
        };
        projections[1].Configuration.Should().BeEquivalentTo(projections[0].Configuration);
        projections[2].Configuration.Should().BeEquivalentTo(projections[0].Configuration);
        projections[0].Owner.Should().Be(SqlOSConfigurationOwners.Code);
        projections[0].IsEditable.Should().BeFalse();
        projections[1].Owner.Should().Be(SqlOSConfigurationOwners.Dashboard);
        projections[2].Owner.Should().Be(SqlOSConfigurationOwners.Dashboard);

        // Mint and validate real client_credentials tokens without any SqlOSFga* tables.
        var codeToken = await ExchangeClientCredentialsAsync(code.Client, "parity-worker", codeSecret, audience, "jobs.run");
        var serviceToken = await ExchangeClientCredentialsAsync(service.Client, "parity-worker", serviceCreated.ClientSecret, audience, "jobs.run");
        var dashboardToken = await ExchangeClientCredentialsAsync(dashboard.Client, "parity-worker", dashboardSecret, audience, "jobs.run");

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(serviceToken);
        jwt.Subject.Should().Be("parity-worker");
        jwt.Claims.Should().ContainSingle(c => c.Type == "token_kind" && c.Value == "service");

        (await code.Crypto.ValidateAccessTokenAsync(codeToken, audience)).Should().NotBeNull();
        (await service.Crypto.ValidateAccessTokenAsync(serviceToken, audience)).Should().NotBeNull();
        (await dashboard.Crypto.ValidateAccessTokenAsync(dashboardToken, audience)).Should().NotBeNull();

        // FGA grant APIs fail closed when FGA is disabled.
        await FluentActions.Invoking(() => service.Machines.AddGrantAsync("parity-worker", new SqlOSMachineClientGrantRequest("res_1", "role_1")))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Fga.Enabled = true*");
        await FluentActions.Invoking(() => service.Machines.CreateAsync(new SqlOSCreateMachineClientRequest(
                "with-grants", "With grants", null, audience, ["jobs.run"], null, null, [new("res_1", "role_1")])))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Fga.Enabled = true*");

        // Rotate secret and validate credential check.
        (await service.Machines.ValidateCredentialAsync("parity-worker", serviceCreated.ClientSecret, audience, ["jobs.run"])).Valid.Should().BeTrue();
        var rotated = await service.Machines.RotateAsync("parity-worker");
        (await service.Machines.ValidateCredentialAsync("parity-worker", serviceCreated.ClientSecret, audience, ["jobs.run"])).Valid.Should().BeFalse();
        (await service.Machines.ValidateCredentialAsync("parity-worker", rotated.ClientSecret, audience, ["jobs.run"])).Valid.Should().BeTrue();

        // Emergency disable and re-enable on code-owned client.
        await code.Machines.EmergencyDisableAsync("parity-worker");
        (await code.Crypto.ValidateAccessTokenAsync(codeToken, audience)).Should().BeNull();
        await code.ReconcileStartupAsync();
        (await code.ProjectMachineClientAsync("parity-worker")).IsEnabled.Should().BeFalse();
        await code.Machines.EmergencyEnableAsync("parity-worker");
        (await code.Crypto.ValidateAccessTokenAsync(codeToken, audience)).Should().NotBeNull();

        // Revoke dashboard-owned client via both admin service and protocol service.
        await service.Machines.RevokeAsync("parity-worker");
        (await service.Crypto.ValidateAccessTokenAsync(serviceToken, audience)).Should().BeNull();

        await dashboard.ClientCredentials.RevokeAsync("parity-worker", "admin-1");
        (await dashboard.Crypto.ValidateAccessTokenAsync(dashboardToken, audience)).Should().BeNull();

        // Organization soft-deletion revokes organization-bound machine clients in AuthN-only mode.
        var org = await service.Admin.CreateOrganizationAsync(new SqlOSCreateOrganizationRequest("Northwind", "northwind"));
        var orgWorker = await service.Machines.CreateAsync(new SqlOSCreateMachineClientRequest(
            "org-worker", "Org Worker", null, audience, ["jobs.run"], org.Id, null, []));
        var orgToken = await ExchangeClientCredentialsAsync(service.Client, "org-worker", orgWorker.ClientSecret, audience, "jobs.run");
        var validatedOrgToken = await service.Crypto.ValidateAccessTokenAsync(orgToken, audience);
        validatedOrgToken.Should().NotBeNull();
        validatedOrgToken!.OrganizationId.Should().Be(org.Id);

        var deletion = service.Context is var _
            ? new SqlOSIdentityDeletionService(service.Context, [])
            : null!;
        await deletion.DeleteOrganizationAsync(org.Id, "operator", confirm: true);
        (await service.Crypto.ValidateAccessTokenAsync(orgToken, audience)).Should().BeNull();

        // Overview stats endpoint reports fgaEnabled: false and queries zero FGA tables.
        var stats = await service.Client.GetFromJsonAsync<JsonElement>("/sqlos/admin/auth/api/stats");
        stats.GetProperty("fgaEnabled").GetBoolean().Should().BeFalse();
        stats.GetProperty("organizations").GetInt32().Should().BeGreaterThanOrEqualTo(1);

        var fgaStatsResponse = await service.Client.GetAsync("/sqlos/admin/fga/api/stats");
        fgaStatsResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // SCIM user provisioning works in AuthN-only mode while SCIM groups return 501.
        var scimOrg = await service.Admin.CreateOrganizationAsync(new SqlOSCreateOrganizationRequest("Contoso", "contoso"));
        service.Context.Set<SqlOSOrganizationDomain>().Add(new SqlOSOrganizationDomain
        {
            Id = "dom_contoso",
            OrganizationId = scimOrg.Id,
            Domain = "contoso.test",
            Status = SqlOSOrganizationDomainStatuses.Active,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            VerifiedAt = DateTime.UtcNow
        });
        await service.Context.SaveChangesAsync();
        var scimConn = await service.Admin.CreateScimConnectionAsync(new SqlOSCreateScimConnectionRequest(scimOrg.Id, "Contoso Directory", Enabled: true));
        using var scimUserReq = new HttpRequestMessage(HttpMethod.Post, "/sqlos/scim/v2/Users")
        {
            Content = new StringContent(
                new JsonObject
                {
                    ["schemas"] = new JsonArray("urn:ietf:params:scim:schemas:core:2.0:User"),
                    ["externalId"] = "ext-1",
                    ["userName"] = "alice@contoso.test",
                    ["displayName"] = "Alice",
                    ["active"] = true,
                    ["emails"] = new JsonArray(new JsonObject { ["value"] = "alice@contoso.test", ["primary"] = true })
                }.ToJsonString(),
                Encoding.UTF8,
                "application/scim+json")
        };
        scimUserReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", scimConn.Token);
        using var scimUserResp = await service.Client.SendAsync(scimUserReq);
        scimUserResp.StatusCode.Should().Be(HttpStatusCode.Created);

        using var scimGroupReq = new HttpRequestMessage(HttpMethod.Post, "/sqlos/scim/v2/Groups")
        {
            Content = new StringContent(
                new JsonObject
                {
                    ["schemas"] = new JsonArray("urn:ietf:params:scim:schemas:core:2.0:Group"),
                    ["displayName"] = "Engineers"
                }.ToJsonString(),
                Encoding.UTF8,
                "application/scim+json")
        };
        scimGroupReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", scimConn.Token);
        using var scimGroupResp = await service.Client.SendAsync(scimGroupReq);
        // Directory groups belong to the auth server, so SCIM Group provisioning works without FGA.
        scimGroupResp.StatusCode.Should().Be(HttpStatusCode.Created);
        (await service.Context.Set<SqlOSScimGroup>().SingleAsync()).DisplayName.Should().Be("Engineers");
    }

    private static async Task<string> ExchangeClientCredentialsAsync(
        HttpClient client,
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
        using var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        return payload.GetProperty("access_token").GetString()!;
    }

    private static void AssertInvalidAuthOnlyConfiguration(Action<SqlOSOptions> configure, string expectedMessageFragment)
    {
        var services = new ServiceCollection();
        services.AddDbContext<TestSqlOSInMemoryDbContext>(db => db.UseInMemoryDatabase(Guid.NewGuid().ToString("N")));
        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(configure);
        act.Should().Throw<InvalidOperationException>().WithMessage($"*{expectedMessageFragment}*");
    }

    private static async Task<WebApplication> BuildSqlOSDbContextHostAsync(bool fgaEnabled)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        var databaseName = $"auth-only-derived-{Guid.NewGuid():N}";
        builder.AddSqlOS<AuthOnlyDerivedDbContext>(
            db => db.UseInMemoryDatabase(databaseName),
            options =>
            {
                options.Fga.Enabled = fgaEnabled;
                options.UseSingleApplication("Acme", app =>
                {
                    app.Origin = "https://acme.example.test";
                    app.Api = "/api";
                });
            });
        builder.Services.RemoveAll<IHostedService>();
        var app = builder.Build();
        await app.StartAsync();
        return app;
    }

    private sealed class AuthOnlyDerivedDbContext(DbContextOptions<AuthOnlyDerivedDbContext> options)
        : SqlOSDbContext<AuthOnlyDerivedDbContext>(options)
    {
        public DbSet<AuthOnlyDocument> Documents => Set<AuthOnlyDocument>();

        protected override void OnApplicationModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<AuthOnlyDocument>(entity =>
            {
                entity.ToTable("Documents");
                entity.HasKey(d => d.Id);
                entity.Property(d => d.Title).HasMaxLength(200).IsRequired();
                entity.HasIndex(d => new { d.Title, d.Id });
            });
        }
    }

    private sealed class AuthOnlyDocument : ISqlOSResourceEntity
    {
        public string Id { get; set; } = string.Empty;
        public string ResourceId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string ResourceTypeId => "document";
        public string ResourceName => Title;
        public string? ParentResourceId => "root";
        public string? ResourceDescription => null;
        public bool ResourceIsActive => true;
    }
}
