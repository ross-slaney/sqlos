using Microsoft.AspNetCore.Http;
using SqlOS.AuthServer.Contracts;
using SqlOS.AuthServer.Errors;
using SqlOS.AuthServer.Models;

namespace SqlOS.AuthServer.Services;

/// <summary>
/// Direct login (the <see cref="SqlOSAuthService"/> password, signup, email/phone code, magic-link,
/// organization-selection and MFA completions, and the <c>/oidc/*</c> browser routes) returns tokens
/// to the caller with no user-agent redirect where a consent screen could appear. Only first-party
/// clients may use it; every other client signs users in through <c>/authorize</c>, whose consent gate
/// applies. This is the same <see cref="SqlOSClientApplication.IsFirstParty"/> rule that skips consent,
/// so it is a secure default rather than an operator switch.
/// <para>
/// Direct login also has no page that could send a person to their identity provider. So it
/// refuses an email address that home realm discovery routes to SSO, which is the same rule the
/// hosted pages and the headless API apply before they redirect.
/// </para>
/// </summary>
internal static class SqlOSDirectLoginPolicy
{
    public const string RejectedAuditEvent = "oauth.direct_login.rejected";
    public const string RejectedError = "invalid_client";
    public const string RejectedMessage = "This client must use the authorization endpoint to sign users in.";
    public const string SsoRequiredAuditEvent = "oauth.direct_login.sso_required";
    public const string SsoRequiredError = "sso_required";
    public const string SsoRequiredMessage = "This email address must sign in with single sign-on.";

    /// <summary>
    /// Returns when <paramref name="client"/> is first-party. Otherwise records one
    /// <see cref="RejectedAuditEvent"/> and throws the generic public <c>invalid_client</c> error.
    /// Callers run this before minting any token, challenge, email, provider state, or session,
    /// and before a direct-login email-code verify consumes the code or claims the address.
    /// </summary>
    public static async Task EnsureFirstPartyAsync(
        SqlOSAdminService adminService,
        SqlOSClientApplication client,
        HttpContext? httpContext,
        string? userId,
        CancellationToken cancellationToken)
    {
        if (client.IsFirstParty)
        {
            return;
        }

        await adminService.RecordAuditAsync(
            RejectedAuditEvent,
            "client",
            client.Id,
            userId: userId,
            ipAddress: httpContext?.Connection.RemoteIpAddress?.ToString(),
            data: new
            {
                client_application_id = client.Id,
                client_id = client.ClientId,
                route = ResolveRoute(httpContext)
            },
            cancellationToken: cancellationToken);

        throw new SqlOSPublicAuthException(
            RejectedError,
            RejectedMessage,
            StatusCodes.Status400BadRequest,
            auditReason: "direct_login_client_not_first_party");
    }

    /// <summary>
    /// Returns when home realm discovery does not route <paramref name="email"/> to SSO. Otherwise
    /// records one <see cref="SsoRequiredAuditEvent"/> and throws the public <c>sso_required</c>
    /// error. Callers run this before they check a password, send a code or link, create a
    /// challenge or an account, spend a code or link, or issue a session. A step that knows no
    /// email address (a phone code or a social sign-in) passes, as it does on the hosted pages.
    /// </summary>
    public static async Task EnsureSsoNotRequiredAsync(
        SqlOSHomeRealmDiscoveryService discoveryService,
        SqlOSAdminService adminService,
        string? clientApplicationId,
        string? email,
        HttpContext? httpContext,
        string? userId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return;
        }

        var discovery = await discoveryService.DiscoverAsync(new SqlOSHomeRealmDiscoveryRequest(email), cancellationToken);
        if (!string.Equals(discovery.Mode, "sso", StringComparison.Ordinal))
        {
            return;
        }

        await adminService.RecordAuditAsync(
            SsoRequiredAuditEvent,
            "client",
            clientApplicationId,
            userId: userId,
            organizationId: discovery.OrganizationId,
            ipAddress: httpContext?.Connection.RemoteIpAddress?.ToString(),
            data: new
            {
                client_application_id = clientApplicationId,
                connection_id = discovery.ConnectionId,
                route = ResolveRoute(httpContext)
            },
            cancellationToken: cancellationToken);

        throw new SqlOSPublicAuthException(
            SsoRequiredError,
            SsoRequiredMessage,
            StatusCodes.Status400BadRequest,
            auditReason: "direct_login_sso_required");
    }

    private static string? ResolveRoute(HttpContext? httpContext)
    {
        if (httpContext == null)
        {
            return null;
        }

        var route = httpContext.Request.PathBase.Add(httpContext.Request.Path).Value;
        return string.IsNullOrEmpty(route) ? null : route;
    }
}
