using Kairo.Storage.SqlServer;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Migrations.Operations.Builders;

namespace Kairo.EntityFrameworkCore.SqlServer;

/// <summary>Creates Kairo's tables in an EF Core migration, so one <c>dotnet ef database update</c> sets up both.</summary>
public static class KairoMigrationBuilderExtensions
{
    private const string ProviderName = "Microsoft.EntityFrameworkCore.SqlServer";

    /// <summary>
    /// Creates Kairo's tables in <paramref name="schema"/>, or upgrades them from <paramref name="fromVersion"/>.
    /// Use the storage with <see cref="SqlServerStorageOptions.AutoMigrate"/> off, so the EF migrations own the schema.
    /// </summary>
    /// <example>
    /// <code>
    /// protected override void Up(MigrationBuilder migrationBuilder)
    /// {
    ///     migrationBuilder.CreateKairoSchema();                  // first migration
    ///     // migrationBuilder.CreateKairoSchema(fromVersion: 2); // a later migration, after upgrading Kairo
    /// }
    /// </code>
    /// </example>
    /// <param name="migrationBuilder">The migration's builder.</param>
    /// <param name="schema">The schema that holds Kairo's tables; the same as <see cref="SqlServerStorageOptions.Schema"/>.</param>
    /// <param name="fromVersion">The Kairo schema version the database already has; 0 creates everything.</param>
    public static OperationBuilder<SqlOperation> CreateKairoSchema(
        this MigrationBuilder migrationBuilder,
        string schema = SqlServerStorageOptions.DefaultSchema,
        int fromVersion = 0)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        // The active provider is null when the migration is only read, for example to list it.
        string? activeProvider = migrationBuilder.ActiveProvider;
        if (activeProvider is not null && activeProvider != ProviderName)
        {
            throw new InvalidOperationException(
                $"CreateKairoSchema from Kairo.EntityFrameworkCore.SqlServer needs the SQL Server provider, but the migration runs on '{activeProvider}'.");
        }

        // EF Core runs each migration in a transaction, so the script does not open its own.
        string script = KairoSqlServer.GenerateMigrationScript(schema, fromVersion, inTransaction: false);
        return migrationBuilder.Sql(script);
    }
}
