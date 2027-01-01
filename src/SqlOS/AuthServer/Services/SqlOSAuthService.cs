using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using SqlOS.AuthServer.Configuration;
using SqlOS.AuthServer.Contracts;
using SqlOS.AuthServer.Interfaces;
using SqlOS.AuthServer.Models;
using SqlOS.Email.Contracts;
using SqlOS.Email.Interfaces;
using SqlOS.Email.Models;
using SqlOS.Email.Services;

namespace SqlOS.AuthServer.Services;

public sealed class SqlOSAuthService
{
    public const string MfaChallengePurpose = "mfa_challenge";
    internal const string MfaChallengeFailureMessage = "MFA code is invalid.";
    private const string MfaChallengeFailedAuditEvent = "user.mfa.challenge_failed";
    private const string PasswordResetPurpose = "password_reset";
    private const string PasswordResetRequestPurpose = "password_reset_request";
    private const string PasswordResetGenericMessage = "If an account can be reset, you'll receive a password reset email shortly.";
    private const string EmailVerificationPurpose = "email_verification";
    private const string EmailVerificationGenericMessage = "If the email can be verified, you'll receive a verification email shortly.";
    private static readonly TimeSpan EmailVerificationLifetime = TimeSpan.FromDays(1);
    private static readonly TimeSpan EmailVerificationResendCooldown = TimeSpan.FromMinutes(1);

    private readonly ISqlOSAuthServerDbContext _context;
    private readonly SqlOSAuthServerOptions _options;
    private readonly SqlOSPasswordResetOptions _passwordResetOptions;
    private readonly SqlOSAdminService _adminService;
    private readonly SqlOSCryptoService _cryptoService;
    private readonly SqlOSSettingsService _settingsService;
    private readonly SqlOSEmailOtpService _emailOtpService;
    private readonly SqlOSMagicLinkService? _magicLinkService;
    private readonly SqlOSPhoneOtpService? _phoneOtpService;
    private readonly SqlOSMfaPolicyService _mfaPolicyService;
    private readonly SqlOSTotpMfaService? _totpMfaService;
    private readonly SqlOSInvitationService? _invitationService;
    private readonly SqlOSPasswordLoginAbuseService _passwordLoginAbuseService;
    private readonly SqlOSMfaAttemptAdmissionService _mfaAttemptAdmissionService;
    private readonly SqlOSDeliveryAdmissionService _deliveryAdmission;
    private readonly ISqlOSTransactionalEmailService? _transactionalEmailService;
    private readonly ISqlOSAuthEmailSender? _authEmailSender;
    private readonly SqlOSHomeRealmDiscoveryService _discoveryService;

    public SqlOSAuthService(
        ISqlOSAuthServerDbContext context,
        IOptions<SqlOSAuthServerOptions> options,
        SqlOSAdminService adminService,
        SqlOSCryptoService cryptoService,
        SqlOSSettingsService settingsService,
        SqlOSEmailOtpService emailOtpService,
        SqlOSInvitationService? invitationService = null,
        SqlOSPasswordLoginAbuseService? passwordLoginAbuseService = null,
        ISqlOSTransactionalEmailService? transactionalEmailService = null,
        SqlOSPhoneOtpService? phoneOtpService = null,
        ISqlOSAuthEmailSender? authEmailSender = null,
        SqlOSMfaPolicyService? mfaPolicyService = null,
        SqlOSTotpMfaService? totpMfaService = null,
        SqlOSMagicLinkService? magicLinkService = null,
        SqlOSMfaAttemptAdmissionService? mfaAttemptAdmissionService = null,
        SqlOSDeliveryAdmissionService? deliveryAdmissionService = null,
        SqlOSHomeRealmDiscoveryService? discoveryService = null)
    {
        _context = context;
        _options = options.Value;
        _passwordResetOptions = _options.PasswordReset;
        _adminService = adminService;
        _cryptoService = cryptoService;
        _settingsService = settingsService;
        _emailOtpService = emailOtpService;
        _magicLinkService = magicLinkService;
        _phoneOtpService = phoneOtpService;
        _invitationService = invitationService;
        _passwordLoginAbuseService = passwordLoginAbuseService
            ?? new SqlOSPasswordLoginAbuseService(context, adminService, cryptoService, options);
        _mfaAttemptAdmissionService = mfaAttemptAdmissionService
            ?? new SqlOSMfaAttemptAdmissionService(context, cryptoService, options);
        _deliveryAdmission = deliveryAdmissionService ?? new SqlOSDeliveryAdmissionService();
        _transactionalEmailService = transactionalEmailService;
        _authEmailSender = authEmailSender;
        _mfaPolicyService = mfaPolicyService ?? new SqlOSMfaPolicyService(context, settingsService, options);
        _totpMfaService = totpMfaService;
        _discoveryService = discoveryService ?? new SqlOSHomeRealmDiscoveryService(context);
    }

    public async Task<SqlOSLoginResult> SignUpAsync(SqlOSSignupRequest request, HttpContext httpContext, CancellationToken cancellationToken = default)
    {
        var credentialSettings = await _settingsService.GetResolvedCredentialSettingsAsync(cancellationToken);
        if (!credentialSettings.PasswordSignupEnabled)
        {
            throw new InvalidOperationException("Password signup is disabled.");
        }

        var input = SqlOSSignupOrchestration.NormalizePasswordSignup(
            request.DisplayName,
            request.Email,
            request.Password,
            request.OrganizationName);
        SqlOSSignupJoinPolicy.RejectUnauthorizedOrganizationJoin(request.OrganizationId);
        var client = await _adminService.RequireClientAsync(request.ClientId, null, cancellationToken);
        await SqlOSDirectLoginPolicy.EnsureFirstPartyAsync(_adminService, client, httpContext, userId: null, cancellationToken);
        await EnsureSsoNotRequiredAsync(client.Id, input.Email, userId: null, httpContext, cancellationToken);

        if (await SqlOSSignupOrchestration.EmailHasAccountAsync(_context, input.Email, cancellationToken))
        {
            // The wrong door: the address has an account, so its password signs it in.
            return await SqlOSSignupOrchestration.SignInExistingAccountAsync(() =>
                LoginWithPasswordAsync(
                    new SqlOSPasswordLoginRequest(input.Email, request.Password, request.ClientId, request.OrganizationId),
                    httpContext,
                    cancellationToken));
        }

        SqlOSPasswordAuthenticationResult? signup = null;
        try
        {
            return await SqlOSSignupOrchestration.ExecuteAsync(_context, async ct =>
            {
                signup = await SqlOSSignupOrchestration.CreatePasswordAccountAsync(
                    _adminService,
                    _context,
                    input,
                    ct);
                var organizationId = signup.Organizations.FirstOrDefault()?.Id;
                await _adminService.RecordAuditAsync(
                    "user.signup",
                    "user",
                    signup.User.Id,
                    userId: signup.User.Id,
                    organizationId: organizationId,
                    ipAddress: GetIp(httpContext),
                    cancellationToken: ct);
                return await FinalizeClientLoginAsync(
                    signup.User,
                    client,
                    organizationId,
                    "password",
                    httpContext,
                    ct,
                    signInEmail: input.Email);
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            if (!SupportsDatabaseTransactions())
            {
                await CleanupNonTransactionalSignupArtifactsAsync(
                    signup,
                    existingOrganizationId: null,
                    input.OrganizationName,
                    cancellationToken);
            }
            else
            {
                await PersistRolledBackSignupAccessDenialAsync(
                    ex,
                    client,
                    signup,
                    httpContext,
                    cancellationToken);
            }

            throw;
        }
    }

    public async Task<SqlOSLoginResult> LoginWithPasswordAsync(SqlOSPasswordLoginRequest request, HttpContext httpContext, CancellationToken cancellationToken = default)
    {
        var credentialSettings = await _settingsService.GetResolvedCredentialSettingsAsync(cancellationToken);
        if (!credentialSettings.PasswordEnabled)
        {
            throw new InvalidOperationException("Local password authentication is disabled.");
        }

        var client = await _adminService.RequireClientAsync(request.ClientId, null, cancellationToken);
        // Refuse a third-party client before the password is checked: its UI must not collect credentials.
        await SqlOSDirectLoginPolicy.EnsureFirstPartyAsync(_adminService, client, httpContext, userId: null, cancellationToken);
        // Refuse an address that must use SSO before the password is checked or an attempt is counted.
        await EnsureSsoNotRequiredAsync(client.Id, request.Email, userId: null, httpContext, cancellationToken);
        var normalizedEmail = SqlOSAdminService.NormalizeEmail(request.Email);
        var attempt = _passwordLoginAbuseService.CreateAttempt(
            normalizedEmail,
            httpContext,
            clientKey: request.ClientId,
            surface: "api");

        var email = await _context.Set<SqlOSUserEmail>()
            .AsNoTracking()
            .FindByEmailAsync(request.Email, cancellationToken);
        attempt = attempt with { UserId = email?.UserId };

        if (email != null && _options.RequireVerifiedEmailForPasswordLogin && !email.IsVerified)
        {
            throw new InvalidOperationException("Email must be verified before password login.");
        }

        var credential = email == null
            ? null
            : await _context.Set<SqlOSCredential>()
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.UserId == email.UserId && x.Type == "password" && x.RevokedAt == null, cancellationToken);
        await _passwordLoginAbuseService.ReserveAsync(attempt, cancellationToken);
        var passwordMatches = _cryptoService.VerifyPassword(
            credential?.SecretHash ?? SqlOSClientAuthenticationService.DummyCredentialHash,
            request.Password);
        if (credential == null || !passwordMatches)
        {
            var failureReason = email == null
                ? "unknown_email"
                : credential == null
                    ? "missing_password_credential"
                    : "invalid_password";
            await _passwordLoginAbuseService.RecordFailureAsync(attempt, failureReason, cancellationToken);
            throw new InvalidOperationException(SqlOSPasswordLoginAbuseService.PublicFailureMessage);
        }

        var user = await _context.Set<SqlOSUser>().AsNoTracking().FirstAsync(x => x.Id == email!.UserId, cancellationToken);
        await _passwordLoginAbuseService.RecordSuccessAsync(attempt, cancellationToken);
        var storedCredential = await _context.Set<SqlOSCredential>().FirstAsync(x => x.Id == credential.Id, cancellationToken);
        storedCredential.LastUsedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);
        return await FinalizeClientLoginAsync(user, client, request.OrganizationId, "password", httpContext, cancellationToken, signInEmail: request.Email);
    }

    public async Task<SqlOSEmailOtpStartResult> RequestEmailOtpAsync(
        SqlOSEmailOtpStartRequest request,
        HttpContext? httpContext = null,
        CancellationToken cancellationToken = default)
        => await _emailOtpService.StartForClientAsync(request, httpContext, cancellationToken);

    public async Task<SqlOSEmailOtpSignupStartResult> RequestEmailOtpSignupAsync(
        SqlOSEmailOtpSignupStartRequest request,
        HttpContext? httpContext = null,
        CancellationToken cancellationToken = default)
        => await _emailOtpService.StartSignupForClientAsync(request, httpContext, cancellationToken);

    public async Task<SqlOSMagicLinkStartResult> RequestMagicLinkAsync(
        SqlOSMagicLinkStartRequest request,
        HttpContext? httpContext = null,
        CancellationToken cancellationToken = default)
        => await RequireMagicLinkService().StartForClientAsync(request, httpContext, cancellationToken);

    public async Task<SqlOSPhoneOtpStartResult> RequestPhoneOtpAsync(
        SqlOSPhoneOtpStartRequest request,
        HttpContext? httpContext = null,
        CancellationToken cancellationToken = default)
        => await RequirePhoneOtpService().StartForClientAsync(request, httpContext, cancellationToken);

    public async Task<SqlOSPhoneOtpSignupStartResult> RequestPhoneOtpSignupAsync(
        SqlOSPhoneOtpSignupStartRequest request,
        HttpContext? httpContext = null,
        CancellationToken cancellationToken = default)
        => await RequirePhoneOtpService().StartSignupForClientAsync(request, httpContext, cancellationToken);

    public async Task<SqlOSEmailInvitationResult> CreateEmailInvitationAsync(
        SqlOSCreateEmailInvitationRequest request,
        HttpContext? httpContext = null,
        CancellationToken cancellationToken = default)
        => await RequireInvitationService().CreateEmailInvitationAsync(request, httpContext, cancellationToken);

    public async Task<SqlOSEmailInvitationResult> ResendEmailInvitationAsync(
        SqlOSResendEmailInvitationRequest request,
        HttpContext? httpContext = null,
        CancellationToken cancellationToken = default)
        => await RequireInvitationService().ResendEmailInvitationAsync(request, httpContext, cancellationToken);

    public async Task<SqlOSEmailInvitationResult> RevokeEmailInvitationAsync(
        SqlOSRevokeEmailInvitationRequest request,
        HttpContext? httpContext = null,
        CancellationToken cancellationToken = default)
        => await RequireInvitationService().RevokeEmailInvitationAsync(request, httpContext, cancellationToken);

    public async Task<SqlOSInvitationAcceptanceResult> AcceptEmailInvitationAsync(
        SqlOSAcceptEmailInvitationRequest request,
        HttpContext? httpContext = null,
        CancellationToken cancellationToken = default)
        => await RequireInvitationService().AcceptEmailInvitationAsync(request, httpContext, cancellationToken);

    public async Task<SqlOSDeviceAuthorizationStartResult> StartDeviceAuthorizationAsync(
        SqlOSDeviceAuthorizationStartRequest request,
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
        => await CreateDeviceAuthorizationService().StartAsync(request, httpContext, cancellationToken);

    public async Task<SqlOSDeviceAuthorizationResolveResult> ResolveDeviceAuthorizationAsync(
        string userCode,
        SqlOSUser? user = null,
        CancellationToken cancellationToken = default)
        => await CreateDeviceAuthorizationService().ResolveAsync(userCode, user, cancellationToken);

    public async Task<SqlOSDeviceAuthorizationResolveResult> ApproveDeviceAuthorizationAsync(
        SqlOSDeviceAuthorizationApprovalRequest request,
        SqlOSUser user,
        string authenticationMethod,
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
        => await CreateDeviceAuthorizationService().ApproveAsync(request, user, authenticationMethod, httpContext, cancellationToken);

    public async Task DenyDeviceAuthorizationAsync(
        string userCode,
        SqlOSUser? user,
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
        => await CreateDeviceAuthorizationService().DenyAsync(userCode, user, httpContext, cancellationToken);

    public async Task<SqlOSDeviceTokenPollResult> PollDeviceAuthorizationAsync(
        SqlOSDeviceTokenPollRequest request,
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
        => await CreateDeviceAuthorizationService().PollAsync(request, httpContext, cancellationToken);

    public async Task<SqlOSLoginResult> AcceptEmailInvitationSignupAsync(
        SqlOSAcceptEmailInvitationSignupRequest request,
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
    {
        // Gate the client before the signup transaction: a rejected client creates no account and
        // runs no signup hook, and its audit event is not rolled back with the transaction.
        var client = await _adminService.RequireClientAsync(request.ClientId, null, cancellationToken);
        await SqlOSDirectLoginPolicy.EnsureFirstPartyAsync(_adminService, client, httpContext, userId: null, cancellationToken);

        // The invitation names the address. Refuse one that must use SSO before the transaction too.
        var invitation = await RequireInvitationService().ResolveEmailInvitationAsync(
            request.InvitationToken,
            httpContext,
            cancellationToken);
        await EnsureSsoNotRequiredAsync(client.Id, invitation.Email, userId: null, httpContext, cancellationToken);

        IDbContextTransaction? transaction = null;
        SqlOSPasswordAuthenticationResult? signup = null;

        try
        {
            if (SupportsDatabaseTransactions())
            {
                transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            }

            signup = await CreateInvitationSignupUserAsync(
                request.DisplayName,
                invitation.Email,
                cancellationToken);

            if (_options.Headless.OnHeadlessSignupAsync != null)
            {
                var organization = await _context.Set<SqlOSOrganization>()
                    .FirstOrDefaultAsync(x => x.Id == invitation.OrganizationId, cancellationToken);
                await _options.Headless.OnHeadlessSignupAsync(
                    new SqlOSHeadlessSignupHookContext(
                        httpContext,
                        null,
                        signup.User,
                        organization,
                        request.CustomFields ?? invitation.CustomFields ?? new JsonObject()),
                    cancellationToken);
            }

            var acceptance = await RequireInvitationService().AcceptEmailInvitationInCurrentTransactionAsync(
                new SqlOSAcceptEmailInvitationRequest(request.InvitationToken, signup.User.Id) { AuthenticationMethod = signup.AuthenticationMethod },
                httpContext,
                cancellationToken);

            await _adminService.RecordAuditAsync(
                "user.signup.invitation",
                "user",
                signup.User.Id,
                userId: signup.User.Id,
                organizationId: acceptance.OrganizationId,
                ipAddress: GetIp(httpContext),
                cancellationToken: cancellationToken);

            var result = await FinalizeClientLoginAsync(
                signup.User,
                client,
                acceptance.OrganizationId,
                signup.AuthenticationMethod,
                httpContext,
                cancellationToken,
                signInEmail: invitation.Email);
            var organizations = await _adminService.GetUserOrganizationsAsync(signup.User.Id, cancellationToken);

            if (transaction != null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return result with { Organizations = organizations };
        }
        catch
        {
            if (transaction != null)
            {
                await transaction.RollbackAsync(cancellationToken);
            }
            else
            {
                await CleanupNonTransactionalSignupArtifactsAsync(
                    signup,
                    existingOrganizationId: null,
                    organizationName: null,
                    cancellationToken: cancellationToken);
            }

            throw;
        }
    }

    public async Task<SqlOSLoginResult> VerifyEmailOtpAsync(
        SqlOSEmailOtpVerifyRequest request,
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
    {
        // The challenge already names its client and its address. Refuse a third-party client, or
        // an address that must use SSO, before verification spends the code or claims the address:
        // that claim revokes credentials, sessions, and grants that were attached before the
        // mailbox was proved. FinalizeClientLoginAsync repeats the client gate before it mints a
        // session.
        await EnsureEmailOtpVerifyMayCompleteAsync(request, httpContext, cancellationToken);

        var verification = await _emailOtpService.VerifyAsync(request, cancellationToken);
        if (verification.Challenge.ClientApplicationId == null)
        {
            throw new InvalidOperationException("The sign-in code is invalid or expired.");
        }

        var client = await _context.Set<SqlOSClientApplication>()
            .FirstAsync(x => x.Id == verification.Challenge.ClientApplicationId, cancellationToken);

        return await FinalizeClientLoginAsync(
            verification.User,
            client,
            verification.Challenge.RequestedOrganizationId,
            verification.AuthenticationMethod,
            httpContext,
            cancellationToken,
            signInEmail: verification.Challenge.Email);
    }

    public async Task<SqlOSLoginResult> CompleteMagicLinkAsync(
        SqlOSMagicLinkCompleteRequest request,
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
    {
        // A direct sign-in link names its address. Refuse one that must use SSO before the link is
        // spent, so a link sent before the organization required SSO does not sign anyone in.
        var pendingLink = string.IsNullOrWhiteSpace(request.Token)
            ? null
            : await _cryptoService.FindTemporaryTokenAsync(SqlOSMagicLinkService.TokenPurpose, request.Token.Trim(), cancellationToken);
        if (pendingLink != null
            && _cryptoService.DeserializePayload<SqlOSMagicLinkService.MagicLinkPayload>(pendingLink) is { AuthorizationRequestId: null } pendingPayload)
        {
            await EnsureSsoNotRequiredAsync(pendingLink.ClientApplicationId, pendingPayload.Email, pendingLink.UserId, httpContext, cancellationToken);
        }

        var verification = await RequireMagicLinkService().CompleteAsync(
            request,
            expectedAuthorizationRequestId: null,
            requireAuthorizationRequestMatch: true,
            cancellationToken);
        if (verification.Token.ClientApplicationId == null)
        {
            throw new InvalidOperationException("The sign-in link is invalid or expired.");
        }

        var client = await _context.Set<SqlOSClientApplication>()
            .FirstAsync(x => x.Id == verification.Token.ClientApplicationId, cancellationToken);

        return await FinalizeClientLoginAsync(
            verification.User,
            client,
            verification.Payload.RequestedOrganizationId,
            verification.AuthenticationMethod,
            httpContext,
            cancellationToken,
            signInEmail: verification.Payload.Email);
    }

    public async Task<SqlOSLoginResult> VerifyPhoneOtpAsync(
        SqlOSPhoneOtpVerifyRequest request,
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
    {
        var verification = await RequirePhoneOtpService().VerifyAsync(request, cancellationToken);
        if (verification.Challenge.ClientApplicationId == null)
        {
            throw new InvalidOperationException("The sign-in code is invalid or expired.");
        }

        var client = await _context.Set<SqlOSClientApplication>()
            .FirstAsync(x => x.Id == verification.Challenge.ClientApplicationId, cancellationToken);

        return await FinalizeClientLoginAsync(
            verification.User,
            client,
            verification.Challenge.RequestedOrganizationId,
            verification.AuthenticationMethod,
            httpContext,
            cancellationToken);
    }

    public async Task<SqlOSLoginResult> VerifyPhoneOtpSignupAsync(
        SqlOSPhoneOtpSignupVerifyRequest request,
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
    {
        // Only a signup token issued before the direct-login gate can name a third-party client.
        // Refuse it before the signup transaction so its audit event is not rolled back.
        await EnsureArtifactClientIsFirstPartyAsync(
            await FindSignupTokenAsync("phone_otp_signup", request.SignupToken, cancellationToken),
            httpContext,
            cancellationToken);

        IDbContextTransaction? transaction = null;
        SqlOSPasswordAuthenticationResult? signup = null;
        SqlOSPhoneOtpSignupVerificationResult? verification = null;

        try
        {
            // Check the code before the sign-up transaction opens: a rejected code must keep its
            // challenge invalidated through the rollback below.
            verification = await RequirePhoneOtpService().VerifySignupAsync(
                request,
                expectedAuthorizationRequestId: null,
                requireAuthorizationRequestMatch: false,
                cancellationToken);

            if (SupportsDatabaseTransactions())
            {
                transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(verification.ClientApplicationId))
            {
                throw new InvalidOperationException("The sign-in code is invalid or expired.");
            }

            var client = await _context.Set<SqlOSClientApplication>()
                .FirstAsync(x => x.Id == verification.ClientApplicationId, cancellationToken);
            await SqlOSDirectLoginPolicy.EnsureFirstPartyAsync(_adminService, client, httpContext, userId: null, cancellationToken);

            signup = await CreatePhoneOtpSignupUserAsync(
                verification.DisplayName,
                verification.PhoneNumber,
                verification.OrganizationName,
                verification.OrganizationId,
                cancellationToken);

            var selectedOrganizationId = verification.OrganizationId ?? signup.Organizations.FirstOrDefault()?.Id;
            var result = await FinalizeClientLoginAsync(
                signup.User,
                client,
                selectedOrganizationId,
                signup.AuthenticationMethod,
                httpContext,
                cancellationToken);

            await RequirePhoneOtpService().ConsumeSignupTokenAsync(verification.SignupToken, cancellationToken);
            await _adminService.RecordAuditAsync(
                "user.signup.phone_otp",
                "user",
                signup.User.Id,
                userId: signup.User.Id,
                organizationId: selectedOrganizationId,
                ipAddress: GetIp(httpContext),
                cancellationToken: cancellationToken);

            if (transaction != null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return result;
        }
        catch
        {
            if (transaction != null)
            {
                await transaction.RollbackAsync(cancellationToken);
            }
            else
            {
                await CleanupNonTransactionalSignupArtifactsAsync(
                    signup,
                    verification?.OrganizationId,
                    verification?.OrganizationName,
                    cancellationToken);
            }

            throw;
        }
    }

    public async Task<SqlOSLoginResult> VerifyEmailOtpSignupAsync(
        SqlOSEmailOtpSignupVerifyRequest request,
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
    {
        // Only a signup token issued before the direct-login gate can name a third-party client.
        // Refuse it before the signup transaction so its audit event is not rolled back.
        var signupToken = await FindSignupTokenAsync("email_otp_signup", request.SignupToken, cancellationToken);
        await EnsureArtifactClientIsFirstPartyAsync(signupToken, httpContext, cancellationToken);
        // The signup token names its address. Refuse one that must use SSO before the code is checked.
        if (signupToken != null)
        {
            await EnsureSsoNotRequiredAsync(
                signupToken.ClientApplicationId,
                _cryptoService.DeserializePayload<SignupTokenEmailPayload>(signupToken)?.Email,
                userId: null,
                httpContext,
                cancellationToken);
        }

        IDbContextTransaction? transaction = null;
        SqlOSPasswordAuthenticationResult? signup = null;
        SqlOSEmailOtpSignupVerificationResult? verification = null;

        try
        {
            // Check the code before the sign-up transaction opens: a wrong code's attempt must
            // survive the rollback below, or the code could be guessed without limit.
            var outcome = await _emailOtpService.VerifySignupOrSignInAsync(
                request,
                expectedAuthorizationRequestId: null,
                requireAuthorizationRequestMatch: false,
                cancellationToken);

            if (outcome.SignIn is { } signIn)
            {
                // The address already has an account and the code proved it: sign that account in.
                if (signIn.Challenge.ClientApplicationId == null)
                {
                    throw new InvalidOperationException("The sign-in code is invalid or expired.");
                }

                var signInClient = await _context.Set<SqlOSClientApplication>()
                    .FirstAsync(x => x.Id == signIn.Challenge.ClientApplicationId, cancellationToken);
                return await FinalizeClientLoginAsync(
                    signIn.User,
                    signInClient,
                    signIn.Challenge.RequestedOrganizationId,
                    signIn.AuthenticationMethod,
                    httpContext,
                    cancellationToken,
                    signInEmail: signIn.Challenge.Email);
            }

            verification = outcome.Signup!;

            if (SupportsDatabaseTransactions())
            {
                transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(verification.ClientApplicationId))
            {
                throw new InvalidOperationException("The sign-in code is invalid or expired.");
            }

            var client = await _context.Set<SqlOSClientApplication>()
                .FirstAsync(x => x.Id == verification.ClientApplicationId, cancellationToken);
            await SqlOSDirectLoginPolicy.EnsureFirstPartyAsync(_adminService, client, httpContext, userId: null, cancellationToken);

            // Serialize successful submissions on the one-use artifacts before account
            // creation; consumption rolls back if the surrounding signup fails.
            if (transaction != null)
            {
                await _emailOtpService.ConsumeSignupTokenAsync(verification.SignupToken, cancellationToken);
            }

            signup = await CreateEmailOtpSignupUserAsync(
                verification.DisplayName,
                verification.Email,
                verification.OrganizationName,
                verification.OrganizationId,
                cancellationToken);

            var selectedOrganizationId = verification.OrganizationId ?? signup.Organizations.FirstOrDefault()?.Id;
            SqlOSOrganization? organization = null;
            if (!string.IsNullOrWhiteSpace(selectedOrganizationId))
            {
                organization = await _context.Set<SqlOSOrganization>()
                    .FirstOrDefaultAsync(x => x.Id == selectedOrganizationId, cancellationToken);
            }

            if (_options.Headless.OnHeadlessSignupAsync != null)
            {
                await _options.Headless.OnHeadlessSignupAsync(
                    new SqlOSHeadlessSignupHookContext(
                        httpContext,
                        null,
                        signup.User,
                        organization,
                        verification.CustomFields ?? new JsonObject()),
                    cancellationToken);
            }

            if (transaction == null)
            {
                await _emailOtpService.ConsumeSignupTokenAsync(verification.SignupToken, cancellationToken);
            }
            await _adminService.RecordAuditAsync(
                "user.signup.email_otp",
                "user",
                signup.User.Id,
                userId: signup.User.Id,
                organizationId: selectedOrganizationId,
                ipAddress: GetIp(httpContext),
                cancellationToken: cancellationToken);

            var result = await FinalizeClientLoginAsync(
                signup.User,
                client,
                selectedOrganizationId,
                signup.AuthenticationMethod,
                httpContext,
                cancellationToken,
                signInEmail: verification.Email);

            if (transaction != null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return result;
        }
        catch
        {
            if (transaction != null)
            {
                await transaction.RollbackAsync(cancellationToken);
            }
            else
            {
                await CleanupNonTransactionalSignupArtifactsAsync(
                    signup,
                    verification?.OrganizationId,
                    verification?.OrganizationName,
                    cancellationToken);
            }

            throw;
        }
    }

    public async Task<SqlOSLoginResult> CompleteExternalLoginAsync(
        SqlOSUser user,
        SqlOSClientApplication client,
        string authenticationMethod,
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
    {
        // The organization pending token below is minted outside FinalizeClientLoginAsync.
        await SqlOSDirectLoginPolicy.EnsureFirstPartyAsync(_adminService, client, httpContext, user.Id, cancellationToken);
        var organizations = await _adminService.GetUserOrganizationsAsync(user.Id, cancellationToken);

        if (organizations.Count > 1)
        {
            var pendingAuthToken = await _cryptoService.CreateTemporaryTokenAsync(
                "pending_auth",
                user.Id,
                client.Id,
                null,
                new PendingAuthPayload(client.ClientId, authenticationMethod),
                cancellationToken: cancellationToken);

            return new SqlOSLoginResult(true, pendingAuthToken, organizations, null);
        }

        var organizationId = organizations.Count == 1 ? organizations[0].Id : null;
        return await FinalizeClientLoginAsync(user, client, organizationId, authenticationMethod, httpContext, cancellationToken);
    }

    public async Task<SqlOSTokenResponse> SelectOrganizationAsync(SqlOSSelectOrganizationRequest request, HttpContext httpContext, CancellationToken cancellationToken = default)
    {
        var result = await SelectOrganizationForLoginAsync(request, httpContext, cancellationToken);
        if (result.Tokens == null)
        {
            throw new InvalidOperationException("The selected organization requires MFA.");
        }

        return result.Tokens;
    }

    public async Task<SqlOSLoginResult> SelectOrganizationForLoginAsync(SqlOSSelectOrganizationRequest request, HttpContext httpContext, CancellationToken cancellationToken = default)
    {
        var token = await _cryptoService.ConsumeTemporaryTokenAsync("pending_auth", request.PendingAuthToken, cancellationToken)
            ?? throw new InvalidOperationException("Pending auth token is invalid or expired.");
        if (token.UserId == null || token.ClientApplicationId == null)
        {
            throw new InvalidOperationException("Pending auth token payload is invalid.");
        }

        if (!await _adminService.UserHasMembershipAsync(token.UserId, request.OrganizationId, cancellationToken))
        {
            throw new InvalidOperationException("User is not a member of the selected organization.");
        }

        var user = await _context.Set<SqlOSUser>().FirstAsync(x => x.Id == token.UserId, cancellationToken);
        var client = await _context.Set<SqlOSClientApplication>().FirstAsync(x => x.Id == token.ClientApplicationId, cancellationToken);
        var payload = _cryptoService.DeserializePayload<PendingAuthPayload>(token);
        var authMethod = payload?.AuthenticationMethod ?? "password";
        // The pending step remembers the address the person signed in with. Refuse it here if the
        // organization began to require SSO after that step was issued.
        await EnsureSsoNotRequiredAsync(client.Id, payload?.SignInEmail, user.Id, httpContext, cancellationToken);
        var organizations = await _adminService.GetUserOrganizationsAsync(user.Id, cancellationToken);
        var result = await FinalizeClientLoginAsync(user, client, request.OrganizationId, authMethod, httpContext, cancellationToken, payload?.SignInEmail);
        await _adminService.RecordAuditAsync(
            "user.login.organization-selected",
            "user",
            user.Id,
            userId: user.Id,
            organizationId: request.OrganizationId,
            ipAddress: GetIp(httpContext),
            cancellationToken: cancellationToken);
        return result with { Organizations = organizations };
    }

    /// <summary>
    /// Rotates a public client's refresh token. A refresh token issued to a
    /// confidential client is rejected with <see cref="SqlOSClientAuthenticationException"/>
    /// before rotation; exchange it at the OAuth token endpoint with the client's
    /// registered authentication method.
    /// </summary>
    public async Task<SqlOSTokenResponse> RefreshAsync(SqlOSRefreshRequest request, CancellationToken cancellationToken = default)
        => (await RefreshWithSessionScopeAsync(request, clientAdmission: null, cancellationToken)).Tokens;

    /// <summary>
    /// Refreshes tokens and also returns the session's granted scope, captured while
    /// the session entity is already loaded. Callers that must echo the scope (RFC
    /// 6749 §5.1) use this instead of querying after <see cref="RefreshAsync"/>
    /// returns — a post-rotation query is a failure boundary that would burn the
    /// consumed refresh token without delivering a response.
    /// </summary>
    internal async Task<(SqlOSTokenResponse Tokens, string? SessionScope)> RefreshWithSessionScopeAsync(
        SqlOSRefreshRequest request,
        SqlOSRefreshClientAdmission? clientAdmission,
        CancellationToken cancellationToken = default)
    {
        var securitySettings = await _settingsService.GetResolvedSecuritySettingsAsync(cancellationToken);
        var hashedToken = _cryptoService.HashToken(request.RefreshToken);
        var refreshToken = await _context.Set<SqlOSRefreshToken>()
            .Include(x => x.Session)
            .ThenInclude(x => x!.User)
            .Include(x => x.Session)
            .ThenInclude(x => x!.ClientApplication)
            .FirstOrDefaultAsync(x => x.TokenHash == hashedToken, cancellationToken)
            ?? throw new InvalidOperationException("Refresh token is invalid.");

        var session = refreshToken.Session ?? throw new InvalidOperationException("Refresh token session missing.");
        if (!string.IsNullOrWhiteSpace(request.ClientId)
            && !string.Equals(session.ClientApplication?.ClientId, request.ClientId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Refresh token was not issued for this client.");
        }

        // Every refresh route converges here, so this is where a confidential
        // client's token requires proof of that client's credentials. It runs
        // before the grace-window branch and before any write: a rejected
        // attempt neither rotates the token nor reads its cached successor.
        if (!SqlOSClientAuthenticationService.IsAdmittedForRefresh(session.ClientApplication, clientAdmission))
        {
            await _adminService.RecordAuditAsync(
                "oauth.client_authentication.failed",
                "oauth_client",
                session.ClientApplication?.ClientId,
                sessionId: session.Id,
                data: new { clientId = session.ClientApplication?.ClientId, grantType = "refresh_token" },
                cancellationToken: cancellationToken);
            throw new SqlOSClientAuthenticationException();
        }

        if (refreshToken.RevokedAt != null || refreshToken.ExpiresAt <= DateTime.UtcNow)
        {
            throw new InvalidOperationException("Refresh token is no longer valid.");
        }

        if (refreshToken.ConsumedAt != null)
        {
            return (await HandleConsumedRefreshTokenAsync(refreshToken, session, request, securitySettings, cancellationToken), session.Scope);
        }

        EnsureSessionIsActive(session);

        if (_options.ResourceIndicators.Enabled && !string.IsNullOrWhiteSpace(request.Resource))
        {
            var requestedResource = request.Resource.Trim();
            if (string.IsNullOrWhiteSpace(session.Resource)
                || !string.Equals(session.Resource, requestedResource, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Resource does not match the original authorization.");
            }
        }

        if (refreshToken.ConsumedAt != null)
        {
            return (await HandleConsumedRefreshTokenAsync(refreshToken, session, request, securitySettings, cancellationToken), session.Scope);
        }

        var requestedOrganizationId = string.IsNullOrWhiteSpace(request.OrganizationId)
            ? null
            : request.OrganizationId.Trim();
        var organizationId = requestedOrganizationId ?? session.OrganizationId;
        var issuanceDecision = await _mfaPolicyService.EvaluateForIssuanceAsync(
            session.UserId,
            organizationId,
            session.AuthenticationMethod ?? "password",
            authorizationRequestId: null,
            cancellationToken);
        if (!issuanceDecision.CanIssue)
        {
            throw new InvalidOperationException(SqlOSMfaPolicyService.UnsatisfiedPolicyMessage);
        }

        await RequireActiveLifecycleAsync(
            session.UserId,
            organizationId,
            "refresh",
            session.Id,
            cancellationToken);
        await _adminService.EnsureApplicationAccessAsync(
            session.ClientApplication!,
            session.UserId,
            organizationId,
            "application.access.refresh_denied",
            cancellationToken: cancellationToken);

        // Mint the access token, build the new refresh token row, and
        // populate the grace-window cache fields all BEFORE the single
        // SaveChangesAsync. This avoids a visibility window where
        // ConsumedAt is set but ReplacementTokenResponse is still null
        // (which would cause concurrent callers to fail the grace
        // window check and trigger false-positive replay detection).
        //
        // Atomicity is enforced by EF Core optimistic concurrency on
        // ConsumedAt (configured via IsConcurrencyToken in the model
        // builder). Only one concurrent refresh wins the UPDATE; the
        // loser(s) get DbUpdateConcurrencyException and route to the
        // grace window path on retry. This makes rotation strictly
        // atomic across any number of app instances behind a load
        // balancer, with no in-process coordination required.
        var accessToken = await _cryptoService.CreateAccessTokenAsync(session.User!, session, session.ClientApplication!, organizationId, cancellationToken);
        var accessTokenExpiresAt = DateTime.UtcNow.Add(_options.AccessTokenLifetime);
        // OIDC refresh responses MAY include a fresh ID token; the nonce is only
        // ever bound to the original authorization request, never a refresh.
        var refreshIdToken = await MintIdTokenIfGrantedAsync(
            session.User!,
            session,
            session.ClientApplication!,
            organizationId,
            session.Scope,
            accessToken,
            nonce: null,
            cancellationToken);

        var newRawRefreshToken = _cryptoService.GenerateOpaqueToken();
        var nextRefreshToken = new SqlOSRefreshToken
        {
            Id = _cryptoService.GenerateId("rfr"),
            SessionId = session.Id,
            FamilyId = refreshToken.FamilyId,
            TokenHash = _cryptoService.HashToken(newRawRefreshToken),
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.Add(securitySettings.RefreshTokenLifetime)
        };

        string? protectedReplacementResponse = null;
        if (securitySettings.RefreshTokenGraceWindow > TimeSpan.Zero)
        {
            var replacementResponse = JsonSerializer.Serialize(
                new RefreshTokenReplacementPayload(accessToken, newRawRefreshToken, refreshIdToken));
            protectedReplacementResponse = _cryptoService.ProtectRefreshTokenResponse(
                replacementResponse,
                securitySettings.RefreshTokenGraceWindow);
        }

        refreshToken.ConsumedAt = DateTime.UtcNow;
        refreshToken.ReplacedByTokenId = nextRefreshToken.Id;

        // Cache the complete response as one purpose-bound, time-limited
        // Data Protection payload. The raw replacement refresh token is
        // otherwise never persisted, and every retry receives this exact
        // pair instead of minting a sibling lineage.
        refreshToken.ReplacementTokenResponse = protectedReplacementResponse;
        refreshToken.ReplacementOrganizationId = organizationId;
        refreshToken.ReplacementAccessTokenExpiresAt = accessTokenExpiresAt;

        session.LastSeenAt = DateTime.UtcNow;
        session.IdleExpiresAt = DateTime.UtcNow.Add(securitySettings.SessionIdleTimeout);
        _context.Set<SqlOSRefreshToken>().Add(nextRefreshToken);

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Lost the rotation race to a concurrent refresh on this or
            // another instance. The winner has already committed the
            // entire rotation (ConsumedAt + ReplacementTokenResponse cache
            // + new refresh token row) atomically, so a fresh re-read
            // will see a fully populated grace-window cache. We need to:
            //   1) Discard our failed-rotation change tracker state (the
            //      stale ConsumedAt UPDATE and the orphan sibling INSERT)
            //      so it doesn't get re-flushed by the next SaveChanges.
            //   2) Re-fetch the row from the database showing the
            //      winner's state.
            //   3) Route to the grace window path so this caller gets the
            //      same cached access token the winner produced.
            //
            // The interface ISqlOSAuthServerDbContext doesn't expose the
            // change tracker, but every concrete implementation is a
            // DbContext subclass — cast and reset.
            if (_context is DbContext dbContext)
            {
                dbContext.ChangeTracker.Clear();
            }

            var fresh = await _context.Set<SqlOSRefreshToken>()
                .Include(x => x.Session)
                .ThenInclude(x => x!.User)
                .Include(x => x.Session)
                .ThenInclude(x => x!.ClientApplication)
                .FirstOrDefaultAsync(x => x.Id == refreshToken.Id, cancellationToken)
                ?? throw new InvalidOperationException("Refresh token vanished after concurrency conflict.");

            if (fresh.RevokedAt != null || fresh.ExpiresAt <= DateTime.UtcNow)
            {
                throw new InvalidOperationException("Refresh token is no longer valid.");
            }

            // A concurrency conflict can now also mean replay detection
            // revoked the session while this request was rotating a live
            // descendant. In that case the parent was not consumed by a
            // winning rotation, so it must never enter the grace path.
            EnsureSessionIsActive(fresh.Session!);
            if (fresh.ConsumedAt == null)
            {
                throw new InvalidOperationException("Refresh token rotation could not be completed.");
            }

            return (await HandleConsumedRefreshTokenAsync(fresh, fresh.Session!, request, securitySettings, cancellationToken), fresh.Session!.Scope);
        }

        return (new SqlOSTokenResponse(
            accessToken,
            newRawRefreshToken,
            session.Id,
            session.ClientApplication!.ClientId,
            organizationId,
            accessTokenExpiresAt,
            nextRefreshToken.ExpiresAt,
            refreshIdToken), session.Scope);
    }

    /// <summary>
    /// Handles a refresh request where the presented token has already been
    /// consumed. If the consumption happened recently AND a replacement
    /// access token was cached, return that access token plus a fresh sibling
    /// refresh token in the same family (grace window). Otherwise, trigger
    /// replay detection and revoke the family.
    /// </summary>
    private async Task<SqlOSTokenResponse> HandleConsumedRefreshTokenAsync(
        SqlOSRefreshToken refreshToken,
        SqlOSSession session,
        SqlOSRefreshRequest request,
        SqlOSResolvedSecuritySettings securitySettings,
        CancellationToken cancellationToken)
    {
        // Consumed-token retries bypass the normal rotation path, so the
        // session lifecycle must be checked here before protected response
        // material is read or released. Token-row revocation is not a
        // substitute for the session security boundary.
        EnsureSessionIsActive(session);

        var cachedOrganizationId = refreshToken.ReplacementOrganizationId ?? session.OrganizationId;

        // A consumed refresh token can only return the cached access token
        // minted by the winning rotation. Never let a retry select a
        // different tenant than that cached token.
        if (!string.IsNullOrWhiteSpace(request.OrganizationId)
            && !string.Equals(request.OrganizationId, cachedOrganizationId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Organization does not match the original refresh.");
        }

        await RequireActiveLifecycleAsync(
            session.UserId,
            cachedOrganizationId,
            "refresh_grace_window",
            session.Id,
            cancellationToken);
        await _adminService.EnsureApplicationAccessAsync(
            session.ClientApplication!,
            session.UserId,
            cachedOrganizationId,
            "application.access.refresh_denied",
            cancellationToken: cancellationToken);

        var graceWindow = securitySettings.RefreshTokenGraceWindow;
        var withinGraceWindow = graceWindow > TimeSpan.Zero
            && refreshToken.ConsumedAt!.Value.Add(graceWindow) > DateTime.UtcNow
            && !string.IsNullOrEmpty(refreshToken.ReplacedByTokenId)
            && !string.IsNullOrEmpty(refreshToken.ReplacementTokenResponse)
            && refreshToken.ReplacementAccessTokenExpiresAt is { } cachedExpiry
            && cachedExpiry > DateTime.UtcNow;

        if (withinGraceWindow)
        {
            var replacement = await _context.Set<SqlOSRefreshToken>()
                .FirstOrDefaultAsync(x => x.Id == refreshToken.ReplacedByTokenId, cancellationToken);

            if (replacement != null
                && replacement.RevokedAt == null
                && replacement.ExpiresAt > DateTime.UtcNow
                && string.Equals(replacement.SessionId, refreshToken.SessionId, StringComparison.Ordinal)
                && string.Equals(replacement.FamilyId, refreshToken.FamilyId, StringComparison.Ordinal))
            {
                // Resource indicator validation must still match the original
                // authorization, even on the grace window path.
                if (_options.ResourceIndicators.Enabled && !string.IsNullOrWhiteSpace(request.Resource))
                {
                    var requestedResource = request.Resource.Trim();
                    if (string.IsNullOrWhiteSpace(session.Resource)
                        || !string.Equals(session.Resource, requestedResource, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("Resource does not match the original authorization.");
                    }
                }

                // Reject any attempt to switch organization on the grace
                // window path. The cached JWT was minted for a specific
                // organization and we must not return it to a caller asking
                // for a different one — that would let a caller skip the
                // membership check by replaying a sibling's refresh token.
                if (!string.IsNullOrWhiteSpace(request.OrganizationId)
                    && !string.Equals(request.OrganizationId, refreshToken.ReplacementOrganizationId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Organization does not match the original refresh.");
                }

                RefreshTokenReplacementPayload cachedResponse;
                try
                {
                    var responseJson = _cryptoService.UnprotectRefreshTokenResponse(refreshToken.ReplacementTokenResponse!);
                    cachedResponse = JsonSerializer.Deserialize<RefreshTokenReplacementPayload>(responseJson)
                        ?? throw new InvalidOperationException("The cached refresh token response is invalid.");

                    if (string.IsNullOrWhiteSpace(cachedResponse.AccessToken)
                        || string.IsNullOrWhiteSpace(cachedResponse.RefreshToken)
                        || !string.Equals(
                            _cryptoService.HashToken(cachedResponse.RefreshToken),
                            replacement.TokenHash,
                            StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("The cached refresh token response does not match its replacement token.");
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or JsonException)
                {
                    await RevokeRefreshTokenFamilyAsync(
                        session.Id,
                        refreshToken.FamilyId,
                        "refresh_token_response_invalid",
                        cancellationToken);
                    throw new InvalidOperationException("Refresh token has already been used.");
                }

                return new SqlOSTokenResponse(
                    cachedResponse.AccessToken,
                    cachedResponse.RefreshToken,
                    session.Id,
                    session.ClientApplication!.ClientId,
                    cachedOrganizationId,
                    refreshToken.ReplacementAccessTokenExpiresAt!.Value,
                    replacement.ExpiresAt,
                    cachedResponse.IdToken);
            }
        }

        await RevokeRefreshTokenFamilyAsync(session.Id, refreshToken.FamilyId, "refresh_token_reuse", cancellationToken);
        throw new InvalidOperationException("Refresh token has already been used.");
    }

    public async Task LogoutAsync(string? refreshToken, string? sessionId, CancellationToken cancellationToken = default)
    {
        SqlOSSession? session = null;
        if (!string.IsNullOrWhiteSpace(refreshToken))
        {
            var hashed = _cryptoService.HashToken(refreshToken);
            var token = await _context.Set<SqlOSRefreshToken>()
                .Include(x => x.Session)
                .FirstOrDefaultAsync(x => x.TokenHash == hashed, cancellationToken);
            session = token?.Session;
        }
        else if (!string.IsNullOrWhiteSpace(sessionId))
        {
            session = await _context.Set<SqlOSSession>().FirstOrDefaultAsync(x => x.Id == sessionId, cancellationToken);
        }

        if (session == null)
        {
            return;
        }

        await RevokeSessionAsync(session, cancellationToken);
    }

    internal async Task<bool> LogoutByRefreshTokenAsync(
        string? refreshToken,
        CancellationToken cancellationToken = default)
    {
        var session = await FindActiveSessionByRefreshTokenAsync(refreshToken, cancellationToken);
        if (session == null)
        {
            return false;
        }

        await RevokeSessionAsync(session, cancellationToken);
        return true;
    }

    private async Task RevokeSessionAsync(SqlOSSession session, CancellationToken cancellationToken)
    {
        session.RevokedAt = DateTime.UtcNow;
        session.RevocationReason = "logout";
        var refreshTokens = await _context.Set<SqlOSRefreshToken>().Where(x => x.SessionId == session.Id && x.RevokedAt == null).ToListAsync(cancellationToken);
        foreach (var token in refreshTokens)
        {
            token.RevokedAt = DateTime.UtcNow;
            token.ReplacementTokenResponse = null;
            token.ReplacementOrganizationId = null;
            token.ReplacementAccessTokenExpiresAt = null;
        }

        await _context.SaveChangesAsync(cancellationToken);
        await _adminService.RecordAuditAsync("user.logout", "session", session.Id, userId: session.UserId, sessionId: session.Id, cancellationToken: cancellationToken);
    }

    public async Task LogoutAllAsync(string userId, CancellationToken cancellationToken = default)
    {
        await SqlOSAuthLifecyclePolicy.RevokeAsync(
            _context,
            userId,
            organizationId: null,
            "logout_all",
            DateTime.UtcNow,
            cancellationToken: cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);
        await _adminService.RecordAuditAsync("user.logout-all", "user", userId, userId: userId, cancellationToken: cancellationToken);
    }

    internal async Task<bool> LogoutAllByRefreshTokenAsync(
        string? refreshToken,
        CancellationToken cancellationToken = default)
    {
        var session = await FindActiveSessionByRefreshTokenAsync(refreshToken, cancellationToken);
        if (session == null)
        {
            return false;
        }

        await LogoutAllAsync(session.UserId, cancellationToken);
        return true;
    }

    internal async Task<SqlOSSession?> FindActiveSessionByRefreshTokenAsync(
        string? refreshToken,
        CancellationToken cancellationToken,
        bool includeClientApplication = false)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            return null;
        }

        var now = DateTime.UtcNow;
        var hashed = _cryptoService.HashToken(refreshToken);
        IQueryable<SqlOSRefreshToken> query = _context.Set<SqlOSRefreshToken>()
            .Include(x => x.Session);
        if (includeClientApplication)
        {
            query = query.Include(x => x.Session!.ClientApplication);
        }

        var token = await query
            .FirstOrDefaultAsync(x => x.TokenHash == hashed
                && x.RevokedAt == null
                && x.ConsumedAt == null
                && x.ExpiresAt >= now,
                cancellationToken);
        var session = token?.Session;
        return session != null
            && session.RevokedAt == null
            && session.IdleExpiresAt >= now
            && session.AbsoluteExpiresAt >= now
                ? session
                : null;
    }

    public async Task<string> CreatePasswordResetTokenAsync(SqlOSForgotPasswordRequest request, CancellationToken cancellationToken = default)
    {
        var email = await _context.Set<SqlOSUserEmail>()
            .Include(x => x.User)
            .FindByEmailAsync(request.Email, cancellationToken)
            ?? throw new InvalidOperationException("Unknown email address.");

        var credentialSettings = await _settingsService.GetResolvedCredentialSettingsAsync(cancellationToken);
        if (!await IsPasswordResetEligibleAsync(email, credentialSettings, cancellationToken))
        {
            throw new InvalidOperationException("Password reset is unavailable for this account.");
        }

        var client = await TryResolveClientApplicationAsync(request.ClientId, cancellationToken);
        var (token, _) = await CreatePasswordResetTokenForEmailAsync(email, client?.Id, cancellationToken);
        return token;
    }

    public async Task<SqlOSPasswordResetRequestResult> RequestPasswordResetEmailAsync(
        SqlOSForgotPasswordRequest request,
        HttpContext? httpContext = null,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var trimmedEmail = NormalizeEmailInput(request.Email);
        var normalizedEmail = SqlOSAdminService.NormalizeEmail(trimmedEmail);
        var maskedEmail = MaskEmail(trimmedEmail);
        var ipAddress = GetIp(httpContext);
        var client = await TryResolveClientApplicationAsync(request.ClientId, cancellationToken);
        var clientKey = NormalizeClientKey(request.ClientId);

        var email = await _context.Set<SqlOSUserEmail>()
            .Include(x => x.User)
            .FindByEmailAsync(trimmedEmail, cancellationToken);

        var rateLimit = await _deliveryAdmission.ReservePasswordResetAsync(
            normalizedEmail,
            email?.UserId,
            ipAddress,
            clientKey,
            _passwordResetOptions,
            now,
            cancellationToken);

        if (!rateLimit.Admitted)
        {
            var retryAfter = rateLimit.RetryAfter?.UtcDateTime;
            await RecordPasswordResetAuditAsync(
                "password_reset.rate_limit_rejected",
                "system",
                null,
                email?.UserId,
                maskedEmail,
                ipAddress,
                new
                {
                    scope = rateLimit.RejectedScope,
                    retryAfter,
                    clientKey
                },
                cancellationToken);
            return BuildPasswordResetRequestResult(trimmedEmail, maskedEmail, now, retryAfter);
        }

        await RecordPasswordResetRequestMarkerAsync(
            normalizedEmail,
            email?.UserId,
            client?.Id,
            ipAddress,
            clientKey,
            "public",
            cancellationToken);

        var credentialSettings = await _settingsService.GetResolvedCredentialSettingsAsync(cancellationToken);
        var eligible = await IsPasswordResetEligibleAsync(email, credentialSettings, cancellationToken);

        await RecordPasswordResetAuditAsync(
            "password_reset.requested",
            "system",
            null,
            email?.UserId,
            maskedEmail,
            ipAddress,
            new { eligible, clientKey },
            cancellationToken);

        if (!eligible || email == null)
        {
            return BuildPasswordResetRequestResult(trimmedEmail, maskedEmail, now);
        }

        try
        {
            await SendPasswordResetEmailToEligibleUserAsync(
                email,
                trustedResetUrlTemplate: null,
                client?.Id,
                client?.IsFirstParty == true ? client.ClientId : null,
                httpContext,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return BuildPasswordResetRequestResult(trimmedEmail, maskedEmail, now);
        }

        return BuildPasswordResetRequestResult(trimmedEmail, maskedEmail, now);
    }

    public async Task<SqlOSPasswordResetEmailResult> SendPasswordResetEmailAsync(
        SqlOSSendPasswordResetEmailRequest request,
        HttpContext? httpContext = null,
        CancellationToken cancellationToken = default)
    {
        var email = await _context.Set<SqlOSUserEmail>()
            .Include(x => x.User)
            .FindByEmailAsync(request.Email, cancellationToken)
            ?? throw new InvalidOperationException("Unknown email address.");

        var credentialSettings = await _settingsService.GetResolvedCredentialSettingsAsync(cancellationToken);
        if (!await IsPasswordResetEligibleAsync(email, credentialSettings, cancellationToken))
        {
            throw new InvalidOperationException("Password reset is unavailable for this account.");
        }

        var client = await TryResolveClientApplicationAsync(request.ClientId, cancellationToken);
        return await SendPasswordResetEmailToEligibleUserAsync(
            email,
            request.ResetUrlTemplate,
            client?.Id,
            client?.IsFirstParty == true ? client.ClientId : null,
            httpContext,
            cancellationToken);
    }

    public async Task<SqlOSPasswordResetEmailResult> SendPasswordResetEmailForUserAsync(
        string userId,
        SqlOSSendUserPasswordResetEmailRequest request,
        HttpContext? httpContext = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedUserId = userId?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalizedUserId))
        {
            throw new InvalidOperationException("User id is required.");
        }

        var user = await _context.Set<SqlOSUser>()
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == normalizedUserId, cancellationToken)
            ?? throw new InvalidOperationException("User not found.");

        var email = await _context.Set<SqlOSUserEmail>()
            .Include(x => x.User)
            .FirstOrDefaultAsync(x => x.UserId == user.Id && x.Email == user.DefaultEmail, cancellationToken)
            ?? await _context.Set<SqlOSUserEmail>()
                .Include(x => x.User)
                .OrderByDescending(x => x.IsVerified)
                .ThenBy(x => x.CreatedAt)
                .FirstOrDefaultAsync(x => x.UserId == user.Id, cancellationToken)
            ?? throw new InvalidOperationException("User does not have an email address.");

        var credentialSettings = await _settingsService.GetResolvedCredentialSettingsAsync(cancellationToken);
        if (!await IsPasswordResetEligibleAsync(email, credentialSettings, cancellationToken))
        {
            throw new InvalidOperationException("Password reset is unavailable for this account.");
        }

        var result = await SendPasswordResetEmailToEligibleUserAsync(
            email,
            request.ResetUrlTemplate,
            clientApplicationId: null,
            clientId: null,
            httpContext,
            cancellationToken);
        await RecordPasswordResetAuditAsync(
            "password_reset.admin_email_sent",
            "admin",
            null,
            email.UserId,
            result.MaskedEmail,
            GetIp(httpContext),
            new { result.DeliveryId, result.DeliveryStatus },
            cancellationToken);
        return result;
    }

    private async Task<SqlOSPasswordResetEmailResult> SendPasswordResetEmailToEligibleUserAsync(
        SqlOSUserEmail email,
        string? trustedResetUrlTemplate,
        string? clientApplicationId,
        string? clientId,
        HttpContext? httpContext,
        CancellationToken cancellationToken)
    {
        var maskedEmail = MaskEmail(email.Email);
        string? token = null;

        try
        {
            var tokenResult = await CreatePasswordResetTokenForEmailAsync(email, clientApplicationId, cancellationToken);
            token = tokenResult.Token;
            var expiresAt = tokenResult.ExpiresAt;
            var context = await BuildPasswordResetMessageContextAsync(
                email.Email,
                maskedEmail,
                token,
                expiresAt,
                trustedResetUrlTemplate,
                clientId,
                cancellationToken);

            if (_passwordResetOptions.BuildMessage != null)
            {
                var authEmailSender = _authEmailSender
                    ?? throw new InvalidOperationException("Auth email sender is not registered.");
                if (!authEmailSender.IsConfigured)
                {
                    throw new InvalidOperationException("Auth email delivery is not configured.");
                }

                var message = BuildLegacyPasswordResetMessage(context);
                await authEmailSender.SendAsync(message, cancellationToken);
                var deliveryId = _cryptoService.GenerateId("edl");
                await RecordPasswordResetAuditAsync(
                    "password_reset.email_sent",
                    "user",
                    email.UserId,
                    email.UserId,
                    context.MaskedEmail,
                    GetIp(httpContext),
                    new { deliveryId, customMessage = true },
                    cancellationToken);
                return new SqlOSPasswordResetEmailResult(
                    email.Email,
                    context.MaskedEmail,
                    expiresAt,
                    deliveryId,
                    SqlOSEmailDeliveryStatuses.Queued,
                    ProviderMessageId: null,
                    SanitizedError: null,
                    $"Password reset email queued for {context.MaskedEmail}.");
            }

            var transactionalEmailService = _transactionalEmailService
                ?? throw new InvalidOperationException("Transactional email service is not registered.");
            var result = await transactionalEmailService.SendAsync(
                new SqlOSSendEmailRequest(
                    SqlOSBuiltInEmailTemplates.AuthPasswordResetKey,
                    email.Email,
                    BuildPasswordResetTemplateVariables(context),
                    IdempotencyKey: $"auth-password-reset:{email.UserId}:{_cryptoService.HashToken(token)[..32]}"),
                cancellationToken);

            if (string.Equals(result.Status, SqlOSEmailDeliveryStatuses.Failed, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(result.SanitizedError ?? "Password reset email delivery failed.");
            }

            await RecordPasswordResetAuditAsync(
                "password_reset.email_sent",
                "user",
                email.UserId,
                email.UserId,
                context.MaskedEmail,
                GetIp(httpContext),
                new { result.DeliveryId, DeliveryStatus = result.Status, result.ProviderMessageId },
                cancellationToken);

            return new SqlOSPasswordResetEmailResult(
                email.Email,
                context.MaskedEmail,
                expiresAt,
                result.DeliveryId,
                result.Status,
                result.ProviderMessageId,
                result.SanitizedError,
                $"Password reset email queued for {context.MaskedEmail}.");
        }
        catch (Exception ex)
        {
            if (token != null)
            {
                // Once the reset token has been persisted, cleanup must not inherit request
                // cancellation. A disconnected caller must not be able to strand a live token
                // between link generation and delivery.
                await InvalidateActivePasswordResetTokensAsync(email.UserId, CancellationToken.None);
            }
            await RecordPasswordResetAuditAsync(
                "password_reset.email_send_failed",
                "system",
                null,
                email.UserId,
                maskedEmail,
                GetIp(httpContext),
                new { error = ex.Message },
                CancellationToken.None);
            throw;
        }
    }

    public async Task ResetPasswordAsync(SqlOSResetPasswordRequest request, CancellationToken cancellationToken = default)
    {
        var credentialSettings = await _settingsService.GetResolvedCredentialSettingsAsync(cancellationToken);
        if (!credentialSettings.PasswordEnabled)
        {
            throw new InvalidOperationException("Local password authentication is disabled.");
        }

        var token = await _cryptoService.ConsumeTemporaryTokenAsync(PasswordResetPurpose, request.Token, cancellationToken);
        if (token == null)
        {
            await RecordPasswordResetAuditAsync(
                "password_reset.invalid_or_expired",
                "system",
                null,
                null,
                null,
                null,
                new { reason = "missing_or_consumed" },
                cancellationToken);
            throw new InvalidOperationException("Password reset token is invalid or expired.");
        }

        var user = await _context.Set<SqlOSUser>()
            .FirstOrDefaultAsync(x => x.Id == token.UserId, cancellationToken);
        if (user == null || !user.IsActive)
        {
            await RecordPasswordResetAuditAsync(
                "password_reset.invalid_or_expired",
                "system",
                null,
                token.UserId,
                null,
                null,
                new { reason = user == null ? "missing_user" : "inactive_user" },
                cancellationToken);
            throw new InvalidOperationException("Password reset token is invalid or expired.");
        }

        var credential = await _context.Set<SqlOSCredential>()
            .FirstOrDefaultAsync(x => x.UserId == token.UserId && x.Type == "password" && x.RevokedAt == null, cancellationToken);

        if (credential == null)
        {
            await RecordPasswordResetAuditAsync(
                "password_reset.invalid_or_expired",
                "system",
                null,
                token.UserId,
                null,
                null,
                new { reason = "missing_password_credential" },
                cancellationToken);
            throw new InvalidOperationException("Password reset token is invalid or expired.");
        }

        var now = DateTime.UtcNow;
        var claim = SqlOSEmailClaimOutcome.NotClaimed;
        var payload = _cryptoService.DeserializePayload<PasswordResetPayload>(token);
        var resetEmail = payload == null
            ? null
            : await _context.Set<SqlOSUserEmail>()
                .FirstOrDefaultAsync(x => x.Id == payload.EmailId && x.UserId == user.Id, cancellationToken);
        if (resetEmail != null && SqlOSEmailAddress.MatchesStoredEmail(resetEmail, payload!.NormalizedEmail))
        {
            // The reset link went to this address, so completing it proves the mailbox. An
            // unverified address is claimed: everything attached before the owner proved it is
            // evicted except the password being reset now.
            claim = await SqlOSEmailOwnershipClaim.ClaimAsync(
                _context,
                resetEmail,
                "password_reset",
                new SqlOSEmailClaimPresentation { PasswordCredentialId = credential.Id },
                now,
                cancellationToken,
                sessionRevocationReason: "password_reset");
        }

        credential.SecretHash = _cryptoService.HashPassword(request.NewPassword);
        credential.LastUsedAt = null;
        if (!claim.Claimed)
        {
            await SqlOSAuthLifecyclePolicy.RevokeAsync(
                _context,
                user.Id,
                organizationId: null,
                "password_reset",
                now,
                cancellationToken: cancellationToken);
        }

        await _context.SaveChangesAsync(cancellationToken);
        await RecordPasswordResetAuditAsync(
            "password_reset.completed",
            "user",
            token.UserId,
            token.UserId,
            null,
            null,
            null,
            cancellationToken);
    }

    private async Task<(string Token, DateTime ExpiresAt)> CreatePasswordResetTokenForEmailAsync(
        SqlOSUserEmail email,
        string? clientApplicationId,
        CancellationToken cancellationToken)
    {
        await InvalidateActivePasswordResetTokensAsync(email.UserId, cancellationToken);

        var expiresAt = DateTime.UtcNow.Add(_passwordResetOptions.TokenLifetime);
        var token = await _cryptoService.CreateTemporaryTokenAsync(
            PasswordResetPurpose,
            email.UserId,
            clientApplicationId,
            null,
            new PasswordResetPayload(email.Id, email.NormalizedEmail),
            _passwordResetOptions.TokenLifetime,
            cancellationToken);

        return (token, expiresAt);
    }

    public async Task<string> CreateEmailVerificationTokenAsync(SqlOSCreateVerificationTokenRequest request, CancellationToken cancellationToken = default)
    {
        var email = await _context.Set<SqlOSUserEmail>().FindByEmailAsync(request.Email, cancellationToken)
            ?? throw new InvalidOperationException("Unknown email address.");

        var token = await _cryptoService.CreateTemporaryTokenAsync(
            EmailVerificationPurpose,
            email.UserId,
            null,
            null,
            new EmailVerificationPayload(email.Id),
            EmailVerificationLifetime,
            cancellationToken);

        await _adminService.RecordAuditAsync("user.email-verification-token-created", "system", null, userId: email.UserId, cancellationToken: cancellationToken);
        return token;
    }

    public async Task<SqlOSEmailVerificationRequestResult> RequestEmailVerificationAsync(
        SqlOSCreateVerificationTokenRequest request,
        HttpContext? httpContext = null,
        CancellationToken cancellationToken = default)
    {
        var trimmedEmail = NormalizeEmailInput(request.Email);
        var maskedEmail = MaskEmail(trimmedEmail);
        var now = DateTime.UtcNow;
        var email = await _context.Set<SqlOSUserEmail>()
            .FindByEmailAsync(trimmedEmail, cancellationToken);

        await _adminService.RecordAuditAsync(
            "user.email-verification-requested",
            "system",
            null,
            userId: email?.UserId,
            ipAddress: GetIp(httpContext),
            data: new { maskedEmail, eligible = email is { IsVerified: false } },
            cancellationToken: cancellationToken);

        if (email == null || email.IsVerified)
        {
            return new SqlOSEmailVerificationRequestResult(EmailVerificationGenericMessage);
        }

        var recentTokens = await _context.Set<SqlOSTemporaryToken>()
            .Where(x => x.Purpose == EmailVerificationPurpose
                && x.UserId == email.UserId
                && x.ConsumedAt == null
                && x.ExpiresAt >= now
                && x.CreatedAt >= now.Subtract(EmailVerificationResendCooldown))
            .ToListAsync(cancellationToken);
        if (recentTokens.Any(token =>
                _cryptoService.DeserializePayload<EmailVerificationPayload>(token)?.EmailId == email.Id))
        {
            return new SqlOSEmailVerificationRequestResult(EmailVerificationGenericMessage);
        }

        string? rawToken = null;
        try
        {
            rawToken = await CreateEmailVerificationTokenAsync(request, cancellationToken);
            var branding = await _settingsService.GetResolvedAuthEmailBrandingAsync(cancellationToken);
            var applicationName = string.IsNullOrWhiteSpace(branding.ApplicationName)
                ? string.IsNullOrWhiteSpace(_options.EmailOtp.ApplicationName)
                    ? "SqlOS"
                    : _options.EmailOtp.ApplicationName.Trim()
                : branding.ApplicationName;
            var verificationUrl = $"{GetTrustedPublicOrigin()}{_options.BasePath.TrimEnd('/')}/email/verify?token={Uri.EscapeDataString(rawToken)}";
            var result = await (_transactionalEmailService
                    ?? throw new InvalidOperationException("Transactional email service is not registered."))
                .SendAsync(
                    new SqlOSSendEmailRequest(
                        SqlOSBuiltInEmailTemplates.AuthEmailVerificationKey,
                        email.Email,
                        new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["applicationName"] = applicationName,
                            ["logoBase64"] = branding.LogoBase64 ?? string.Empty,
                            ["logoImageDisplay"] = string.IsNullOrWhiteSpace(branding.LogoBase64) ? "none" : "block",
                            ["logoTextDisplay"] = string.IsNullOrWhiteSpace(branding.LogoBase64) ? "block" : "none",
                            ["maskedEmail"] = MaskEmail(email.Email),
                            ["verificationUrl"] = verificationUrl,
                            ["expiresInHours"] = (int)EmailVerificationLifetime.TotalHours,
                            ["primaryColor"] = branding.PrimaryColor,
                            ["accentColor"] = branding.AccentColor,
                            ["backgroundColor"] = branding.BackgroundColor
                        },
                        IdempotencyKey: $"auth-email-verification:{email.Id}:{_cryptoService.HashToken(rawToken)[..32]}"),
                    cancellationToken);

            if (string.Equals(result.Status, SqlOSEmailDeliveryStatuses.Failed, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(result.SanitizedError ?? "Email verification delivery failed.");
            }

            await _adminService.RecordAuditAsync(
                "user.email-verification-sent",
                "system",
                null,
                userId: email.UserId,
                ipAddress: GetIp(httpContext),
                data: new { maskedEmail, result.DeliveryId, DeliveryStatus = result.Status, result.ProviderMessageId },
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (rawToken != null)
            {
                var token = await _cryptoService.FindTemporaryTokenAsync(
                    EmailVerificationPurpose,
                    rawToken,
                    CancellationToken.None);
                if (token != null)
                {
                    token.ConsumedAt = DateTime.UtcNow;
                    await _context.SaveChangesAsync(CancellationToken.None);
                }
            }

            await _adminService.RecordAuditAsync(
                "user.email-verification-send-failed",
                "system",
                null,
                userId: email.UserId,
                ipAddress: GetIp(httpContext),
                data: new { maskedEmail, error = ex.Message },
                cancellationToken: CancellationToken.None);
        }

        return new SqlOSEmailVerificationRequestResult(EmailVerificationGenericMessage);
    }

    public async Task VerifyEmailAsync(SqlOSVerifyEmailRequest request, CancellationToken cancellationToken = default)
    {
        var token = await _cryptoService.ConsumeTemporaryTokenAsync(EmailVerificationPurpose, request.Token, cancellationToken)
            ?? throw new InvalidOperationException("Email verification token is invalid or expired.");
        var payload = _cryptoService.DeserializePayload<EmailVerificationPayload>(token)
            ?? throw new InvalidOperationException("Email verification token payload is invalid.");

        var email = await _context.Set<SqlOSUserEmail>().FirstAsync(x => x.Id == payload.EmailId, cancellationToken);
        email.IsVerified = true;
        email.VerifiedAt = DateTime.UtcNow;
        var user = await _context.Set<SqlOSUser>().FirstAsync(x => x.Id == email.UserId, cancellationToken);
        user.DefaultEmail = email.Email;
        user.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);
        await _adminService.RecordAuditAsync("user.email-verified", "user", email.UserId, userId: email.UserId, cancellationToken: cancellationToken);
    }

    public Task<SqlOSValidatedToken?> ValidateAccessTokenAsync(
        string rawToken,
        string expectedAudience,
        CancellationToken cancellationToken = default)
        => _cryptoService.ValidateAccessTokenAsync(rawToken, expectedAudience, cancellationToken);

    [Obsolete("This method does not validate the JWT aud claim and must only be used for token introspection or diagnostics. Resource servers must call ValidateAccessTokenAsync(rawToken, expectedAudience, cancellationToken).", false)]
    public Task<SqlOSValidatedToken?> ValidateAccessTokenWithoutAudienceForIntrospectionOnlyAsync(
        string rawToken,
        CancellationToken cancellationToken = default)
        => _cryptoService.ValidateAccessTokenWithoutAudienceForIntrospectionOnlyAsync(rawToken, cancellationToken);

    public async Task<SqlOSMfaStatusResult> GetMfaStatusAsync(
        string userId,
        string? organizationId = null,
        CancellationToken cancellationToken = default)
        => await RequireTotpMfaService().GetStatusAsync(userId, organizationId, cancellationToken);

    public async Task<IReadOnlyList<SqlOSMfaAuthenticatorDto>> ListMfaAuthenticatorsAsync(
        string userId,
        CancellationToken cancellationToken = default)
        => await RequireTotpMfaService().ListAuthenticatorsAsync(userId, cancellationToken);

    public async Task<SqlOSTotpEnrollmentStartResult> StartTotpEnrollmentAsync(
        string userId,
        SqlOSTotpEnrollmentStartRequest request,
        string? organizationId = null,
        CancellationToken cancellationToken = default)
        => await RequireTotpMfaService().StartEnrollmentAsync(
            userId,
            organizationId,
            request.DisplayName,
            cancellationToken: cancellationToken);

    public async Task<SqlOSTotpEnrollmentStartResult> StartTotpEnrollmentForChallengeAsync(
        string mfaToken,
        SqlOSTotpEnrollmentStartRequest request,
        CancellationToken cancellationToken = default)
        => await StartTotpEnrollmentForChallengeAsync(mfaToken, request, httpContext: null, cancellationToken);

    internal async Task<SqlOSTotpEnrollmentStartResult> StartTotpEnrollmentForChallengeAsync(
        string mfaToken,
        SqlOSTotpEnrollmentStartRequest request,
        HttpContext? httpContext,
        CancellationToken cancellationToken)
        => await StartTotpEnrollmentForChallengeCoreAsync(
            mfaToken,
            request,
            expectedFlow: "client",
            expectedAuthorizationRequestId: null,
            httpContext,
            cancellationToken);

    internal async Task<SqlOSTotpEnrollmentStartResult> StartTotpEnrollmentForAuthorizationChallengeAsync(
        string mfaToken,
        string authorizationRequestId,
        SqlOSTotpEnrollmentStartRequest request,
        CancellationToken cancellationToken = default)
        => await StartTotpEnrollmentForChallengeCoreAsync(
            mfaToken,
            request,
            expectedFlow: "authorization",
            expectedAuthorizationRequestId: authorizationRequestId,
            httpContext: null,
            cancellationToken);

    private async Task<SqlOSTotpEnrollmentStartResult> StartTotpEnrollmentForChallengeCoreAsync(
        string mfaToken,
        SqlOSTotpEnrollmentStartRequest request,
        string expectedFlow,
        string? expectedAuthorizationRequestId,
        HttpContext? httpContext,
        CancellationToken cancellationToken)
    {
        var token = await RequireTotpMfaService().GetPendingMfaTokenAsync(mfaToken, cancellationToken);
        await EnsureClientFlowChallengeMayCompleteAsync(token, httpContext, cancellationToken);
        try
        {
            var payload = await ValidateEnrollmentChallengeAsync(
                token,
                expectedFlow,
                expectedAuthorizationRequestId,
                cancellationToken);
            return await RequireTotpMfaService().StartChallengeEnrollmentAsync(
                token,
                payload,
                request.DisplayName,
                cancellationToken);
        }
        catch (InvalidOperationException)
        {
            await RecordRejectedChallengeEnrollmentAsync(token, "start", cancellationToken);
            throw new InvalidOperationException("MFA enrollment is not authorized for this challenge.");
        }
    }

    public async Task<SqlOSTotpEnrollmentVerifyResult> VerifyTotpEnrollmentAsync(
        SqlOSTotpEnrollmentVerifyRequest request,
        HttpContext? httpContext = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.MfaToken))
        {
            return await RequireTotpMfaService().VerifyEnrollmentAsync(request, cancellationToken);
        }

        // Outside the enrollment transaction, so a refused client's audit event is not rolled back.
        await EnsureClientFlowChallengeMayCompleteAsync(
            await _cryptoService.FindTemporaryTokenAsync(MfaChallengePurpose, request.MfaToken, cancellationToken),
            httpContext,
            cancellationToken);

        IDbContextTransaction? transaction = null;
        try
        {
            if (SupportsDatabaseTransactions() && _context.Database.CurrentTransaction == null)
            {
                transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            }

            var verification = await VerifyTotpChallengeEnrollmentCoreAsync(
                request,
                expectedFlow: "client",
                expectedAuthorizationRequestId: null,
                cancellationToken);
            var challengeResult = await CompleteConsumedMfaChallengeAsync(
                verification.ChallengeToken,
                SqlOSMfaFactorTypes.Totp,
                httpContext,
                cancellationToken);
            if (transaction != null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return verification.Enrollment with
            {
                Tokens = challengeResult.Tokens,
                RedirectUrl = challengeResult.RedirectUrl
            };
        }
        catch
        {
            if (transaction != null)
            {
                await transaction.RollbackAsync(cancellationToken);
            }

            throw;
        }
        finally
        {
            if (transaction != null)
            {
                await transaction.DisposeAsync();
            }
        }
    }

    internal async Task<SqlOSTotpChallengeEnrollmentVerification> VerifyTotpEnrollmentForAuthorizationChallengeAsync(
        SqlOSTotpEnrollmentVerifyRequest request,
        string authorizationRequestId,
        CancellationToken cancellationToken = default)
        => await VerifyTotpChallengeEnrollmentCoreAsync(
            request,
            expectedFlow: "authorization",
            expectedAuthorizationRequestId: authorizationRequestId,
            cancellationToken);

    private async Task<SqlOSTotpChallengeEnrollmentVerification> VerifyTotpChallengeEnrollmentCoreAsync(
        SqlOSTotpEnrollmentVerifyRequest request,
        string expectedFlow,
        string? expectedAuthorizationRequestId,
        CancellationToken cancellationToken)
        => await RequireTotpMfaService().VerifyChallengeEnrollmentAsync(
            request,
            expectedFlow,
            expectedAuthorizationRequestId,
            cancellationToken);

    private async Task<SqlOSMfaChallengePayload> ValidateEnrollmentChallengeAsync(
        SqlOSTemporaryToken token,
        string expectedFlow,
        string? expectedAuthorizationRequestId,
        CancellationToken cancellationToken)
    {
        if (token.UserId == null || token.ClientApplicationId == null)
        {
            throw new InvalidOperationException("MFA challenge payload is invalid.");
        }

        var payload = _cryptoService.DeserializePayload<SqlOSMfaChallengePayload>(token)
            ?? throw new InvalidOperationException("MFA challenge payload is invalid.");
        if (!payload.EnrollmentRequired
            || payload.PermittedEnrollmentFactors?.Contains(SqlOSMfaFactorTypes.Totp, StringComparer.OrdinalIgnoreCase) != true
            || !string.Equals(payload.Flow, expectedFlow, StringComparison.Ordinal)
            || (expectedAuthorizationRequestId != null
                && !string.Equals(payload.AuthorizationRequestId, expectedAuthorizationRequestId, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("MFA enrollment is not authorized for this challenge.");
        }

        var client = await _context.Set<SqlOSClientApplication>()
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == token.ClientApplicationId, cancellationToken);
        if (client == null || !string.Equals(client.ClientId, payload.ClientId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("MFA challenge client binding is invalid.");
        }

        if (string.Equals(expectedFlow, "authorization", StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(payload.AuthorizationRequestId))
            {
                throw new InvalidOperationException("MFA challenge authorization binding is invalid.");
            }

            var request = await _context.Set<SqlOSAuthorizationRequest>()
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == payload.AuthorizationRequestId, cancellationToken);
            if (request == null || !string.Equals(request.ClientApplicationId, token.ClientApplicationId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("MFA challenge authorization binding is invalid.");
            }
        }

        return payload;
    }

    private async Task RecordRejectedChallengeEnrollmentAsync(
        SqlOSTemporaryToken token,
        string stage,
        CancellationToken cancellationToken)
    {
        try
        {
            await _adminService.RecordAuditAsync(
                "user.mfa.enrollment.challenge_rejected",
                "user",
                token.UserId,
                userId: token.UserId,
                organizationId: token.OrganizationId,
                data: new
                {
                    stage,
                    challenge_id = token.Id,
                    client_application_id = token.ClientApplicationId
                },
                cancellationToken: cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Rejection must remain fail-closed even if audit persistence is unavailable.
        }
    }

    public async Task<SqlOSMfaChallengeVerifyResult> VerifyMfaChallengeAsync(
        SqlOSMfaChallengeVerifyRequest request,
        HttpContext? httpContext = null,
        CancellationToken cancellationToken = default)
    {
        var token = await _cryptoService.FindTemporaryTokenAsync(MfaChallengePurpose, request.MfaToken, cancellationToken)
            ?? throw new InvalidOperationException("MFA challenge is invalid or expired.");
        if (token.UserId == null || token.ClientApplicationId == null)
        {
            throw new InvalidOperationException("MFA challenge payload is invalid.");
        }

        var payload = _cryptoService.DeserializePayload<SqlOSMfaChallengePayload>(token)
            ?? throw new InvalidOperationException("MFA challenge payload is invalid.");
        if (!string.Equals(payload.Flow, "client", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("MFA challenge is not valid for direct authentication.");
        }

        if (payload.EnrollmentRequired)
        {
            throw new InvalidOperationException("MFA enrollment must be completed with its challenge-bound enrollment proof.");
        }

        await EnsureClientFlowChallengeMayCompleteAsync(token, httpContext, cancellationToken);
        var factorMethod = await VerifyMfaChallengeFactorAsync(token, request.Code, httpContext, cancellationToken);
        token.ConsumedAt = DateTime.UtcNow;
        return await CompleteConsumedMfaChallengeAsync(token, factorMethod, httpContext, cancellationToken);
    }

    internal async Task<string> VerifyMfaChallengeFactorAsync(
        SqlOSTemporaryToken token,
        string code,
        HttpContext? httpContext,
        CancellationToken cancellationToken)
    {
        if (token.UserId == null)
        {
            throw new InvalidOperationException("MFA challenge payload is invalid.");
        }

        var payload = _cryptoService.DeserializePayload<SqlOSMfaChallengePayload>(token)
            ?? throw new InvalidOperationException("MFA challenge payload is invalid.");
        var reservationId = await _mfaAttemptAdmissionService.ReserveAsync(
            token,
            httpContext,
            payload.AuthorizationRequestId,
            cancellationToken);
        try
        {
            var factorMethod = await RequireTotpMfaService().VerifySecondFactorCodeAsync(token.UserId, code, cancellationToken);
            await _mfaAttemptAdmissionService.RecordSuccessAsync(reservationId, CancellationToken.None);
            return factorMethod;
        }
        catch (InvalidOperationException)
        {
            await _mfaAttemptAdmissionService.RecordFailureAsync(reservationId, CancellationToken.None);
            var attemptCount = await RecordMfaChallengeFailureAsync(token, cancellationToken);
            await TryRecordMfaChallengeAuditAsync(
                MfaChallengeFailedAuditEvent,
                token,
                httpContext,
                new
                {
                    attemptCount,
                    challengeLocked = attemptCount >= _options.Mfa.Totp.MaxFailedAttemptsPerChallenge
                },
                cancellationToken);
            throw new InvalidOperationException(MfaChallengeFailureMessage);
        }
    }

    internal async Task<string> CreateMfaChallengeAsync(
        SqlOSUser user,
        SqlOSClientApplication client,
        string? organizationId,
        string authenticationMethod,
        string flow,
        bool enrollmentRequired,
        IReadOnlyList<string> permittedEnrollmentFactors,
        string? authorizationRequestId = null,
        string? resource = null,
        CancellationToken cancellationToken = default,
        bool credentialSignIn = false,
        string? signInEmail = null)
    {
        if (await _mfaAttemptAdmissionService.IsUserCapacityExhaustedAsync(user.Id, cancellationToken))
        {
            await TryRecordMfaChallengeAuditAsync(
                "user.mfa.challenge_issue_rejected",
                user.Id,
                organizationId,
                null,
                new { reason = "user_budget_exhausted" },
                cancellationToken);
            throw new InvalidOperationException(MfaChallengeFailureMessage);
        }

        return await _cryptoService.CreateTemporaryTokenAsync(
            MfaChallengePurpose,
            user.Id,
            client.Id,
            organizationId,
            new SqlOSMfaChallengePayload(
                flow,
                client.ClientId,
                authenticationMethod,
                authorizationRequestId,
                resource,
                enrollmentRequired,
                permittedEnrollmentFactors,
                CredentialSignIn: credentialSignIn,
                SignInEmail: signInEmail),
            _options.Mfa.Totp.ChallengeTokenLifetime,
            cancellationToken);
    }

    private async Task<int> RecordMfaChallengeFailureAsync(
        SqlOSTemporaryToken token,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var payload = _cryptoService.DeserializePayload<SqlOSMfaChallengePayload>(token)
                ?? throw new InvalidOperationException("MFA challenge payload is invalid.");
            if (token.ConsumedAt != null)
            {
                return payload.FailedAttempts;
            }

            var attemptCount = payload.FailedAttempts + 1;
            token.PayloadJson = JsonSerializer.Serialize(payload with { FailedAttempts = attemptCount });
            if (attemptCount >= _options.Mfa.Totp.MaxFailedAttemptsPerChallenge)
            {
                token.ConsumedAt = DateTime.UtcNow;
            }

            try
            {
                await _context.SaveChangesAsync(cancellationToken);
                return attemptCount;
            }
            catch (DbUpdateConcurrencyException) when (_context is DbContext dbContext)
            {
                dbContext.ChangeTracker.Clear();
                token = await _context.Set<SqlOSTemporaryToken>()
                    .FirstOrDefaultAsync(x => x.Id == token.Id, cancellationToken)
                    ?? throw new InvalidOperationException(MfaChallengeFailureMessage);
            }
        }
    }

    private Task TryRecordMfaChallengeAuditAsync(
        string eventType,
        SqlOSTemporaryToken token,
        HttpContext? httpContext,
        object data,
        CancellationToken cancellationToken)
        => TryRecordMfaChallengeAuditAsync(
            eventType,
            token.UserId!,
            token.OrganizationId,
            GetIp(httpContext),
            new { challengeId = token.Id, details = data },
            cancellationToken);

    private async Task TryRecordMfaChallengeAuditAsync(
        string eventType,
        string userId,
        string? organizationId,
        string? ipAddress,
        object data,
        CancellationToken cancellationToken)
    {
        try
        {
            await _adminService.RecordAuditAsync(
                eventType,
                "system",
                null,
                userId: userId,
                organizationId: organizationId,
                ipAddress: ipAddress,
                data: data,
                cancellationToken: cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The challenge state is already fail-closed; audit availability must not reopen it.
        }
    }

    internal async Task<SqlOSAuthorizationMfaChallengeState> GetAuthorizationMfaChallengeStateAsync(
        string mfaToken,
        string authorizationRequestId,
        CancellationToken cancellationToken = default)
    {
        var token = await RequireTotpMfaService().GetPendingMfaTokenAsync(mfaToken, cancellationToken);
        if (token.UserId == null)
        {
            throw new InvalidOperationException("MFA challenge is invalid or expired.");
        }

        var payload = _cryptoService.DeserializePayload<SqlOSMfaChallengePayload>(token);
        if (payload == null
            || !string.Equals(payload.Flow, "authorization", StringComparison.Ordinal)
            || !string.Equals(payload.AuthorizationRequestId, authorizationRequestId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("MFA challenge is invalid or expired.");
        }

        var evaluation = await RequireMfaPolicyService().EvaluateAsync(
            token.UserId,
            token.OrganizationId,
            payload.AuthenticationMethod,
            cancellationToken);
        if (!evaluation.RequiresMfa || evaluation.EnrollmentRequired != payload.EnrollmentRequired)
        {
            throw new InvalidOperationException("MFA challenge is invalid or expired.");
        }

        return new SqlOSAuthorizationMfaChallengeState(
            payload.EnrollmentRequired,
            evaluation.AvailableFactors);
    }

    /// <summary>
    /// A client-flow MFA challenge finishes as direct login, so it is first-party only. A third-party
    /// client can hold one only if it was issued before the direct-login gate; refuse it before the
    /// factor is checked or any enrollment state is written. The challenge also remembers the
    /// address the person signed in with, and is refused if that address must now use SSO.
    /// Authorization-flow challenges pass.
    /// </summary>
    private async Task EnsureClientFlowChallengeMayCompleteAsync(
        SqlOSTemporaryToken? token,
        HttpContext? httpContext,
        CancellationToken cancellationToken)
    {
        if (token != null
            && _cryptoService.DeserializePayload<SqlOSMfaChallengePayload>(token) is { Flow: "client" } payload)
        {
            await EnsureArtifactClientIsFirstPartyAsync(token, httpContext, cancellationToken);
            await EnsureSsoNotRequiredAsync(token.ClientApplicationId, payload.SignInEmail, token.UserId, httpContext, cancellationToken);
        }
    }

    /// <summary>
    /// Refuses an email address that home realm discovery routes to SSO. This is the rule the
    /// hosted pages and the headless API apply before they redirect to the identity provider.
    /// </summary>
    private Task EnsureSsoNotRequiredAsync(
        string? clientApplicationId,
        string? email,
        string? userId,
        HttpContext? httpContext,
        CancellationToken cancellationToken)
        => SqlOSDirectLoginPolicy.EnsureSsoNotRequiredAsync(
            _discoveryService,
            _adminService,
            clientApplicationId,
            email,
            httpContext,
            userId,
            cancellationToken);

    /// <summary>
    /// Refuses a third-party client named by an active email-code challenge, or a challenge whose
    /// address must use SSO, before
    /// <see cref="SqlOSEmailOtpService.VerifyAsync"/> spends the code or claims the address.
    /// An inactive challenge is left to verification, which answers with the generic invalid-code
    /// error and writes nothing. The lookup is untracked so verification's attempt counter is not
    /// overwritten by a stale tracked value.
    /// </summary>
    private async Task EnsureEmailOtpVerifyMayCompleteAsync(
        SqlOSEmailOtpVerifyRequest request,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var rawChallengeToken = request.ChallengeToken?.Trim();
        if (string.IsNullOrWhiteSpace(rawChallengeToken))
        {
            return;
        }

        var now = DateTime.UtcNow;
        var binding = await _context.Set<SqlOSEmailOtpChallenge>()
            .AsNoTracking()
            .Where(x => x.ChallengeTokenHash == _cryptoService.HashToken(rawChallengeToken)
                && x.ConsumedAt == null
                && x.InvalidatedAt == null
                && x.ExpiresAt > now
                && x.AttemptCount < x.MaxAttempts)
            .Select(x => new { x.ClientApplicationId, x.UserId, x.Email })
            .FirstOrDefaultAsync(cancellationToken);
        if (binding?.ClientApplicationId == null)
        {
            return;
        }

        var client = await _context.Set<SqlOSClientApplication>()
            .FirstOrDefaultAsync(x => x.Id == binding.ClientApplicationId, cancellationToken);
        if (client == null)
        {
            return;
        }

        await SqlOSDirectLoginPolicy.EnsureFirstPartyAsync(
            _adminService,
            client,
            httpContext,
            binding.UserId,
            cancellationToken);
        await EnsureSsoNotRequiredAsync(client.Id, binding.Email, binding.UserId, httpContext, cancellationToken);
    }

    /// <summary>
    /// Refuses the third-party client bound to a direct-login artifact (a signup token or MFA
    /// challenge issued before the direct-login gate) before the caller writes anything or opens a
    /// transaction, so the refusal's audit event is never rolled back.
    /// </summary>
    private async Task EnsureArtifactClientIsFirstPartyAsync(
        SqlOSTemporaryToken? token,
        HttpContext? httpContext,
        CancellationToken cancellationToken)
    {
        if (token?.ClientApplicationId == null)
        {
            return;
        }

        var client = await _context.Set<SqlOSClientApplication>()
            .FirstOrDefaultAsync(x => x.Id == token.ClientApplicationId, cancellationToken);
        if (client != null)
        {
            await SqlOSDirectLoginPolicy.EnsureFirstPartyAsync(_adminService, client, httpContext, token.UserId, cancellationToken);
        }
    }

    private async Task<SqlOSTemporaryToken?> FindSignupTokenAsync(
        string purpose,
        string? signupToken,
        CancellationToken cancellationToken)
        => string.IsNullOrWhiteSpace(signupToken)
            ? null
            : await _cryptoService.FindTemporaryTokenAsync(purpose, signupToken.Trim(), cancellationToken);

    private async Task<SqlOSMfaChallengeVerifyResult> CompleteConsumedMfaChallengeAsync(
        SqlOSTemporaryToken token,
        string factorMethod,
        HttpContext? httpContext,
        CancellationToken cancellationToken)
    {
        if (token.UserId == null || token.ClientApplicationId == null)
        {
            throw new InvalidOperationException("MFA challenge payload is invalid.");
        }

        var payload = _cryptoService.DeserializePayload<SqlOSMfaChallengePayload>(token)
            ?? throw new InvalidOperationException("MFA challenge payload is invalid.");
        if (!string.Equals(payload.Flow, "client", StringComparison.Ordinal))
        {
            return new SqlOSMfaChallengeVerifyResult(null, null);
        }

        var user = await _context.Set<SqlOSUser>().FirstAsync(x => x.Id == token.UserId, cancellationToken);
        var client = await _context.Set<SqlOSClientApplication>().FirstAsync(x => x.Id == token.ClientApplicationId, cancellationToken);
        // The client flow is direct login: it mints tokens here, outside FinalizeClientLoginAsync.
        await SqlOSDirectLoginPolicy.EnsureFirstPartyAsync(_adminService, client, httpContext, user.Id, cancellationToken);
        var authenticationMethod = SqlOSMfaPolicyService.AddAuthenticationMethod(payload.AuthenticationMethod, factorMethod);
        var tokens = await CreateSessionAndTokensAsync(
            user,
            client,
            token.OrganizationId,
            authenticationMethod,
            httpContext?.Request.Headers.UserAgent.ToString(),
            GetIp(httpContext),
            payload.Resource,
            scope: null,
            nonce: null,
            authenticatedAt: null,
            await _settingsService.GetResolvedSecuritySettingsAsync(cancellationToken),
            cancellationToken);

        await _adminService.RecordAuditAsync(
            "user.login.mfa",
            "user",
            user.Id,
            userId: user.Id,
            organizationId: token.OrganizationId,
            ipAddress: GetIp(httpContext),
            cancellationToken: cancellationToken);

        return new SqlOSMfaChallengeVerifyResult(tokens, null);
    }

    public Task<SqlOSLoginResult> CompleteClientAuthenticationAsync(
        SqlOSUser user,
        SqlOSClientApplication client,
        string? organizationId,
        string authenticationMethod,
        HttpContext httpContext,
        CancellationToken cancellationToken = default)
        => FinalizeClientLoginAsync(user, client, organizationId, authenticationMethod, httpContext, cancellationToken);

    public async Task<SqlOSTokenResponse> CreateSessionTokensForUserAsync(
        SqlOSUser user,
        SqlOSClientApplication client,
        string? organizationId,
        string authenticationMethod,
        string? userAgent,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        var securitySettings = await _settingsService.GetResolvedSecuritySettingsAsync(cancellationToken);
        return await CreateSessionAndTokensAsync(
            user,
            client,
            organizationId,
            authenticationMethod,
            userAgent,
            ipAddress,
            null,
            scope: null,
            nonce: null,
            authenticatedAt: null,
            securitySettings,
            cancellationToken);
    }

    public async Task<SqlOSTokenResponse> CreateSessionTokensForUserAsync(
        SqlOSUser user,
        SqlOSClientApplication client,
        string? organizationId,
        string authenticationMethod,
        string? userAgent,
        string? ipAddress,
        string? resource,
        CancellationToken cancellationToken = default)
        => await CreateSessionTokensForUserAsync(
            user,
            client,
            organizationId,
            authenticationMethod,
            userAgent,
            ipAddress,
            resource,
            scope: null,
            nonce: null,
            authenticatedAt: null,
            cancellationToken);

    /// <summary>
    /// Creates a session and token pair for an OAuth grant, persisting the granted
    /// scope and the moment of actual user authentication on the session. The nonce
    /// is accepted alongside them so OIDC token issuance can bind it once OpenID
    /// Provider mode ships; it is not stored on the session.
    /// </summary>
    public async Task<SqlOSTokenResponse> CreateSessionTokensForUserAsync(
        SqlOSUser user,
        SqlOSClientApplication client,
        string? organizationId,
        string authenticationMethod,
        string? userAgent,
        string? ipAddress,
        string? resource,
        string? scope,
        string? nonce,
        DateTime? authenticatedAt,
        CancellationToken cancellationToken = default)
    {
        var securitySettings = await _settingsService.GetResolvedSecuritySettingsAsync(cancellationToken);
        return await CreateSessionAndTokensAsync(
            user,
            client,
            organizationId,
            authenticationMethod,
            userAgent,
            ipAddress,
            resource,
            scope,
            nonce,
            authenticatedAt,
            securitySettings,
            cancellationToken);
    }

    private async Task<SqlOSTokenResponse> CreateSessionAndTokensAsync(
        SqlOSUser user,
        SqlOSClientApplication client,
        string? organizationId,
        string authenticationMethod,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var securitySettings = await _settingsService.GetResolvedSecuritySettingsAsync(cancellationToken);
        return await CreateSessionAndTokensAsync(
            user,
            client,
            organizationId,
            authenticationMethod,
            httpContext.Request.Headers.UserAgent.ToString(),
            GetIp(httpContext),
            null,
            scope: null,
            nonce: null,
            authenticatedAt: null,
            securitySettings,
            cancellationToken);
    }

    private async Task<SqlOSTokenResponse> CreateSessionAndTokensAsync(
        SqlOSUser user,
        SqlOSClientApplication client,
        string? organizationId,
        string authenticationMethod,
        string? userAgent,
        string? ipAddress,
        string? resource,
        string? scope,
        string? nonce,
        DateTime? authenticatedAt,
        SqlOSResolvedSecuritySettings securitySettings,
        CancellationToken cancellationToken)
    {
        organizationId = string.IsNullOrWhiteSpace(organizationId) ? null : organizationId.Trim();
        var issuanceDecision = await _mfaPolicyService.EvaluateForIssuanceAsync(
            user.Id,
            organizationId,
            authenticationMethod,
            authorizationRequestId: null,
            cancellationToken);
        if (!issuanceDecision.CanIssue)
        {
            throw new InvalidOperationException(SqlOSMfaPolicyService.UnsatisfiedPolicyMessage);
        }

        await RequireActiveLifecycleAsync(
            user.Id,
            organizationId,
            "token_issue",
            sessionId: null,
            cancellationToken);
        var effectiveAudience = ResolveEffectiveAudience(client, resource);
        await _adminService.EnsureApplicationAccessAsync(
            client,
            user.Id,
            organizationId,
            "application.access.token_denied",
            ipAddress,
            cancellationToken);
        var session = new SqlOSSession
        {
            Id = _cryptoService.GenerateId("ses"),
            UserId = user.Id,
            ClientApplicationId = client.Id,
            OrganizationId = organizationId,
            AuthenticationMethod = authenticationMethod,
            Resource = resource,
            EffectiveAudience = effectiveAudience,
            Scope = scope,
            AuthenticatedAt = authenticatedAt,
            CreatedAt = DateTime.UtcNow,
            LastSeenAt = DateTime.UtcNow,
            IdleExpiresAt = DateTime.UtcNow.Add(securitySettings.SessionIdleTimeout),
            AbsoluteExpiresAt = DateTime.UtcNow.Add(securitySettings.SessionAbsoluteLifetime),
            UserAgent = userAgent,
            IpAddress = ipAddress
        };
        _context.Set<SqlOSSession>().Add(session);

        var rawRefreshToken = _cryptoService.GenerateOpaqueToken();
        var refreshToken = new SqlOSRefreshToken
        {
            Id = _cryptoService.GenerateId("rfr"),
            SessionId = session.Id,
            FamilyId = _cryptoService.GenerateId("fam"),
            TokenHash = _cryptoService.HashToken(rawRefreshToken),
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.Add(securitySettings.RefreshTokenLifetime)
        };
        _context.Set<SqlOSRefreshToken>().Add(refreshToken);
        await _context.SaveChangesAsync(cancellationToken);

        var accessToken = await _cryptoService.CreateAccessTokenAsync(user, session, client, organizationId, cancellationToken);
        var idToken = await MintIdTokenIfGrantedAsync(
            user,
            session,
            client,
            organizationId,
            scope,
            accessToken,
            nonce,
            cancellationToken);
        return new SqlOSTokenResponse(
            accessToken,
            rawRefreshToken,
            session.Id,
            client.ClientId,
            organizationId,
            DateTime.UtcNow.Add(_options.AccessTokenLifetime),
            refreshToken.ExpiresAt,
            idToken);
    }

    /// <summary>
    /// Mints an ID token when OpenID Provider mode is enabled and the granted scope
    /// includes <c>openid</c>. Returns null otherwise — client-credentials and
    /// OAuth-only grants never receive one.
    /// </summary>
    private async Task<string?> MintIdTokenIfGrantedAsync(
        SqlOSUser user,
        SqlOSSession session,
        SqlOSClientApplication client,
        string? organizationId,
        string? scope,
        string accessToken,
        string? nonce,
        CancellationToken cancellationToken)
    {
        if (!_options.OpenIdProvider.Enabled)
        {
            return null;
        }

        var grantedScopes = SqlOSScopePolicy.Split(scope);
        if (!grantedScopes.Contains(SqlOSOpenIdScopeWarnings.OpenIdScope, StringComparer.Ordinal))
        {
            return null;
        }

        return await _cryptoService.CreateIdTokenAsync(
            user,
            session,
            client,
            organizationId,
            grantedScopes,
            accessToken,
            nonce,
            cancellationToken);
    }

    private async Task RequireActiveLifecycleAsync(
        string userId,
        string? organizationId,
        string boundary,
        string? sessionId,
        CancellationToken cancellationToken)
    {
        var lifecycle = await SqlOSAuthLifecyclePolicy.EvaluateAsync(
            _context,
            userId,
            organizationId,
            cancellationToken);
        if (lifecycle.IsActive)
        {
            return;
        }

        await SqlOSAuthLifecyclePolicy.RevokeForDenialAsync(
            _context,
            userId,
            organizationId,
            lifecycle,
            DateTime.UtcNow,
            cancellationToken);
        SqlOSAuthLifecyclePolicy.AddDeniedAudit(
            _context,
            _cryptoService.GenerateId("aud"),
            boundary,
            lifecycle,
            userId,
            organizationId,
            sessionId);
        await _context.SaveChangesAsync(cancellationToken);
        throw new InvalidOperationException("Session is no longer active.");
    }

    private string BuildPasswordResetUrl(string token, string? trustedResetUrlTemplate)
    {
        var escapedToken = Uri.EscapeDataString(token);
        if (!string.IsNullOrWhiteSpace(trustedResetUrlTemplate))
        {
            var template = trustedResetUrlTemplate.Trim();
            if (template.Contains("{token}", StringComparison.Ordinal))
            {
                ValidatePasswordResetTemplate(template);
                return template.Replace("{token}", escapedToken, StringComparison.Ordinal);
            }

            var templateUri = new Uri(ValidatePasswordResetUrl(template), UriKind.Absolute);
            var builder = new UriBuilder(templateUri);
            var query = builder.Query.TrimStart('?');
            builder.Query = string.IsNullOrEmpty(query)
                ? $"token={escapedToken}"
                : $"{query}&token={escapedToken}";
            return builder.Uri.AbsoluteUri;
        }

        return $"{GetTrustedPublicOrigin()}{_options.BasePath.TrimEnd('/')}/password/reset?token={escapedToken}";
    }

    private async Task<SqlOSPasswordResetMessageContext> BuildPasswordResetMessageContextAsync(
        string email,
        string maskedEmail,
        string token,
        DateTime expiresAt,
        string? trustedResetUrlTemplate,
        string? clientId,
        CancellationToken cancellationToken)
    {
        var branding = await _settingsService.GetResolvedAuthEmailBrandingAsync(cancellationToken);
        var applicationName = string.IsNullOrWhiteSpace(branding.ApplicationName)
            ? string.IsNullOrWhiteSpace(_options.EmailOtp.ApplicationName)
                ? "SqlOS"
                : _options.EmailOtp.ApplicationName.Trim()
            : branding.ApplicationName;
        var resetUrl = _passwordResetOptions.BuildResetUrl?.Invoke(
            new SqlOSPasswordResetUrlContext(
                token,
                email,
                maskedEmail,
                expiresAt,
                _passwordResetOptions.TokenLifetime,
                clientId))
            ?? BuildPasswordResetUrl(token, trustedResetUrlTemplate);
        resetUrl = ValidateGeneratedPasswordResetUrl(resetUrl, token);

        return new SqlOSPasswordResetMessageContext(
            applicationName,
            email,
            maskedEmail,
            resetUrl,
            expiresAt,
            _passwordResetOptions.TokenLifetime)
        {
            Branding = branding with { ApplicationName = applicationName }
        };
    }

    private IReadOnlyDictionary<string, object?> BuildPasswordResetTemplateVariables(SqlOSPasswordResetMessageContext context)
    {
        var minutes = Math.Max(1, (int)Math.Ceiling(context.TokenLifetime.TotalMinutes));
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["applicationName"] = context.ApplicationName,
            ["logoBase64"] = context.Branding.LogoBase64 ?? string.Empty,
            ["logoImageDisplay"] = string.IsNullOrWhiteSpace(context.Branding.LogoBase64) ? "none" : "block",
            ["logoTextDisplay"] = string.IsNullOrWhiteSpace(context.Branding.LogoBase64) ? "block" : "none",
            ["maskedEmail"] = context.MaskedEmail,
            ["resetUrl"] = context.ResetUrl,
            ["expiresInMinutes"] = minutes,
            ["primaryColor"] = context.Branding.PrimaryColor,
            ["accentColor"] = context.Branding.AccentColor,
            ["backgroundColor"] = context.Branding.BackgroundColor
        };
    }

    private SqlOSAuthEmailMessage BuildLegacyPasswordResetMessage(SqlOSPasswordResetMessageContext context)
    {
        var subject = string.IsNullOrWhiteSpace(_passwordResetOptions.Subject)
            ? "Reset your password"
            : _passwordResetOptions.Subject
                .Replace("{applicationName}", context.ApplicationName, StringComparison.Ordinal)
                .Replace("{ApplicationName}", context.ApplicationName, StringComparison.Ordinal);

        return _passwordResetOptions.BuildMessage?.Invoke(context)
            ?? new SqlOSAuthEmailMessage(
                context.Email,
                subject,
                SqlOSAuthEmailTemplateRenderer.BuildPasswordResetHtmlBody(context),
                SqlOSAuthEmailTemplateRenderer.BuildPasswordResetTextBody(context));
    }

    private async Task<bool> IsPasswordResetEligibleAsync(
        SqlOSUserEmail? email,
        SqlOSResolvedCredentialSettings credentialSettings,
        CancellationToken cancellationToken)
    {
        if (!credentialSettings.PasswordEnabled || email?.User == null || !email.User.IsActive)
        {
            return false;
        }

        return await _context.Set<SqlOSCredential>()
            .AnyAsync(x => x.UserId == email.UserId && x.Type == "password" && x.RevokedAt == null, cancellationToken);
    }

    private async Task<SqlOSClientApplication?> TryResolveClientApplicationAsync(
        string? clientId,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizeClientKey(clientId);
        if (normalized == null)
        {
            return null;
        }

        return await _context.Set<SqlOSClientApplication>()
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.ClientId == normalized && x.IsActive && x.DisabledAt == null, cancellationToken);
    }

    private async Task RecordPasswordResetRequestMarkerAsync(
        string normalizedEmail,
        string? userId,
        string? clientApplicationId,
        string? ipAddress,
        string? clientKey,
        string surface,
        CancellationToken cancellationToken)
    {
        await _cryptoService.CreateTemporaryTokenAsync(
            PasswordResetRequestPurpose,
            userId,
            clientApplicationId,
            organizationId: null,
            payload: new PasswordResetRequestPayload(normalizedEmail, ipAddress, clientKey, surface),
            lifetime: _passwordResetOptions.RateLimitWindow,
            cancellationToken: cancellationToken);
    }

    private async Task InvalidateActivePasswordResetTokensAsync(string userId, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var activeTokens = await _context.Set<SqlOSTemporaryToken>()
            .Where(x => x.Purpose == PasswordResetPurpose
                && x.UserId == userId
                && x.ConsumedAt == null
                && x.ExpiresAt > now)
            .ToListAsync(cancellationToken);

        if (activeTokens.Count == 0)
        {
            return;
        }

        foreach (var activeToken in activeTokens)
        {
            activeToken.ConsumedAt = now;
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task RecordPasswordResetAuditAsync(
        string eventType,
        string actorType,
        string? actorId,
        string? userId,
        string? maskedEmail,
        string? ipAddress,
        object? data,
        CancellationToken cancellationToken)
        => await _adminService.RecordAuditAsync(
            eventType,
            actorType,
            actorId,
            userId: userId,
            ipAddress: ipAddress,
            data: new
            {
                maskedEmail,
                details = data
            },
            cancellationToken: cancellationToken);

    private SqlOSPasswordResetRequestResult BuildPasswordResetRequestResult(
        string email,
        string maskedEmail,
        DateTime now,
        DateTime? nextAllowedSendAt = null)
        => new(
            email,
            maskedEmail,
            PasswordResetGenericMessage,
            now.Add(_passwordResetOptions.TokenLifetime),
            nextAllowedSendAt ?? now.Add(_passwordResetOptions.ResendCooldown));

    private string GetTrustedPublicOrigin()
    {
        if (!string.IsNullOrWhiteSpace(_options.PublicOrigin))
        {
            return _options.PublicOrigin.TrimEnd('/');
        }

        if (!Uri.TryCreate(_options.Issuer, UriKind.Absolute, out var issuer))
        {
            throw new InvalidOperationException("AuthServer.Issuer must be an absolute URI before password reset links can be generated.");
        }

        return issuer.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    private static string ValidatePasswordResetUrl(string? resetUrl)
    {
        var trimmed = resetUrl?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)
            || trimmed.Any(char.IsControl)
            || trimmed.Contains('\\', StringComparison.Ordinal)
            || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || uri == null
            || (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) || !uri.IsLoopback))
            || string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidOperationException("The configured password reset URL must be an absolute HTTPS URL (or loopback HTTP URL) without user information.");
        }

        return trimmed;
    }

    private static void ValidatePasswordResetTemplate(string template)
    {
        const string marker = "sqlos-password-reset-token-marker";
        var probe = template.Replace("{token}", marker, StringComparison.Ordinal);
        var probeUri = new Uri(ValidatePasswordResetUrl(probe), UriKind.Absolute);
        if (probeUri.GetLeftPart(UriPartial.Authority).Contains(marker, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The password reset token placeholder cannot appear in the URL authority.");
        }
    }

    private static string ValidateGeneratedPasswordResetUrl(string? resetUrl, string token)
    {
        var validated = ValidatePasswordResetUrl(resetUrl);
        var uri = new Uri(validated, UriKind.Absolute);
        if (uri.GetLeftPart(UriPartial.Authority).Contains(token, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The password reset token cannot appear in the URL authority.");
        }

        return validated;
    }

    private static string MaskEmail(string email)
    {
        var atIndex = email.IndexOf('@');
        if (atIndex <= 1 || atIndex == email.Length - 1)
        {
            return email;
        }

        var local = email[..atIndex];
        var domain = email[(atIndex + 1)..];
        var visibleCount = Math.Min(2, local.Length);
        return $"{local[..visibleCount]}***@{domain}";
    }

    private static string NormalizeEmailInput(string? email)
    {
        var trimmed = email?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new InvalidOperationException("Email address is required.");
        }

        return trimmed;
    }

    private static string? NormalizeClientKey(string? clientKey)
        => string.IsNullOrWhiteSpace(clientKey) ? null : clientKey.Trim();

    private static string? GetIp(HttpContext? httpContext) => httpContext?.Connection.RemoteIpAddress?.ToString();

    private static string ResolveEffectiveAudience(SqlOSClientApplication client, string? resource)
        => string.IsNullOrWhiteSpace(resource)
            ? client.Audience
            : resource.Trim();

    private bool SupportsDatabaseTransactions()
        => !string.Equals(_context.Database.ProviderName, "Microsoft.EntityFrameworkCore.InMemory", StringComparison.Ordinal);

    private async Task<SqlOSPasswordAuthenticationResult> CreateEmailOtpSignupUserAsync(
        string displayName,
        string email,
        string? organizationName,
        string? organizationId,
        CancellationToken cancellationToken)
    {
        var credentialSettings = await _settingsService.GetResolvedCredentialSettingsAsync(cancellationToken);
        if (!credentialSettings.EmailOtpEnabled)
        {
            throw new InvalidOperationException("Email sign-in is unavailable.");
        }

        SqlOSSignupJoinPolicy.RejectUnauthorizedOrganizationJoin(organizationId);

        var user = await _adminService.CreateUserAsync(
            new SqlOSCreateUserRequest(displayName, email, null),
            cancellationToken);

        var emailRecord = await _context.Set<SqlOSUserEmail>()
            .FirstAsync(x => x.UserId == user.Id && x.IsPrimary, cancellationToken);
        emailRecord.IsVerified = true;
        emailRecord.VerifiedAt = DateTime.UtcNow;
        user.DefaultEmail = emailRecord.Email;
        user.UpdatedAt = DateTime.UtcNow;

        if (!string.IsNullOrWhiteSpace(organizationName))
        {
            var createdOrganization = await _adminService.CreateOrganizationAsync(
                new SqlOSCreateOrganizationRequest(organizationName, null),
                cancellationToken);
            await _adminService.CreateMembershipAsync(createdOrganization.Id, new SqlOSCreateMembershipRequest(user.Id, "owner"), cancellationToken);
        }

        await _context.SaveChangesAsync(cancellationToken);

        var organizations = await _adminService.GetUserOrganizationsAsync(user.Id, cancellationToken);
        return new SqlOSPasswordAuthenticationResult(user, organizations, "email_otp");
    }

    private async Task<SqlOSPasswordAuthenticationResult> CreatePhoneOtpSignupUserAsync(
        string displayName,
        string phoneNumber,
        string? organizationName,
        string? organizationId,
        CancellationToken cancellationToken)
    {
        var credentialSettings = await _settingsService.GetResolvedCredentialSettingsAsync(cancellationToken);
        if (!credentialSettings.PhoneOtpEnabled)
        {
            throw new InvalidOperationException("Phone sign-in is unavailable.");
        }

        SqlOSSignupJoinPolicy.RejectUnauthorizedOrganizationJoin(organizationId);

        var user = new SqlOSUser
        {
            Id = _cryptoService.GenerateId("usr"),
            DisplayName = displayName,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        _context.Set<SqlOSUser>().Add(user);
        await _context.SaveChangesAsync(cancellationToken);
        await RequirePhoneOtpService().AddVerifiedPhoneNumberAsync(user, phoneNumber, cancellationToken);

        if (!string.IsNullOrWhiteSpace(organizationName))
        {
            var createdOrganization = await _adminService.CreateOrganizationAsync(
                new SqlOSCreateOrganizationRequest(organizationName, null),
                cancellationToken);
            await _adminService.CreateMembershipAsync(createdOrganization.Id, new SqlOSCreateMembershipRequest(user.Id, "owner"), cancellationToken);
        }

        var organizations = await _adminService.GetUserOrganizationsAsync(user.Id, cancellationToken);
        return new SqlOSPasswordAuthenticationResult(user, organizations, "phone_otp");
    }

    private async Task<SqlOSPasswordAuthenticationResult> CreateInvitationSignupUserAsync(
        string displayName,
        string email,
        CancellationToken cancellationToken)
    {
        var user = await _adminService.CreateUserAsync(
            new SqlOSCreateUserRequest(displayName, email, null),
            cancellationToken);

        var emailRecord = await _context.Set<SqlOSUserEmail>()
            .FirstAsync(x => x.UserId == user.Id && x.IsPrimary, cancellationToken);
        emailRecord.IsVerified = true;
        emailRecord.VerifiedAt = DateTime.UtcNow;
        user.DefaultEmail = emailRecord.Email;
        user.UpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync(cancellationToken);

        return new SqlOSPasswordAuthenticationResult(
            user,
            Array.Empty<SqlOSOrganizationOption>(),
            "invitation");
    }

    private async Task PersistRolledBackSignupAccessDenialAsync(
        Exception exception,
        SqlOSClientApplication client,
        SqlOSPasswordAuthenticationResult? signup,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        if (signup == null
            || exception is not InvalidOperationException
            || !string.Equals(exception.Message, "Application access is not allowed.", StringComparison.Ordinal))
        {
            return;
        }

        if (_context is DbContext tracked)
        {
            tracked.ChangeTracker.Clear();
        }

        try
        {
            await _adminService.EnsureApplicationAccessAsync(
                client,
                signup.User.Id,
                signup.Organizations.FirstOrDefault()?.Id,
                "application.access.token_denied",
                GetIp(httpContext),
                cancellationToken);
        }
        catch (InvalidOperationException persistException)
            when (string.Equals(persistException.Message, exception.Message, StringComparison.Ordinal))
        {
        }
    }

    private async Task CleanupNonTransactionalSignupArtifactsAsync(
        SqlOSPasswordAuthenticationResult? signup,
        string? existingOrganizationId,
        string? organizationName,
        CancellationToken cancellationToken)
    {
        if (signup == null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(organizationName) && string.IsNullOrWhiteSpace(existingOrganizationId))
        {
            var organizationIds = signup.Organizations
                .Select(static x => x.Id)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            if (organizationIds.Length > 0)
            {
                var organizations = await _context.Set<SqlOSOrganization>()
                    .Where(x => organizationIds.Contains(x.Id))
                    .ToListAsync(cancellationToken);
                if (organizations.Count > 0)
                {
                    _context.Set<SqlOSOrganization>().RemoveRange(organizations);
                }
            }
        }

        var user = await _context.Set<SqlOSUser>()
            .FirstOrDefaultAsync(x => x.Id == signup.User.Id, cancellationToken);
        if (user != null)
        {
            var phoneNumbers = await _context.Set<SqlOSUserPhoneNumber>()
                .Where(x => x.UserId == user.Id)
                .ToListAsync(cancellationToken);
            if (phoneNumbers.Count > 0)
            {
                _context.Set<SqlOSUserPhoneNumber>().RemoveRange(phoneNumbers);
            }

            _context.Set<SqlOSUser>().Remove(user);
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    private SqlOSPhoneOtpService RequirePhoneOtpService()
        => _phoneOtpService ?? throw new InvalidOperationException("Phone OTP service is not registered.");

    private SqlOSMagicLinkService RequireMagicLinkService()
        => _magicLinkService ?? throw new InvalidOperationException("Magic-link service is not registered.");

    private SqlOSTotpMfaService RequireTotpMfaService()
        => _totpMfaService ?? throw new InvalidOperationException("TOTP MFA service is not registered.");

    private SqlOSMfaPolicyService RequireMfaPolicyService()
        => _mfaPolicyService;

    private async Task<SqlOSLoginResult?> TryCreateMfaLoginResultAsync(
        SqlOSUser user,
        SqlOSClientApplication client,
        string? organizationId,
        string authenticationMethod,
        IReadOnlyList<SqlOSOrganizationOption> organizations,
        string? signInEmail,
        CancellationToken cancellationToken)
    {
        var evaluation = await _mfaPolicyService.EvaluateAsync(user.Id, organizationId, authenticationMethod, cancellationToken);
        if (!evaluation.RequiresMfa)
        {
            return null;
        }

        var mfaToken = await CreateMfaChallengeAsync(
            user,
            client,
            organizationId,
            authenticationMethod,
            "client",
            evaluation.EnrollmentRequired,
            evaluation.EnrollmentRequired
                ? evaluation.AvailableFactors.Where(static factor =>
                    string.Equals(factor, SqlOSMfaFactorTypes.Totp, StringComparison.OrdinalIgnoreCase)).ToArray()
                : Array.Empty<string>(),
            cancellationToken: cancellationToken,
            signInEmail: signInEmail);

        return new SqlOSLoginResult(
            false,
            null,
            organizations,
            null,
            RequiresMfa: true,
            MfaToken: mfaToken,
            RequiresMfaEnrollment: evaluation.EnrollmentRequired,
            MfaMethods: evaluation.AvailableFactors);
    }

    private async Task<SqlOSLoginResult> FinalizeClientLoginAsync(
        SqlOSUser user,
        SqlOSClientApplication client,
        string? requestedOrganizationId,
        string authenticationMethod,
        HttpContext httpContext,
        CancellationToken cancellationToken,
        string? signInEmail = null)
    {
        // Every direct-login completion converges here. It returns tokens to the caller with no
        // consent screen, so it is first-party only; checked before any MFA challenge, organization
        // pending token, or session is minted.
        await SqlOSDirectLoginPolicy.EnsureFirstPartyAsync(_adminService, client, httpContext, user.Id, cancellationToken);
        var organizations = await _adminService.GetUserOrganizationsAsync(user.Id, cancellationToken);

        if (!string.IsNullOrWhiteSpace(requestedOrganizationId))
        {
            if (!await _adminService.UserHasMembershipAsync(user.Id, requestedOrganizationId, cancellationToken))
            {
                throw new InvalidOperationException("User is not a member of the selected organization.");
            }

            var mfaResult = await TryCreateMfaLoginResultAsync(
                user,
                client,
                requestedOrganizationId,
                authenticationMethod,
                organizations,
                signInEmail,
                cancellationToken);
            if (mfaResult != null)
            {
                return mfaResult;
            }

            var tokens = await CreateSessionAndTokensAsync(user, client, requestedOrganizationId, authenticationMethod, httpContext, cancellationToken);
            await _adminService.RecordAuditAsync(
                $"user.login.{authenticationMethod}",
                "user",
                user.Id,
                userId: user.Id,
                organizationId: requestedOrganizationId,
                ipAddress: GetIp(httpContext),
                cancellationToken: cancellationToken);
            return new SqlOSLoginResult(false, null, organizations, tokens);
        }

        if (organizations.Count > 1)
        {
            var pendingAuthToken = await _cryptoService.CreateTemporaryTokenAsync(
                "pending_auth",
                user.Id,
                client.Id,
                null,
                new PendingAuthPayload(client.ClientId, authenticationMethod, signInEmail),
                cancellationToken: cancellationToken);

            return new SqlOSLoginResult(true, pendingAuthToken, organizations, null);
        }

        var organizationId = organizations.Count == 1 ? organizations[0].Id : null;
        var directMfaResult = await TryCreateMfaLoginResultAsync(
            user,
            client,
            organizationId,
            authenticationMethod,
            organizations,
            signInEmail,
            cancellationToken);
        if (directMfaResult != null)
        {
            return directMfaResult;
        }

        var directTokens = await CreateSessionAndTokensAsync(user, client, organizationId, authenticationMethod, httpContext, cancellationToken);
        await _adminService.RecordAuditAsync(
            $"user.login.{authenticationMethod}",
            "user",
            user.Id,
            userId: user.Id,
            organizationId: organizationId,
            ipAddress: GetIp(httpContext),
            cancellationToken: cancellationToken);
        return new SqlOSLoginResult(false, null, organizations, directTokens);
    }

    private async Task RevokeRefreshTokenFamilyAsync(string sessionId, string familyId, string reason, CancellationToken cancellationToken)
    {
        var revokedAt = DateTime.UtcNow;

        if (SupportsDatabaseTransactions())
        {
            // Replay revocation must win against a concurrent rotation on a
            // different app instance. Revoking the session first takes the
            // lifecycle lock observed by RefreshAsync's concurrency token;
            // the family update then covers every descendant visible in the
            // same transaction, including one committed just before it.
            IDbContextTransaction? transaction = null;
            try
            {
                if (_context.Database.CurrentTransaction == null)
                {
                    transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
                }

                await _context.Set<SqlOSSession>()
                    .Where(x => x.Id == sessionId && x.RevokedAt == null)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.RevokedAt, revokedAt)
                        .SetProperty(x => x.RevocationReason, reason), cancellationToken);

                await _context.Set<SqlOSRefreshToken>()
                    .Where(x => x.SessionId == sessionId && x.FamilyId == familyId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.RevokedAt, x => x.RevokedAt ?? revokedAt)
                        .SetProperty(x => x.ReplacementTokenResponse, (string?)null)
                        .SetProperty(x => x.ReplacementOrganizationId, (string?)null)
                        .SetProperty(x => x.ReplacementAccessTokenExpiresAt, (DateTime?)null), cancellationToken);

                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }
            }
            catch
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                }

                throw;
            }
            finally
            {
                if (transaction != null)
                {
                    await transaction.DisposeAsync();
                }
            }

            // ExecuteUpdate intentionally bypasses tracked state. Nothing in
            // this failed grant may subsequently flush a stale active token
            // or cached response back to the database.
            if (_context is DbContext dbContext)
            {
                dbContext.ChangeTracker.Clear();
            }

            return;
        }

        // The in-memory provider used by unit tests has no transactions or
        // server-side ExecuteUpdate support, so retain an equivalent tracked
        // implementation for that provider.
        var session = await _context.Set<SqlOSSession>().FirstOrDefaultAsync(x => x.Id == sessionId, cancellationToken);
        if (session != null && session.RevokedAt == null)
        {
            session.RevokedAt = revokedAt;
            session.RevocationReason = reason;
        }

        var refreshTokens = await _context.Set<SqlOSRefreshToken>()
            .Where(x => x.SessionId == sessionId && x.FamilyId == familyId)
            .ToListAsync(cancellationToken);

        foreach (var token in refreshTokens)
        {
            token.RevokedAt ??= revokedAt;
            token.ReplacementTokenResponse = null;
            token.ReplacementOrganizationId = null;
            token.ReplacementAccessTokenExpiresAt = null;
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    private static void EnsureSessionIsActive(SqlOSSession session)
    {
        var now = DateTime.UtcNow;
        if (session.RevokedAt != null || session.AbsoluteExpiresAt <= now || session.IdleExpiresAt <= now)
        {
            throw new InvalidOperationException("Session is no longer active.");
        }
    }

    // SignInEmail is the address the person signed in with, when the step knew one. It defaults so
    // a pending token issued before it existed still deserializes.
    private sealed record PendingAuthPayload(string ClientId, string AuthenticationMethod, string? SignInEmail = null);
    private sealed record SignupTokenEmailPayload(string? Email);
    private sealed record AuthCodePayload(string ClientId, string RedirectUri, string AuthenticationMethod);
    // IdToken defaults so replacement payloads cached before OP mode deserialize cleanly.
    private sealed record RefreshTokenReplacementPayload(string AccessToken, string RefreshToken, string? IdToken = null);
    private sealed record PasswordResetPayload(string EmailId, string NormalizedEmail);
    private sealed record PasswordResetRequestPayload(
        string NormalizedEmail,
        string? IpAddress,
        string? ClientKey,
        string Surface);
    private sealed record EmailVerificationPayload(string EmailId);

    private SqlOSInvitationService RequireInvitationService()
        => _invitationService ?? throw new InvalidOperationException("SqlOS invitations are not configured.");

    private SqlOSDeviceAuthorizationService CreateDeviceAuthorizationService()
        => new(_context, _adminService, this, _cryptoService, Options.Create(_options), _mfaPolicyService);
}
