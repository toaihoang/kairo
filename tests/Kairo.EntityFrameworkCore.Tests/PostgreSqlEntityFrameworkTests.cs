using Kairo.EntityFrameworkCore.PostgreSql;
using Kairo.Storage.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Kairo.EntityFrameworkCore.Tests;

[Collection(SharedPostgreSql.Name)]
public class PostgreSqlEntityFrameworkTests
{
    private readonly PostgreSqlServerFixture _fixture;

    public PostgreSqlEntityFrameworkTests(PostgreSqlServerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task EfMigration_CreatesKairoTables_ThatTheStorageAcceptsWithAutoMigrateOff()
    {
        string connectionString = await _fixture.CreateDatabaseAsync();
        await using (PostgreSqlShopContext db = PostgreSqlShopContext.Create(connectionString))
        {
            await db.Database.MigrateAsync();
        }

        // With AutoMigrate off, the storage only checks the schema version: it fails if the migration did not run.
        await using PostgreSqlJobStorage storage = CreateStorage(connectionString);
        await storage.CreateAsync(TestJobs.NewJob("job-1"), CancellationToken.None);

        Assert.NotNull(await storage.GetAsync("job-1", CancellationToken.None));
        Assert.Equal(KairoPostgreSql.LatestSchemaVersion, await GetSchemaVersionAsync(connectionString));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnlistedEfTransaction_SavesTheOrderAndTheJob_OnlyTogether(bool commit)
    {
        string connectionString = await _fixture.CreateDatabaseAsync();
        await using (PostgreSqlShopContext migrator = PostgreSqlShopContext.Create(connectionString))
        {
            await migrator.Database.MigrateAsync();
        }

        await using PostgreSqlJobStorage storage = CreateStorage(connectionString);
        await using (PostgreSqlShopContext db = PostgreSqlShopContext.Create(connectionString))
        {
            await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync();
            db.Orders.Add(new Order { Id = 42, Customer = "alice" });
            await db.SaveChangesAsync();

            using (db.Database.EnlistKairoTransaction())
            {
                await storage.CreateAsync(TestJobs.NewJob("order-42-email"), CancellationToken.None);
            }

            if (commit)
            {
                await transaction.CommitAsync();
            }
            else
            {
                await transaction.RollbackAsync();
            }
        }

        await using PostgreSqlShopContext reader = PostgreSqlShopContext.Create(connectionString);
        bool orderSaved = await reader.Orders.AnyAsync(order => order.Id == 42);
        bool jobSaved = await storage.GetAsync("order-42-email", CancellationToken.None) is not null;
        Assert.Equal(commit, orderSaved);
        Assert.Equal(commit, jobSaved);
    }

    [Fact]
    public async Task EnlistKairoTransaction_WithoutAnOpenTransaction_Throws()
    {
        string connectionString = await _fixture.CreateDatabaseAsync();
        await using PostgreSqlShopContext db = PostgreSqlShopContext.Create(connectionString);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => db.Database.EnlistKairoTransaction());
        Assert.Contains("no open transaction", exception.Message, StringComparison.Ordinal);
    }

    private static PostgreSqlJobStorage CreateStorage(string connectionString)
    {
        PostgreSqlStorageOptions options = new PostgreSqlStorageOptions
        {
            ConnectionString = connectionString,
            AutoMigrate = false,
            UseNotifications = false,
        };
        return new PostgreSqlJobStorage(options);
    }

    private static async Task<int> GetSchemaVersionAsync(string connectionString)
    {
        await using NpgsqlConnection connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using NpgsqlCommand command = new NpgsqlCommand("select max(version) from kairo.schema_versions", connection);
        object? version = await command.ExecuteScalarAsync();
        return Convert.ToInt32(version, System.Globalization.CultureInfo.InvariantCulture);
    }
}
