using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SqlOS.AuthServer.Interfaces;
using SqlOS.Configuration;
using SqlOS.Fga.Models;

namespace SqlOS.Database;

/// <summary>
/// Propagates <see cref="SqlOSOptions"/> into EF Core model building and model-cache keys so
/// <c>modelBuilder.UseSqlOS(...)</c> automatically honors <c>options.Fga.Enabled</c> without
/// changing <c>OnModelCreating</c> signatures or colliding model cache entries across in-process
/// hosts sharing the same <see cref="DbContext"/> type.
/// </summary>
internal static class SqlOSModelContext
{
    private static readonly AsyncLocal<SqlOSOptions?> ActiveOptions = new();

    public static SqlOSOptions? CurrentOptions => ActiveOptions.Value;

    public static IDisposable Push(SqlOSOptions? options)
    {
        var previous = ActiveOptions.Value;
        ActiveOptions.Value = options;
        return new Scope(previous);
    }

    public static bool TryGetOptions(DbContext context, out SqlOSOptions options)
    {
        IDbContextOptions? dbOptions;
        try
        {
            dbOptions = context.GetService<IDbContextOptions>();
        }
        catch (InvalidOperationException)
        {
            options = null!;
            return false;
        }

        if (dbOptions.FindExtension<SqlOSDbContextOptionsExtension>() is { } extension)
        {
            options = extension.Options;
            return true;
        }

        var applicationServices = dbOptions.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider;
        if (applicationServices?.GetService<IOptions<SqlOSOptions>>()?.Value is { } resolved)
        {
            options = resolved;
            return true;
        }

        options = null!;
        return false;
    }

    public static bool IsRuntimeFgaEnabled(ISqlOSAuthServerDbContext context)
    {
        if (context is not DbContext db)
        {
            return false;
        }

        if (TryGetOptions(db, out var options) && !options.Fga.Enabled)
        {
            return false;
        }

        return db.Model.FindEntityType(typeof(SqlOSFgaServiceAccount)) != null;
    }

    public static (bool FgaEnabled, string AuthSchema, string FgaSchema, int MaxHierarchyDepth) GetCacheKey(DbContext context)
    {
        if (TryGetOptions(context, out var options))
        {
            return (
                options.Fga.Enabled,
                options.AuthServer.Schema,
                options.Fga.Schema,
                options.Fga.Enabled ? options.Fga.MaxResourceHierarchyDepth : 0);
        }

        return (true, "dbo", "dbo", 10);
    }

    public static void ConfigureDbContextOptions(DbContextOptionsBuilder builder, SqlOSOptions options)
    {
        ((IDbContextOptionsBuilderInfrastructure)builder).AddOrUpdateExtension(
            new SqlOSDbContextOptionsExtension(options));
        builder.ReplaceService<IModelCacheKeyFactory, SqlOSModelCacheKeyFactory>();
        builder.ReplaceService<IModelCustomizer, SqlOSModelCustomizer>();
    }

    private sealed class Scope(SqlOSOptions? previous) : IDisposable
    {
        public void Dispose() => ActiveOptions.Value = previous;
    }
}

internal sealed class SqlOSDbContextOptionsExtension : IDbContextOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;

    public SqlOSDbContextOptionsExtension(SqlOSOptions options)
    {
        Options = options;
    }

    public SqlOSOptions Options { get; }

    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services)
    {
    }

    public void Validate(IDbContextOptions options)
    {
    }

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension)
        : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => string.Empty;

        public override int GetServiceProviderHashCode() => 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other)
            => other is ExtensionInfo;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
        {
            debugInfo["SqlOS:Extension"] = "1";
        }
    }
}

internal sealed class SqlOSModelCacheKeyFactory : ModelCacheKeyFactory
{
    public SqlOSModelCacheKeyFactory(ModelCacheKeyFactoryDependencies dependencies)
        : base(dependencies)
    {
    }

    public override object Create(DbContext context, bool designTime)
        => (base.Create(context, designTime), SqlOSModelContext.GetCacheKey(context));
}

internal sealed class SqlOSModelCustomizer : RelationalModelCustomizer
{
    public SqlOSModelCustomizer(ModelCustomizerDependencies dependencies)
        : base(dependencies)
    {
    }

    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        SqlOSModelContext.TryGetOptions(context, out var options);
        using var _ = SqlOSModelContext.Push(options);
        base.Customize(modelBuilder, context);
    }
}
