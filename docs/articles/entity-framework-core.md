# EF Core integration

For apps that already use EF Core with PostgreSQL or SQL Server:

```bash
dotnet add package Kairo.EntityFrameworkCore.PostgreSql   # or Kairo.EntityFrameworkCore.SqlServer
```

## Kairo's tables in your EF migrations
Add Kairo's tables to an EF migration, so one `dotnet ef database update` sets up both:

```csharp
using Kairo.EntityFrameworkCore.PostgreSql;   // or .SqlServer

public partial class AddKairo : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateKairoSchema();   // schema "kairo" by default
    }
}
```

The EF migrations now own the schema, so turn off the storage's own migrations:

```csharp
kairo.UsePostgreSqlStorage(connectionString, options => options.AutoMigrate = false);
```

- **Upgrading Kairo.** When a new version adds a schema version, add an EF migration with `CreateKairoSchema(fromVersion: N)`, where N is the version you had. `KairoPostgreSql.LatestSchemaVersion` (or `KairoSqlServer.LatestSchemaVersion`) tells you the newest one.
- **A missing migration is caught.** With `AutoMigrate` off, the storage checks the schema version on first use and fails with a clear error.
- **One transaction.** EF Core runs each migration in a transaction, so the Kairo script is added without its own begin and commit.
- **The right provider.** `CreateKairoSchema` checks the migration's provider and refuses to run the PostgreSQL script on SQL Server, or the other way round.

## Jobs in the DbContext's transaction
```csharp
await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync();
db.Orders.Add(order);
await db.SaveChangesAsync();
using (db.Database.EnlistKairoTransaction())
{
    await jobs.EnqueueAsync<SendOrderEmailJob, int>(order.Id);
}
await transaction.CommitAsync();   // the order and the job are saved together, or not at all
```

Until the returned object is disposed, jobs created in this async flow are written with the DbContext's connection and transaction. `EnlistKairoTransaction` throws when no transaction is open.
