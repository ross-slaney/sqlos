using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SqlOS.AuthServer.Configuration;
using SqlOS.AuthServer.Contracts;
using SqlOS.AuthServer.Interfaces;
using SqlOS.AuthServer.Models;
using SqlOS.Database;
using SqlOS.Fga.Models;

namespace SqlOS.AuthServer.Services;

public sealed class SqlOSClientCredentialsService
{
    private readonly ISqlOSAuthServerDbContext _context;
    private readonly SqlOSCryptoService _crypto;
    private readonly SqlOSAdminService _admin;
    private readonly SqlOSAuthServerOptions _options;

    public SqlOSClientCredentialsService(
        ISqlOSAuthServerDbContext context,
        SqlOSCryptoService crypto,
        SqlOSAdminService admin,
        IOptions<SqlOSAuthServerOptions> options)
    {
        _context = context;
        _crypto = crypto;
        _admin = admin;
        _options = options.Value;
    }

    public async Task<SqlOSClientCredentialsTokenResult> ExchangeAsync(
        string clientId,
        string clientSecret,
        string resource,
        string? requestedScope,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var client = await _context.Set<SqlOSClientApplication>()
            .SingleOrDefaultAsync(x => x.ClientId == clientId, cancellationToken);
        var now = DateTime.UtcNow;
        var credentials = client == null
            ? []
            : await _context.Set<SqlOSClientCredential>()
                .Where(x => x.ClientApplicationId == client.Id
                    && x.RevokedAt == null
                    && (x.ExpiresAt == null || x.ExpiresAt > now))
                .ToListAsync(cancellationToken);
        var candidateSecret = clientSecret.Length <= 256 ? clientSecret : string.Empty;
        var credentialVerified = false;
        if (credentials.Count == 0)
        {
            _ = _crypto.VerifyPassword(SqlOSClientAuthenticationService.DummyCredentialHash, candidateSecret);
        }
        else
        {
            foreach (var credential in credentials)
            {
                credentialVerified |= _crypto.VerifyPassword(credential.SecretHash, candidateSecret);
            }
        }
        if (client == null
            || !client.IsActive
            || client.DisabledAt != null
            || !string.Equals(client.ClientType, "confidential", StringComparison.Ordinal)
            || !string.Equals(client.TokenEndpointAuthMethod, "client_secret_basic", StringComparison.Ordinal)
            || clientSecret.Length is < 43 or > 256
            || !credentialVerified)
        {
            await AuditAsync("oauth.client_credentials.failed", clientId, null, httpContext, cancellationToken);
            throw new SqlOSClientCredentialsException("invalid_client", "Client authentication failed.", StatusCodes.Status401Unauthorized);
        }

        return await ExchangeAsync(client, resource, requestedScope, httpContext, cancellationToken);
    }

    private bool IsFgaEnabled => SqlOSModelContext.IsRuntimeFgaEnabled(_context);

    public async Task<SqlOSClientCredentialsTokenResult> ExchangeAsync(
        SqlOSClientApplication client,
        string resource,
        string? requestedScope,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var grants = SqlOSAdminService.DeserializeJsonList(client.GrantTypesJson);
        var now = DateTime.UtcNow;
        if (!client.IsActive
            || client.DisabledAt != null
            || !string.Equals(client.ClientType, "confidential", StringComparison.Ordinal)
            || !string.Equals(client.TokenEndpointAuthMethod, "client_secret_basic", StringComparison.Ordinal)
            || !grants.Contains(SqlOSOAuthGrantTypes.ClientCredentials, StringComparer.Ordinal))
        {
            await AuditAsync("oauth.client_credentials.failed", client.ClientId, null, httpContext, cancellationToken);
            throw new SqlOSClientCredentialsException("unauthorized_client", "The client is not authorized to use this grant.");
        }

        if (!IsFgaEnabled)
        {
            var metadata = SqlOSMachineClientAdminService.ReadAuthOnlyMetadata(client.MetadataJson);
            var authOnlyOwnerDeleted = metadata.OrganizationId is { } authOnlyOwnerId
                && await _context.Set<SqlOSOrganization>()
                    .AnyAsync(x => x.Id == authOnlyOwnerId && x.DeletedAt != null, cancellationToken);
            if (authOnlyOwnerDeleted || metadata.ExpiresAt <= now)
            {
                await AuditAsync("oauth.client_credentials.failed", client.ClientId, client.ClientId, httpContext, cancellationToken);
                throw new SqlOSClientCredentialsException("invalid_client", "Client authentication failed.", StatusCodes.Status401Unauthorized);
            }

            if (string.IsNullOrWhiteSpace(resource)
                || !string.Equals(resource, client.Audience, StringComparison.Ordinal))
            {
                throw new SqlOSClientCredentialsException("invalid_target", "An authorized resource is required.");
            }

            var authOnlyScopes = SqlOSScopePolicy.Grant(requestedScope, client.AllowedScopesJson);
            var authOnlyToken = await _crypto.CreateServiceAccessTokenAsync(
                client.ClientId,
                client,
                resource,
                authOnlyScopes,
                metadata.OrganizationId,
                cancellationToken);
            client.LastSeenAt = now;
            await _context.SaveChangesAsync(cancellationToken);
            await AuditAsync("oauth.client_credentials.issued", client.ClientId, client.ClientId, httpContext, cancellationToken);
            return new SqlOSClientCredentialsTokenResult(authOnlyToken, now.Add(_options.AccessTokenLifetime), authOnlyScopes);
        }

        var account = await _context.Set<SqlOSFgaServiceAccount>()
            .Include(x => x.Subject)
            .SingleOrDefaultAsync(x => x.ClientId == client.ClientId, cancellationToken);
        var ownerDeleted = account?.Subject?.OrganizationId is { } ownerId && await _context.Set<SqlOSOrganization>()
            .AnyAsync(x => x.Id == ownerId && x.DeletedAt != null, cancellationToken);
        if (ownerDeleted || account?.ExpiresAt <= now)
        {
            await AuditAsync("oauth.client_credentials.failed", client.ClientId, account?.SubjectId, httpContext, cancellationToken);
            throw new SqlOSClientCredentialsException("invalid_client", "Client authentication failed.", StatusCodes.Status401Unauthorized);
        }

        if (string.IsNullOrWhiteSpace(resource)
            || !string.Equals(resource, client.Audience, StringComparison.Ordinal))
        {
            throw new SqlOSClientCredentialsException("invalid_target", "An authorized resource is required.");
        }

        var scopes = SqlOSScopePolicy.Grant(requestedScope, client.AllowedScopesJson);

        var tokenSubject = account?.SubjectId ?? client.ClientId;
        var token = await _crypto.CreateServiceAccessTokenAsync(
            tokenSubject,
            client,
            resource,
            scopes,
            account?.Subject?.OrganizationId,
            cancellationToken);
        if (account != null)
        {
            account.LastUsedAt = now;
            account.UpdatedAt = now;
        }
        client.LastSeenAt = now;
        await _context.SaveChangesAsync(cancellationToken);
        await AuditAsync("oauth.client_credentials.issued", client.ClientId, account?.SubjectId, httpContext, cancellationToken);
        return new SqlOSClientCredentialsTokenResult(token, now.Add(_options.AccessTokenLifetime), scopes);
    }

    public async Task RotateSecretAsync(
        string clientId,
        string newSecret,
        string? actorId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(newSecret) || newSecret.Length is < 43 or > 256)
        {
            throw new ArgumentException("A service-client secret must contain 43 to 256 characters.", nameof(newSecret));
        }

        if (!IsFgaEnabled)
        {
            var authOnlyClient = await RequireAuthOnlyServiceClientAsync(clientId, cancellationToken);
            SqlOSConfigurationOwnershipPolicy.EnsureDashboardEditable(
                authOnlyClient.ConfigurationOwner,
                $"Machine client '{clientId}'");
            var metadata = SqlOSMachineClientAdminService.ReadAuthOnlyMetadata(authOnlyClient.MetadataJson);
            var rotatedAt = DateTime.UtcNow;
            var newSecretHash = _crypto.HashPassword(newSecret);
            var activeAuthOnlyCredentials = await _context.Set<SqlOSClientCredential>()
                .Where(x => x.ClientApplicationId == authOnlyClient.Id && x.RevokedAt == null)
                .ToListAsync(cancellationToken);
            foreach (var credential in activeAuthOnlyCredentials)
            {
                credential.RevokedAt = rotatedAt;
            }
            _context.Set<SqlOSClientCredential>().Add(new SqlOSClientCredential
            {
                Id = _crypto.GenerateId("clcred"),
                ClientApplicationId = authOnlyClient.Id,
                SecretHash = newSecretHash,
                DisplayName = "Machine client credential",
                CreatedAt = rotatedAt,
                ExpiresAt = metadata.ExpiresAt,
                ConfigurationOwner = authOnlyClient.ConfigurationOwner,
                ConfigurationSourceKey = authOnlyClient.ConfigurationOwner == SqlOSConfigurationOwners.Code ? "primary" : null,
                LastReconciledAt = authOnlyClient.LastReconciledAt
            });
            await _context.SaveChangesAsync(cancellationToken);
            await _admin.RecordAuditAsync(
                "oauth.client_credentials.rotated",
                "admin",
                actorId,
                organizationId: metadata.OrganizationId,
                data: new { clientId, subjectId = authOnlyClient.ClientId },
                cancellationToken: cancellationToken);
            return;
        }

        var account = await RequireServiceAccountAsync(clientId, cancellationToken);
        SqlOSConfigurationOwnershipPolicy.EnsureDashboardEditable(
            account.ConfigurationOwner,
            $"Machine client '{clientId}'");
        var client = await _context.Set<SqlOSClientApplication>()
            .SingleAsync(x => x.ClientId == clientId, cancellationToken);
        var now = DateTime.UtcNow;
        var secretHash = _crypto.HashPassword(newSecret);
        account.ClientSecretHash = secretHash;
        account.UpdatedAt = now;
        var activeCredentials = await _context.Set<SqlOSClientCredential>()
            .Where(x => x.ClientApplicationId == client.Id && x.RevokedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var credential in activeCredentials)
        {
            credential.RevokedAt = now;
        }
        _context.Set<SqlOSClientCredential>().Add(new SqlOSClientCredential
        {
            Id = _crypto.GenerateId("clcred"),
            ClientApplicationId = client.Id,
            SecretHash = secretHash,
            DisplayName = "Machine client credential",
            CreatedAt = now,
            ConfigurationOwner = account.ConfigurationOwner,
            ConfigurationSourceKey = account.ConfigurationOwner == SqlOSConfigurationOwners.Code ? "primary" : null,
            LastReconciledAt = account.LastReconciledAt
        });
        await _context.SaveChangesAsync(cancellationToken);
        await _admin.RecordAuditAsync(
            "oauth.client_credentials.rotated",
            "admin",
            actorId,
            organizationId: account.Subject?.OrganizationId,
            data: new { clientId, subjectId = account.SubjectId },
            cancellationToken: cancellationToken);
    }

    public async Task RevokeAsync(
        string clientId,
        string? actorId = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsFgaEnabled)
        {
            var authOnlyClient = await RequireAuthOnlyServiceClientAsync(clientId, cancellationToken);
            SqlOSConfigurationOwnershipPolicy.EnsureDashboardEditable(
                authOnlyClient.ConfigurationOwner,
                $"Machine client '{clientId}'");
            var metadata = SqlOSMachineClientAdminService.ReadAuthOnlyMetadata(authOnlyClient.MetadataJson);
            var ended = await SqlOSDatabase.UtcNowAsync(_context.Database, cancellationToken);
            authOnlyClient.IsActive = false;
            authOnlyClient.DisabledAt = ended;
            authOnlyClient.DisabledReason = SqlOSMachineClientAdminService.RevokedReason;
            if (metadata.MachineClient)
            {
                authOnlyClient.MetadataJson = SqlOSMachineClientAdminService.WriteAuthOnlyMetadata(
                    metadata.OrganizationId,
                    ended,
                    metadata.ConfigurationFingerprint);
            }
            var authOnlyCredentials = await _context.Set<SqlOSClientCredential>()
                .Where(x => x.ClientApplicationId == authOnlyClient.Id && x.RevokedAt == null)
                .ToListAsync(cancellationToken);
            foreach (var credential in authOnlyCredentials)
            {
                credential.RevokedAt = ended;
            }
            await _context.SaveChangesAsync(cancellationToken);
            await _admin.RecordAuditAsync(
                "oauth.client_credentials.revoked",
                "admin",
                actorId,
                organizationId: metadata.OrganizationId,
                data: new { clientId, subjectId = authOnlyClient.ClientId },
                cancellationToken: cancellationToken);
            return;
        }

        var account = await RequireServiceAccountAsync(clientId, cancellationToken);
        SqlOSConfigurationOwnershipPolicy.EnsureDashboardEditable(
            account.ConfigurationOwner,
            $"Machine client '{clientId}'");
        var client = await _context.Set<SqlOSClientApplication>()
            .SingleAsync(x => x.ClientId == clientId, cancellationToken);
        account.ExpiresAt = await SqlOSDatabase.UtcNowAsync(_context.Database, cancellationToken);
        account.UpdatedAt = account.ExpiresAt.Value;
        var credentials = await _context.Set<SqlOSClientCredential>()
            .Where(x => x.ClientApplicationId == client.Id && x.RevokedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var credential in credentials)
        {
            credential.RevokedAt = account.ExpiresAt;
        }
        await _context.SaveChangesAsync(cancellationToken);
        await _admin.RecordAuditAsync(
            "oauth.client_credentials.revoked",
            "admin",
            actorId,
            organizationId: account.Subject?.OrganizationId,
            data: new { clientId, subjectId = account.SubjectId },
            cancellationToken: cancellationToken);
    }

    private async Task<SqlOSClientApplication> RequireAuthOnlyServiceClientAsync(
        string clientId,
        CancellationToken cancellationToken)
    {
        var client = await _context.Set<SqlOSClientApplication>()
            .SingleOrDefaultAsync(x => x.ClientId == clientId, cancellationToken);
        if (client == null
            || !SqlOSAdminService.DeserializeJsonList(client.GrantTypesJson)
                .Contains(SqlOSOAuthGrantTypes.ClientCredentials, StringComparer.Ordinal))
        {
            throw new InvalidOperationException("The service client does not exist.");
        }

        return client;
    }

    private async Task<SqlOSFgaServiceAccount> RequireServiceAccountAsync(
        string clientId,
        CancellationToken cancellationToken)
    {
        var account = await _context.Set<SqlOSFgaServiceAccount>()
            .Include(x => x.Subject)
            .SingleOrDefaultAsync(x => x.ClientId == clientId, cancellationToken);
        if (account == null)
        {
            throw new InvalidOperationException("The service client does not exist.");
        }
        return account;
    }

    private Task AuditAsync(
        string action,
        string clientId,
        string? subjectId,
        HttpContext httpContext,
        CancellationToken cancellationToken)
        => _admin.RecordAuditAsync(
            action,
            "oauth_client",
            clientId,
            organizationId: null,
            ipAddress: httpContext.Connection.RemoteIpAddress?.ToString(),
            data: new { clientId, subjectId },
            cancellationToken: cancellationToken);
}

public sealed record SqlOSClientCredentialsTokenResult(
    string AccessToken,
    DateTime ExpiresAt,
    IReadOnlyList<string> Scopes);

public sealed class SqlOSClientCredentialsException : Exception
{
    public SqlOSClientCredentialsException(string error, string description, int statusCode = StatusCodes.Status400BadRequest)
        : base(description)
    {
        Error = error;
        StatusCode = statusCode;
    }

    public string Error { get; }
    public int StatusCode { get; }
}
