using Kairo.Storage.SqlServer;
using Microsoft.Extensions.DependencyInjection;

namespace Kairo;

/// <summary>Registers the SQL Server storage.</summary>
public static class SqlServerKairoBuilderExtensions
{
    /// <summary>
    /// Stores jobs in SQL Server 2014 or later, or Azure SQL. The tables are created in the "kairo" schema
    /// on first use, unless <see cref="SqlServerStorageOptions.AutoMigrate"/> is turned off.
    /// </summary>
    /// <remarks>
    /// SQL Server has no notifications like PostgreSQL's LISTEN/NOTIFY: workers of other servers find new
    /// jobs on their next poll (<see cref="KairoOptions.PollInterval"/>), while jobs created in this process
    /// wake its workers at once.
    /// </remarks>
    public static KairoBuilder UseSqlServerStorage(
        this KairoBuilder builder,
        string connectionString,
        Action<SqlServerStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        SqlServerStorageOptions options = new SqlServerStorageOptions { ConnectionString = connectionString };
        if (configure is not null)
        {
            configure(options);
        }

        // Fails here, at startup, when the options are wrong.
        options.Validate();

        builder.Services.AddSingleton(services => new SqlServerJobStorage(options));
        builder.UseStorage(services => services.GetRequiredService<SqlServerJobStorage>());
        return builder;
    }
}
