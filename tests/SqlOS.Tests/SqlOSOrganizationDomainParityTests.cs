using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlOS.AuthServer.Configuration;
using SqlOS.AuthServer.Contracts;
using SqlOS.AuthServer.Interfaces;
using SqlOS.AuthServer.Models;
using SqlOS.Tests.Infrastructure;

namespace SqlOS.Tests;

/// <summary>
/// A domain claim can be started from code (<c>SeedOrganization</c>), from the public service,
/// and from the dashboard route. All three must prove ownership the same way, through the DNS
/// TXT record, and must open the same runtime door: SCIM may create people at the domain only
/// once it is verified.
///
/// A claim has no code or dashboard owner to compare. Startup only ever adds a claim, and it
/// never edits or revokes one, so there is nothing for an ownership marker to protect.
/// </summary>
[TestClass]
public sealed class SqlOSOrganizationDomainParityTests
{
    private const string TypedDomain = " Parity.Example ";
    private const string Domain = "parity.example";

    [TestMethod]
    public async Task DomainClaim_CodeServiceAndDashboard_ProveOwnershipThroughDnsAndGateProvisioningEquivalently()
    {
        var dns = new FakeDomainDns();
        await using var code = await CreateAsync(dns, options => options.SeedOrganization("parity", organization =>
        {
            organization.Name = "Parity Org";
            organization.Domains.Add(TypedDomain);
        }));
        await using var service = await CreateAsync(dns);
        await using var dashboard = await CreateAsync(dns);
        var harnesses = new[] { code, service, dashboard };

        // Arrange the same intent through each control plane.
        await code.ReconcileStartupAsync();
        await service.Admin.CreateOrganizationAsync(new SqlOSCreateOrganizationRequest("Parity Org", "parity"));
        await dashboard.Admin.CreateOrganizationAsync(new SqlOSCreateOrganizationRequest("Parity Org", "parity"));
        var organizations = new Dictionary<ControlPlaneParityHarness, string>();
        var scimTokens = new Dictionary<ControlPlaneParityHarness, string>();
        foreach (var harness in harnesses)
        {
            var organization = await harness.Context.Set<SqlOSOrganization>().AsNoTracking().SingleAsync();
            organizations[harness] = organization.Id;
            scimTokens[harness] = (await harness.Admin.CreateScimConnectionAsync(
                new SqlOSCreateScimConnectionRequest(organization.Id, "Parity Directory", Enabled: true))).Token;
        }

        await service.Domains.StartVerificationAsync(organizations[service], new SqlOSSsoPortalDomainRequest(TypedDomain));
        await dashboard.PostDashboardAsync(
            DashboardAdminContracts.OrganizationDomains(organizations[dashboard]),
            new { domain = TypedDomain });

        // Declaring a domain proves nothing on any plane: the claim waits for DNS.
        var pending = new Dictionary<ControlPlaneParityHarness, JsonElement>();
        foreach (var harness in harnesses)
        {
            pending[harness] = await ReadClaimAsync(harness, organizations[harness]);
            Project(pending[harness]).Should().BeEquivalentTo(new Dictionary<string, string?>
            {
                ["domain"] = Domain,
                ["status"] = SqlOSOrganizationDomainStatuses.PendingOwnership,
                ["recordType"] = "TXT",
                ["recordName"] = $"_sqlos-verify.{Domain}",
                ["hasRecordValue"] = "True"
            });
            (await ProvisionAsync(harness, scimTokens[harness], "before")).Should().Be(HttpStatusCode.BadRequest,
                "SCIM must not create a person at a domain that is only declared");
        }

        pending.Values.Select(RecordValue).Distinct().Should().HaveCount(3, "each claim has its own secret record value");

        // Asking each plane to check again, with no record published, still proves nothing.
        await code.ReconcileStartupAsync();
        await service.Domains.ConfirmOwnershipAsync(organizations[service], pending[service].GetProperty("id").GetString()!);
        await dashboard.PostDashboardAsync(
            DashboardAdminContracts.OrganizationDomainVerify(organizations[dashboard], pending[dashboard].GetProperty("id").GetString()!),
            new { });
        foreach (var harness in harnesses)
        {
            var unproven = await ReadClaimAsync(harness, organizations[harness]);
            unproven.GetProperty("status").GetString().Should().Be(SqlOSOrganizationDomainStatuses.PendingOwnership);
            unproven.GetProperty("lastError").GetString().Should().Contain("TXT record not found");
            RecordValue(unproven).Should().Be(RecordValue(pending[harness]), "the record to publish must not change between checks");
        }

        // The operator publishes each record. Each plane then confirms through the same check.
        foreach (var harness in harnesses)
        {
            dns.Publish(pending[harness].GetProperty("ownershipRecord").Deserialize<SqlOSDomainOwnershipRecord>(JsonSerializerOptions.Web)!);
        }

        await code.ReconcileStartupAsync();
        await service.Domains.ConfirmOwnershipAsync(organizations[service], pending[service].GetProperty("id").GetString()!);
        await dashboard.PostDashboardAsync(
            DashboardAdminContracts.OrganizationDomainVerify(organizations[dashboard], pending[dashboard].GetProperty("id").GetString()!),
            new { });

        foreach (var harness in harnesses)
        {
            var verified = await ReadClaimAsync(harness, organizations[harness]);
            verified.GetProperty("id").GetString().Should().Be(pending[harness].GetProperty("id").GetString());
            verified.GetProperty("status").GetString().Should().Be(SqlOSOrganizationDomainStatuses.Active);
            verified.GetProperty("ownershipRecord").ValueKind.Should().Be(JsonValueKind.Null,
                "the record value is shown only while the claim is waiting for it");
            (await harness.Context.Set<SqlOSOrganization>().AsNoTracking().SingleAsync()).PrimaryDomain.Should().Be(Domain);
            (await ProvisionAsync(harness, scimTokens[harness], "after")).Should().Be(HttpStatusCode.Created);

            var events = await harness.Context.Set<SqlOSAuditEvent>().AsNoTracking()
                .Where(x => x.EventType.StartsWith("organization.domain.verification."))
                .Select(x => x.EventType)
                .ToListAsync();
            events.Should().Contain("organization.domain.verification.started")
                .And.Contain("organization.domain.verification.failed")
                .And.Contain("organization.domain.verification.confirmed");
        }

        // Revoking is an operator action on the service and the dashboard. Code has no revoke:
        // removing a domain from the seed leaves the claim, and a domain that is still declared
        // starts a fresh claim that has to be proven again.
        var codeClaimId = pending[code].GetProperty("id").GetString()!;
        await code.Domains.RevokeAsync(organizations[code], codeClaimId);
        await service.Domains.RevokeAsync(organizations[service], pending[service].GetProperty("id").GetString()!);
        await dashboard.PostDashboardAsync(
            DashboardAdminContracts.OrganizationDomainRevoke(organizations[dashboard], pending[dashboard].GetProperty("id").GetString()!),
            new { });
        foreach (var harness in harnesses)
        {
            (await ProvisionAsync(harness, scimTokens[harness], "revoked")).Should().Be(HttpStatusCode.BadRequest);
        }

        await code.ReconcileStartupAsync();
        var restarted = await ReadClaimAsync(code, organizations[code]);
        restarted.GetProperty("id").GetString().Should().NotBe(codeClaimId);
        restarted.GetProperty("status").GetString().Should().Be(SqlOSOrganizationDomainStatuses.PendingOwnership);
        RecordValue(restarted).Should().NotBe(RecordValue(pending[code]), "the record published for the revoked claim must not prove the new one");
        (await ProvisionAsync(code, scimTokens[code], "restarted")).Should().Be(HttpStatusCode.BadRequest);
    }

    [TestMethod]
    public async Task InvalidDomain_IsRejectedWithTheSameMessageOnEveryPlane()
    {
        const string wildcard = "*.parity.example";
        var dns = new FakeDomainDns();
        await using var code = await CreateAsync(dns, options => options.SeedOrganization("parity", organization => organization.Domains.Add(wildcard)));
        await using var service = await CreateAsync(dns);
        await using var dashboard = await CreateAsync(dns);
        var serviceOrganization = await service.Admin.CreateOrganizationAsync(new SqlOSCreateOrganizationRequest("Parity Org", "parity"));
        var dashboardOrganization = await dashboard.Admin.CreateOrganizationAsync(new SqlOSCreateOrganizationRequest("Parity Org", "parity"));

        var fromCode = await FluentActions.Awaiting(() => code.ReconcileStartupAsync())
            .Should().ThrowAsync<InvalidOperationException>();
        var fromService = await FluentActions.Awaiting(() => service.Domains.StartVerificationAsync(
                serviceOrganization.Id, new SqlOSSsoPortalDomainRequest(wildcard)))
            .Should().ThrowAsync<InvalidOperationException>();
        using var fromDashboard = await dashboard.Client.PostAsJsonAsync(
            DashboardAdminContracts.OrganizationDomains(dashboardOrganization.Id),
            new { domain = wildcard });

        fromDashboard.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var message = (await fromDashboard.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString();
        message.Should().Be("Wildcard domains cannot be verified.");
        fromService.Which.Message.Should().Be(message);
        // Startup gives the same reason, and says which seed and which domain it is about.
        fromCode.Which.Message.Should().Be($"Organization seed 'parity' cannot claim domain '{wildcard}': {message}");
        foreach (var harness in new[] { code, service, dashboard })
        {
            (await harness.Context.Set<SqlOSOrganizationDomain>().AnyAsync()).Should().BeFalse();
        }
    }

    private static Task<ControlPlaneParityHarness> CreateAsync(FakeDomainDns dns, Action<SqlOSAuthServerOptions>? configure = null)
        => ControlPlaneParityHarness.CreateAuthOnlyAsync(configure, services =>
        {
            services.RemoveAll<ISqlOSDomainDnsVerifier>();
            services.AddSingleton<ISqlOSDomainDnsVerifier>(dns);
        });

    /// <summary>Reads the organization's one live claim through the route the dashboard uses.</summary>
    private static async Task<JsonElement> ReadClaimAsync(ControlPlaneParityHarness harness, string organizationId)
    {
        var response = await harness.Client.GetFromJsonAsync<JsonElement>(DashboardAdminContracts.OrganizationDomains(organizationId));
        return response.GetProperty("data").EnumerateArray().Single().Clone();
    }

    /// <summary>The parts of a claim that must match across planes. Ids, times and the secret record value are left out.</summary>
    private static Dictionary<string, string?> Project(JsonElement claim)
    {
        var record = claim.GetProperty("ownershipRecord");
        return new Dictionary<string, string?>
        {
            ["domain"] = claim.GetProperty("domain").GetString(),
            ["status"] = claim.GetProperty("status").GetString(),
            ["recordType"] = record.GetProperty("type").GetString(),
            ["recordName"] = record.GetProperty("name").GetString(),
            ["hasRecordValue"] = (!string.IsNullOrWhiteSpace(record.GetProperty("value").GetString())).ToString()
        };
    }

    private static string? RecordValue(JsonElement claim)
        => claim.GetProperty("ownershipRecord").GetProperty("value").GetString();

    /// <summary>Asks the real SCIM endpoint to create a person at the claimed domain.</summary>
    private static async Task<HttpStatusCode> ProvisionAsync(ControlPlaneParityHarness harness, string token, string name)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/sqlos/scim/v2/Users")
        {
            Content = new StringContent(
                new JsonObject
                {
                    ["schemas"] = new JsonArray("urn:ietf:params:scim:schemas:core:2.0:User"),
                    ["externalId"] = $"ext-{name}",
                    ["userName"] = $"{name}@{Domain}",
                    ["displayName"] = name,
                    ["active"] = true,
                    ["emails"] = new JsonArray(new JsonObject { ["value"] = $"{name}@{Domain}", ["primary"] = true })
                }.ToJsonString(),
                Encoding.UTF8,
                "application/scim+json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await harness.Client.SendAsync(request);
        return response.StatusCode;
    }
}
