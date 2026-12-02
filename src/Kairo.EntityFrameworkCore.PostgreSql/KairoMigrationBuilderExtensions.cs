using Kairo.Storage.PostgreSql;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Migrations.Operations.Builders;

namespace Kairo.EntityFrameworkCore.PostgreSql;

/// <summary>Creates Kairo's tables in an EF Core migration, so one <c>dotnet ef database update</c> sets up both.</summary>
public static class KairoMigrationBuilderExtensions
{
    private const string ProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    /// <summary>
    /// Creates Kairo's tables in <paramref name="schema"/>, or upgrades them from <paramref name="fromVersion"/>.
    /// Use the storage with <see cref="PostgreSqlStorageOptions.AutoMigrate"/> off, so the EF migrations own the schema.
    /// </summary>
    /// <example>
    /// <code>
    /// protected override void Up(MigrationBuilder migrationBuilder)
    /// {
    ///     migrationBuilder.CreateKairoSchema();                  // first migration
    ///     // migrationBuilder.CreateKairoSchema(fromVersion: 3); // a later migration, after upgrading Kairo
    /// }
    /// </code>
    /// </example>
    /// <param name="migrationBuilder">The migration's builder.</param>
    /// <param name="schema">The schema that holds Kairo's tables; the same as <see cref="PostgreSqlStorageOptions.Schema"/>.</param>
    /// <param name="fromVersion">The Kairo schema version the database already has; 0 creates everything.</param>
    public static OperationBuilder<SqlOperation> CreateKairoSchema(
        this MigrationBuilder migrationBuilder,
        string schema = PostgreSqlStorageOptions.DefaultSchema,
        int fromVersion = 0)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        // The active provider is null when the migration is only read, for example to list it.
        string? activeProvider = migrationBuilder.ActiveProvider;
        if (activeProvider is not null && activeProvider != ProviderName)
        {
            throw new InvalidOperationException(
                $"CreateKairoSchema from Kairo.EntityFrameworkCore.PostgreSql needs the PostgreSQL provider, but the migration runs on '{activeProvider}'.");
        }

        // EF Core runs each migration in a transaction, so the script must not begin or commit its own.
        string script = KairoPostgreSql.GenerateMigrationScript(schema, fromVersion, inTransaction: false);
        return migrationBuilder.Sql(script);
    }
}
