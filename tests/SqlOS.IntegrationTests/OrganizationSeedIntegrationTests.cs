using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlOS.AuthServer.Configuration;
using SqlOS.AuthServer.Contracts;
using SqlOS.AuthServer.Interfaces;
using SqlOS.AuthServer.Models;
using SqlOS.AuthServer.Services;
using SqlOS.IntegrationTests.Infrastructure;

namespace SqlOS.IntegrationTests;

/// <summary>
/// The complete code-first enterprise path against a real database: an organization declared in
/// code, its domain proven through DNS, and a SAML connection whose reply URL is known before
/// the first deploy. Each "startup" below runs the same reconcilers the bootstrapper runs, in
/// the same order, on a fresh context.
/// </summary>
[TestClass]
public sealed class OrganizationSeedIntegrationTests
{
    private const string Domain = "acme-seeded.example";

    [TestMethod]
    public async Task CodeFirstOrganization_ClaimsItsDomainThroughDns_AndKeepsItsSamlReplyUrlAcrossRestarts()
    {
        await using var setup = await AspireFixture.CreateIsolatedAuthContextAsync("OrganizationSeed");
        try
        {
            var connectionString = setup.Database.GetConnectionString()!;
            var dns = new FakeDns();
            var options = CreateOptions("sso_acme_entra");

            // First startup: nothing is published in DNS yet.
            await StartupAsync(connectionString, options, dns);

            var organization = await setup.Set<SqlOSOrganization>().AsNoTracking().SingleAsync();
            organization.Slug.Should().Be("acme");
            organization.Name.Should().Be("Acme");
            organization.PrimaryDomain.Should().BeNull("a declared domain is not trusted until DNS proves it");

            var claim = await setup.Set<SqlOSOrganizationDomain>().AsNoTracking().SingleAsync();
            claim.Domain.Should().Be(Domain);
            claim.Status.Should().Be(SqlOSOrganizationDomainStatuses.PendingOwnership);
            claim.LastCheckedAt.Should().NotBeNull("startup checks DNS for a pending claim");
            (await IsVerifiedAsync(setup, organization.Id)).Should().BeFalse();

            var connection = await setup.Set<SqlOSSsoConnection>().AsNoTracking().SingleAsync();
            connection.Id.Should().Be("sso_acme_entra");
            connection.OrganizationId.Should().Be(organization.Id);
            AdminFor(setup, options).GetAssertionConsumerServiceUrl(connection.Id)
                .Should().EndWith("/saml/acs/sso_acme_entra");

            // A startup while DNS cannot be reached does not stop the app and proves nothing.
            dns.Failure = new HttpRequestException("DNS is unreachable.");
            await StartupAsync(connectionString, options, dns);
            dns.Failure = null;
            var afterOutage = await setup.Set<SqlOSOrganizationDomain>().AsNoTracking().SingleAsync();
            afterOutage.Status.Should().Be(SqlOSOrganizationDomainStatuses.PendingOwnership);
            afterOutage.VerificationToken.Should().Be(claim.VerificationToken, "the record the operator was told to publish must not change");

            // The operator publishes the record that SqlOS asked for. The next startup confirms it.
            var record = DomainsFor(setup, options, dns).ToResult(afterOutage).OwnershipRecord!;
            record.Type.Should().Be("TXT");
            dns.AddTxt(record.Name, record.Value);
            await StartupAsync(connectionString, options, dns);

            var verified = await setup.Set<SqlOSOrganizationDomain>().AsNoTracking().SingleAsync();
            verified.Id.Should().Be(claim.Id);
            verified.Status.Should().Be(SqlOSOrganizationDomainStatuses.Active);
            verified.VerifiedAt.Should().NotBeNull();
            (await IsVerifiedAsync(setup, organization.Id)).Should().BeTrue();
            (await setup.Set<SqlOSOrganization>().AsNoTracking().SingleAsync()).PrimaryDomain.Should().Be(Domain);

            // An operator renames the organization in the dashboard. Later startups change nothing:
            // the seed only creates, and every id stays what it was.
            await AdminFor(setup, options).UpdateOrganizationAsync(
                organization.Id,
                new SqlOSUpdateOrganizationRequest("Acme Corporation", "acme", Domain, true));
            setup.ChangeTracker.Clear();
            await StartupAsync(connectionString, options, dns);
            await StartupAsync(connectionString, options, dns);

            var afterRestarts = await setup.Set<SqlOSOrganization>().AsNoTracking().SingleAsync();
            afterRestarts.Id.Should().Be(organization.Id);
            afterRestarts.Name.Should().Be("Acme Corporation");
            (await setup.Set<SqlOSOrganizationDomain>().AsNoTracking().SingleAsync()).Id.Should().Be(claim.Id);
            (await setup.Set<SqlOSSsoConnection>().AsNoTracking().SingleAsync()).Id.Should().Be("sso_acme_entra");
            (await setup.Set<SqlOSAuditEvent>().AsNoTracking().CountAsync(x => x.EventType == "configuration.reconciled"
                && x.DataJson != null && x.DataJson.Contains("\"organization\""))).Should().Be(1);

            // Revoking is an operator's decision and startup does not undo it. The domain is still
            // declared, so the next startup starts a fresh claim, which must be proven again with
            // a new record.
            await DomainsFor(setup, options, dns).RevokeAsync(organization.Id, claim.Id);
            setup.ChangeTracker.Clear();
            (await IsVerifiedAsync(setup, organization.Id)).Should().BeFalse();
            await StartupAsync(connectionString, options, dns);

            var fresh = await setup.Set<SqlOSOrganizationDomain>().AsNoTracking().SingleAsync(x => x.RevokedAt == null);
            fresh.Id.Should().NotBe(claim.Id);
            fresh.Status.Should().Be(SqlOSOrganizationDomainStatuses.PendingOwnership);
            fresh.VerificationToken.Should().NotBe(claim.VerificationToken);
            (await IsVerifiedAsync(setup, organization.Id)).Should().BeFalse("the old DNS record does not prove the new claim");

            // The reply URL is configured in the identity provider, so a stored connection never
            // changes its id. A seed that asks for a different one stops startup and names both.
            var changed = CreateOptions("sso_acme_other");
            var startup = async () => await StartupAsync(connectionString, changed, dns);
            (await startup.Should().ThrowAsync<InvalidOperationException>())
                .Which.Message.Should().Contain("sso_acme_other").And.Contain("sso_acme_entra");
            (await setup.Set<SqlOSSsoConnection>().AsNoTracking().SingleAsync()).Id.Should().Be("sso_acme_entra");
        }
        finally
        {
            await setup.Database.EnsureDeletedAsync();
        }
    }

    [TestMethod]
    public async Task ConcurrentStartups_CreateOneOrganizationAndOneDomainClaim()
    {
        await using var setup = await AspireFixture.CreateIsolatedAuthContextAsync("OrganizationSeedRace");
        try
        {
            var connectionString = setup.Database.GetConnectionString()!;
            var options = CreateOptions(connectionId: null);
            var dns = new FakeDns();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var startups = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                await ready.Task;
                await StartupAsync(connectionString, options, dns);
            })).ToArray();
            ready.SetResult();
            await Task.WhenAll(startups).WaitAsync(TimeSpan.FromSeconds(60));

            (await setup.Set<SqlOSOrganization>().AsNoTracking().CountAsync()).Should().Be(1);
            (await setup.Set<SqlOSOrganizationDomain>().AsNoTracking().CountAsync()).Should().Be(1);
            (await setup.Set<SqlOSSsoConnection>().AsNoTracking().CountAsync()).Should().Be(1);
        }
        finally
        {
            await setup.Database.EnsureDeletedAsync();
        }
    }

    [TestMethod]
    public async Task ConcurrentRequests_ForTheSameDomain_CreateOneClaim_AndVerifyItOnce()
    {
        await using var setup = await AspireFixture.CreateIsolatedAuthContextAsync("OrganizationDomainRace");
        try
        {
            var connectionString = setup.Database.GetConnectionString()!;
            var options = new SqlOSAuthServerOptions { Issuer = "https://auth.acme-seeded.example/sqlos/auth" };
            var dns = new FakeDns();
            var organization = await AdminFor(setup, options).CreateOrganizationAsync(new SqlOSCreateOrganizationRequest("Acme", "acme"));

            // The dashboard, the admin API and the setup portal can all ask at the same moment.
            // Each request has its own context, like each HTTP request does.
            async Task<SqlOSOrganizationDomainResult> OnOwnContextAsync(Func<SqlOSOrganizationDomainService, Task<SqlOSOrganizationDomainResult>> call)
            {
                await using var context = new TestSqlOSDbContext(
                    new DbContextOptionsBuilder<TestSqlOSDbContext>().UseTestProvider(connectionString).Options);
                return await call(DomainsFor(context, options, dns));
            }

            var started = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => OnOwnContextAsync(
                domains => domains.StartVerificationAsync(organization.Id, new SqlOSSsoPortalDomainRequest(Domain))))))
                .WaitAsync(TimeSpan.FromSeconds(60));

            started.Select(x => x.Id).Distinct().Should().ContainSingle("every request must get the one claim");
            (await setup.Set<SqlOSOrganizationDomain>().AsNoTracking().CountAsync()).Should().Be(1);

            dns.AddTxt(started[0].OwnershipRecord!.Name, started[0].OwnershipRecord!.Value);
            var confirmed = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => OnOwnContextAsync(
                domains => domains.ConfirmOwnershipAsync(organization.Id, started[0].Id)))))
                .WaitAsync(TimeSpan.FromSeconds(60));

            confirmed.Should().OnlyContain(x => x.Status == SqlOSOrganizationDomainStatuses.Active);
            (await setup.Set<SqlOSAuditEvent>().AsNoTracking()
                .CountAsync(x => x.EventType == "organization.domain.verification.confirmed"))
                .Should().Be(1, "the claim is verified once, however many requests ask");
            (await IsVerifiedAsync(setup, organization.Id)).Should().BeTrue();
        }
        finally
        {
            await setup.Database.EnsureDeletedAsync();
        }
    }

    private static SqlOSAuthServerOptions CreateOptions(string? connectionId)
    {
        var options = new SqlOSAuthServerOptions { Issuer = "https://auth.acme-seeded.example/sqlos/auth" };
        options.SeedOrganization("acme", organization =>
        {
            organization.Name = "Acme";
            organization.Domains.Add(Domain);
        });
        options.SeedSamlConnection("entra", seed =>
        {
            seed.ConnectionId = connectionId;
            seed.OrganizationSlug = "acme";
            seed.DisplayName = "Microsoft Entra";
            seed.IdentityProviderEntityId = "urn:acme-seeded:idp";
            seed.SingleSignOnUrl = "https://idp.example.test/sso";
            seed.X509CertificatePem = CertificatePem;
        });
        return options;
    }

    /// <summary>Runs the seed reconcilers in the bootstrapper's order on a context of its own.</summary>
    private static async Task StartupAsync(string connectionString, SqlOSAuthServerOptions options, FakeDns dns)
    {
        await using var context = new TestSqlOSDbContext(
            new DbContextOptionsBuilder<TestSqlOSDbContext>().UseTestProvider(connectionString).Options);
        var admin = AdminFor(context, options);
        await admin.UpsertSeededOrganizationsAsync();
        await DomainsFor(context, options, dns).ReconcileSeededDomainsAsync();
        await admin.UpsertSeededSamlConnectionsAsync();
    }

    private static SqlOSAdminService AdminFor(TestSqlOSDbContext context, SqlOSAuthServerOptions options)
    {
        var wrapped = Options.Create(options);
        return new SqlOSAdminService(context, wrapped, new SqlOSCryptoService(context, wrapped, AspireFixture.DataProtectionProvider));
    }

    private static SqlOSOrganizationDomainService DomainsFor(TestSqlOSDbContext context, SqlOSAuthServerOptions options, FakeDns dns)
    {
        var wrapped = Options.Create(options);
        var crypto = new SqlOSCryptoService(context, wrapped, AspireFixture.DataProtectionProvider);
        return new SqlOSOrganizationDomainService(context, wrapped, crypto, new SqlOSAdminService(context, wrapped, crypto), dns);
    }

    private static Task<bool> IsVerifiedAsync(TestSqlOSDbContext context, string organizationId)
        => SqlOSOrganizationEmailDomains.IsAtVerifiedDomainAsync(context, organizationId, $"person@{Domain}", CancellationToken.None);

    private static readonly string CertificatePem = CreateCertificatePem();

    private static string CreateCertificatePem()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=OrganizationSeed", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return certificate.ExportCertificatePem();
    }

    private sealed class FakeDns : ISqlOSDomainDnsVerifier
    {
        private readonly object _gate = new();
        private readonly HashSet<(string Name, string Value)> _records = [];

        public Exception? Failure { get; set; }

        public void AddTxt(string name, string value)
        {
            lock (_gate)
            {
                _records.Add((name.ToLowerInvariant(), SqlOSDomainOwnershipVerification.NormalizeTxtValue(value)));
            }
        }

        public Task<bool> HasTxtRecordValueAsync(string recordName, string expectedValue, CancellationToken cancellationToken = default)
        {
            if (Failure != null)
            {
                throw Failure;
            }

            lock (_gate)
            {
                return Task.FromResult(_records.Contains(
                    (recordName.ToLowerInvariant(), SqlOSDomainOwnershipVerification.NormalizeTxtValue(expectedValue))));
            }
        }
    }
}
