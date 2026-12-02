using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using PostgreSqlExtensions = Kairo.EntityFrameworkCore.PostgreSql.KairoMigrationBuilderExtensions;
using SqlServerExtensions = Kairo.EntityFrameworkCore.SqlServer.KairoMigrationBuilderExtensions;

namespace Kairo.EntityFrameworkCore.Tests;

/// <summary>What CreateKairoSchema adds to a migration, without a database.</summary>
public class MigrationBuilderTests
{
    private const string PostgreSqlProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string SqlServerProvider = "Microsoft.EntityFrameworkCore.SqlServer";

    [Fact]
    public void PostgreSql_AddsTheKairoScript_WithoutItsOwnTransaction()
    {
        MigrationBuilder migrationBuilder = new MigrationBuilder(PostgreSqlProvider);

        PostgreSqlExtensions.CreateKairoSchema(migrationBuilder, schema: "jobs");

        SqlOperation operation = Assert.IsType<SqlOperation>(Assert.Single(migrationBuilder.Operations));
        Assert.Contains("create table jobs.jobs", operation.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("begin;", operation.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("commit;", operation.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlServer_AddsTheKairoScript_WithoutItsOwnTransaction()
    {
        MigrationBuilder migrationBuilder = new MigrationBuilder(SqlServerProvider);

        SqlServerExtensions.CreateKairoSchema(migrationBuilder, schema: "jobs");

        SqlOperation operation = Assert.IsType<SqlOperation>(Assert.Single(migrationBuilder.Operations));
        Assert.Contains("[jobs]", operation.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("begin transaction", operation.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("commit transaction", operation.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void FromTheLatestVersion_AddsOnlyTheVersionTable()
    {
        MigrationBuilder migrationBuilder = new MigrationBuilder(PostgreSqlProvider);

        PostgreSqlExtensions.CreateKairoSchema(migrationBuilder, fromVersion: Kairo.Storage.PostgreSql.KairoPostgreSql.LatestSchemaVersion);

        SqlOperation operation = Assert.IsType<SqlOperation>(Assert.Single(migrationBuilder.Operations));
        Assert.DoesNotContain("create table kairo.jobs", operation.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtensionOfTheOtherDatabase_IsRejected()
    {
        Assert.Throws<InvalidOperationException>(() => PostgreSqlExtensions.CreateKairoSchema(new MigrationBuilder(SqlServerProvider)));
        Assert.Throws<InvalidOperationException>(() => SqlServerExtensions.CreateKairoSchema(new MigrationBuilder(PostgreSqlProvider)));
    }
}
