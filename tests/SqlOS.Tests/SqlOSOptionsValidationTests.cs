using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SqlOS.AuthServer.Configuration;
using SqlOS.AuthServer.Interfaces;
using SqlOS.AuthServer.Services;
using SqlOS.Configuration;
using SqlOS.Email.Configuration;
using SqlOS.Email.Interfaces;
using SqlOS.Email.Services;
using SqlOS.Extensions;
using SqlOS.Tests.Infrastructure;

namespace SqlOS.Tests;

[TestClass]
public sealed class SqlOSOptionsValidationTests
{
    [DataTestMethod]
    [DataRow("host-without-from", "*FromAddress is required when Smtp.Host is set*")]
    [DataRow("from-without-provider", "*requires FromAddress together with either Smtp.Host or AzureCommunicationServicesConnectionString*")]
    [DataRow("login-without-host", "*Smtp.Host is required when Smtp.Username or Smtp.Password is set*")]
    [DataRow("username-without-password", "*requires both Smtp.Username and Smtp.Password when either is set*")]
    [DataRow("login-without-tls", "*Smtp.RequireTls must stay on when Smtp.Username is set*")]
    [DataRow("both-providers", "*accepts Smtp.Host or AzureCommunicationServicesConnectionString, not both*")]
    [DataRow("bad-port", "*Smtp.Port must be between 1 and 65535*")]
    [DataRow("bad-timeout", "*Smtp.Timeout must be greater than zero*")]
    public void AddSqlOS_Throws_WhenSmtpSettingsAreIncomplete(string problem, string message)
    {
        // The two places that send email share one set of rules.
        Action transactional = () => new ServiceCollection().AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
            options.ConfigureEmail(email => email.FromAddress = Break(email.Smtp, value => email.AzureCommunicationServicesConnectionString = value)));
        Action signIn = () => new ServiceCollection().AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
            options.AuthServer.ConfigureEmailOtp(email => email.FromAddress = Break(email.Smtp, value => email.AzureCommunicationServicesConnectionString = value)));

        transactional.Should().Throw<InvalidOperationException>().WithMessage(message);
        signIn.Should().Throw<InvalidOperationException>().WithMessage(message);

        string? Break(SqlOSSmtpOptions smtp, Action<string> setAzure)
        {
            smtp.Host = "smtp.example.com";
            smtp.Username = "user";
            smtp.Password = "password";
            switch (problem)
            {
                case "host-without-from": return null;
                case "from-without-provider": smtp.Host = smtp.Username = smtp.Password = null; break;
                case "login-without-host": smtp.Host = null; return null;
                case "username-without-password": smtp.Password = null; break;
                case "login-without-tls": smtp.RequireTls = false; break;
                case "both-providers": setAzure("endpoint=https://example.communication.azure.com/;accesskey=a2V5"); break;
                case "bad-port": smtp.Port = 0; break;
                case "bad-timeout": smtp.Timeout = TimeSpan.Zero; break;
            }

            return "hello@example.com";
        }
    }

    [TestMethod]
    public void AddSqlOS_UsesTheSmtpSenders_WhenSmtpIsConfigured()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TestSqlOSInMemoryDbContext>(options => options.UseInMemoryDatabase("smtp-senders"));
        services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.ConfigureEmail(email => { email.Smtp.Host = "smtp.example.com"; email.FromAddress = "hello@example.com"; });
            options.AuthServer.ConfigureEmailOtp(email => { email.Smtp.Host = "smtp.example.com"; email.FromAddress = "hello@example.com"; });
        });
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ISqlOSEmailSender>().Should().BeOfType<SqlOSSmtpEmailSender>().Which.IsConfigured.Should().BeTrue();
        provider.GetRequiredService<ISqlOSAuthEmailSender>().Should().BeOfType<SqlOSSmtpAuthEmailSender>().Which.IsConfigured.Should().BeTrue();

        // These two make a sender of their own.
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<SqlOSDeviceAuthorizationService>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<SqlOSSamlService>().Should().NotBeNull();
    }

    [TestMethod]
    public void AddSqlOS_KeepsTheAzureSenders_WhenSmtpIsNotConfigured()
    {
        var services = new ServiceCollection();
        services.AddSqlOS<TestSqlOSInMemoryDbContext>(_ => { });
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ISqlOSEmailSender>().Should().BeOfType<SqlOSDefaultEmailSender>();
        provider.GetRequiredService<ISqlOSAuthEmailSender>().Should().BeOfType<SqlOSAcsAuthEmailSender>();
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenDashboardPasswordModeHasNoPassword()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.Dashboard.AuthMode = SqlOSDashboardAuthMode.Password;
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Dashboard.Password is required when Dashboard.AuthMode is Password.*");
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenPublicOriginIncludesPath()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.PublicOrigin = "https://app.example.com/root";
            options.AuthServer.Issuer = "https://app.example.com/sqlos/auth";
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*AuthServer.PublicOrigin must be an origin only, without a path.*");
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenIssuerDoesNotMatchPublicOriginAndBasePath()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.PublicOrigin = "https://app.example.com";
            options.AuthServer.Issuer = "https://app.example.com/not-sqlos/auth";
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*AuthServer.Issuer must be 'https://app.example.com/sqlos/auth' when AuthServer.PublicOrigin is set.*");
    }

    [DataTestMethod]
    [DataRow("issuer")]
    [DataRow("public-origin")]
    [DataRow("single-application")]
    public void AddSqlOS_Throws_WhenTrustedAuthorityIncludesUserInformation(string source)
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            if (source == "issuer")
            {
                options.AuthServer.Issuer = "https://trusted.example@attacker.example/sqlos/auth";
            }
            else if (source == "public-origin")
            {
                options.AuthServer.PublicOrigin = "https://trusted.example@attacker.example";
                options.AuthServer.Issuer = "https://trusted.example@attacker.example/sqlos/auth";
            }
            else
            {
                options.UseSingleApplication("Acme", application =>
                    application.Origin = "https://trusted.example@attacker.example");
            }
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*cannot include user information.*");
    }

    [DataTestMethod]
    [DataRow("/")]
    [DataRow("sqlos/scim/v2")]
    [DataRow("/sqlos/scim/v2?tenant=acme")]
    [DataRow("/sqlos/auth/scim")]
    [DataRow("/SQLos/Auth/scim")]
    [DataRow("/sqlos/admin/auth/api/scim")]
    public void AddSqlOS_Throws_WhenScimBasePathIsUnsafe(string path)
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.EnableScim = true;
            options.AuthServer.ScimBasePath = path;
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*AuthServer.ScimBasePath*");
    }

    [TestMethod]
    public void AddSqlOS_AllowsHeadlessApiBasePathWithoutBuildUiUrl()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.Headless.HeadlessApiBasePath = "/sqlos/auth/custom-headless";
        });

        act.Should().NotThrow();
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenHeadlessApiBasePathIsSetButHeadlessApiIsDisabled()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.Headless.EnableApi = false;
            options.AuthServer.Headless.HeadlessApiBasePath = "/sqlos/auth/custom-headless";
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*AuthServer.Headless.HeadlessApiBasePath requires AuthServer.Headless.EnableApi.*");
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenScopeDisplaySeedsContainDuplicateScopes()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.SeedScopeDisplayName("todo:read", "Read your tasks");
            options.AuthServer.SeedScopeDisplayName("todo:read", "Read tasks again");
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*AuthServer scope display seeds contain duplicate scope 'todo:read'.*");
    }

    [TestMethod]
    public void AddSqlOS_AllowsDistinctScopeDisplaySeedScopes_ComparedOrdinally()
    {
        var services = new ServiceCollection();

        // Scope policy compares ordinally, so scopes differing only by case are distinct.
        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.SeedScopeDisplayName("todo:read", "Read your tasks");
            options.AuthServer.SeedScopeDisplayName("TODO:READ", "Shouting variant");
        });

        act.Should().NotThrow();
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenScopeDisplaySeedScopeExceedsColumnLength()
    {
        var services = new ServiceCollection();
        var overlongScope = new string('s', 201);

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
            options.AuthServer.SeedScopeDisplayName(overlongScope, "Too long"));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*cannot exceed 200 characters.*");
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenScopeDisplaySeedIsMissingDisplayName()
    {
        var services = new ServiceCollection();

        // Configuration-bound seeds bypass the SeedScopeDisplayName helper, so the
        // validator must reject a missing display name itself.
        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
            options.AuthServer.ScopeDisplaySeeds.Add(new SqlOSScopeDisplaySeedOptions
            {
                Scope = "todo:read",
                DisplayName = "   "
            }));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*AuthServer scope display seed 'todo:read' requires a display name.*");
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenScopeDisplaySeedDisplayNameExceedsColumnLength()
    {
        var services = new ServiceCollection();
        var overlongDisplayName = new string('d', 201);

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
            options.AuthServer.SeedScopeDisplayName("todo:read", overlongDisplayName));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*AuthServer scope display seed 'todo:read' display name cannot exceed 200 characters.*");
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenScopeDisplaySeedDescriptionExceedsColumnLength()
    {
        var services = new ServiceCollection();
        var overlongDescription = new string('d', 1001);

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
            options.AuthServer.SeedScopeDisplayName("todo:read", "Read your tasks", overlongDescription));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*AuthServer scope display seed 'todo:read' description cannot exceed 1000 characters.*");
    }

    [TestMethod]
    public void AddSqlOS_AllowsValidHostedConfiguration()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.PublicOrigin = "https://app.example.com";
            options.AuthServer.Issuer = "https://app.example.com/sqlos/auth";
            options.Dashboard.AuthMode = SqlOSDashboardAuthMode.Password;
            options.Dashboard.Password = "test-password";
        });

        act.Should().NotThrow();
    }

    [TestMethod]
    public void AddSqlOS_RejectsNonPositiveFgaHierarchyDepth()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
            options.Fga.MaxResourceHierarchyDepth = 0);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Fga.MaxResourceHierarchyDepth must be greater than zero.*");
    }

    [TestMethod]
    public void AddSqlOS_RejectsFgaHierarchyDepthBeyondSqlServerLimit()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
            options.Fga.MaxResourceHierarchyDepth = 101);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage(
                "*Fga.MaxResourceHierarchyDepth cannot exceed 100, "
                + "the SQL Server recursive CTE limit used by FGA list authorization.*");
    }

    [DataTestMethod]
    [DataRow("default-src 'self'; script-src 'self'")]
    [DataRow("default-src 'self'; script-src 'nonce-{nonce}'; style-src 'self'")]
    [DataRow("default-src 'self'; script-src 'self' 'unsafe-inline' 'nonce-{nonce}'; style-src 'nonce-{nonce}'")]
    [DataRow("default-src 'self'; script-src 'self' 'nonce-{nonce}'; style-src 'unsafe-inline' 'nonce-{nonce}'")]
    [DataRow("default-src 'self'; script-src 'nonce-{nonce}'; frame-ancestors https://example.test")]
    [DataRow("default-src 'self'; script-src 'nonce-{nonce}'\r\nX-Test: injected")]
    public void AddSqlOS_RejectsUnsafeBrowserSecurityPolicy(string policy)
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
            options.BrowserSecurity.ContentSecurityPolicy = policy);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*BrowserSecurity.ContentSecurityPolicy*");
    }

    [TestMethod]
    public void AddSqlOS_SingleApplicationOriginDerivesIssuerWithoutPublicOriginSetup()
    {
        var services = new ServiceCollection();

        services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
            options.UseSingleApplication("Acme", application =>
                application.Origin = "http://localhost:5050"));

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<SqlOSAuthServerOptions>>().Value;
        options.PublicOrigin.Should().BeNull();
        options.Issuer.Should().Be("http://localhost:5050/sqlos/auth");
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenSigningKeyCleanupIsShorterThanJwksGrace()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.DefaultSigningKeyGraceWindowDays = 7;
            options.AuthServer.DefaultSigningKeyRetiredCleanupDays = 6;
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*DefaultSigningKeyRetiredCleanupDays must be at least DefaultSigningKeyGraceWindowDays*");
    }

    [TestMethod]
    public void AddSqlOS_RegistersTransactionalEmailService()
    {
        var services = new ServiceCollection();

        services.AddSqlOS<TestSqlOSInMemoryDbContext>();

        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(ISqlOSTransactionalEmailService));
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(ISqlOSEmailSender));
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenDashboardLoginThrottlingWindowIsNotPositive()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.Dashboard.LoginThrottling.Window = TimeSpan.Zero;
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Dashboard.LoginThrottling.Window must be greater than zero.*");
    }

    [TestMethod]
    public void AddSqlOS_AllowsValidHeadlessConfiguration()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.PublicOrigin = "https://app.example.com";
            options.AuthServer.Issuer = "https://app.example.com/sqlos/auth";
            options.AuthServer.UseHeadlessAuthPage(headless =>
            {
                headless.HeadlessApiBasePath = "/sqlos/auth/custom-headless";
                headless.BuildUiUrl = _ => "https://app.example.com/auth/authorize";
            });
        });

        act.Should().NotThrow();
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenCimdDefaultCacheTtlIsNotPositive()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.ClientRegistration.Cimd.DefaultCacheTtl = TimeSpan.Zero;
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*AuthServer.ClientRegistration.Cimd.DefaultCacheTtl must be greater than zero.*");
    }

    [TestMethod]
    public void AddSqlOS_AllowsPortableCimdWithoutHostAllowlist()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.EnablePortableMcpClients();
        });

        act.Should().NotThrow();
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenAccessTokenValidationIntervalsAreNegative()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.AccessTokenValidationSigningKeyCacheTtl = TimeSpan.FromSeconds(-1);
            options.AuthServer.AccessTokenValidationLastSeenDebounceInterval = TimeSpan.FromSeconds(-1);
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*AuthServer.AccessTokenValidationSigningKeyCacheTtl must be zero or greater.*")
            .WithMessage("*AuthServer.AccessTokenValidationLastSeenDebounceInterval must be zero or greater.*");
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenDcrRateLimitWindowIsNotPositive()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.ClientRegistration.Dcr.RateLimitWindow = TimeSpan.Zero;
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*AuthServer.ClientRegistration.Dcr.RateLimitWindow must be greater than zero.*");
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenDcrScopeCeilingsAreNotPositive()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.ClientRegistration.Dcr.MaxScopeCount = 0;
            options.AuthServer.ClientRegistration.Dcr.MaxScopeLength = 0;
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*AuthServer.ClientRegistration.Dcr.MaxScopeCount must be greater than zero.*")
            .WithMessage("*AuthServer.ClientRegistration.Dcr.MaxScopeLength must be greater than zero.*");
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenOpenIdProviderIdTokenLifetimeIsNotPositive()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.ConfigureOpenIdProvider(provider => provider.IdTokenLifetime = TimeSpan.Zero);
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*OpenIdProvider.IdTokenLifetime must be positive*");
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenOpenIdProviderIdTokenLifetimeExceedsSigningKeyGraceWindow()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.AuthServer.DefaultSigningKeyGraceWindowDays = 7;
            options.AuthServer.ConfigureOpenIdProvider(provider =>
                provider.IdTokenLifetime = TimeSpan.FromDays(8));
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*OpenIdProvider.IdTokenLifetime must not exceed the DefaultSigningKeyGraceWindowDays JWKS grace window*");
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenCalendarConnectSessionLifetimeIsNotPositive()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.Calendar.ConnectSessionLifetime = TimeSpan.Zero;
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Calendar.ConnectSessionLifetime must be greater than zero.*");
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenCalendarSyncWindowsAreInvalid()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.Calendar.AccessTokenRefreshSkew = TimeSpan.FromSeconds(-1);
            options.Calendar.SyncWindowPastDays = -1;
            options.Calendar.SyncWindowFutureDays = 0;
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Calendar.AccessTokenRefreshSkew must be zero or greater.*")
            .WithMessage("*Calendar.SyncWindowPastDays must be zero or greater.*")
            .WithMessage("*Calendar.SyncWindowFutureDays must be greater than zero.*");
    }

    [TestMethod]
    public void AddSqlOS_Throws_WhenCalendarSchedulerIsMisconfigured()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.ConfigureCalendar(calendar => calendar.ConfigureSyncScheduler(scheduler =>
            {
                scheduler.Interval = TimeSpan.Zero;
                scheduler.SyncEvery = TimeSpan.Zero;
                scheduler.MaxConnectionsPerRun = 0;
            }));
        });

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Calendar.SyncScheduler.Interval must be greater than zero.*")
            .WithMessage("*Calendar.SyncScheduler.SyncEvery must be greater than zero.*")
            .WithMessage("*Calendar.SyncScheduler.MaxConnectionsPerRun must be greater than zero.*");
    }

    [TestMethod]
    public void AddSqlOS_Allows_DisabledCalendarSchedulerWithInvalidIntervals()
    {
        var services = new ServiceCollection();

        Action act = () => services.AddSqlOS<TestSqlOSInMemoryDbContext>(options =>
        {
            options.ConfigureCalendar(calendar => calendar.ConfigureSyncScheduler(scheduler =>
            {
                scheduler.Enabled = false;
                scheduler.Interval = TimeSpan.Zero;
            }));
        });

        act.Should().NotThrow();
    }
}
