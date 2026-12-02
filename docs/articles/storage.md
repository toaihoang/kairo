# Storage

Every storage implements the same contract, `IJobStorage`, and passes the same conformance tests, so jobs behave the same on all of them.

## Choosing one
| Storage | Servers | Wakes other servers | Survives a restart | Good for |
|---|---|---|---|---|
| PostgreSQL | many | yes (`LISTEN/NOTIFY`) | yes | most apps; transactional enqueue |
| SQL Server / Azure SQL | many | no (they poll) | yes | apps already on SQL Server 2014+; transactional enqueue |
| Redis | many | yes (pub/sub) | if Redis persists | high throughput, when Redis is configured to keep data |
| JSON file | one process | – | yes | a small service, a desktop app or a device without a database |
| In-memory | one process | – | no | development, tests, work that may be lost |

## PostgreSQL
```csharp
kairo.UsePostgreSqlStorage(connectionString, options => options.Schema = "kairo");
```

- **Tables are created on first use** from versioned scripts embedded in the package; an advisory lock makes servers that start together wait for each other. For a DBA, set `AutoMigrate = false` and give them `KairoPostgreSql.GenerateMigrationScript("kairo")`; the storage then checks the schema version on first use. Or create the tables in your [EF Core migrations](entity-framework-core.md).
- **Workers fetch jobs with `FOR UPDATE SKIP LOCKED`**: rows locked by another worker are skipped instead of waited for.
- **`LISTEN/NOTIFY`** wakes idle workers on every server when a job is enqueued. PostgreSQL delivers it only when the transaction commits.
- **Transactional enqueue:**

  ```csharp
  await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
  // ... save the order with this transaction ...
  using (KairoPostgreSql.EnlistTransaction(transaction))
  {
      await jobs.EnqueueAsync<SendOrderEmailJob, OrderId>(orderId);
  }
  await transaction.CommitAsync();   // the job exists only from here on
  ```

- **Schema name:** lowercase letters, digits and underscores, at most 57 characters (the notification channel is `kairo_<schema>`, and PostgreSQL limits channel names to 63).

## SQL Server
```csharp
kairo.UseSqlServerStorage(connectionString, options => options.Schema = "kairo");
```

- **SQL Server 2014 and later, and Azure SQL.** Tables are created on first use under `sp_getapplock`; `KairoSqlServer.GenerateMigrationScript` gives a DBA the same scripts.
- **Workers take jobs with `UPDLOCK, READPAST`**, plus `READCOMMITTEDLOCK`, so they stay correct with `READ_COMMITTED_SNAPSHOT` on (the Azure SQL default). Every row is found by a seek, which avoids deadlocks between updates; a deadlock victim is retried up to five times.
- **The hot path creates no tempdb objects:** history is written with `OUTPUT ... INTO`, and a single queue is passed without a table-valued parameter.
- **No notifications:** other servers find new jobs on their next poll (`PollInterval`, 1 second).
- **Transactional enqueue** with `KairoSqlServer.EnlistTransaction(sqlTransaction)`.

## Redis
```csharp
kairo.UseRedisStorage("localhost:6379", options => options.Prefix = "kairo");
```

- **Every operation is one Lua script**, which Redis runs alone, so many servers share one Redis without client-side locking.
- **Redis Cluster** works: every key starts with the prefix as a hash tag (`{kairo}:...`), so all keys share one slot.
- **Pub/sub** wakes idle workers on every server.
- **Configure Redis to keep the data:** `appendonly yes` and `maxmemory-policy noeviction`. Without them, jobs are lost when Redis restarts or evicts keys.

## JSON file
```csharp
kairo.UseJsonFileStorage("data/kairo.json");
```

- Jobs live in memory; every change is appended to a journal and flushed before the call returns, and the records are compacted into a snapshot every 10,000 changes and at shutdown.
- **Crash-safe:** the snapshot is replaced by renaming a temporary file, and a journal line cut off by a crash is dropped.
- **One process per file,** enforced by an exclusive lock file. Keep retention on: everything is in memory.

## In-memory
```csharp
kairo.UseInMemoryStorage();
```

Fast and needs nothing, but jobs are lost when the process stops.

## Writing a provider
Implement `IJobStorage`, then run the conformance tests from `Kairo.Storage.Testing` against it:

```csharp
public class MyStorageConformanceTests : JobStorageConformanceTests
{
    protected override Task<IJobStorage> CreateStorageAsync() => Task.FromResult<IJobStorage>(new MyStorage());
}
```
