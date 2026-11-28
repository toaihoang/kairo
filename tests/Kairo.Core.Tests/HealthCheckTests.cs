using System.Reflection;
using Kairo.Internal;
using Kairo.Storage;
using Kairo.Storage.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Time.Testing;

namespace Kairo.Core.Tests;

public sealed class HealthCheckTests : IDisposable
{
    private static readonly TimeSpan s_heartbeatInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan s_serverTimeout = TimeSpan.FromMinutes(1);

    private readonly FakeTimeProvider _time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly IJobStorage _storage;
    private readonly SwitchableStorage _switch;
    private readonly ServiceProvider _provider;
    private readonly CancellationTokenSource _stop = new CancellationTokenSource();

    public HealthCheckTests()
    {
        _storage = SwitchableStorage.Create(new InMemoryJobStorage());
        _switch = (SwitchableStorage)_storage;

        ServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddKairo(kairo => kairo
            .UseStorage(serviceProvider => _storage)
            .Configure(options =>
            {
                options.ServerName = "web-1";
                options.ApplicationName = "shop";
                options.HeartbeatInterval = s_heartbeatInterval;
                options.ServerTimeout = s_serverTimeout;
            }));
        _provider = services.BuildServiceProvider();
    }

    [Fact]
    public async Task WithoutARunningServer_ChecksThatTheStorageAnswers()
    {
        HealthCheckResult healthy = await CheckAsync();
        Assert.Equal(HealthStatus.Healthy, healthy.Status);
        Assert.Equal("web-1", healthy.Data["server"]);

        _switch.IsFailing = true;
        HealthCheckResult unhealthy = await CheckAsync();
        Assert.Equal(HealthStatus.Unhealthy, unhealthy.Status);
        Assert.IsType<InvalidOperationException>(unhealthy.Exception);
    }

    [Fact]
    public async Task RunningServer_IsHealthy_ThenDegraded_ThenUnhealthy_AsHeartbeatsFail()
    {
        ServerCoordinator coordinator = _provider.GetRequiredService<ServerCoordinator>();
        Task heartbeats = Task.Run(() => coordinator.RunAsync(_stop.Token));
        await WaitForAttemptAsync(coordinator, _time.GetUtcNow());

        HealthCheckResult healthy = await CheckAsync();
        Assert.Equal(HealthStatus.Healthy, healthy.Status);
        Assert.Equal(true, healthy.Data["is_leader"]);

        // One heartbeat fails: still within the server timeout.
        _switch.IsFailing = true;
        _time.Advance(s_heartbeatInterval);
        await WaitForAttemptAsync(coordinator, _time.GetUtcNow());
        HealthCheckResult degraded = await CheckAsync();
        Assert.Equal(HealthStatus.Degraded, degraded.Status);
        Assert.Equal(false, degraded.Data["is_leader"]);

        // No heartbeat for longer than the server timeout: other servers treat this one as dead.
        for (int i = 0; i < 4; i++)
        {
            _time.Advance(s_heartbeatInterval);
            await WaitForAttemptAsync(coordinator, _time.GetUtcNow());
        }

        HealthCheckResult unhealthy = await CheckAsync();
        Assert.Equal(HealthStatus.Unhealthy, unhealthy.Status);
        Assert.NotNull(unhealthy.Exception);

        // The storage comes back.
        _switch.IsFailing = false;
        _time.Advance(s_heartbeatInterval);
        await WaitForAttemptAsync(coordinator, _time.GetUtcNow());
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync()).Status);

        await _stop.CancelAsync();
        await heartbeats;
    }

    [Fact]
    public async Task FailureStatus_ComesFromTheRegistration()
    {
        _switch.IsFailing = true;

        HealthCheckResult result = await CheckAsync(HealthStatus.Degraded);

        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    [Fact]
    public void AddCheck_UsesTheRegisteredHealthCheck()
    {
        ServiceCollection services = new ServiceCollection();
        services.AddLogging();
        services.AddKairo(kairo => kairo.UseInMemoryStorage());
        services.AddHealthChecks().AddCheck<KairoHealthCheck>("kairo");
        using ServiceProvider provider = services.BuildServiceProvider();

        HealthCheckServiceOptions options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions>>().Value;
        HealthCheckRegistration registration = Assert.Single(options.Registrations);
        Assert.Same(provider.GetRequiredService<KairoHealthCheck>(), registration.Factory(provider));
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
        _provider.Dispose();
    }

    private Task<HealthCheckResult> CheckAsync(HealthStatus failureStatus = HealthStatus.Unhealthy)
    {
        KairoHealthCheck check = _provider.GetRequiredService<KairoHealthCheck>();
        HealthCheckContext context = new HealthCheckContext
        {
            Registration = new HealthCheckRegistration("kairo", check, failureStatus, tags: null),
        };
        return check.CheckHealthAsync(context);
    }

    /// <summary>Waits until the background heartbeat loop has tried a heartbeat at <paramref name="time"/>.</summary>
    private static async Task WaitForAttemptAsync(ServerCoordinator coordinator, DateTimeOffset time)
    {
        using CancellationTokenSource deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (coordinator.Status.LastAttemptAt != time)
        {
            await Task.Delay(5, deadline.Token);
        }
    }

    /// <summary>A storage that forwards every call, or throws while <see cref="IsFailing"/> is true.</summary>
    public class SwitchableStorage : DispatchProxy
    {
        private IJobStorage? _inner;

        public bool IsFailing { get; set; }

        public static IJobStorage Create(IJobStorage inner)
        {
            IJobStorage proxy = DispatchProxy.Create<IJobStorage, SwitchableStorage>();
            ((SwitchableStorage)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (IsFailing)
            {
                throw new InvalidOperationException("The storage is down.");
            }

            return targetMethod.Invoke(_inner, args);
        }
    }
}
