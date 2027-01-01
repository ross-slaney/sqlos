namespace SqlOS.AuthServer.Contracts;

public static class SqlOSMfaFactorTypes
{
    public const string Totp = "totp";
    public const string RecoveryCode = "recovery_code";
}

public sealed record SqlOSMfaSettingsDto(
    bool Enabled,
    bool TotpEnabled,
    bool UserSelfEnrollmentEnabled,
    bool RecoveryCodesEnabled,
    bool RequireForAllUsers,
    bool RequireForOwnersAndAdmins,
    IReadOnlyList<string> RequiredRoles,
    IReadOnlyList<string> AvailableFactors,
    DateTime UpdatedAt,
    bool ManagedByStartupSeed,
    SqlOSConfigurationOwnershipDto Ownership);

public sealed record SqlOSUpdateMfaSettingsRequest(
    bool Enabled,
    bool TotpEnabled,
    bool UserSelfEnrollmentEnabled,
    bool RecoveryCodesEnabled,
    bool RequireForAllUsers,
    bool RequireForOwnersAndAdmins,
    IReadOnlyList<string>? RequiredRoles,
    IReadOnlyList<string>? AvailableFactors);

public sealed record SqlOSOrganizationMfaPolicyDto(
    string OrganizationId,
    string? OrganizationSlug,
    string? OrganizationName,
    bool IsEnabled,
    bool RequireMfaForAllUsers,
    bool RequireMfaForOwnersAndAdmins,
    bool UserSelfEnrollmentEnabled,
    bool RecoveryCodesEnabled,
    IReadOnlyList<string> RequiredRoles,
    IReadOnlyList<string> AvailableFactors,
    DateTime UpdatedAt);

public sealed record SqlOSUpdateOrganizationMfaPolicyRequest(
    bool IsEnabled,
    bool RequireMfaForAllUsers,
    bool RequireMfaForOwnersAndAdmins,
    bool UserSelfEnrollmentEnabled,
    bool RecoveryCodesEnabled,
    IReadOnlyList<string>? RequiredRoles,
    IReadOnlyList<string>? AvailableFactors);

public sealed record SqlOSMfaStatusResult(
    bool MfaEnabled,
    bool Required,
    bool EnrollmentRequired,
    bool UserSelfEnrollmentEnabled,
    bool HasTotp,
    int RecoveryCodeCount,
    IReadOnlyList<string> AvailableFactors,
    string? PolicyReason);

public sealed record SqlOSMfaAuthenticatorDto(
    string Id,
    string Type,
    string DisplayName,
    bool IsConfirmed,
    DateTime CreatedAt,
    DateTime? ConfirmedAt,
    DateTime? LastUsedAt);

public sealed record SqlOSTotpEnrollmentStartRequest(string? DisplayName = null);

public sealed record SqlOSTotpChallengeEnrollmentStartRequest(
    string MfaToken,
    string? DisplayName = null);

public sealed record SqlOSTotpEnrollmentStartResult(
    string EnrollmentToken,
    string AuthenticatorId,
    string Secret,
    string ProvisioningUri,
    string QrCodeDataUrl,
    DateTime ExpiresAt);

public sealed record SqlOSTotpEnrollmentVerifyRequest(
    string EnrollmentToken,
    string Code,
    string? MfaToken = null);

public sealed record SqlOSTotpEnrollmentVerifyResult(
    string AuthenticatorId,
    IReadOnlyList<string> RecoveryCodes,
    SqlOSTokenResponse? Tokens = null,
    string? RedirectUrl = null);

public sealed record SqlOSMfaChallengeVerifyRequest(
    string MfaToken,
    string Code);

public sealed record SqlOSMfaChallengeVerifyResult(
    SqlOSTokenResponse? Tokens,
    string? RedirectUrl);

// CredentialSignIn defaults so challenges minted before the field existed still
// deserialize and keep the presented-session check at issuance.
internal sealed record SqlOSMfaChallengePayload(
    string Flow,
    string ClientId,
    string AuthenticationMethod,
    string? AuthorizationRequestId = null,
    string? Resource = null,
    bool EnrollmentRequired = false,
    IReadOnlyList<string>? PermittedEnrollmentFactors = null,
    int FailedAttempts = 0,
    bool CredentialSignIn = false,
    // The address a direct sign-in used, so the challenge is refused if that address must now use SSO.
    string? SignInEmail = null);

internal sealed record SqlOSAuthorizationMfaChallengeState(
    bool EnrollmentRequired,
    IReadOnlyList<string> Methods);

public sealed class SqlOSIssuanceAssurance
{
    private SqlOSIssuanceAssurance(
        string userId,
        string? organizationId,
        string authenticationMethod,
        string? authorizationRequestId,
        DateTime evaluatedAtUtc)
    {
        UserId = userId;
        OrganizationId = organizationId;
        AuthenticationMethod = authenticationMethod;
        AuthorizationRequestId = authorizationRequestId;
        EvaluatedAtUtc = evaluatedAtUtc;
    }

    public string UserId { get; }
    public string? OrganizationId { get; }
    public string AuthenticationMethod { get; }
    public string? AuthorizationRequestId { get; }
    public DateTime EvaluatedAtUtc { get; }

    internal static SqlOSIssuanceAssurance Create(
        string userId,
        string? organizationId,
        string authenticationMethod,
        string? authorizationRequestId)
        => new(
            userId,
            organizationId,
            authenticationMethod,
            authorizationRequestId,
            DateTime.UtcNow);
}
