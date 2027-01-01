using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlOS.AuthServer.Configuration;
using SqlOS.AuthServer.Contracts;
using SqlOS.AuthServer.Models;
using SqlOS.AuthServer.Services;
using SqlOS.Tests.Infrastructure;

namespace SqlOS.Tests;

[TestClass]
public sealed class SqlOSOrganizationSeedingTests
{
    [TestMethod]
    public async Task OrganizationSeed_CreatesOnce_AndLeavesAnExistingOrganizationAsItIs()
    {
        await using var context = CreateContext();
        var options = new SqlOSAuthServerOptions();
        var admin = AdminFor(context, options);
        var existing = await admin.CreateOrganizationAsync(new SqlOSCreateOrganizationRequest("Named In The Dashboard", "existing"));
        options.SeedOrganization("existing", organization => organization.Name = "Named In Code");
        options.SeedOrganization("acme", organization => organization.Name = "Acme");
        options.SeedOrganization("no-name");

        await admin.UpsertSeededOrganizationsAsync();
        await admin.UpsertSeededOrganizationsAsync();

        var organizations = await context.Set<SqlOSOrganization>().AsNoTracking().OrderBy(x => x.Slug).ToListAsync();
        organizations.Select(x => x.Slug).Should().Equal("acme", "existing", "no-name");
        organizations.Single(x => x.Slug == "acme").Name.Should().Be("Acme");
        organizations.Single(x => x.Slug == "no-name").Name.Should().Be("no-name");
        organizations.Single(x => x.Slug == "existing").Should().BeEquivalentTo(
            new { existing.Id, Name = "Named In The Dashboard" },
            "the seed creates an organization that is missing and never takes over one that exists");
        (await context.Set<SqlOSAuditEvent>().CountAsync(x => x.EventType == "configuration.reconciled")).Should().Be(2);
    }

    [TestMethod]
    public async Task OrganizationSeed_RejectsSlugsThatConnectionSeedsCouldNotFind()
    {
        foreach (var slug in new[] { "Acme", "acme corp", "acme--corp", "-acme", new string('a', 121) })
        {
            await using var context = CreateContext();
            var options = new SqlOSAuthServerOptions();
            options.SeedOrganization(slug);

            await FluentActions.Awaiting(() => AdminFor(context, options).UpsertSeededOrganizationsAsync())
                .Should().ThrowAsync<InvalidOperationException>($"'{slug}' is not a slug");
            (await context.Set<SqlOSOrganization>().AnyAsync()).Should().BeFalse();
        }

        await using var duplicateContext = CreateContext();
        var duplicate = new SqlOSAuthServerOptions();
        duplicate.SeedOrganization("acme");
        duplicate.SeedOrganization("acme");
        (await FluentActions.Awaiting(() => AdminFor(duplicateContext, duplicate).UpsertSeededOrganizationsAsync())
            .Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("more than once");

        FluentActions.Invoking(() => new SqlOSAuthServerOptions().SeedOrganization(" "))
            .Should().Throw<InvalidOperationException>();
    }

    [TestMethod]
    public async Task SeededDomain_IsTrustedOnlyAfterDnsProvesIt_AndADnsOutageDoesNotStopStartup()
    {
        await using var context = CreateContext();
        var dns = new FakeDomainDns();
        var options = new SqlOSAuthServerOptions();
        options.SeedOrganization("acme", organization =>
        {
            organization.Domains.Add("Acme.Example");
            organization.Domains.Add("acme.example");
        });
        var admin = AdminFor(context, options);
        var domains = DomainsFor(context, options, dns);

        await admin.UpsertSeededOrganizationsAsync();
        await domains.ReconcileSeededDomainsAsync();

        var organization = await context.Set<SqlOSOrganization>().SingleAsync();
        var claim = await context.Set<SqlOSOrganizationDomain>().SingleAsync();
        claim.Domain.Should().Be("acme.example", "the same domain written twice is one claim");
        claim.Status.Should().Be(SqlOSOrganizationDomainStatuses.PendingOwnership);
        (await IsVerifiedAsync(context, organization.Id)).Should().BeFalse();

        dns.Failure = new HttpRequestException("DNS is unreachable.");
        await domains.ReconcileSeededDomainsAsync();
        dns.Failure = new TaskCanceledException("DNS timed out.");
        await domains.ReconcileSeededDomainsAsync();
        dns.Failure = null;
        claim.Status.Should().Be(SqlOSOrganizationDomainStatuses.PendingOwnership);

        dns.Publish(domains.ToResult(claim).OwnershipRecord!);
        await domains.ReconcileSeededDomainsAsync();
        claim.Status.Should().Be(SqlOSOrganizationDomainStatuses.Active);
        (await IsVerifiedAsync(context, organization.Id)).Should().BeTrue();

        // Removing the domain from code does not revoke the claim.
        options.OrganizationSeeds[0].Domains.Clear();
        await domains.ReconcileSeededDomainsAsync();
        (await IsVerifiedAsync(context, organization.Id)).Should().BeTrue();
    }

    [TestMethod]
    public async Task SeededDomain_AlreadyVerifiedByAnotherOrganization_StopsStartupAndNamesBoth()
    {
        await using var context = CreateContext();
        var dns = new FakeDomainDns();
        var options = new SqlOSAuthServerOptions();
        var admin = AdminFor(context, options);
        var domains = DomainsFor(context, options, dns);
        var owner = await admin.CreateOrganizationAsync(new SqlOSCreateOrganizationRequest("Owner", "owner"));
        var owned = await domains.StartVerificationAsync(owner.Id, new SqlOSSsoPortalDomainRequest("taken.example"));
        dns.Publish(owned.OwnershipRecord!);
        await domains.ConfirmOwnershipAsync(owner.Id, owned.Id);

        options.SeedOrganization("acme", organization => organization.Domains.Add("taken.example"));
        await admin.UpsertSeededOrganizationsAsync();

        (await FluentActions.Awaiting(() => domains.ReconcileSeededDomainsAsync())
            .Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("acme").And.Contain("taken.example").And.Contain("another organization");
        var acme = await context.Set<SqlOSOrganization>().SingleAsync(x => x.Slug == "acme");
        (await context.Set<SqlOSOrganizationDomain>().AnyAsync(x => x.OrganizationId == acme.Id)).Should().BeFalse();
    }

    [TestMethod]
    public async Task SamlSeed_ConnectionId_IsUsedWhenCreating_AndAStoredConnectionNeverChangesItsId()
    {
        await using var context = CreateContext();
        var options = new SqlOSAuthServerOptions { Issuer = "https://auth.example.test/sqlos/auth" };
        var admin = AdminFor(context, options);
        options.SeedOrganization("acme");
        options.SeedSamlConnection("entra", seed => ConfigureSaml(seed, "urn:entra:idp", "sso_acme_entra"));
        options.SeedSamlConnection("legacy", seed => ConfigureSaml(seed, "urn:legacy:idp", connectionId: null));

        await admin.UpsertSeededOrganizationsAsync();
        await admin.UpsertSeededSamlConnectionsAsync();
        await admin.UpsertSeededSamlConnectionsAsync();

        var entra = await context.Set<SqlOSSsoConnection>().SingleAsync(x => x.ConfigurationSourceKey == "entra");
        entra.Id.Should().Be("sso_acme_entra");
        admin.GetAssertionConsumerServiceUrl(entra.Id).Should().Be("https://auth.example.test/sqlos/auth/saml/acs/sso_acme_entra");
        var legacy = await context.Set<SqlOSSsoConnection>().SingleAsync(x => x.ConfigurationSourceKey == "legacy");
        legacy.Id.Should().StartWith("sso_", "a seed without an id keeps getting a generated one");

        // Adding an id to a seed whose connection already exists would change the reply URL the
        // identity provider was given, so startup refuses and names both ids.
        options.SamlConnectionSeeds[1].ConnectionId = "sso_acme_legacy";
        (await FluentActions.Awaiting(() => admin.UpsertSeededSamlConnectionsAsync())
            .Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("sso_acme_legacy").And.Contain(legacy.Id);

        // Writing the id the connection already has is fine.
        options.SamlConnectionSeeds[1].ConnectionId = legacy.Id;
        await admin.UpsertSeededSamlConnectionsAsync();
        (await context.Set<SqlOSSsoConnection>().CountAsync()).Should().Be(2);
    }

    [TestMethod]
    public async Task SamlSeed_ConnectionId_MustBeUrlSafeAndUnused()
    {
        foreach (var id in new[] { "has space", "slash/id", "dot.id", new string('a', 65) })
        {
            await using var context = CreateContext();
            var options = new SqlOSAuthServerOptions();
            options.SeedOrganization("acme");
            options.SeedSamlConnection("entra", seed => ConfigureSaml(seed, "urn:entra:idp", id));
            var admin = AdminFor(context, options);
            await admin.UpsertSeededOrganizationsAsync();

            await FluentActions.Awaiting(() => admin.UpsertSeededSamlConnectionsAsync())
                .Should().ThrowAsync<InvalidOperationException>($"'{id}' cannot be part of a reply URL");
            (await context.Set<SqlOSSsoConnection>().AnyAsync()).Should().BeFalse();
        }

        await using var taken = CreateContext();
        var takenOptions = new SqlOSAuthServerOptions();
        takenOptions.SeedOrganization("acme");
        takenOptions.SeedSamlConnection("first", seed => ConfigureSaml(seed, "urn:first:idp", "sso_shared"));
        var takenAdmin = AdminFor(taken, takenOptions);
        await takenAdmin.UpsertSeededOrganizationsAsync();
        await takenAdmin.UpsertSeededSamlConnectionsAsync();
        takenOptions.SeedSamlConnection("second", seed => ConfigureSaml(seed, "urn:second:idp", "sso_shared"));
        (await FluentActions.Awaiting(() => takenAdmin.UpsertSeededSamlConnectionsAsync())
            .Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("another connection already uses");

        // Two new seeds that ask for the same id in one startup get the same clear message.
        await using var twins = CreateContext();
        var twinOptions = new SqlOSAuthServerOptions();
        twinOptions.SeedOrganization("acme");
        twinOptions.SeedSamlConnection("first", seed => ConfigureSaml(seed, "urn:first:idp", "sso_shared"));
        twinOptions.SeedSamlConnection("second", seed => ConfigureSaml(seed, "urn:second:idp", "sso_shared"));
        var twinAdmin = AdminFor(twins, twinOptions);
        await twinAdmin.UpsertSeededOrganizationsAsync();
        (await FluentActions.Awaiting(() => twinAdmin.UpsertSeededSamlConnectionsAsync())
            .Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("second").And.Contain("another connection already uses");
    }

    [TestMethod]
    public async Task SeededDomain_ThatCanNeverBeClaimed_StopsStartupBeforeAnythingIsCreated()
    {
        foreach (var domain in new[] { "*.acme.example", "10.0.0.1", "localhost" })
        {
            await using var context = CreateContext();
            var options = new SqlOSAuthServerOptions();
            options.SeedOrganization("acme", organization => organization.Domains.Add(domain));

            (await FluentActions.Awaiting(() => AdminFor(context, options).UpsertSeededOrganizationsAsync())
                .Should().ThrowAsync<InvalidOperationException>())
                .Which.Message.Should().Contain("'acme'").And.Contain($"'{domain}'");
            (await context.Set<SqlOSOrganization>().AnyAsync()).Should().BeFalse();
        }
    }

    [TestMethod]
    public async Task InactiveOrganization_CannotClaimOrVerifyADomain_ButItsClaimsCanStillBeRead()
    {
        await using var context = CreateContext();
        var dns = new FakeDomainDns();
        var options = new SqlOSAuthServerOptions();
        var admin = AdminFor(context, options);
        var domains = DomainsFor(context, options, dns);
        var organization = await admin.CreateOrganizationAsync(new SqlOSCreateOrganizationRequest("Acme", "acme"));
        var claim = await domains.StartVerificationAsync(organization.Id, new SqlOSSsoPortalDomainRequest("acme.example"));
        dns.Publish(claim.OwnershipRecord!);
        await admin.UpdateOrganizationAsync(organization.Id, new SqlOSUpdateOrganizationRequest("Acme", "acme", IsActive: false));

        // The DNS record is there, but an organization that is turned off does not gain a domain.
        (await FluentActions.Awaiting(() => domains.ConfirmOwnershipAsync(organization.Id, claim.Id))
            .Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("inactive");
        (await FluentActions.Awaiting(() => domains.StartVerificationAsync(organization.Id, new SqlOSSsoPortalDomainRequest("other.example")))
            .Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("inactive");
        (await domains.ListOrganizationDomainsAsync(organization.Id)).Should().ContainSingle()
            .Which.Status.Should().Be(SqlOSOrganizationDomainStatuses.PendingOwnership);

        await admin.UpdateOrganizationAsync(organization.Id, new SqlOSUpdateOrganizationRequest("Acme", "acme", IsActive: true));
        (await domains.ConfirmOwnershipAsync(organization.Id, claim.Id)).Status.Should().Be(SqlOSOrganizationDomainStatuses.Active);
    }

    [TestMethod]
    public async Task DnsResolverThatDoesNotAnswerInTime_ProvesNothing_AndIsNotAnError()
    {
        using var client = new HttpClient(new TimingOutHandler());
        var verifier = new SqlOSDnsOverHttpsDomainVerifier(client);

        (await verifier.HasTxtRecordValueAsync("_sqlos-verify.acme.example", "sqlos-domain-verification=abc")).Should().BeFalse();

        // A caller that gives up is still told so.
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => verifier.HasTxtRecordValueAsync("_sqlos-verify.acme.example", "sqlos-domain-verification=abc", cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [TestMethod]
    public async Task DnsRecordSetWithSeveralValues_ProvesTheClaimWhoseValueIsAmongThem()
    {
        // Several apps or environments can each claim the same domain in their own database.
        // Each has its own value, and all of them are published at the one record name.
        const string answer = """
            {"Status":0,"Answer":[
              {"name":"_sqlos-verify.acme.example","type":16,"TTL":300,"data":"\"sqlos-domain-verification=first-app\""},
              {"name":"_sqlos-verify.acme.example","type":16,"TTL":300,"data":"\"sqlos-domain-verification=second-app\""},
              {"name":"_sqlos-verify.acme.example","type":16,"TTL":300,"data":"\"sqlos-domain-verification=third-app\""}]}
            """;
        using var client = new HttpClient(new AnsweringHandler(answer));
        var verifier = new SqlOSDnsOverHttpsDomainVerifier(client);

        foreach (var app in new[] { "first-app", "second-app", "third-app" })
        {
            (await verifier.HasTxtRecordValueAsync("_sqlos-verify.acme.example", $"sqlos-domain-verification={app}"))
                .Should().BeTrue($"the value of {app} is one of the published values");
        }

        (await verifier.HasTxtRecordValueAsync("_sqlos-verify.acme.example", "sqlos-domain-verification=fourth-app"))
            .Should().BeFalse("a value that was not published proves nothing");
    }

    /// <summary>Answers every DNS-over-HTTPS request with the same JSON.</summary>
    private sealed class AnsweringHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/dns-json")
            });
    }

    /// <summary>Fails every request the way HttpClient does when its timeout passes.</summary>
    private sealed class TimingOutHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException());
        }
    }

    private static void ConfigureSaml(SqlOSSamlConnectionSeedOptions seed, string entityId, string? connectionId)
    {
        seed.ConnectionId = connectionId;
        seed.OrganizationSlug = "acme";
        seed.DisplayName = entityId;
        seed.IdentityProviderEntityId = entityId;
        seed.SingleSignOnUrl = "https://idp.example.test/sso";
        seed.X509CertificatePem = CertificatePem;
    }

    private static SqlOSAdminService AdminFor(TestSqlOSInMemoryDbContext context, SqlOSAuthServerOptions options)
    {
        var wrapped = Options.Create(options);
        return new SqlOSAdminService(context, wrapped, TestCryptoService.Create(context, wrapped));
    }

    private static SqlOSOrganizationDomainService DomainsFor(TestSqlOSInMemoryDbContext context, SqlOSAuthServerOptions options, FakeDomainDns dns)
    {
        var wrapped = Options.Create(options);
        var crypto = TestCryptoService.Create(context, wrapped);
        return new SqlOSOrganizationDomainService(context, wrapped, crypto, new SqlOSAdminService(context, wrapped, crypto), dns);
    }

    private static Task<bool> IsVerifiedAsync(TestSqlOSInMemoryDbContext context, string organizationId)
        => SqlOSOrganizationEmailDomains.IsAtVerifiedDomainAsync(context, organizationId, "person@acme.example", CancellationToken.None);

    private static readonly string CertificatePem = CreateCertificatePem();

    private static string CreateCertificatePem()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=OrganizationSeed", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return certificate.ExportCertificatePem();
    }

    private static TestSqlOSInMemoryDbContext CreateContext()
        => new(new DbContextOptionsBuilder<TestSqlOSInMemoryDbContext>()
            .UseInMemoryDatabase($"organization-seed-{Guid.NewGuid():N}")
            .Options);
}
