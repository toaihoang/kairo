using Kairo.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kairo.Storage.PostgreSql.Tests;

/// <summary>Behavior specific to PostgreSQL: migrations, transactional enqueue and notifications.</summary>
[Collection(SharedPostgreSql.Name)]
public class PostgreSqlStorageTests
{
    private static readonly DateTimeOffset s_now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly PostgreSqlFixture _fixture;

    public PostgreSqlStorageTests(PostgreSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Migration_RunsOnce_EvenWhenManyServersStartTogether()
    {
        string schema = PostgreSqlFixture.NewSchemaName();
        List<PostgreSqlJobStorage> storages = new List<PostgreSqlJobStorage>();
        for (int i = 0; i < 5; i++)
        {
            storages.Add(_fixture.CreateStorage(schema));
        }

        List<Task> firstUses = new List<Task>();
        foreach (PostgreSqlJobStorage storage in storages)
        {
            firstUses.Add(storage.GetRecurringJobsAsync(CancellationToken.None));
        }

        await Task.WhenAll(firstUses);

        List<int> versions = await QueryVersionsAsync(schema);
        Assert.Equal(AllVersions(), versions);

        foreach (PostgreSqlJobStorage storage in storages)
        {
            await storage.DisposeAsync();
        }
    }

    [Fact]
    public async Task DatabaseAtAnOlderVersion_IsUpgraded_AndKeepsItsJobs()
    {
        string schema = PostgreSqlFixture.NewSchemaName();
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_fixture.ConnectionString);

        // A database that an older Kairo created: version 1 only, with a job in it.
        PostgreSqlMigrator.Migration first = PostgreSqlMigrator.LoadMigrations()[0];
        string versionOne = $"""
            create schema {schema};
            create table {schema}.schema_versions (version integer not null primary key, applied_at timestamptz not null);
            {first.Script.Replace("{schema}", schema, StringComparison.Ordinal)}
            insert into {schema}.schema_versions (version, applied_at) values (1, now());
            insert into {schema}.jobs (id, name, queue, state, created_at, due_at, attempt, max_attempts)
            values ('old-job', 'test-job', 'default', 1, now(), now(), 0, 3);
            """;
        await using (NpgsqlCommand command = dataSource.CreateCommand(versionOne))
        {
            await command.ExecuteNonQueryAsync();
        }

        await using PostgreSqlJobStorage storage = _fixture.CreateStorage(schema);
        await storage.HeartbeatAsync(
            new ServerRecord
            {
                Id = "server",
                Name = "server",
                ApplicationName = "app",
                Queues = new[] { "default" },
                WorkerCount = 1,
                StartedAt = s_now,
                HeartbeatAt = s_now,
            },
            CancellationToken.None);

        Assert.Equal(AllVersions(), await QueryVersionsAsync(schema));
        Assert.NotNull(await storage.GetAsync("old-job", CancellationToken.None));
        Assert.Single(await storage.GetServersAsync(CancellationToken.None));
    }

    [Fact]
    public void Migrations_AreEmbeddedAndNumberedFromOne()
    {
        List<PostgreSqlMigrator.Migration> migrations = PostgreSqlMigrator.LoadMigrations();

        Assert.NotEmpty(migrations);
        for (int i = 0; i < migrations.Count; i++)
        {
            Assert.Equal(i + 1, migrations[i].Version);
        }
    }

    [Theory]
    [InlineData("Kairo")]
    [InlineData("kairo; drop table x")]
    [InlineData("1kairo")]
    public void InvalidSchemaName_IsRejected(string schema)
    {
        PostgreSqlStorageOptions options = new PostgreSqlStorageOptions { ConnectionString = _fixture.ConnectionString, Schema = schema };

        Assert.Throws<ArgumentException>(() => new PostgreSqlJobStorage(options));
    }

    [Fact]
    public void SchemaName_LongerThanMaxSchemaLength_IsRejected()
    {
        string tooLong = new string('k', PostgreSqlStorageOptions.MaxSchemaLength + 1);
        PostgreSqlStorageOptions options = new PostgreSqlStorageOptions { ConnectionString = _fixture.ConnectionString, Schema = tooLong };

        Assert.Throws<ArgumentException>(() => new PostgreSqlJobStorage(options));
    }

    [Fact]
    public async Task LongestSchemaName_CanEnqueueAndNotify()
    {
        string schema = "s" + Guid.NewGuid().ToString("N") + new string('x', PostgreSqlStorageOptions.MaxSchemaLength - 33);
        await using PostgreSqlJobStorage storage = _fixture.CreateStorage(schema);

        // Enqueued jobs send a NOTIFY on "kairo_" + schema, which fails when the name is too long.
        string id = await storage.CreateAsync(NewJob("job"), CancellationToken.None);

        Assert.Equal("job", id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnlistedTransaction_KeepsTheJob_OnlyWhenItCommits(bool commit)
    {
        await using PostgreSqlJobStorage storage = _fixture.CreateStorage();
        await using NpgsqlConnection connection = await storage.DataSource.OpenConnectionAsync();
        await storage.EnsureSchemaAsync(CancellationToken.None);

        await using (NpgsqlTransaction transaction = await connection.BeginTransactionAsync())
        {
            using (KairoPostgreSql.EnlistTransaction(transaction))
            {
                await storage.CreateAsync(NewJob("job"), CancellationToken.None);
            }

            // Not visible to other connections before the commit.
            Assert.Null(await storage.GetAsync("job", CancellationToken.None));

            if (commit)
            {
                await transaction.CommitAsync();
            }
            else
            {
                await transaction.RollbackAsync();
            }
        }

        JobRecord? job = await storage.GetAsync("job", CancellationToken.None);
        Assert.Equal(commit, job is not null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnlistedTransaction_KeepsTheBatch_OnlyWhenItCommits(bool commit)
    {
        await using PostgreSqlJobStorage storage = _fixture.CreateStorage();
        await using NpgsqlConnection connection = await storage.DataSource.OpenConnectionAsync();
        await storage.EnsureSchemaAsync(CancellationToken.None);
        BatchRecord batch = new BatchRecord { Id = "batch", CreatedAt = DateTimeOffset.UtcNow, JobCount = 2 };
        JobRecord[] jobs = new[] { NewJob("first") with { BatchId = "batch" }, NewJob("second") with { BatchId = "batch" } };

        await using (NpgsqlTransaction transaction = await connection.BeginTransactionAsync())
        {
            using (KairoPostgreSql.EnlistTransaction(transaction))
            {
                await storage.CreateBatchAsync(batch, jobs, CancellationToken.None);
            }

            Assert.Null(await storage.GetBatchAsync("batch", CancellationToken.None));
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
    public async Task JobClient_RunsJobsThroughPostgreSql_WithRetries()
    {
        JobProbe probe = new JobProbe();
        string schema = PostgreSqlFixture.NewSchemaName();
        await using KairoTestHost host = KairoTestHost.Create(
            kairo => kairo
                .UsePostgreSqlStorage(_fixture.ConnectionString, options => options.Schema = schema)
                .AddJob<FlakyJob, string>(configure: options => options.Backoff = Backoff.Fixed(TimeSpan.FromMinutes(1))),
            services => services.AddSingleton(probe));

        string jobId = await host.Client.EnqueueAsync<FlakyJob, string>("hello");

        Assert.Equal(1, await host.RunDueJobsAsync());
        Assert.Equal(JobState.Scheduled, (await host.GetJobAsync(jobId)).State);
        Assert.Equal(1, await host.AdvanceAsync(TimeSpan.FromMinutes(1)));

        JobRecord job = await host.GetJobAsync(jobId);
        Assert.Equal(JobState.Succeeded, job.State);
        Assert.Equal(2, job.Attempt);
        Assert.Equal(new[] { "hello", "hello" }, probe.Payloads);
    }

    [Fact]
    public async Task JobCreatedByAnotherProcess_WakesAnIdleServer_ThroughNotify()
    {
        JobProbe probe = new JobProbe();
        string schema = PostgreSqlFixture.NewSchemaName();

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(probe);
        builder.Services.AddKairo(kairo => kairo
            .UsePostgreSqlStorage(_fixture.ConnectionString, options => options.Schema = schema)
            .AddJob<FlakyJob, string>("flaky")
            .Configure(options => options.PollInterval = TimeSpan.FromMinutes(10)));
        using IHost host = builder.Build();
        await host.StartAsync();

        // Give the listener time to connect, so the wake-up below can only come from NOTIFY.
        await Task.Delay(TimeSpan.FromSeconds(1));

        // A separate storage instance plays "another process": no in-process signal reaches the server.
        await using PostgreSqlJobStorage otherProcess = _fixture.CreateStorage(schema);
        JobRecord job = NewJob("from-another-process") with { Name = "flaky", Payload = "\"hi\"", CreatedAt = DateTimeOffset.UtcNow, DueAt = DateTimeOffset.UtcNow };
        await otherProcess.CreateAsync(job, CancellationToken.None);

        await probe.WaitForPayloadsAsync(1, TimeSpan.FromSeconds(10));
        await host.StopAsync();
    }

    [Fact]
    public async Task ContinuationReleasedByAnotherServer_WakesAnIdleServer_ThroughNotify()
    {
        JobProbe probe = new JobProbe();
        string schema = PostgreSqlFixture.NewSchemaName();

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(probe);
        builder.Services.AddKairo(kairo => kairo
            .UsePostgreSqlStorage(_fixture.ConnectionString, options => options.Schema = schema)
            .AddJob<RecordingJob, string>("recording")
            .Configure(options => options.PollInterval = TimeSpan.FromMinutes(10)));
        using IHost host = builder.Build();
        await host.StartAsync();
        await Task.Delay(TimeSpan.FromSeconds(1));

        // Another server runs the parent, in a queue the idle server does not watch, and finishes it.
        await using PostgreSqlJobStorage otherServer = _fixture.CreateStorage(schema);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await otherServer.CreateAsync(NewJob("parent") with { Queue = "elsewhere", CreatedAt = now, DueAt = now }, CancellationToken.None);
        JobRecord continuation = NewJob("continuation") with
        {
            Name = "recording",
            Payload = "\"continued\"",
            State = JobState.Awaiting,
            ParentJobId = "parent",
            CreatedAt = now,
            DueAt = now,
        };
        await otherServer.CreateAsync(continuation, CancellationToken.None);
        await otherServer.AcquireAsync(new AcquireRequest(new[] { "elsewhere" }, 1, "other-server", now, TimeSpan.FromMinutes(1)), CancellationToken.None);
        await otherServer.TransitionAsync(new JobTransition { JobId = "parent", Owner = "other-server", NewState = JobState.Succeeded, Now = DateTimeOffset.UtcNow }, CancellationToken.None);

        await probe.WaitForPayloadsAsync(1, TimeSpan.FromSeconds(10));
        await host.StopAsync();

        Assert.Equal(new[] { "continued" }, probe.Payloads);
    }

    [Fact]
    public async Task ManyServersOnOneDatabase_RunEveryJobExactlyOnce()
    {
        const int ServerCount = 3;
        const int JobCount = 60;
        JobProbe probe = new JobProbe();
        string schema = PostgreSqlFixture.NewSchemaName();

        // The servers share one schema. They run in this process but have their own storage
        // instances and connection pools, like separate processes would.
        List<IHost> servers = new List<IHost>();
        for (int i = 0; i < ServerCount; i++)
        {
            HostApplicationBuilder builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(probe);
            string serverName = "server-" + i;
            builder.Services.AddKairo(kairo => kairo
                .UsePostgreSqlStorage(_fixture.ConnectionString, options => options.Schema = schema)
                .AddJob<RecordingJob, string>("recording")
                .Configure(options =>
                {
                    options.ServerName = serverName;
                    options.PollInterval = TimeSpan.FromMilliseconds(50);
                }));
            servers.Add(builder.Build());
        }

        foreach (IHost server in servers)
        {
            await server.StartAsync();
        }

        await using PostgreSqlJobStorage producer = _fixture.CreateStorage(schema);
        List<string> expected = new List<string>();
        for (int i = 0; i < JobCount; i++)
        {
            string payload = "job-" + i;
            expected.Add(payload);
            JobRecord job = NewJob(payload) with { Name = "recording", Payload = "\"" + payload + "\"", CreatedAt = DateTimeOffset.UtcNow, DueAt = DateTimeOffset.UtcNow };
            await producer.CreateAsync(job, CancellationToken.None);
        }

        await probe.WaitForPayloadsAsync(JobCount, TimeSpan.FromSeconds(30));

        // Wait a little longer: a job run twice would show up here.
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        foreach (IHost server in servers)
        {
            await server.StopAsync();
            server.Dispose();
        }

        List<string> payloads = probe.Payloads;
        payloads.Sort(StringComparer.Ordinal);
        expected.Sort(StringComparer.Ordinal);
        Assert.Equal(expected, payloads);

        foreach (string id in expected)
        {
            JobRecord? job = await producer.GetAsync(id, CancellationToken.None);
            Assert.NotNull(job);
            Assert.Equal(JobState.Succeeded, job.State);
            Assert.Equal(1, job.Attempt);
        }
    }

    [Fact]
    public async Task RecurringJob_OnManyServers_HasOneLeader_AndRunsEachOccurrenceOnce()
    {
        const int ServerCount = 3;
        JobProbe probe = new JobProbe();
        string schema = PostgreSqlFixture.NewSchemaName();

        List<IHost> servers = new List<IHost>();
        for (int i = 0; i < ServerCount; i++)
        {
            HostApplicationBuilder builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(probe);
            string serverName = "server-" + i;
            builder.Services.AddKairo(kairo => kairo
                .UsePostgreSqlStorage(_fixture.ConnectionString, options => options.Schema = schema)
                .AddRecurringJob<OccurrenceJob>("every-second", schedule => schedule.EverySeconds(1))
                .Configure(options =>
                {
                    options.ServerName = serverName;
                    options.ApplicationName = "cluster";
                    options.PollInterval = TimeSpan.FromMilliseconds(50);
                    options.HeartbeatInterval = TimeSpan.FromMilliseconds(200);
                    options.ServerTimeout = TimeSpan.FromSeconds(1);
                }));
            servers.Add(builder.Build());
        }

        foreach (IHost server in servers)
        {
            await server.StartAsync();
        }

        await probe.WaitForPayloadsAsync(3, TimeSpan.FromSeconds(15));

        await using PostgreSqlJobStorage storage = _fixture.CreateStorage(schema);
        IReadOnlyList<ServerRecord> registered = await storage.GetServersAsync(CancellationToken.None);
        Assert.Equal(ServerCount, registered.Count);
        Assert.All(registered, server => Assert.Equal("cluster", server.ApplicationName));
        Assert.Equal(1, await CountRowsAsync($"select count(*) from {schema}.locks where name = 'leader:cluster'"));

        foreach (IHost server in servers)
        {
            await server.StopAsync();
            server.Dispose();
        }

        List<string> occurrences = probe.Payloads;
        Assert.Equal(occurrences.Count, occurrences.Distinct(StringComparer.Ordinal).Count());
        Assert.Empty(await storage.GetServersAsync(CancellationToken.None));
        Assert.Equal(0, await CountRowsAsync($"select count(*) from {schema}.locks"));
    }

    [Fact]
    public async Task AutoMigrateOff_WithoutTheScript_FailsWithAClearError()
    {
        await using PostgreSqlJobStorage storage = CreateStorageWithoutAutoMigrate(PostgreSqlFixture.NewSchemaName());

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => storage.GetAsync("job", CancellationToken.None));

        Assert.Contains("GenerateMigrationScript", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GeneratedScript_CreatesTheSameTablesAsAutoMigrate_AndTheStorageAcceptsThem()
    {
        string scripted = PostgreSqlFixture.NewSchemaName();
        string migrated = PostgreSqlFixture.NewSchemaName();
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_fixture.ConnectionString);

        // What a DBA does.
        await using (NpgsqlCommand command = dataSource.CreateCommand(KairoPostgreSql.GenerateMigrationScript(scripted)))
        {
            await command.ExecuteNonQueryAsync();
        }

        await using (PostgreSqlJobStorage autoMigrated = _fixture.CreateStorage(migrated))
        {
            await autoMigrated.EnsureSchemaAsync(CancellationToken.None);
        }

        Assert.Equal(await DescribeTablesAsync(dataSource, migrated), await DescribeTablesAsync(dataSource, scripted));
        Assert.Equal(await QueryVersionsAsync(migrated), await QueryVersionsAsync(scripted));

        await using PostgreSqlJobStorage storage = CreateStorageWithoutAutoMigrate(scripted);
        await storage.CreateAsync(NewJob("job"), CancellationToken.None);
        Assert.NotNull(await storage.GetAsync("job", CancellationToken.None));
    }

    [Fact]
    public async Task GeneratedScript_RunTwice_FailsAndChangesNothing()
    {
        string schema = PostgreSqlFixture.NewSchemaName();
        string script = KairoPostgreSql.GenerateMigrationScript(schema);
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_fixture.ConnectionString);
        await using (NpgsqlCommand first = dataSource.CreateCommand(script))
        {
            await first.ExecuteNonQueryAsync();
        }

        await using (NpgsqlCommand second = dataSource.CreateCommand(script))
        {
            await Assert.ThrowsAsync<PostgresException>(() => second.ExecuteNonQueryAsync());
        }

        Assert.Equal(AllVersions(), await QueryVersionsAsync(schema));
    }

    [Fact]
    public void GeneratedScript_FromTheLatestVersion_HasNoMigrations()
    {
        string script = KairoPostgreSql.GenerateMigrationScript("kairo", PostgreSqlMigrator.LatestVersion);

        Assert.DoesNotContain("create table kairo.jobs", script, StringComparison.Ordinal);
        Assert.DoesNotContain("insert into kairo.schema_versions", script, StringComparison.Ordinal);
    }

    [Fact]
    public void GeneratedScript_RejectsAnInvalidSchemaName()
    {
        Assert.Throws<ArgumentException>(() => KairoPostgreSql.GenerateMigrationScript("kairo; drop table x"));
    }

    private PostgreSqlJobStorage CreateStorageWithoutAutoMigrate(string schema)
    {
        PostgreSqlStorageOptions options = new PostgreSqlStorageOptions
        {
            ConnectionString = _fixture.ConnectionString,
            Schema = schema,
            AutoMigrate = false,
        };
        return new PostgreSqlJobStorage(options);
    }

    /// <summary>Every column of every table in the schema, as "table.column type nullable", in a stable order.</summary>
    private static async Task<List<string>> DescribeTablesAsync(NpgsqlDataSource dataSource, string schema)
    {
        const string Sql = """
            select table_name || '.' || column_name || ' ' || data_type || ' ' || is_nullable
            from information_schema.columns
            where table_schema = @schema
            order by table_name, ordinal_position
            """;
        await using NpgsqlCommand command = dataSource.CreateCommand(Sql);
        command.Parameters.Add(new NpgsqlParameter<string>("schema", schema));
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();

        List<string> columns = new List<string>();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }

    private async Task<long> CountRowsAsync(string sql)
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_fixture.ConnectionString);
        await using NpgsqlCommand command = dataSource.CreateCommand(sql);
        object? count = await command.ExecuteScalarAsync();
        return (long)count!;
    }

    /// <summary>Every migration version, 1 to the latest.</summary>
    private static List<int> AllVersions()
    {
        return Enumerable.Range(1, PostgreSqlMigrator.LatestVersion).ToList();
    }

    private async Task<List<int>> QueryVersionsAsync(string schema)
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_fixture.ConnectionString);
        await using NpgsqlCommand command = dataSource.CreateCommand("select version from " + schema + ".schema_versions order by version");
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();

        List<int> versions = new List<int>();
        while (await reader.ReadAsync())
        {
            versions.Add(reader.GetInt32(0));
        }

        return versions;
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
}
