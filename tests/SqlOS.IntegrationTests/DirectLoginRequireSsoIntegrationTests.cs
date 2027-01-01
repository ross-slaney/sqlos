using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlOS.AuthServer.Contracts;
using SqlOS.AuthServer.Errors;
using SqlOS.AuthServer.Interfaces;
using SqlOS.AuthServer.Models;
using SqlOS.AuthServer.Services;
using SqlOS.Email.Interfaces;
using SqlOS.IntegrationTests.Infrastructure;

namespace SqlOS.IntegrationTests;

/// <summary>
/// Real-SQL, wire-level proof that the direct sign-in APIs apply "Require SSO for existing members"
/// (#566). The hosted pages and the headless API send such a person to the identity provider. The
/// direct routes return tokens in the response body and have no page to redirect, so they refuse
/// with <c>sso_required</c>: at every start route before anything is checked, sent or created, and
/// at every completing route even when its code, link or pending step was issued before the
/// organization turned the policy on. Each refusal writes one audit event. A person home realm
/// discovery does not send to SSO signs in as before.
/// </summary>
[TestClass]
public sealed class DirectLoginRequireSsoIntegrationTests
{
    private const string Origin = HostedAuthorizeTokenFixture.TrustedOrigin;
    private const string Password = HostedAuthorizeTokenFixture.Password;
    private const string ClientId = HostedAuthorizeTokenFixture.ClientId;
    private const string SsoRequiredEvent = "oauth.direct_login.sso_required";

    [TestMethod]
    public async Task RequireSsoMember_IsRefusedAtEveryDirectSignInStart_BeforeAnythingIsChecked()
    {
        await using var host = await SsoHost.CreateAsync();
        var organization = await host.CreateSamlOrganizationAsync(requireSso: true, justInTime: false);
        var member = await host.CreateMemberAsync(organization);

        using (new AssertionScope())
        {
            await AssertSsoRequiredAsync(host, organization, "/sqlos/auth/password/login", () => host.Client.PostAsJsonAsync(
                "/sqlos/auth/password/login",
                new { email = member.Email, password = Password, clientId = ClientId }));

            // Signup with an existing address and its password would otherwise sign that account in.
            await AssertSsoRequiredAsync(host, organization, "/sqlos/auth/signup", () => host.Client.PostAsJsonAsync(
                "/sqlos/auth/signup",
                new { displayName = "Member Again", email = member.Email, password = Password, clientId = ClientId }));

            await AssertSsoRequiredAsync(host, organization, "/sqlos/auth/email-otp/start", () => host.Client.PostAsJsonAsync(
                "/sqlos/auth/email-otp/start",
                new { email = member.Email, clientId = ClientId }));

            await AssertSsoRequiredAsync(host, organization, "/sqlos/auth/magic-link/start", () => host.Client.PostAsJsonAsync(
                "/sqlos/auth/magic-link/start",
                new { email = member.Email, clientId = ClientId }));

            host.EmailSender.Messages.Should().BeEmpty("no code or link is emailed to a person who must use SSO");
            (await host.QueryAsync(db => db.Set<SqlOSEmailOtpChallenge>().CountAsync(x => x.Email == member.Email)))
                .Should().Be(0);
            (await host.QueryAsync(db => db.Set<SqlOSTemporaryToken>().CountAsync(x => x.UserId == member.Id)))
                .Should().Be(0, "no magic link, pending-auth, or MFA token is minted");
            (await host.QueryAsync(db => db.Set<SqlOSSession>().CountAsync(x => x.UserId == member.Id)))
                .Should().Be(0);
        }
    }

    [TestMethod]
    public async Task RequireSsoTurnedOnAfterAStepWasIssued_RefusesEveryCompletingRoute()
    {
        await using var host = await SsoHost.CreateAsync();
        var organization = await host.CreateSamlOrganizationAsync(requireSso: false, justInTime: false);

        // Each step below is issued while the organization does not yet require SSO.
        var otpMember = await host.CreateMemberAsync(organization);
        string challengeToken;
        using (var started = await host.Client.PostAsJsonAsync("/sqlos/auth/email-otp/start", new { email = otpMember.Email, clientId = ClientId }))
        {
            challengeToken = await ReadStringAsync(started, "challengeToken");
        }

        var otpCode = host.LatestOtpCode(otpMember.Email);

        var linkMember = await host.CreateMemberAsync(organization);
        using (var started = await host.Client.PostAsJsonAsync("/sqlos/auth/magic-link/start", new { email = linkMember.Email, clientId = ClientId }))
        {
            started.StatusCode.Should().Be(HttpStatusCode.OK, "body: {0}", await started.Content.ReadAsStringAsync());
        }

        var linkToken = host.LatestMagicLinkToken(linkMember.Email);

        var orgMember = await host.CreateMemberAsync(organization, extraOrganizations: 1);
        string pendingAuthToken;
        using (var login = await host.Client.PostAsJsonAsync(
            "/sqlos/auth/password/login",
            new { email = orgMember.Email, password = Password, clientId = ClientId }))
        {
            pendingAuthToken = await ReadStringAsync(login, "pendingAuthToken");
        }

        var mfaMember = await host.CreateMemberAsync(organization);
        var totpSecret = await host.EnrollTotpAsync(mfaMember.Id);
        string mfaToken;
        using (var login = await host.Client.PostAsJsonAsync(
            "/sqlos/auth/password/login",
            new { email = mfaMember.Email, password = Password, clientId = ClientId }))
        {
            mfaToken = await ReadStringAsync(login, "mfaToken");
        }

        await host.SetRequireSsoAsync(organization, requireSso: true);

        using (new AssertionScope())
        {
            await AssertSsoRequiredAsync(host, organization, "/sqlos/auth/email-otp/verify", () => host.Client.PostAsJsonAsync(
                "/sqlos/auth/email-otp/verify",
                new { challengeToken, code = otpCode }));
            (await host.QueryAsync(db => db.Set<SqlOSEmailOtpChallenge>()
                    .CountAsync(x => x.Email == otpMember.Email && x.ConsumedAt == null && x.AttemptCount == 0)))
                .Should().Be(1, "the code is refused before it is checked or spent");

            await AssertSsoRequiredAsync(host, organization, "/sqlos/auth/magic-link/complete", () => host.Client.PostAsJsonAsync(
                "/sqlos/auth/magic-link/complete",
                new { token = linkToken }));
            (await host.QueryAsync(db => db.Set<SqlOSTemporaryToken>()
                    .CountAsync(x => x.UserId == linkMember.Id && x.Purpose == SqlOSMagicLinkService.TokenPurpose && x.ConsumedAt == null)))
                .Should().Be(1, "the link is refused before it is spent");

            await AssertSsoRequiredAsync(host, organization, "/sqlos/auth/select-organization", () => host.Client.PostAsJsonAsync(
                "/sqlos/auth/select-organization",
                new { pendingAuthToken, organizationId = organization.Id }));

            var totpCode = await host.NextTotpCodeAsync(totpSecret);
            await AssertSsoRequiredAsync(host, organization, "/sqlos/auth/mfa/challenge/verify", () => host.Client.PostAsJsonAsync(
                "/sqlos/auth/mfa/challenge/verify",
                new { mfaToken, code = totpCode }));

            foreach (var userId in new[] { otpMember.Id, linkMember.Id, orgMember.Id, mfaMember.Id })
            {
                (await host.QueryAsync(db => db.Set<SqlOSSession>().CountAsync(x => x.UserId == userId)))
                    .Should().Be(0, "a refused direct sign-in creates no session");
            }
        }
    }

    [TestMethod]
    public async Task SignupApis_RefuseAnAddressThatMustUseSso_AndCreateNoAccount()
    {
        await using var host = await SsoHost.CreateAsync();
        // Just-in-time provisioning sends a new person at the domain to the identity provider.
        var organization = await host.CreateSamlOrganizationAsync(requireSso: true, justInTime: true);
        var passwordEmail = $"new-password-{Guid.NewGuid():N}@{organization.Domain}";
        var codeEmail = $"new-code-{Guid.NewGuid():N}@{organization.Domain}";
        var invitedEmail = $"new-invited-{Guid.NewGuid():N}@{organization.Domain}";
        var earlierEmail = $"new-earlier-{Guid.NewGuid():N}@{organization.Domain}";

        // A code signup that starts before the organization sends new people to its identity provider.
        await host.SetJustInTimeAsync(organization, justInTime: false);
        SqlOSEmailOtpSignupStartResult earlierSignup;
        string invitationToken;
        await using (var scope = host.Fixture.App.Services.CreateAsyncScope())
        {
            earlierSignup = await scope.ServiceProvider.GetRequiredService<SqlOSAuthService>().RequestEmailOtpSignupAsync(
                new SqlOSEmailOtpSignupStartRequest("Earlier Signup", earlierEmail, ClientId, "Earlier Workspace", null, new JsonObject()),
                CreateHttpContext("/test/email-otp-signup/start"));
            var invitation = await scope.ServiceProvider.GetRequiredService<SqlOSAuthService>().CreateEmailInvitationAsync(
                new SqlOSCreateEmailInvitationRequest(organization.Id, invitedEmail, "member", SendEmail: false),
                CreateHttpContext("/test/invitations"));
            invitationToken = ExtractInvitationToken(invitation.InviteUrl!);
        }

        var earlierCode = host.LatestOtpCode(earlierEmail);
        await host.SetJustInTimeAsync(organization, justInTime: true);
        var emailsBefore = host.EmailSender.Messages.Count;

        using (new AssertionScope())
        {
            await AssertSsoRequiredAsync(host, organization, "/sqlos/auth/signup", () => host.Client.PostAsJsonAsync(
                "/sqlos/auth/signup",
                new { displayName = "New Password Signup", email = passwordEmail, password = Password, clientId = ClientId }));

            await AssertServiceSsoRequiredAsync(host, organization, "/test/email-otp-signup/start", (auth, http) =>
                auth.RequestEmailOtpSignupAsync(
                    new SqlOSEmailOtpSignupStartRequest("New Code Signup", codeEmail, ClientId, "Code Workspace", null, new JsonObject()),
                    http));

            await AssertServiceSsoRequiredAsync(host, organization, "/test/email-otp-signup/verify", (auth, http) =>
                auth.VerifyEmailOtpSignupAsync(
                    new SqlOSEmailOtpSignupVerifyRequest(earlierSignup.SignupToken, earlierSignup.ChallengeToken, earlierCode),
                    http));

            await AssertServiceSsoRequiredAsync(host, organization, "/test/invitation-signup", (auth, http) =>
                auth.AcceptEmailInvitationSignupAsync(
                    new SqlOSAcceptEmailInvitationSignupRequest(invitationToken, "New Invited Signup", ClientId),
                    http));

            host.EmailSender.Messages.Count.Should().Be(emailsBefore, "no code is emailed to an address that must use SSO");
            foreach (var email in new[] { passwordEmail, codeEmail, invitedEmail, earlierEmail })
            {
                (await host.FindUserIdAsync(email)).Should().BeNull("a refused signup creates no account for {0}", email);
            }
        }
    }

    [TestMethod]
    public async Task MemberOfAnOrganizationWithoutRequireSso_StillSignsInOnEveryDirectRoute()
    {
        await using var host = await SsoHost.CreateAsync();
        // The organization has a SAML connection, but it neither requires SSO nor provisions new people.
        var organization = await host.CreateSamlOrganizationAsync(requireSso: false, justInTime: false);

        var passwordMember = await host.CreateMemberAsync(organization);
        using (var login = await host.Client.PostAsJsonAsync(
            "/sqlos/auth/password/login",
            new { email = passwordMember.Email, password = Password, clientId = ClientId }))
        {
            await AssertTokensAsync(login);
        }

        var otpMember = await host.CreateMemberAsync(organization);
        string challengeToken;
        using (var started = await host.Client.PostAsJsonAsync("/sqlos/auth/email-otp/start", new { email = otpMember.Email, clientId = ClientId }))
        {
            challengeToken = await ReadStringAsync(started, "challengeToken");
        }

        host.EmailSender.Messages.Should().Contain(message => message.To == otpMember.Email, "the member still gets a code");
        using (var verified = await host.Client.PostAsJsonAsync(
            "/sqlos/auth/email-otp/verify",
            new { challengeToken, code = host.LatestOtpCode(otpMember.Email) }))
        {
            await AssertTokensAsync(verified);
        }

        var linkMember = await host.CreateMemberAsync(organization);
        using (var started = await host.Client.PostAsJsonAsync("/sqlos/auth/magic-link/start", new { email = linkMember.Email, clientId = ClientId }))
        {
            started.StatusCode.Should().Be(HttpStatusCode.OK, "body: {0}", await started.Content.ReadAsStringAsync());
        }

        using (var completed = await host.Client.PostAsJsonAsync(
            "/sqlos/auth/magic-link/complete",
            new { token = host.LatestMagicLinkToken(linkMember.Email) }))
        {
            await AssertTokensAsync(completed);
        }

        var orgMember = await host.CreateMemberAsync(organization, extraOrganizations: 1);
        string pendingAuthToken;
        using (var login = await host.Client.PostAsJsonAsync(
            "/sqlos/auth/password/login",
            new { email = orgMember.Email, password = Password, clientId = ClientId }))
        {
            pendingAuthToken = await ReadStringAsync(login, "pendingAuthToken");
        }

        using (var selected = await host.Client.PostAsJsonAsync(
            "/sqlos/auth/select-organization",
            new { pendingAuthToken, organizationId = organization.Id }))
        {
            await AssertTokensAsync(selected);
        }

        var mfaMember = await host.CreateMemberAsync(organization);
        var totpSecret = await host.EnrollTotpAsync(mfaMember.Id);
        string mfaToken;
        using (var login = await host.Client.PostAsJsonAsync(
            "/sqlos/auth/password/login",
            new { email = mfaMember.Email, password = Password, clientId = ClientId }))
        {
            mfaToken = await ReadStringAsync(login, "mfaToken");
        }

        using (var verified = await host.Client.PostAsJsonAsync(
            "/sqlos/auth/mfa/challenge/verify",
            new { mfaToken, code = await host.NextTotpCodeAsync(totpSecret) }))
        {
            await AssertTokensAsync(verified);
        }

        (await host.ListSsoRequiredAsync(organization)).Should().BeEmpty("nobody was refused");
    }

    [TestMethod]
    public async Task ThirdPartyClient_StillGetsInvalidClient_ForAnAddressThatMustUseSso()
    {
        await using var host = await SsoHost.CreateAsync();
        var organization = await host.CreateSamlOrganizationAsync(requireSso: true, justInTime: false);
        var member = await host.CreateMemberAsync(organization);
        await using (var scope = host.Fixture.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SqlOSAdminService>().CreateClientAsync(
                new SqlOSCreateClientRequest("sso-third-party", "SSO Third Party", "sqlos", ["https://third-party.example.test/cb"]));
        }

        using var response = await host.Client.PostAsJsonAsync(
            "/sqlos/auth/email-otp/start",
            new { email = member.Email, clientId = "sso-third-party" });
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "body: {0}", body);
        body.Should().Contain("\"error\":\"invalid_client\"", "the first-party rule comes first and says nothing about SSO");
        (await host.ListSsoRequiredAsync(organization)).Should().BeEmpty();
    }

    private static async Task AssertSsoRequiredAsync(
        SsoHost host,
        SamlOrganization organization,
        string route,
        Func<Task<HttpResponseMessage>> send)
    {
        var earlier = (await host.ListSsoRequiredAsync(organization)).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        using var response = await send();
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "{0} must refuse a person who must use SSO (body: {1})", route, body);
        body.Should().Contain("\"error\":\"sso_required\"", "{0} answers with the SSO error", route);
        body.Should().NotContain("accessToken", "{0} must not return tokens", route)
            .And.NotContain("pendingAuthToken")
            .And.NotContain("mfaToken")
            .And.NotContain("challengeToken");
        await AssertOneSsoRequiredAuditedAsync(host, organization, route, earlier);
    }

    private static async Task AssertServiceSsoRequiredAsync(
        SsoHost host,
        SamlOrganization organization,
        string route,
        Func<SqlOSAuthService, HttpContext, Task> call)
    {
        var earlier = (await host.ListSsoRequiredAsync(organization)).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        await using (var scope = host.Fixture.App.Services.CreateAsyncScope())
        {
            var auth = scope.ServiceProvider.GetRequiredService<SqlOSAuthService>();
            var act = async () => await call(auth, CreateHttpContext(route));
            (await act.Should().ThrowAsync<SqlOSPublicAuthException>("{0} must refuse an address that must use SSO", route))
                .Which.Error.Should().Be("sso_required");
        }

        await AssertOneSsoRequiredAuditedAsync(host, organization, route, earlier);
    }

    private static async Task AssertOneSsoRequiredAuditedAsync(
        SsoHost host,
        SamlOrganization organization,
        string route,
        IReadOnlyCollection<string> earlier)
    {
        var added = (await host.ListSsoRequiredAsync(organization))
            .Where(item => !earlier.Contains(item.Id))
            .ToList();
        added.Should().ContainSingle("{0} writes exactly one {1} event", route, SsoRequiredEvent);
        if (added.Count == 1)
        {
            added[0].Route.Should().Be(route);
            added[0].ConnectionId.Should().Be(organization.ConnectionId);
        }
    }

    private static async Task AssertTokensAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "body: {0}", body);
        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("tokens").GetProperty("accessToken").GetString()
            .Should().NotBeNullOrWhiteSpace("body: {0}", body);
    }

    private static async Task<string> ReadStringAsync(HttpResponseMessage response, string property)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "body: {0}", body);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty(property).GetString()
            ?? throw new InvalidOperationException($"Response did not include '{property}': {body}");
    }

    private static DefaultHttpContext CreateHttpContext(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("auth.example.test");
        context.Request.Path = path;
        return context;
    }

    private static string ExtractInvitationToken(string inviteUrl)
    {
        var tokenPart = new Uri(inviteUrl).Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .First(x => x.StartsWith("token=", StringComparison.Ordinal));
        return Uri.UnescapeDataString(tokenPart["token=".Length..]);
    }

    private sealed record SamlOrganization(string Id, string Domain, string ConnectionId);

    private sealed record TestUser(string Id, string Email);

    private sealed record SsoRequired(string Id, string? ConnectionId, string? Route);

    private sealed class SsoHost : IAsyncDisposable
    {
        private static readonly Regex OtpCodePattern = new(@"code is (\d{4,8})", RegexOptions.Compiled);
        private static readonly Regex MagicLinkTokenPattern = new(@"[?&]token=([^\s&]+)", RegexOptions.Compiled);

        private SsoHost(HostedAuthorizeTokenFixture fixture, TestAuthEmailSender emailSender)
        {
            Fixture = fixture;
            EmailSender = emailSender;
        }

        public HostedAuthorizeTokenFixture Fixture { get; }

        public TestAuthEmailSender EmailSender { get; }

        public HttpClient Client => Fixture.Client;

        public static async Task<SsoHost> CreateAsync()
        {
            var emailSender = new TestAuthEmailSender { IsConfigured = true };
            var fixture = await HostedAuthorizeTokenFixture.CreateAsync(
                "DirectLoginSso",
                configure: options =>
                {
                    options.AuthServer.SeedAuthPage(page =>
                    {
                        page.EnabledCredentialTypes = ["password", "email_otp", "magic_link"];
                        page.EnablePasswordSignup = true;
                    });
                    options.AuthServer.Mfa.Enabled = true;
                    options.AuthServer.Mfa.AllowUserSelfEnrollmentByDefault = true;
                },
                configureServices: services =>
                {
                    services.RemoveAll<ISqlOSAuthEmailSender>();
                    services.RemoveAll<ISqlOSEmailSender>();
                    services.AddSingleton<ISqlOSAuthEmailSender>(emailSender);
                    services.AddSingleton<ISqlOSEmailSender>(emailSender);
                });
            return new SsoHost(fixture, emailSender);
        }

        /// <summary>An organization whose primary domain routes to an enabled SAML connection.</summary>
        public async Task<SamlOrganization> CreateSamlOrganizationAsync(bool requireSso, bool justInTime)
        {
            await using var scope = Fixture.App.Services.CreateAsyncScope();
            var admin = scope.ServiceProvider.GetRequiredService<SqlOSAdminService>();
            var domain = $"sso-{Guid.NewGuid():N}"[..24] + ".test";
            var organization = await admin.CreateOrganizationAsync(
                new SqlOSCreateOrganizationRequest($"SSO {Guid.NewGuid():N}", null, domain));
            var connection = await admin.CreateSsoConnectionAsync(new SqlOSCreateSsoConnectionRequest(
                organization.Id,
                "Direct login SSO",
                $"urn:direct-login:{Guid.NewGuid():N}",
                "https://idp.example.test/sso",
                CreateSamlCertificatePem(),
                AutoProvisionUsers: justInTime,
                AutoLinkByEmail: requireSso,
                "email",
                "first_name",
                "last_name"));
            return new SamlOrganization(organization.Id, domain, connection.Id);
        }

        /// <summary>An existing member with a verified address at the organization's domain.</summary>
        public async Task<TestUser> CreateMemberAsync(SamlOrganization organization, int extraOrganizations = 0)
        {
            await using var scope = Fixture.App.Services.CreateAsyncScope();
            var admin = scope.ServiceProvider.GetRequiredService<SqlOSAdminService>();
            var email = $"member-{Guid.NewGuid():N}@{organization.Domain}";
            var user = await admin.CreateUserAsync(new SqlOSCreateUserRequest("SSO Member", email, Password));
            await admin.CreateMembershipAsync(organization.Id, new SqlOSCreateMembershipRequest(user.Id, "member"));
            for (var index = 0; index < extraOrganizations; index++)
            {
                var extra = await admin.CreateOrganizationAsync(
                    new SqlOSCreateOrganizationRequest($"Other org {Guid.NewGuid():N}", null));
                await admin.CreateMembershipAsync(extra.Id, new SqlOSCreateMembershipRequest(user.Id, "member"));
            }

            await QueryAsync(db => db.Set<SqlOSUserEmail>()
                .Where(x => x.UserId == user.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.IsVerified, true)
                    .SetProperty(x => x.VerifiedAt, DateTime.UtcNow)));
            return new TestUser(user.Id, email);
        }

        public async Task SetRequireSsoAsync(SamlOrganization organization, bool requireSso)
            => await QueryAsync(db => db.Set<SqlOSSsoConnection>()
                .Where(x => x.Id == organization.ConnectionId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AutoLinkByEmail, requireSso)));

        public async Task SetJustInTimeAsync(SamlOrganization organization, bool justInTime)
            => await QueryAsync(db => db.Set<SqlOSSsoConnection>()
                .Where(x => x.Id == organization.ConnectionId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AutoProvisionUsers, justInTime)));

        public async Task<string> EnrollTotpAsync(string userId)
        {
            await using var scope = Fixture.App.Services.CreateAsyncScope();
            var auth = scope.ServiceProvider.GetRequiredService<SqlOSAuthService>();
            var totp = scope.ServiceProvider.GetRequiredService<SqlOSTotpMfaService>();
            var enrollment = await auth.StartTotpEnrollmentAsync(userId, new SqlOSTotpEnrollmentStartRequest("Direct login authenticator"));
            await auth.VerifyTotpEnrollmentAsync(new SqlOSTotpEnrollmentVerifyRequest(
                enrollment.EnrollmentToken,
                totp.GenerateCodeForTesting(enrollment.Secret)));
            return enrollment.Secret;
        }

        public async Task<string> NextTotpCodeAsync(string secret)
        {
            await using var scope = Fixture.App.Services.CreateAsyncScope();
            // The enrollment consumed the current time step; the next one is still inside the window.
            return scope.ServiceProvider.GetRequiredService<SqlOSTotpMfaService>()
                .GenerateCodeForTesting(secret, DateTimeOffset.UtcNow.AddSeconds(30));
        }

        public string LatestOtpCode(string email)
        {
            var message = EmailSender.Messages.Last(item => string.Equals(item.To, email, StringComparison.OrdinalIgnoreCase));
            return OtpCodePattern.Match(message.TextBody ?? string.Empty).Groups[1].Value;
        }

        public string LatestMagicLinkToken(string email)
        {
            var message = EmailSender.Messages.Last(item => string.Equals(item.To, email, StringComparison.OrdinalIgnoreCase));
            var match = MagicLinkTokenPattern.Match(message.TextBody ?? string.Empty);
            return Uri.UnescapeDataString(match.Groups[1].Value.TrimEnd('.', ')'));
        }

        public async Task<string?> FindUserIdAsync(string email)
        {
            var normalizedEmail = SqlOSAdminService.NormalizeEmail(email);
            return await QueryAsync(db => db.Set<SqlOSUserEmail>()
                .Where(x => x.NormalizedEmail == normalizedEmail)
                .Select(x => (string?)x.UserId)
                .SingleOrDefaultAsync());
        }

        public async Task<IReadOnlyList<SsoRequired>> ListSsoRequiredAsync(SamlOrganization organization)
        {
            var events = await QueryAsync(db => db.Set<SqlOSAuditEvent>()
                .AsNoTracking()
                .Where(x => x.EventType == SsoRequiredEvent && x.OrganizationId == organization.Id)
                .Select(x => new { x.Id, x.MetadataJson })
                .ToListAsync());
            return events
                .Select(item =>
                {
                    using var metadata = JsonDocument.Parse(item.MetadataJson ?? "{}");
                    return new SsoRequired(
                        item.Id,
                        ReadString(metadata.RootElement, "connection_id"),
                        ReadString(metadata.RootElement, "route"));
                })
                .ToList();
        }

        public async Task<T> QueryAsync<T>(Func<TestSqlOSDbContext, Task<T>> query)
        {
            await using var scope = Fixture.App.Services.CreateAsyncScope();
            return await query(scope.ServiceProvider.GetRequiredService<TestSqlOSDbContext>());
        }

        public ValueTask DisposeAsync() => Fixture.DisposeAsync();

        private static string CreateSamlCertificatePem()
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=DirectLoginRequireSsoIdP",
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddDays(30));
            return certificate.ExportCertificatePem();
        }

        private static string? ReadString(JsonElement element, string property)
            => element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty(property, out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
    }
}
