using Microsoft.EntityFrameworkCore;
using SqlOS.Configuration;
using SqlOS.AuthServer.Configuration;
using SqlOS.Calendar.Configuration;
using SqlOS.Database;
using SqlOS.Email.Configuration;
using SqlOS.Fga.Configuration;

namespace SqlOS.Extensions;

public static class ModelBuilderExtensions
{
    /// <summary>
    /// Registers SqlOS auth server and FGA EF models.
    /// </summary>
    public static ModelBuilder UseSqlOS(this ModelBuilder modelBuilder, Type? contextType = null, string? providerName = null)
    {
        var activeOptions = SqlOSModelContext.CurrentOptions;
        var authOptions = activeOptions?.AuthServer ?? new SqlOSAuthServerOptions();
        var fgaOptions = activeOptions?.Fga ?? new SqlOSFgaOptions();

        SqlOSAuthServerModelConfiguration.Configure(modelBuilder, authOptions, providerName);
        SqlOSEmailModelConfiguration.Configure(modelBuilder, authOptions.Schema, providerName);
        SqlOSCalendarModelConfiguration.Configure(modelBuilder, authOptions.Schema);
        if (fgaOptions.Enabled)
        {
            SqlOSFgaModelConfiguration.Configure(modelBuilder, fgaOptions, contextType);
        }
        if (SqlOSDatabase.IsPostgreSql(providerName))
        {
            SqlOSDatabase.EnablePostgreSqlTimestampCompatibility();
            var sqlosAssembly = typeof(SqlOSDatabase).Assembly;
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                if (entityType.ClrType.Assembly != sqlosAssembly)
                {
                    continue;
                }

                foreach (var property in entityType.GetProperties())
                {
                    if (property.ClrType == typeof(DateTime) || property.ClrType == typeof(DateTime?))
                    {
                        property.SetColumnType("timestamp without time zone");
                    }
                }
            }
        }

        return modelBuilder;
    }
}
