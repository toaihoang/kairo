# Native AOT

Kairo's packages are trim- and AOT-compatible: they build with the trim and AOT analyzers on, and CI publishes the sample app with Native AOT, fails on any warning, and runs the native binary.

For an AOT app:

1. **Put every payload type in a `JsonSerializerContext`** and register it. Native AOT disables reflection-based JSON, so a payload without source-generated metadata cannot be stored. The KAIRO003 analyzer reports the ones you missed when `PublishAot` is on.

   ```csharp
   [JsonSerializable(typeof(Email))]
   internal sealed partial class AppJsonContext : JsonSerializerContext
   {
   }

   kairo.AddJsonTypeInfoResolver(AppJsonContext.Default);
   ```

2. **Register jobs with `[Job]` and `AddKairoJobs()`,** so the source generator creates them by calling their constructors, with no reflection.

## Storage providers
| Storage | Native AOT |
|---|---|
| In-memory, JSON file | yes |
| PostgreSQL (Npgsql) | yes |
| Redis (StackExchange.Redis 3) | yes |
| SQL Server | works with SQL authentication, but `Microsoft.Data.SqlClient` 8 reports trim warnings, and it needs ICU, so do not set `InvariantGlobalization` |
