using Kairo.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kairo.Storage.SqlServer.Tests;

/// <summary>Behavior specific to SQL Server: migrations, collation, transactional enqueue and several servers.</summary>
[Collection(SharedSqlServer.Name)]
public class SqlServerStorageTests
{
    private static readonly DateTimeOffset s_now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly SqlServerFixture _fixture;

    public SqlServerStorageTests(SqlServerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Migration_RunsOnce_EvenWhenManyServersStartTogether()
    {
        string schema = SqlServerFixture.NewSchemaName();
        List<SqlServerJobStorage> storages = new List<SqlServerJobStorage>();
        for (int i = 0; i < 5; i++)
        {
            storages.Add(_fixture.CreateStorage(schema));
        }

        await Task.WhenAll(storages.Select(storage => storage.GetRecurringJobsAsync(CancellationToken.None)));

        Assert.Equal(AllVersions(), await QueryVersionsAsync(schema));
        foreach (SqlServerJobStorage storage in storages)
        {
            storage.Dispose();
        }
    }

    [Fact]
    public void Migrations_AreEmbeddedAndNumberedFromOne()
    {
        List<SqlServerMigrator.Migration> migrations = SqlServerMigrator.LoadMigrations();

        Assert.NotEmpty(migrations);
        for (int i = 0; i < migrations.Count; i++)
        {
            Assert.Equal(i + 1, migrations[i].Version);
            Assert.DoesNotContain("\ngo", migrations[i].Script, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("kairo; drop table x")]
    [InlineData("1kairo")]
    [InlineData("kairo]")]
    public void InvalidSchemaName_IsRejected(string schema)
    {
        SqlServerStorageOptions options = new SqlServerStorageOptions { ConnectionString = _fixture.ConnectionString, Schema = schema };

        Assert.Throws<ArgumentException>(() => new SqlServerJobStorage(options));
        Assert.Throws<ArgumentException>(() => KairoSqlServer.GenerateMigrationScript(schema));
    }

    [Fact]
    public async Task IdsQueuesAndIdempotencyKeys_AreCaseSensitive()
    {
        using SqlServerJobStorage storage = _fixture.CreateStorage();

        await storage.CreateAsync(NewJob("job") with { IdempotencyKey = "key" }, CancellationToken.None);
        await storage.CreateAsync(NewJob("JOB") with { IdempotencyKey = "KEY", Queue = "Default" }, CancellationToken.None);

        Assert.Equal("job", (await storage.GetAsync("job", CancellationToken.None))!.Id);
        Assert.Equal("JOB", (await storage.GetAsync("JOB", CancellationToken.None))!.Id);
        AcquireRequest request = new AcquireRequest(new[] { KairoOptions.DefaultQueue }, 10, "worker", s_now, TimeSpan.FromMinutes(1));
        Assert.Equal("job", Assert.Single(await storage.AcquireAsync(request, CancellationToken.None)).Id);
    }

    [Fact]
    public async Task LongTexts_AreStoredWhole()
    {
        using SqlServerJobStorage storage = _fixture.CreateStorage();
        string payload = "\"" + new string('x', 100_000) + "\"";

        await storage.CreateAsync(NewJob("job") with { Payload = payload }, CancellationToken.None);

        Assert.Equal(payload, (await storage.GetAsync("job", CancellationToken.None))!.Payload);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnlistedTransaction_KeepsTheJob_OnlyWhenItCommits(bool commit)
    {
        using SqlServerJobStorage storage = _fixture.CreateStorage();
        await storage.EnsureSchemaAsync(CancellationToken.None);
        await using SqlConnection connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync())
        {
            using (KairoSqlServer.EnlistTransaction(transaction))
            {
                await storage.CreateAsync(NewJob("job"), CancellationToken.None);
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

        Assert.Equal(commit, await storage.GetAsync("job", CancellationToken.None) is not null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnlistedTransaction_KeepsTheBatch_OnlyWhenItCommits(bool commit)
    {
        using SqlServerJobStorage storage = _fixture.CreateStorage();
        await storage.EnsureSchemaAsync(CancellationToken.None);
        await using SqlConnection connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        BatchRecord batch = new BatchRecord { Id = "batch", CreatedAt = DateTimeOffset.UtcNow, JobCount = 2 };
        JobRecord[] jobs = new[] { NewJob("first") with { BatchId = "batch" }, NewJob("second") with { BatchId = "batch" } };

        await using (SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync())
        {
            using (KairoSqlServer.EnlistTransaction(transaction))
            {
                await storage.CreateBatchAsync(batch, jobs, CancellationToken.None);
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

        Assert.Equal(commit, await storage.GetBatchAsync("batch", CancellationToken.None) is not null);
        Assert.Equal(commit, await storage.GetAsync("first", CancellationToken.None) is not null);
        Assert.Equal(commit, await storage.GetAsync("second", CancellationToken.None) is not null);
    }

    [Fact]
    public async Task JobClient_RunsJobsThroughSqlServer_WithRetries()
    {
        JobProbe probe = new JobProbe();
        string schema = SqlServerFixture.NewSchemaName();
        await using KairoTestHost host = KairoTestHost.Create(
            kairo => kairo
                .UseSqlServerStorage(_fixture.ConnectionString, options => options.Schema = schema)
                .AddJob<FlakyJob, string>(configure: options => options.Backoff = Backoff.Fixed(TimeSpan.FromMinutes(1))),
            services => services.AddSingleton(probe));

        string jobId = await host.Client.EnqueueAsync<FlakyJob, string>("hello");

        Assert.Equal(1, await host.RunDueJobsAsync());
        Assert.Equal(JobState.Scheduled, (await host.GetJobAsync(jobId)).State);
        Assert.Equal(1, await host.AdvanceAsync(TimeSpan.FromMinutes(1)));
        Assert.Equal(JobState.Succeeded, (await host.GetJobAsync(jobId)).State);
        Assert.Equal(new[] { "hello", "hello" }, probe.Payloads);
    }

    [Fact]
    public async Task ManyServersOnOneDatabase_RunEveryJobExactlyOnce()
    {
        const int ServerCount = 3;
        const int JobCount = 60;
        JobProbe probe = new JobProbe();
        string schema = SqlServerFixture.NewSchemaName();
        List<IHost> servers = new List<IHost>();
        for (int i = 0; i < ServerCount; i++)
        {
            servers.Add(BuildServer(schema, "server-" + i, probe, kairo => kairo.AddJob<RecordingJob, string>("recording")));
        }

        foreach (IHost server in servers)
        {
            await server.StartAsync();
        }

        using SqlServerJobStorage producer = _fixture.CreateStorage(schema);
        List<string> expected = new List<string>();
        for (int i = 0; i < JobCount; i++)
        {
            string payload = "job-" + i;
            expected.Add(payload);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            await producer.CreateAsync(NewJob(payload) with { Name = "recording", Payload = "\"" + payload + "\"", CreatedAt = now, DueAt = now }, CancellationToken.None);
        }

        await probe.WaitForPayloadsAsync(JobCount, TimeSpan.FromSeconds(30));

        // Wait a little longer: a job run twice would show up here.
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        await StopAllAsync(servers);

        List<string> payloads = probe.Payloads;
        payloads.Sort(StringComparer.Ordinal);
        expected.Sort(StringComparer.Ordinal);
        Assert.Equal(expected, payloads);
    }

    [Fact]
    public async Task RecurringJob_OnManyServers_HasOneLeader_AndRunsEachOccurrenceOnce()
    {
        JobProbe probe = new JobProbe();
        string schema = SqlServerFixture.NewSchemaName();
        List<IHost> servers = new List<IHost>();
        for (int i = 0; i < 3; i++)
        {
            servers.Add(BuildServer(schema, "server-" + i, probe, kairo => kairo.AddRecurringJob<OccurrenceJob>("every-second", schedule => schedule.EverySeconds(1))));
        }

        foreach (IHost server in servers)
        {
            await server.StartAsync();
        }

        await probe.WaitForPayloadsAsync(3, TimeSpan.FromSeconds(15));

        using SqlServerJobStorage storage = _fixture.CreateStorage(schema);
        Assert.Equal(3, (await storage.GetServersAsync(CancellationToken.None)).Count);
        Assert.NotNull(await storage.GetLockOwnerAsync(KairoLocks.Leader("cluster"), DateTimeOffset.UtcNow, CancellationToken.None));

        await StopAllAsync(servers);

        List<string> occurrences = probe.Payloads;
        Assert.Equal(occurrences.Count, occurrences.Distinct(StringComparer.Ordinal).Count());
        Assert.Empty(await storage.GetServersAsync(CancellationToken.None));
        Assert.Null(await storage.GetLockOwnerAsync(KairoLocks.Leader("cluster"), DateTimeOffset.UtcNow, CancellationToken.None));
    }

    [Fact]
    public async Task AutoMigrateOff_WithoutTheScript_FailsWithAClearError()
    {
        using SqlServerJobStorage storage = CreateStorageWithoutAutoMigrate(SqlServerFixture.NewSchemaName());

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => storage.GetAsync("job", CancellationToken.None));

        Assert.Contains("GenerateMigrationScript", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GeneratedScript_CreatesTheSameTablesAsAutoMigrate_AndTheStorageAcceptsThem()
    {
        string scripted = SqlServerFixture.NewSchemaName();
        string migrated = SqlServerFixture.NewSchemaName();

        // What a DBA does.
        await ExecuteAsync(KairoSqlServer.GenerateMigrationScript(scripted));
        using (SqlServerJobStorage autoMigrated = _fixture.CreateStorage(migrated))
        {
            await autoMigrated.EnsureSchemaAsync(CancellationToken.None);
        }

        Assert.Equal(await DescribeTablesAsync(migrated), await DescribeTablesAsync(scripted));
        Assert.Equal(AllVersions(), await QueryVersionsAsync(scripted));

        using SqlServerJobStorage storage = CreateStorageWithoutAutoMigrate(scripted);
        await storage.CreateAsync(NewJob("job"), CancellationToken.None);
        Assert.NotNull(await storage.GetAsync("job", CancellationToken.None));
    }

    [Fact]
    public async Task GeneratedScript_RunTwice_FailsAndChangesNothing()
    {
        string schema = SqlServerFixture.NewSchemaName();
        string script = KairoSqlServer.GenerateMigrationScript(schema);
        await ExecuteAsync(script);

        await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(script));

        Assert.Equal(AllVersions(), await QueryVersionsAsync(schema));
    }

    [Fact]
    public async Task GeneratedScript_UpgradesTheSchemaOfAnOlderVersion_WithItsJobs()
    {
        string schema = SqlServerFixture.NewSchemaName();
        int olderVersion = SqlServerMigrator.LatestVersion - 1;
        await ExecuteAsync(SqlServerMigrator.GenerateScript(schema, fromVersion: 0, inTransaction: true, toVersion: olderVersion));
        await ExecuteAsync($"insert into [{schema}].[jobs] (id, name, queue, state, created_at, due_at, attempt, max_attempts) values (N'old', N'test-job', N'default', 1, sysdatetimeoffset(), sysdatetimeoffset(), 0, 3);");

        // What a DBA does to upgrade: the script from the version the schema has.
        await ExecuteAsync(KairoSqlServer.GenerateMigrationScript(schema, olderVersion));

        Assert.Equal(AllVersions(), await QueryVersionsAsync(schema));
        using SqlServerJobStorage storage = CreateStorageWithoutAutoMigrate(schema);
        Assert.NotNull(await storage.GetAsync("old", CancellationToken.None));
        BatchRecord batch = new BatchRecord { Id = "batch", CreatedAt = DateTimeOffset.UtcNow, JobCount = 1 };
        await storage.CreateBatchAsync(batch, new[] { NewJob("new") with { BatchId = "batch" } }, CancellationToken.None);
        Assert.Equal("batch", (await storage.GetAsync("new", CancellationToken.None))!.BatchId);
    }

    private static List<int> AllVersions()
    {
        return Enumerable.Range(1, SqlServerMigrator.LatestVersion).ToList();
    }

    private static JobRecord NewJob(string id)
    {
        return new JobRecord
        {
            Id = id,
            Name = "test-job",
            Queue = KairoOptions.DefaultQueue,
            State = JobState.Enqueued,
            CreatedAt = s_now,
            DueAt = s_now,
            MaxAttempts = 3,
        };
    }

    private static async Task StopAllAsync(List<IHost> servers)
    {
        foreach (IHost server in servers)
        {
            await server.StopAsync();
            server.Dispose();
        }
    }

    private IHost BuildServer(string schema, string serverName, JobProbe probe, Action<KairoBuilder> configure)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(probe);
        builder.Services.AddKairo(kairo =>
        {
            kairo.UseSqlServerStorage(_fixture.ConnectionString, options => options.Schema = schema);
            configure(kairo);

            // No notifications in SQL Server: the servers poll often in these tests.
            kairo.Configure(options =>
            {
                options.ServerName = serverName;
                options.ApplicationName = "cluster";
                options.PollInterval = TimeSpan.FromMilliseconds(50);
                options.HeartbeatInterval = TimeSpan.FromMilliseconds(200);
                options.ServerTimeout = TimeSpan.FromSeconds(1);
            });
        });
        return builder.Build();
    }

    private SqlServerJobStorage CreateStorageWithoutAutoMigrate(string schema)
    {
        SqlServerStorageOptions options = new SqlServerStorageOptions
        {
            ConnectionString = _fixture.ConnectionString,
            Schema = schema,
            AutoMigrate = false,
        };
        return new SqlServerJobStorage(options);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using SqlConnection connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using SqlCommand command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Every column of every table in the schema, with type, size, nullability and collation.</summary>
    private async Task<List<string>> DescribeTablesAsync(string schema)
    {
        const string Sql = """
            select table_name + '.' + column_name + ' ' + data_type + ' ' + coalesce(cast(character_maximum_length as varchar(20)), '-')
                   + ' ' + is_nullable + ' ' + coalesce(collation_name, '-')
            from information_schema.columns
            where table_schema = @schema
            order by table_name, ordinal_position
            """;
        await using SqlConnection connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using SqlCommand command = new SqlCommand(Sql, connection);
        command.Parameters.AddWithValue("@schema", schema);

        List<string> columns = new List<string>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }

    private async Task<List<int>> QueryVersionsAsync(string schema)
    {
        await using SqlConnection connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using SqlCommand command = new SqlCommand($"select version from [{schema}].[schema_versions] order by version", connection);

        List<int> versions = new List<int>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            versions.Add(reader.GetInt32(0));
        }

        return versions;
    }
}
