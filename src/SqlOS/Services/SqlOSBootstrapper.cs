using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SqlOS.Configuration;
using SqlOS.AuthServer.Services;
using SqlOS.Email.Services;
using SqlOS.Fga;
using SqlOS.Fga.Interfaces;
using SqlOS.Fga.Services;

namespace SqlOS.Services;

public sealed class SqlOSBootstrapper
{
    private readonly SqlOSOptions _options;
    private readonly SqlOSSchemaInitializer _authSchemaInitializer;
    private readonly SqlOSCryptoService _cryptoService;
    private readonly SqlOSAdminService _adminService;
    private readonly SqlOSMachineClientAdminService _machineClients;
    private readonly SqlOSSettingsService _settingsService;
    private readonly SqlOSEmailAdminService _emailAdminService;
    private readonly SqlOSFgaSchemaInitializer? _fgaSchemaInitializer;
    private readonly SqlOSFgaFunctionInitializer? _fgaFunctionInitializer;
    private readonly SqlOSFgaHierarchyValidator? _fgaHierarchyValidator;
    private readonly SqlOSFgaSeedService? _fgaSeedService;
    private readonly ISqlOSFgaDbContext? _fgaContext;
    private readonly SqlOSOrganizationDomainService? _organizationDomains;
    private readonly ILogger<SqlOSBootstrapper> _logger;

    public SqlOSBootstrapper(
        IOptions<SqlOSOptions> options,
        SqlOSSchemaInitializer authSchemaInitializer,
        SqlOSCryptoService cryptoService,
        SqlOSAdminService adminService,
        SqlOSMachineClientAdminService machineClients,
        SqlOSSettingsService settingsService,
        SqlOSEmailAdminService emailAdminService,
        SqlOSFgaSchemaInitializer fgaSchemaInitializer,
        SqlOSFgaFunctionInitializer fgaFunctionInitializer,
        SqlOSFgaHierarchyValidator fgaHierarchyValidator,
        SqlOSFgaSeedService fgaSeedService,
        ISqlOSFgaDbContext fgaContext,
        ILogger<SqlOSBootstrapper> logger)
        : this(
            options,
            authSchemaInitializer,
            cryptoService,
            adminService,
            machineClients,
            settingsService,
            emailAdminService,
            logger,
            fgaSchemaInitializer,
            fgaFunctionInitializer,
            fgaHierarchyValidator,
            fgaSeedService,
            fgaContext)
    {
    }

    [ActivatorUtilitiesConstructor]
    public SqlOSBootstrapper(
        IOptions<SqlOSOptions> options,
        SqlOSSchemaInitializer authSchemaInitializer,
        SqlOSCryptoService cryptoService,
        SqlOSAdminService adminService,
        SqlOSMachineClientAdminService machineClients,
        SqlOSSettingsService settingsService,
        SqlOSEmailAdminService emailAdminService,
        ILogger<SqlOSBootstrapper> logger,
        SqlOSFgaSchemaInitializer? fgaSchemaInitializer = null,
        SqlOSFgaFunctionInitializer? fgaFunctionInitializer = null,
        SqlOSFgaHierarchyValidator? fgaHierarchyValidator = null,
        SqlOSFgaSeedService? fgaSeedService = null,
        ISqlOSFgaDbContext? fgaContext = null,
        SqlOSOrganizationDomainService? organizationDomains = null)
    {
        _options = options.Value;
        _authSchemaInitializer = authSchemaInitializer;
        _cryptoService = cryptoService;
        _adminService = adminService;
        _machineClients = machineClients;
        _settingsService = settingsService;
        _emailAdminService = emailAdminService;
        _fgaSchemaInitializer = fgaSchemaInitializer;
        _fgaFunctionInitializer = fgaFunctionInitializer;
        _fgaHierarchyValidator = fgaHierarchyValidator;
        _fgaSeedService = fgaSeedService;
        _fgaContext = fgaContext;
        _organizationDomains = organizationDomains;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Initializing SqlOS...");

        await _authSchemaInitializer.EnsureSchemaAsync(cancellationToken);
        await _cryptoService.EnsureActiveSigningKeyAsync(cancellationToken);
        await _settingsService.EnsureDefaultSettingsAsync(cancellationToken);
        await _settingsService.EnsureDefaultAuthPageSettingsAsync(cancellationToken);
        await _settingsService.EnsureDefaultMfaSettingsAsync(cancellationToken);
        await _settingsService.UpsertSeededAuthPageSettingsAsync(cancellationToken);
        await _settingsService.UpsertSeededAuthEmailSettingsAsync(cancellationToken);
        await _settingsService.UpsertSeededMfaSettingsAsync(cancellationToken);
        await _emailAdminService.EnsureBuiltInTemplatesAsync(cancellationToken);

        if (_options.Fga.Enabled)
        {
            // Application access seeds may reference FGA groups, service accounts, agents, and roles.
            // Make those stable principals available before client policy reconciliation.
            if (_fgaSchemaInitializer != null)
            {
                await _fgaSchemaInitializer.EnsureSchemaAsync(cancellationToken);
            }

            if (_options.Fga.InitializeFunctions && _fgaFunctionInitializer != null)
            {
                await _fgaFunctionInitializer.EnsureFunctionsExistAsync(cancellationToken);
            }

            // Log indexes that got no page order, and fill the entry table of a new page order whose application table has rows.
            if (_fgaContext is DbContext fgaDbContext)
            {
                await SqlOSFgaPageOrderMaintenance.ReconcileAsync(fgaDbContext, _logger, cancellationToken);
            }

            if (_options.Fga.SeedCoreData && _fgaSeedService != null)
            {
                await _fgaSeedService.SeedCoreAsync(cancellationToken);
            }

            if (_options.Fga.StartupSeedData != null && _fgaSeedService != null)
            {
                await _fgaSeedService.SeedAuthorizationDataAsync(_options.Fga.StartupSeedData, cancellationToken);
            }
        }

        // Organizations come first: the connection seeds below refer to them by slug.
        await _adminService.UpsertSeededOrganizationsAsync(cancellationToken);
        if (_organizationDomains != null)
        {
            await _organizationDomains.ReconcileSeededDomainsAsync(cancellationToken);
        }

        await _adminService.UpsertSeededClientsAsync(cancellationToken);
        await _adminService.UpsertSeededScopeDisplayNamesAsync(cancellationToken);
        await _machineClients.UpsertSeededMachineClientsAsync(cancellationToken);
        await _machineClients.MigrateLegacyClientCredentialsAsync(cancellationToken);
        await _adminService.UpsertSeededOidcConnectionsAsync(cancellationToken);
        await _adminService.UpsertSeededSamlConnectionsAsync(cancellationToken);
        await _adminService.UpsertSeededScimConnectionsAsync(cancellationToken);
        await _adminService.BackfillScimDirectoryGroupsAsync(cancellationToken);
        await _adminService.CleanupExpiredScimOperationCommitsAsync(cancellationToken);
        await _adminService.CleanupExpiredTemporaryTokensAsync(cancellationToken);
        await _adminService.CleanupExpiredEmailOtpChallengesAsync(cancellationToken);
        await _adminService.CleanupExpiredPhoneOtpChallengesAsync(cancellationToken);
        await _adminService.CleanupExpiredRefreshTokensAsync(cancellationToken);
        await _adminService.CleanupStaleDynamicClientsAsync(cancellationToken);

        await _adminService.ReconcileDisabledScimManagedGrantsAsync(cancellationToken);

        if (_options.Fga.Enabled && _fgaHierarchyValidator != null)
        {
            await _fgaHierarchyValidator.ValidateExistingDataAsync(cancellationToken);
        }

        _logger.LogInformation("SqlOS initialization complete.");
    }
}
