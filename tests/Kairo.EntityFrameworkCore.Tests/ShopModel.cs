using Kairo.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Kairo.EntityFrameworkCore.Tests;

/// <summary>The app's own data: an order saved in the same transaction as a Kairo job.</summary>
public sealed class Order
{
    public int Id { get; set; }

    public string Customer { get; set; } = "";
}

/// <summary>A small app DbContext. One subclass per database, because each has its own migration.</summary>
public abstract class ShopContext : DbContext
{
    protected ShopContext(DbContextOptions options)
        : base(options)
    {
    }

    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>(order =>
        {
            order.ToTable("orders");
            order.Property(o => o.Id).ValueGeneratedNever();
            order.Property(o => o.Customer).HasMaxLength(100);
        });
    }

    /// <summary>The tests keep no model snapshot, which EF Core would report as pending model changes.</summary>
    protected static void IgnoreMissingSnapshot(DbContextOptionsBuilder builder)
    {
        builder.ConfigureWarnings(warnings => warnings.Ignore(RelationalEventId.PendingModelChangesWarning));
    }
}

public sealed class PostgreSqlShopContext : ShopContext
{
    private PostgreSqlShopContext(DbContextOptions<PostgreSqlShopContext> options)
        : base(options)
    {
    }

    public static PostgreSqlShopContext Create(string connectionString)
    {
        DbContextOptionsBuilder<PostgreSqlShopContext> builder = new DbContextOptionsBuilder<PostgreSqlShopContext>();
        builder.UseNpgsql(connectionString);
        IgnoreMissingSnapshot(builder);
        return new PostgreSqlShopContext(builder.Options);
    }
}

public sealed class SqlServerShopContext : ShopContext
{
    private SqlServerShopContext(DbContextOptions<SqlServerShopContext> options)
        : base(options)
    {
    }

    public static SqlServerShopContext Create(string connectionString)
    {
        DbContextOptionsBuilder<SqlServerShopContext> builder = new DbContextOptionsBuilder<SqlServerShopContext>();
        builder.UseSqlServer(connectionString);
        IgnoreMissingSnapshot(builder);
        return new SqlServerShopContext(builder.Options);
    }
}

/// <summary>The app's first migration: its own table, and Kairo's tables through the extension under test.</summary>
[DbContext(typeof(PostgreSqlShopContext))]
[Migration("20261202000000_OrdersAndKairo")]
public sealed class PostgreSqlOrdersAndKairo : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        CreateOrdersTable(migrationBuilder);
        Kairo.EntityFrameworkCore.PostgreSql.KairoMigrationBuilderExtensions.CreateKairoSchema(migrationBuilder);
    }

    internal static void CreateOrdersTable(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "orders",
            columns: table => new
            {
                Id = table.Column<int>(nullable: false),
                Customer = table.Column<string>(maxLength: 100, nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_orders", order => order.Id));
    }
}

[DbContext(typeof(SqlServerShopContext))]
[Migration("20261202000000_OrdersAndKairo")]
public sealed class SqlServerOrdersAndKairo : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        PostgreSqlOrdersAndKairo.CreateOrdersTable(migrationBuilder);
        Kairo.EntityFrameworkCore.SqlServer.KairoMigrationBuilderExtensions.CreateKairoSchema(migrationBuilder);
    }
}

internal static class TestJobs
{
    public static JobRecord NewJob(string id)
    {
        DateTimeOffset now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return new JobRecord
        {
            Id = id,
            Name = "send-order-email",
            Queue = KairoOptions.DefaultQueue,
            State = JobState.Enqueued,
            CreatedAt = now,
            DueAt = now,
            MaxAttempts = 3,
        };
    }
}
