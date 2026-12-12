using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SqlOS.AuthServer.Configuration;
using SqlOS.AuthServer.Contracts;
using SqlOS.AuthServer.Interfaces;
using SqlOS.AuthServer.Models;
using SqlOS.Database;
using SqlOS.Fga.Models;
using SqlOS.Pagination;

namespace SqlOS.AuthServer.Services;

public sealed class SqlOSMachineClientAdminService
{
    internal const string EmergencyDisabledReason = "machine_client_emergency_disabled";
    internal const string RevokedReason = "machine_client_revoked";

    private readonly ISqlOSAuthServerDbContext _context;
    private readonly SqlOSAdminService _admin;
    private readonly SqlOSCryptoService _crypto;
    private readonly SqlOSAuthServerOptions _options;

    public SqlOSMachineClientAdminService(
        ISqlOSAuthServerDbContext context,
        SqlOSAdminService admin,
        SqlOSCryptoService crypto,
        IOptions<SqlOSAuthServerOptions> options)
    {
        _context = context;
        _admin = admin;
        _crypto = crypto;
        _options = options.Value;
    }

    public async Task UpsertSeededMachineClientsAsync(CancellationToken cancellationToken = default)
    {
        if (!_context.Database.IsRelational() || _context.Database.CurrentTransaction != null)
        {
            await UpsertSeededMachineClientsCoreAsync(cancellationToken);
            return;
        }

        var strategy = _context.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(SqlOSDatabase.ExclusiveWorkIsolationLevel(_context.Database), cancellationToken);
            await SqlOSDatabase.AcquireExclusiveTransactionLockAsync(
                _context.Database,
                "SqlOS:MachineClientReconciliation",
                TimeSpan.FromSeconds(30),
                "Could not acquire the machine-client reconciliation lock.",
                cancellationToken);
            await UpsertSeededMachineClientsCoreAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        });
    }

    private bool IsFgaEnabled => SqlOSModelContext.IsRuntimeFgaEnabled(_context);

    public async Task<SqlOSMachineClientCreated> CreateAsync(SqlOSCreateMachineClientRequest request, CancellationToken cancellationToken = default)
    {
        var fgaEnabled = IsFgaEnabled;
        var normalized = await NormalizeCreateAsync(request, fgaEnabled, cancellationToken);
        var secret = GenerateSecret();
        var secretHash = _crypto.HashPassword(secret);
        var transaction = _context.Database.IsRelational() && _context.Database.CurrentTransaction == null
            ? await _context.Database.BeginTransactionAsync(SqlOSDatabase.ExclusiveWorkIsolationLevel(_context.Database), cancellationToken)
            : null;
        try
        {
            var clientExists = await _context.Set<SqlOSClientApplication>().AnyAsync(x => x.ClientId == normalized.ClientId, cancellationToken)
                || (fgaEnabled && await _context.Set<SqlOSFgaServiceAccount>().AnyAsync(x => x.ClientId == normalized.ClientId, cancellationToken));
            if (clientExists)
            {
                throw new InvalidOperationException("A client with that client ID already exists.");
            }

            var now = DateTime.UtcNow;
            var client = CreateClient(normalized, now);
            if (!fgaEnabled)
            {
                client.MetadataJson = WriteAuthOnlyMetadata(normalized.OrganizationId, normalized.ExpiresAt);
                var authOnlyCredential = new SqlOSClientCredential
                {
                    Id = _crypto.GenerateId("clcred"), ClientApplicationId = client.Id, SecretHash = secretHash,
                    DisplayName = "Machine client credential", CreatedAt = now, ExpiresAt = normalized.ExpiresAt,
                    ConfigurationOwner = SqlOSConfigurationOwners.Dashboard
                };
                _context.Set<SqlOSClientApplication>().Add(client);
                _context.Set<SqlOSClientCredential>().Add(authOnlyCredential);
                await _context.SaveChangesAsync(cancellationToken);
                await _admin.RecordAuditAsync("machine_client.created", "admin", null, organizationId: normalized.OrganizationId,
                    data: new { normalized.ClientId, subjectId = client.ClientId, grantCount = 0 }, cancellationToken: cancellationToken);
                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }
                return new SqlOSMachineClientCreated(ToAuthOnlyDto(client), secret);
            }

            var subject = new SqlOSFgaSubject
            {
                Id = _crypto.GenerateId("sub"), SubjectTypeId = "service_account", OrganizationId = normalized.OrganizationId,
                DisplayName = normalized.DisplayName, ExternalRef = normalized.ClientId, CreatedAt = now, UpdatedAt = now
            };
            var account = new SqlOSFgaServiceAccount
            {
                Id = _crypto.GenerateId("sa"), SubjectId = subject.Id, ClientId = normalized.ClientId,
                ClientSecretHash = secretHash, Description = normalized.Description, ExpiresAt = normalized.ExpiresAt,
                ConfigurationOwner = SqlOSConfigurationOwners.Dashboard, CreatedAt = now, UpdatedAt = now
            };
            var credential = new SqlOSClientCredential
            {
                Id = _crypto.GenerateId("clcred"), ClientApplicationId = client.Id, SecretHash = secretHash,
                DisplayName = "Machine client credential", CreatedAt = now,
                ConfigurationOwner = SqlOSConfigurationOwners.Dashboard
            };
            _context.Set<SqlOSClientApplication>().Add(client);
            _context.Set<SqlOSFgaSubject>().Add(subject);
            _context.Set<SqlOSFgaServiceAccount>().Add(account);
            _context.Set<SqlOSClientCredential>().Add(credential);
            AddGrants(subject.Id, normalized.Grants, now, marker: null);
            await _context.SaveChangesAsync(cancellationToken);
            await _admin.RecordAuditAsync("machine_client.created", "admin", null, organizationId: normalized.OrganizationId,
                data: new { normalized.ClientId, subjectId = subject.Id, grantCount = normalized.Grants.Count }, cancellationToken: cancellationToken);
            if (transaction != null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            return new SqlOSMachineClientCreated(ToDto(client, account, subject, normalized.Grants.Count), secret);
        }
        finally
        {
            if (transaction != null)
            {
                await transaction.DisposeAsync();
            }
        }
    }

    public async Task<object> ListAsync(
        string? cursor = null,
        int? pageSize = null,
        int? page = null,
        CancellationToken cancellationToken = default)
    {
        SqlOSCursorPagination.RejectLegacyOffset(page);
        var size = SqlOSCursorPagination.NormalizePageSize(pageSize, 25);
        if (!IsFgaEnabled)
        {
            var authOnlyPage = await SqlOSCursorPagination.ToPageAsync(
                _context.Set<SqlOSClientApplication>().AsNoTracking()
                    .Where(x => x.MetadataJson != null && x.MetadataJson.Contains(AuthOnlyMachineClientMarker)),
                SqlOSKeyset<SqlOSClientApplication>.Create()
                    .Ascending(x => x.ClientId)
                    .ThenAscending(x => x.Id),
                "auth.machine-clients",
                SqlOSCursorCodec.Fingerprint(),
                cursor,
                size,
                cancellationToken);
            var authOnlyData = authOnlyPage.Data.Select(ToAuthOnlyDto).ToList();
            return new
            {
                Data = authOnlyData,
                PageSize = authOnlyPage.PageSize,
                NextCursor = authOnlyPage.NextCursor,
                HasNextPage = authOnlyPage.HasNextPage
            };
        }

        var clientIdsWithApps = _context.Set<SqlOSClientApplication>().AsNoTracking().Select(x => x.ClientId);
        var pageResult = await SqlOSCursorPagination.ToPageAsync(
            _context.Set<SqlOSFgaServiceAccount>().AsNoTracking()
                .Include(x => x.Subject)
                .Where(x => clientIdsWithApps.Contains(x.ClientId)),
            SqlOSKeyset<SqlOSFgaServiceAccount>.Create()
                .Ascending(x => x.ClientId)
                .ThenAscending(x => x.Id),
            "auth.machine-clients",
            SqlOSCursorCodec.Fingerprint(),
            cursor,
            size,
            cancellationToken);
        var clientIds = pageResult.Data.Select(x => x.ClientId).ToList();
        var clients = clientIds.Count == 0
            ? new Dictionary<string, SqlOSClientApplication>(StringComparer.Ordinal)
            : await _context.Set<SqlOSClientApplication>().AsNoTracking()
                .Where(x => clientIds.Contains(x.ClientId))
                .ToDictionaryAsync(x => x.ClientId, cancellationToken);
        var subjectIds = pageResult.Data.Select(x => x.SubjectId).ToList();
        var counts = subjectIds.Count == 0
            ? new Dictionary<string, int>(StringComparer.Ordinal)
            : await _context.Set<SqlOSFgaGrant>().AsNoTracking()
                .Where(x => subjectIds.Contains(x.SubjectId))
                .GroupBy(x => x.SubjectId)
                .Select(x => new { x.Key, Count = x.Count() })
                .ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);
        var data = pageResult.Data
            .Where(x => x.Subject != null && clients.ContainsKey(x.ClientId))
            .Select(x => ToDto(clients[x.ClientId], x, x.Subject!, counts.GetValueOrDefault(x.SubjectId)))
            .ToList();
        return new
        {
            Data = data,
            PageSize = pageResult.PageSize,
            NextCursor = pageResult.NextCursor,
            HasNextPage = pageResult.HasNextPage
        };
    }

    public async Task<SqlOSMachineClientCreated> RotateAsync(string clientId, CancellationToken cancellationToken = default)
    {
        if (!IsFgaEnabled)
        {
            var authOnlyClient = await RequireAuthOnlyClientAsync(clientId, cancellationToken);
            EnsureDashboardOwned(authOnlyClient.ConfigurationOwner);
            var metadata = ReadAuthOnlyMetadata(authOnlyClient.MetadataJson);
            var newSecret = GenerateSecret();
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
                Id = _crypto.GenerateId("clcred"), ClientApplicationId = authOnlyClient.Id, SecretHash = newSecretHash,
                DisplayName = "Machine client credential", CreatedAt = rotatedAt, ExpiresAt = metadata.ExpiresAt,
                ConfigurationOwner = SqlOSConfigurationOwners.Dashboard
            });
            await _context.SaveChangesAsync(cancellationToken);
            await _admin.RecordAuditAsync("machine_client.secret_rotated", "admin", null, organizationId: metadata.OrganizationId,
                data: new { clientId, subjectId = authOnlyClient.ClientId }, cancellationToken: cancellationToken);
            return new SqlOSMachineClientCreated(ToAuthOnlyDto(authOnlyClient), newSecret);
        }

        var (client, account, subject) = await RequireAsync(clientId, cancellationToken);
        EnsureDashboardOwned(account.ConfigurationOwner);
        var secret = GenerateSecret();
        var now = DateTime.UtcNow;
        var secretHash = _crypto.HashPassword(secret);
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
            Id = _crypto.GenerateId("clcred"), ClientApplicationId = client.Id, SecretHash = secretHash,
            DisplayName = "Machine client credential", CreatedAt = now,
            ConfigurationOwner = SqlOSConfigurationOwners.Dashboard
        });
        await _context.SaveChangesAsync(cancellationToken);
        await _admin.RecordAuditAsync("machine_client.secret_rotated", "admin", null, organizationId: subject.OrganizationId,
            data: new { clientId, subjectId = subject.Id }, cancellationToken: cancellationToken);
        var grantCount = await _context.Set<SqlOSFgaGrant>().CountAsync(x => x.SubjectId == subject.Id, cancellationToken);
        return new SqlOSMachineClientCreated(ToDto(client, account, subject, grantCount), secret);
    }

    public async Task<SqlOSMachineClientValidation> ValidateCredentialAsync(string clientId, string secret, string resource, IReadOnlyList<string> scopes, CancellationToken cancellationToken = default)
    {
        SqlOSClientApplication client;
        DateTime? expiresAt;
        string? organizationId;
        if (!IsFgaEnabled)
        {
            client = await RequireAuthOnlyClientAsync(clientId, cancellationToken);
            var metadata = ReadAuthOnlyMetadata(client.MetadataJson);
            expiresAt = metadata.ExpiresAt;
            organizationId = metadata.OrganizationId;
        }
        else
        {
            var required = await RequireAsync(clientId, cancellationToken);
            client = required.Client;
            expiresAt = required.Account.ExpiresAt;
            organizationId = required.Subject.OrganizationId;
        }

        var now = DateTime.UtcNow;
        var credentialHashes = await _context.Set<SqlOSClientCredential>().AsNoTracking()
            .Where(x => x.ClientApplicationId == client.Id
                && x.RevokedAt == null
                && (x.ExpiresAt == null || x.ExpiresAt > now))
            .Select(x => x.SecretHash)
            .ToListAsync(cancellationToken);
        var credentialVerified = false;
        var candidateSecret = secret.Length <= 256 ? secret : string.Empty;
        if (credentialHashes.Count == 0)
        {
            _ = _crypto.VerifyPassword(SqlOSClientAuthenticationService.DummyCredentialHash, candidateSecret);
        }
        else
        {
            foreach (var hash in credentialHashes)
            {
                credentialVerified |= _crypto.VerifyPassword(hash, candidateSecret);
            }
        }
        var valid = client.IsActive && client.DisabledAt == null && (expiresAt == null || expiresAt > now)
            && secret.Length is >= 43 and <= 256 && credentialVerified
            && string.Equals(resource, client.Audience, StringComparison.Ordinal)
            && scopes.All(scope => SqlOSAdminService.DeserializeJsonList(client.AllowedScopesJson).Contains(scope, StringComparer.Ordinal));
        await _admin.RecordAuditAsync(valid ? "machine_client.credential_test_succeeded" : "machine_client.credential_test_failed",
            "admin", null, organizationId: organizationId, data: new { clientId, resource, scopes }, cancellationToken: cancellationToken);
        return new SqlOSMachineClientValidation(valid, valid ? "ready" : "credential_or_binding_invalid");
    }

    public async Task RevokeAsync(string clientId, CancellationToken cancellationToken = default)
    {
        if (!IsFgaEnabled)
        {
            var authOnlyClient = await RequireAuthOnlyClientAsync(clientId, cancellationToken);
            EnsureDashboardOwned(authOnlyClient.ConfigurationOwner);
            var metadata = ReadAuthOnlyMetadata(authOnlyClient.MetadataJson);
            var ended = await SqlOSDatabase.UtcNowAsync(_context.Database, cancellationToken);
            authOnlyClient.IsActive = false;
            authOnlyClient.DisabledAt = ended;
            authOnlyClient.DisabledReason = RevokedReason;
            authOnlyClient.MetadataJson = WriteAuthOnlyMetadata(metadata.OrganizationId, ended, metadata.ConfigurationFingerprint);
            var authOnlyCredentials = await _context.Set<SqlOSClientCredential>()
                .Where(x => x.ClientApplicationId == authOnlyClient.Id && x.RevokedAt == null)
                .ToListAsync(cancellationToken);
            foreach (var credential in authOnlyCredentials)
            {
                credential.RevokedAt = ended;
            }
            await _context.SaveChangesAsync(cancellationToken);
            await _admin.RecordAuditAsync("machine_client.revoked", "admin", null, organizationId: metadata.OrganizationId,
                data: new { clientId, subjectId = authOnlyClient.ClientId }, cancellationToken: cancellationToken);
            return;
        }

        var (client, account, subject) = await RequireAsync(clientId, cancellationToken);
        EnsureDashboardOwned(account.ConfigurationOwner);
        account.ExpiresAt = await SqlOSDatabase.UtcNowAsync(_context.Database, cancellationToken);
        account.UpdatedAt = account.ExpiresAt.Value;
        client.IsActive = false;
        client.DisabledAt = account.ExpiresAt;
        client.DisabledReason = RevokedReason;
        var credentials = await _context.Set<SqlOSClientCredential>()
            .Where(x => x.ClientApplicationId == client.Id && x.RevokedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var credential in credentials)
        {
            credential.RevokedAt = account.ExpiresAt;
        }
        await _context.SaveChangesAsync(cancellationToken);
        await _admin.RecordAuditAsync("machine_client.revoked", "admin", null, organizationId: subject.OrganizationId,
            data: new { clientId, subjectId = subject.Id }, cancellationToken: cancellationToken);
    }

    public async Task<SqlOSMachineClientDto> EmergencyDisableAsync(string clientId, CancellationToken cancellationToken = default)
    {
        if (!IsFgaEnabled)
        {
            var authOnlyClient = await RequireAuthOnlyClientAsync(clientId, cancellationToken);
            if (IsEmergencyDisabled(authOnlyClient)
                || string.Equals(authOnlyClient.DisabledReason, RevokedReason, StringComparison.Ordinal))
            {
                return ToAuthOnlyDto(authOnlyClient);
            }

            var disabledAt = DateTime.UtcNow;
            authOnlyClient.IsActive = false;
            authOnlyClient.DisabledAt = disabledAt;
            authOnlyClient.DisabledReason = EmergencyDisabledReason;
            await _context.SaveChangesAsync(cancellationToken);
            var metadata = ReadAuthOnlyMetadata(authOnlyClient.MetadataJson);
            await _admin.RecordAuditAsync("machine_client.emergency_disabled", "admin", null, organizationId: metadata.OrganizationId,
                data: new { clientId, subjectId = authOnlyClient.ClientId, reason = EmergencyDisabledReason }, cancellationToken: cancellationToken);
            return ToAuthOnlyDto(authOnlyClient);
        }

        var (client, account, subject) = await RequireAsync(clientId, cancellationToken);
        if (IsEmergencyDisabled(client))
        {
            return await ToDtoAsync(client, account, subject, cancellationToken);
        }

        if (string.Equals(client.DisabledReason, RevokedReason, StringComparison.Ordinal))
        {
            return await ToDtoAsync(client, account, subject, cancellationToken);
        }

        var now = DateTime.UtcNow;
        client.IsActive = false;
        client.DisabledAt = now;
        client.DisabledReason = EmergencyDisabledReason;
        account.UpdatedAt = now;
        await _context.SaveChangesAsync(cancellationToken);
        await _admin.RecordAuditAsync("machine_client.emergency_disabled", "admin", null, organizationId: subject.OrganizationId,
            data: new { clientId, subjectId = subject.Id, reason = EmergencyDisabledReason }, cancellationToken: cancellationToken);
        return await ToDtoAsync(client, account, subject, cancellationToken);
    }

    public async Task<SqlOSMachineClientDto> EmergencyEnableAsync(string clientId, CancellationToken cancellationToken = default)
    {
        if (!IsFgaEnabled)
        {
            var authOnlyClient = await RequireAuthOnlyClientAsync(clientId, cancellationToken);
            if (authOnlyClient.IsActive && authOnlyClient.DisabledAt == null)
            {
                return ToAuthOnlyDto(authOnlyClient);
            }

            if (string.Equals(authOnlyClient.DisabledReason, RevokedReason, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("This machine client was revoked. Emergency enable cannot restore a structurally revoked client.");
            }

            if (authOnlyClient.DisabledAt == null)
            {
                throw new InvalidOperationException("This machine client is disabled in its seed. Set IsActive in source control to re-enable it.");
            }

            authOnlyClient.IsActive = true;
            authOnlyClient.DisabledAt = null;
            authOnlyClient.DisabledReason = null;
            await _context.SaveChangesAsync(cancellationToken);
            var metadata = ReadAuthOnlyMetadata(authOnlyClient.MetadataJson);
            await _admin.RecordAuditAsync("machine_client.emergency_enabled", "admin", null, organizationId: metadata.OrganizationId,
                data: new { clientId, subjectId = authOnlyClient.ClientId }, cancellationToken: cancellationToken);
            return ToAuthOnlyDto(authOnlyClient);
        }

        var (client, account, subject) = await RequireAsync(clientId, cancellationToken);
        if (client.IsActive && client.DisabledAt == null)
        {
            return await ToDtoAsync(client, account, subject, cancellationToken);
        }

        if (string.Equals(client.DisabledReason, RevokedReason, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("This machine client was revoked. Emergency enable cannot restore a structurally revoked client.");
        }

        if (client.DisabledAt == null)
        {
            throw new InvalidOperationException("This machine client is disabled in its seed. Set IsActive in source control to re-enable it.");
        }

        client.IsActive = true;
        client.DisabledAt = null;
        client.DisabledReason = null;
        account.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);
        await _admin.RecordAuditAsync("machine_client.emergency_enabled", "admin", null, organizationId: subject.OrganizationId,
            data: new { clientId, subjectId = subject.Id }, cancellationToken: cancellationToken);
        return await ToDtoAsync(client, account, subject, cancellationToken);
    }

    public async Task AddGrantAsync(string clientId, SqlOSMachineClientGrantRequest request, CancellationToken cancellationToken = default)
    {
        if (!IsFgaEnabled)
        {
            throw new InvalidOperationException("FGA grants require Fga.Enabled = true.");
        }

        var (_, account, subject) = await RequireAsync(clientId, cancellationToken);
        EnsureDashboardOwned(account.ConfigurationOwner);
        var grants = await NormalizeGrantsAsync([new(request.ResourceId, request.RoleId, request.Description)], cancellationToken);
        if (!await _context.Set<SqlOSFgaGrant>().AnyAsync(x => x.SubjectId == subject.Id && x.ResourceId == request.ResourceId && x.RoleId == request.RoleId, cancellationToken))
        {
            AddGrants(subject.Id, grants, DateTime.UtcNow, marker: null);
            await _context.SaveChangesAsync(cancellationToken);
            await _admin.RecordAuditAsync("machine_client.grant_added", "admin", null, organizationId: subject.OrganizationId,
                data: new { clientId, request.ResourceId, request.RoleId }, cancellationToken: cancellationToken);
        }
    }

    public async Task MigrateLegacyClientCredentialsAsync(CancellationToken cancellationToken = default)
    {
        if (!IsFgaEnabled)
        {
            return;
        }

        var clients = await _context.Set<SqlOSClientApplication>()
            .Where(x => x.TokenEndpointAuthMethod == "client_secret_basic")
            .ToListAsync(cancellationToken);
        if (clients.Count == 0)
        {
            return;
        }

        var clientIds = clients.Select(x => x.ClientId).ToArray();
        var accounts = await _context.Set<SqlOSFgaServiceAccount>()
            .Where(x => clientIds.Contains(x.ClientId))
            .ToDictionaryAsync(x => x.ClientId, cancellationToken);
        var applicationIds = clients.Select(client => client.Id).ToArray();
        var existingClientIds = await _context.Set<SqlOSClientCredential>()
            .Where(x => applicationIds.Contains(x.ClientApplicationId))
            .Select(x => x.ClientApplicationId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var now = DateTime.UtcNow;
        foreach (var client in clients.Where(x => !existingClientIds.Contains(x.Id)))
        {
            if (!accounts.TryGetValue(client.ClientId, out var account)
                || string.IsNullOrWhiteSpace(account.ClientSecretHash))
            {
                continue;
            }
            _context.Set<SqlOSClientCredential>().Add(new SqlOSClientCredential
            {
                Id = _crypto.GenerateId("clcred"),
                ClientApplicationId = client.Id,
                SecretHash = account.ClientSecretHash,
                DisplayName = "Migrated machine-client credential",
                CreatedAt = now,
                ConfigurationOwner = account.ConfigurationOwner,
                ConfigurationSourceKey = account.ConfigurationOwner == SqlOSConfigurationOwners.Code ? "primary" : null,
                LastReconciledAt = account.LastReconciledAt
            });
        }
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task RemoveGrantAsync(string clientId, string grantId, CancellationToken cancellationToken = default)
    {
        if (!IsFgaEnabled)
        {
            throw new InvalidOperationException("FGA grants require Fga.Enabled = true.");
        }

        var (_, account, subject) = await RequireAsync(clientId, cancellationToken);
        EnsureDashboardOwned(account.ConfigurationOwner);
        var grant = await _context.Set<SqlOSFgaGrant>().SingleOrDefaultAsync(x => x.Id == grantId && x.SubjectId == subject.Id, cancellationToken)
            ?? throw new InvalidOperationException("Grant not found.");
        _context.Set<SqlOSFgaGrant>().Remove(grant);
        await _context.SaveChangesAsync(cancellationToken);
        await _admin.RecordAuditAsync("machine_client.grant_removed", "admin", null, organizationId: subject.OrganizationId,
            data: new { clientId, grantId, grant.ResourceId, grant.RoleId }, cancellationToken: cancellationToken);
    }

    private async Task UpsertSeededMachineClientsCoreAsync(CancellationToken cancellationToken)
    {
        var seeds = _options.ClientSeeds.Where(x => x.MachineClient != null).ToArray();
        var keys = seeds.Select(x => x.ClientId.Trim()).ToHashSet(StringComparer.Ordinal);
        var now = DateTime.UtcNow;
        if (!IsFgaEnabled)
        {
            var authOnlyOrphans = await _context.Set<SqlOSClientApplication>()
                .Where(x => x.ConfigurationOwner == SqlOSConfigurationOwners.Code
                    && x.ConfigurationSourceKey != null
                    && x.MetadataJson != null
                    && x.MetadataJson.Contains(AuthOnlyMachineClientMarker)
                    && !keys.Contains(x.ConfigurationSourceKey))
                .ToListAsync(cancellationToken);
            foreach (var orphan in authOnlyOrphans)
            {
                if (orphan.ConfigurationOrphanedAt != null) continue;
                orphan.ConfigurationOrphanedAt = now;
                await _admin.RecordAuditAsync("configuration.orphaned", "system", "startup",
                    data: new { resourceType = "machine_client", clientId = orphan.ClientId, sourceKey = orphan.ConfigurationSourceKey }, cancellationToken: cancellationToken);
            }

            foreach (var seed in seeds)
            {
                var machine = seed.MachineClient!;
                if (machine.Grants.Count > 0)
                {
                    throw new InvalidOperationException("FGA grants require Fga.Enabled = true.");
                }

                var sourceKey = seed.ClientId.Trim();
                var client = await _context.Set<SqlOSClientApplication>().SingleOrDefaultAsync(x => x.ClientId == sourceKey, cancellationToken)
                    ?? throw new InvalidOperationException($"Machine client '{sourceKey}' has no reconciled OAuth client.");
                SqlOSConfigurationOwnershipPolicy.EnsureCodeOwnership(client.ConfigurationOwner, client.ConfigurationSourceKey, sourceKey, $"Machine client '{sourceKey}'");
                var organizationId = await ResolveOrganizationIdAsync(machine.OrganizationId, machine.OrganizationSlug, cancellationToken);
                var existingMetadata = ReadAuthOnlyMetadata(client.MetadataJson);
                if (existingMetadata.MachineClient
                    && !string.Equals(existingMetadata.OrganizationId, organizationId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Machine client '{sourceKey}' cannot move between organizations.");
                }

                _ = ResolveSeedSecretHash(machine, account: null);
                var primaryCredential = await _context.Set<SqlOSClientCredential>()
                    .SingleOrDefaultAsync(x => x.ClientApplicationId == client.Id
                        && x.ConfigurationOwner == SqlOSConfigurationOwners.Code
                        && x.ConfigurationSourceKey == "primary", cancellationToken);
                if (primaryCredential != null && primaryCredential.ExpiresAt != machine.ExpiresAt)
                {
                    primaryCredential.ExpiresAt = machine.ExpiresAt;
                }

                var fingerprint = SqlOSConfigurationOwnershipPolicy.Fingerprint(new
                {
                    sourceKey, organizationId, seed.Name, seed.Description, seed.Audience, seed.AllowedScopes, machine.ExpiresAt
                });
                var changed = !existingMetadata.MachineClient
                    || existingMetadata.ConfigurationFingerprint != fingerprint
                    || client.ConfigurationOrphanedAt != null;
                if (!changed) continue;

                client.MetadataJson = WriteAuthOnlyMetadata(organizationId, machine.ExpiresAt, fingerprint);
                client.LastReconciledAt = now;
                client.ConfigurationOrphanedAt = null;
                await _admin.RecordAuditAsync("configuration.reconciled", "system", "startup", organizationId: organizationId,
                    data: new { resourceType = "machine_client", clientId = sourceKey, subjectId = client.ClientId, owner = SqlOSConfigurationOwners.Code, fingerprint }, cancellationToken: cancellationToken);
            }

            await _context.SaveChangesAsync(cancellationToken);
            return;
        }

        var orphans = await _context.Set<SqlOSFgaServiceAccount>()
            .Where(x => x.ConfigurationOwner == SqlOSConfigurationOwners.Code && x.ConfigurationSourceKey != null && !keys.Contains(x.ConfigurationSourceKey))
            .ToListAsync(cancellationToken);
        foreach (var orphan in orphans)
        {
            if (orphan.ConfigurationOrphanedAt != null) continue;
            orphan.ConfigurationOrphanedAt = now;
            await _admin.RecordAuditAsync("configuration.orphaned", "system", "startup",
                data: new { resourceType = "machine_client", clientId = orphan.ClientId, sourceKey = orphan.ConfigurationSourceKey }, cancellationToken: cancellationToken);
        }

        foreach (var seed in seeds)
        {
            var machine = seed.MachineClient!;
            var sourceKey = seed.ClientId.Trim();
            var client = await _context.Set<SqlOSClientApplication>().SingleOrDefaultAsync(x => x.ClientId == sourceKey, cancellationToken)
                ?? throw new InvalidOperationException($"Machine client '{sourceKey}' has no reconciled OAuth client.");
            var organizationId = await ResolveOrganizationIdAsync(machine.OrganizationId, machine.OrganizationSlug, cancellationToken);
            var grants = await NormalizeGrantsAsync(machine.Grants, cancellationToken);
            var fingerprint = SqlOSConfigurationOwnershipPolicy.Fingerprint(new
            {
                sourceKey, organizationId, seed.Name, seed.Description, seed.Audience, seed.AllowedScopes, machine.ExpiresAt,
                Grants = grants.Select(x => new { x.ResourceId, x.RoleId, x.Description })
            });
            var account = await _context.Set<SqlOSFgaServiceAccount>().Include(x => x.Subject)
                .SingleOrDefaultAsync(x => x.ConfigurationSourceKey == sourceKey || x.ClientId == sourceKey, cancellationToken);
            if (account != null)
            {
                SqlOSConfigurationOwnershipPolicy.EnsureCodeOwnership(account.ConfigurationOwner, account.ConfigurationSourceKey, sourceKey, $"Machine client '{sourceKey}'");
                if (!string.Equals(account.Subject!.OrganizationId, organizationId, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Machine client '{sourceKey}' cannot move between organizations.");
            }

            var secretHash = ResolveSeedSecretHash(machine, account);
            var isNew = account == null;
            if (account == null)
            {
                var subject = new SqlOSFgaSubject
                {
                    Id = _crypto.GenerateId("sub"), SubjectTypeId = "service_account", OrganizationId = organizationId,
                    DisplayName = seed.Name, ExternalRef = sourceKey, CreatedAt = now, UpdatedAt = now
                };
                account = new SqlOSFgaServiceAccount
                {
                    Id = _crypto.GenerateId("sa"), SubjectId = subject.Id, Subject = subject, ClientId = sourceKey,
                    ClientSecretHash = secretHash, Description = seed.Description, ExpiresAt = machine.ExpiresAt,
                    ConfigurationOwner = SqlOSConfigurationOwners.Code, ConfigurationSourceKey = sourceKey, CreatedAt = now
                };
                _context.Set<SqlOSFgaSubject>().Add(subject);
                _context.Set<SqlOSFgaServiceAccount>().Add(account);
            }
            var marker = $"[sqlos-machine:{sourceKey}]";
            var old = await _context.Set<SqlOSFgaGrant>().Where(x => x.SubjectId == account.SubjectId && x.Description != null && x.Description.StartsWith(marker)).ToListAsync(cancellationToken);
            var desiredGrants = grants.Select(x => (x.ResourceId, x.RoleId, Description: $"{marker} {x.Description}".Trim()))
                .OrderBy(x => x.ResourceId, StringComparer.Ordinal).ThenBy(x => x.RoleId, StringComparer.Ordinal).ToArray();
            var currentGrants = old.Select(x => (x.ResourceId, x.RoleId, x.Description!))
                .OrderBy(x => x.ResourceId, StringComparer.Ordinal).ThenBy(x => x.RoleId, StringComparer.Ordinal).ToArray();
            var grantDrift = !desiredGrants.SequenceEqual(currentGrants);
            var changed = isNew || account.ConfigurationFingerprint != fingerprint || account.ConfigurationOrphanedAt != null
                || account.ClientSecretHash != secretHash || grantDrift;
            if (!changed) continue;

            account.Subject!.DisplayName = seed.Name;
            account.Description = seed.Description;
            account.ClientSecretHash = secretHash;
            account.ExpiresAt = machine.ExpiresAt;
            account.ConfigurationFingerprint = fingerprint;
            account.LastReconciledAt = now;
            account.ConfigurationOrphanedAt = null;
            account.UpdatedAt = now;
            // Emergency disable lives on the OAuth client DisabledAt flag. Do not
            // expire, revoke credentials, or otherwise mutate that runtime override here.

            _context.Set<SqlOSFgaGrant>().RemoveRange(old);
            AddGrants(account.SubjectId, grants, now, marker);
            await _admin.RecordAuditAsync("configuration.reconciled", "system", "startup", organizationId: organizationId,
                data: new { resourceType = "machine_client", clientId = sourceKey, subjectId = account.SubjectId, owner = SqlOSConfigurationOwners.Code, fingerprint }, cancellationToken: cancellationToken);
        }
        await _context.SaveChangesAsync(cancellationToken);
    }

    private string ResolveSeedSecretHash(SqlOSMachineClientSeedOptions machine, SqlOSFgaServiceAccount? account)
    {
        if ((machine.SecretResolver == null) == (machine.SecretHashResolver == null))
            throw new InvalidOperationException("Machine-client seeds require exactly one secret or secret-hash resolver.");
        if (machine.SecretHashResolver != null)
        {
            var hash = machine.SecretHashResolver()?.Trim();
            if (string.IsNullOrWhiteSpace(hash)) throw new InvalidOperationException("Machine-client secret hash resolution returned no value.");
            if (!IsSupportedPasswordHash(hash)) throw new InvalidOperationException("Machine-client secret hash resolution returned an unsupported PasswordHasher payload.");
            return hash;
        }
        var secret = machine.SecretResolver!()?.Trim();
        if (string.IsNullOrWhiteSpace(secret) || secret.Length is < 43 or > 256)
            throw new InvalidOperationException("Machine-client secret resolution must return 43 to 256 characters.");
        return account != null && _crypto.VerifyPassword(account.ClientSecretHash, secret) ? account.ClientSecretHash : _crypto.HashPassword(secret);
    }

    internal const string AuthOnlyMachineClientMarker = "\"MachineClient\":true";

    internal static string WriteAuthOnlyMetadata(string? organizationId, DateTime? expiresAt, string? configurationFingerprint = null)
        => JsonSerializer.Serialize(new SqlOSAuthOnlyMachineClientMetadata(true, organizationId, expiresAt, configurationFingerprint));

    internal static SqlOSAuthOnlyMachineClientMetadata ReadAuthOnlyMetadata(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)
            || !metadataJson.Contains(AuthOnlyMachineClientMarker, StringComparison.Ordinal))
        {
            return SqlOSAuthOnlyMachineClientMetadata.None;
        }

        try
        {
            return JsonSerializer.Deserialize<SqlOSAuthOnlyMachineClientMetadata>(metadataJson)
                ?? SqlOSAuthOnlyMachineClientMetadata.None;
        }
        catch (JsonException)
        {
            return SqlOSAuthOnlyMachineClientMetadata.None;
        }
    }

    private async Task<NormalizedCreate> NormalizeCreateAsync(SqlOSCreateMachineClientRequest request, bool fgaEnabled, CancellationToken cancellationToken)
    {
        var clientId = Require(request.ClientId, "Client ID is required.", 200);
        var displayName = Require(request.DisplayName, "Display name is required.", 200);
        var audience = Require(request.Audience, "Audience is required.", 500);
        var organizationId = await ResolveOrganizationIdAsync(request.OrganizationId, null, cancellationToken);
        var scopes = request.Scopes.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        if (scopes.Length == 0) throw new InvalidOperationException("At least one scope is required.");
        IReadOnlyList<SqlOSMachineClientGrantSeedOptions> grants;
        if (!fgaEnabled)
        {
            if (request.Grants.Count > 0)
            {
                throw new InvalidOperationException("FGA grants require Fga.Enabled = true.");
            }
            grants = [];
        }
        else
        {
            grants = await NormalizeGrantsAsync(request.Grants, cancellationToken);
        }
        return new(clientId, displayName, request.Description?.Trim(), audience, scopes, organizationId, request.ExpiresAt, grants);
    }

    private async Task<string?> ResolveOrganizationIdAsync(string? organizationId, string? organizationSlug, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(organizationId) && !string.IsNullOrWhiteSpace(organizationSlug))
            throw new InvalidOperationException("Specify an organization ID or slug, not both.");
        if (string.IsNullOrWhiteSpace(organizationId) && string.IsNullOrWhiteSpace(organizationSlug)) return null;
        var organization = await _context.Set<SqlOSOrganization>().AsNoTracking().SingleOrDefaultAsync(x =>
            !string.IsNullOrWhiteSpace(organizationId) ? x.Id == organizationId.Trim() : x.Slug == organizationSlug!.Trim(), cancellationToken);
        return organization?.Id ?? throw new InvalidOperationException("Organization not found.");
    }

    private async Task<IReadOnlyList<SqlOSMachineClientGrantSeedOptions>> NormalizeGrantsAsync(IEnumerable<SqlOSMachineClientGrantSeedOptions> grants, CancellationToken cancellationToken)
    {
        var normalized = grants.Select(x => new SqlOSMachineClientGrantSeedOptions(Require(x.ResourceId, "Grant resource is required.", 450), Require(x.RoleId, "Grant role is required.", 450), x.Description?.Trim()))
            .DistinctBy(x => (x.ResourceId, x.RoleId)).ToArray();
        var resourceIds = normalized.Select(x => x.ResourceId).Distinct().ToArray();
        var roleIds = normalized.Select(x => x.RoleId).Distinct().ToArray();
        if (await _context.Set<SqlOSFgaResource>().CountAsync(x => resourceIds.Contains(x.Id), cancellationToken) != resourceIds.Length) throw new InvalidOperationException("One or more grant resources do not exist.");
        if (await _context.Set<SqlOSFgaRole>().CountAsync(x => roleIds.Contains(x.Id), cancellationToken) != roleIds.Length) throw new InvalidOperationException("One or more grant roles do not exist.");
        return normalized;
    }

    private void AddGrants(string subjectId, IReadOnlyList<SqlOSMachineClientGrantSeedOptions> grants, DateTime now, string? marker)
    {
        foreach (var grant in grants) _context.Set<SqlOSFgaGrant>().Add(new SqlOSFgaGrant
        {
            Id = _crypto.GenerateId("grant"), SubjectId = subjectId, ResourceId = grant.ResourceId, RoleId = grant.RoleId,
            Description = marker == null ? grant.Description : $"{marker} {grant.Description}".Trim(), CreatedAt = now, UpdatedAt = now
        });
    }

    private SqlOSClientApplication CreateClient(NormalizedCreate request, DateTime now) => new()
    {
        Id = _crypto.GenerateId("cli"), ClientId = request.ClientId, Name = request.DisplayName, Description = request.Description,
        Audience = request.Audience, ClientType = "confidential", RegistrationSource = "admin", TokenEndpointAuthMethod = "client_secret_basic",
        GrantTypesJson = JsonSerializer.Serialize(new[] { SqlOSOAuthGrantTypes.ClientCredentials }), ResponseTypesJson = "[]", RequirePkce = false,
        AllowedScopesJson = JsonSerializer.Serialize(request.Scopes), RedirectUrisJson = "[]", IsActive = true,
        AccessMode = SqlOSApplicationAccessModes.AllOrganizations, CreatedAt = now
    };

    private async Task<SqlOSClientApplication> RequireAuthOnlyClientAsync(string clientId, CancellationToken cancellationToken)
    {
        var client = await _context.Set<SqlOSClientApplication>()
            .SingleOrDefaultAsync(x => x.ClientId == clientId, cancellationToken);
        if (client == null || !ReadAuthOnlyMetadata(client.MetadataJson).MachineClient)
        {
            throw new InvalidOperationException("Machine client not found.");
        }
        return client;
    }

    private async Task<(SqlOSClientApplication Client, SqlOSFgaServiceAccount Account, SqlOSFgaSubject Subject)> RequireAsync(string clientId, CancellationToken cancellationToken)
    {
        var account = await _context.Set<SqlOSFgaServiceAccount>().Include(x => x.Subject).SingleOrDefaultAsync(x => x.ClientId == clientId, cancellationToken)
            ?? throw new InvalidOperationException("Machine client not found.");
        var client = await _context.Set<SqlOSClientApplication>().SingleAsync(x => x.ClientId == clientId, cancellationToken);
        return (client, account, account.Subject!);
    }

    private static void EnsureDashboardOwned(string configurationOwner)
    {
        if (!string.Equals(configurationOwner, SqlOSConfigurationOwners.Dashboard, StringComparison.Ordinal))
            throw new InvalidOperationException("This machine client is code-owned. Change its seed and secret resolver instead.");
    }

    private static bool IsEmergencyDisabled(SqlOSClientApplication client)
        => client.DisabledAt != null
            && string.Equals(client.DisabledReason, EmergencyDisabledReason, StringComparison.Ordinal);

    private static SqlOSMachineClientDto ToAuthOnlyDto(SqlOSClientApplication client)
    {
        var metadata = ReadAuthOnlyMetadata(client.MetadataJson);
        var fingerprint = metadata.ConfigurationFingerprint ?? client.ConfigurationFingerprint;
        return new(
            client.ClientId,
            client.Name,
            client.Description,
            client.Audience,
            SqlOSAdminService.DeserializeJsonList(client.AllowedScopesJson),
            metadata.OrganizationId,
            metadata.ExpiresAt,
            client.LastSeenAt,
            client.IsActive && client.DisabledAt == null && (metadata.ExpiresAt == null || metadata.ExpiresAt > DateTime.UtcNow),
            client.ConfigurationOwner,
            client.ConfigurationSourceKey,
            client.ConfigurationOrphanedAt,
            0,
            SqlOSConfigurationOwnershipPolicy.ToDto(
                client.ConfigurationOwner,
                client.ConfigurationSourceKey,
                client.LastReconciledAt,
                fingerprint,
                client.ConfigurationOrphanedAt),
            IsEmergencyDisabled(client),
            client.DisabledReason);
    }

    private async Task<SqlOSMachineClientDto> ToDtoAsync(
        SqlOSClientApplication client,
        SqlOSFgaServiceAccount account,
        SqlOSFgaSubject subject,
        CancellationToken cancellationToken)
    {
        var grantCount = await _context.Set<SqlOSFgaGrant>().CountAsync(x => x.SubjectId == subject.Id, cancellationToken);
        return ToDto(client, account, subject, grantCount);
    }

    private static SqlOSMachineClientDto ToDto(SqlOSClientApplication client, SqlOSFgaServiceAccount account, SqlOSFgaSubject subject, int grantCount)
        => new(client.ClientId, subject.DisplayName, account.Description, client.Audience, SqlOSAdminService.DeserializeJsonList(client.AllowedScopesJson), subject.OrganizationId,
            account.ExpiresAt, account.LastUsedAt, client.IsActive && client.DisabledAt == null && (account.ExpiresAt == null || account.ExpiresAt > DateTime.UtcNow),
            account.ConfigurationOwner, account.ConfigurationSourceKey, account.ConfigurationOrphanedAt, grantCount,
            SqlOSConfigurationOwnershipPolicy.ToDto(
                account.ConfigurationOwner,
                account.ConfigurationSourceKey,
                account.LastReconciledAt,
                account.ConfigurationFingerprint,
                account.ConfigurationOrphanedAt),
            IsEmergencyDisabled(client),
            client.DisabledReason);

    private static string GenerateSecret() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(48));
    private static bool IsSupportedPasswordHash(string hash)
    {
        try
        {
            var payload = Convert.FromBase64String(hash);
            return payload.Length >= 13 && payload[0] is 0x00 or 0x01;
        }
        catch (FormatException)
        {
            return false;
        }
    }
    private static string Require(string? value, string message, int max)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrWhiteSpace(normalized)) throw new InvalidOperationException(message);
        if (normalized.Length > max) throw new InvalidOperationException($"{message} Maximum length is {max}.");
        return normalized;
    }

    private sealed record NormalizedCreate(string ClientId, string DisplayName, string? Description, string Audience, IReadOnlyList<string> Scopes, string? OrganizationId, DateTime? ExpiresAt, IReadOnlyList<SqlOSMachineClientGrantSeedOptions> Grants);
}

public sealed record SqlOSCreateMachineClientRequest(string ClientId, string DisplayName, string? Description, string Audience, IReadOnlyList<string> Scopes, string? OrganizationId, DateTime? ExpiresAt, IReadOnlyList<SqlOSMachineClientGrantSeedOptions> Grants);
public sealed record SqlOSMachineClientGrantRequest(string ResourceId, string RoleId, string? Description = null);
public sealed record SqlOSMachineClientDto(
    string ClientId,
    string DisplayName,
    string? Description,
    string Audience,
    IReadOnlyList<string> Scopes,
    string? OrganizationId,
    DateTime? ExpiresAt,
    DateTime? LastUsedAt,
    bool Ready,
    string ConfigurationOwner,
    string? ConfigurationSourceKey,
    DateTime? ConfigurationOrphanedAt,
    int GrantCount,
    SqlOSConfigurationOwnershipDto Ownership,
    bool EmergencyDisabled,
    string? DisabledReason);
public sealed record SqlOSMachineClientCreated(SqlOSMachineClientDto Client, string ClientSecret);
public sealed record SqlOSMachineClientValidation(bool Valid, string Status);

internal sealed record SqlOSAuthOnlyMachineClientMetadata(
    bool MachineClient,
    string? OrganizationId,
    DateTime? ExpiresAt,
    string? ConfigurationFingerprint = null)
{
    public static readonly SqlOSAuthOnlyMachineClientMetadata None = new(false, null, null, null);
}
