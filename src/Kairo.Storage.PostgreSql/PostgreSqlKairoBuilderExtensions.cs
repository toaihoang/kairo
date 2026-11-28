using Kairo.Storage;
using Kairo.Storage.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kairo;

/// <summary>Registers the PostgreSQL storage.</summary>
public static class PostgreSqlKairoBuilderExtensions
{
    /// <summary>
    /// Stores jobs in PostgreSQL. The tables are created in the "kairo" schema on first use,
    /// unless <see cref="PostgreSqlStorageOptions.AutoMigrate"/> is turned off.
    /// </summary>
    public static KairoBuilder UsePostgreSqlStorage(
        this KairoBuilder builder,
        string connectionString,
        Action<PostgreSqlStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        PostgreSqlStorageOptions options = new PostgreSqlStorageOptions { ConnectionString = connectionString };
        return UsePostgreSqlStorage(builder, options, configure);
    }

    /// <summary>Stores jobs in PostgreSQL, using a data source that the app owns and disposes.</summary>
    public static KairoBuilder UsePostgreSqlStorage(
        this KairoBuilder builder,
        NpgsqlDataSource dataSource,
        Action<PostgreSqlStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(dataSource);

        PostgreSqlStorageOptions options = new PostgreSqlStorageOptions { DataSource = dataSource };
        return UsePostgreSqlStorage(builder, options, configure);
    }

    private static KairoBuilder UsePostgreSqlStorage(
        KairoBuilder builder,
        PostgreSqlStorageOptions options,
        Action<PostgreSqlStorageOptions>? configure)
    {
        if (configure is not null)
        {
            configure(options);
        }

        // Fails here, at startup, when the options are wrong.
        options.Validate();

        builder.Services.AddSingleton(services => new PostgreSqlJobStorage(options));
        builder.UseStorage(services => services.GetRequiredService<PostgreSqlJobStorage>());

        if (options.UseNotifications)
        {
            builder.Services.AddSingleton<IJobNotificationListener, PostgreSqlNotificationListener>();
        }

        return builder;
    }
}
