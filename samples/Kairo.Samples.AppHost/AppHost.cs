// Runs the Minimal API sample end to end with .NET Aspire: PostgreSQL and Redis in containers, the sample on each, and
// the Aspire dashboard with the traces, metrics and logs of every server. Docker must run.
//
// dotnet run --project samples/Kairo.Samples.AppHost
IDistributedApplicationBuilder builder = DistributedApplication.CreateBuilder(args);

IResourceBuilder<PostgresDatabaseResource> kairoDatabase = builder.AddPostgres("postgres").AddDatabase("kairo");
IResourceBuilder<RedisResource> redis = builder.AddRedis("redis");
const string SampleProject = "../Kairo.Samples.MinimalApi/Kairo.Samples.MinimalApi.csproj";

// The password of the dashboards' first admin ("admin"): generated once, kept in the AppHost's user secrets, and shown
// (hidden until revealed) on the Parameters of the Aspire dashboard.
IResourceBuilder<ParameterResource> adminPassword = builder.AddParameter(
    "kairo-admin-password",
    new GenerateParameterDefault { MinLength = 16, Special = false },
    secret: true,
    persist: true);

// Two servers of one application share PostgreSQL: both run jobs, one leads and schedules the recurring job.
builder.AddDotnetProject("shop-postgresql", SampleProject)
    .WithReference(kairoDatabase, connectionName: "Kairo")
    .WithEnvironment("KairoDashboard__AdminPassword", adminPassword)
    .WaitFor(kairoDatabase)
    .WithReplicas(2);

// The same application on Redis: a storage of its own, so its jobs and dashboard are separate.
builder.AddDotnetProject("shop-redis", SampleProject)
    .WithReference(redis, connectionName: "KairoRedis")
    .WithEnvironment("KairoDashboard__AdminPassword", adminPassword)
    .WaitFor(redis);

builder.Build().Run();
