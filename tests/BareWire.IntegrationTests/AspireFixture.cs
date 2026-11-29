using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BareWire.IntegrationTests;

public sealed class AspireFixture : IAsyncLifetime
{
    // Kafka (KRaft-mode container) starts noticeably slower than RabbitMQ, so the shared
    // startup budget is generous enough to cover the slowest resource in the AppHost.
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(120);
    private DistributedApplication? _app;
    private string? _rabbitMqConnectionString;
    private string? _kafkaBootstrapServers;
    private string? _redisConnectionString;
    private readonly SemaphoreSlim _rabbitMq44Gate = new(1, 1);
    private string? _rabbitMq44ConnectionString;

    public async ValueTask InitializeAsync()
    {
        var builder = await DistributedApplicationTestingBuilder
            .CreateAsync<Projects.BareWire_AppHost>();
        _app = await builder.BuildAsync();
        var notifier = _app.Services.GetRequiredService<ResourceNotificationService>();
        await _app.StartAsync();

        using var cts = new CancellationTokenSource(StartupTimeout);
        await notifier.WaitForResourceHealthyAsync("rmq", cts.Token);
        await notifier.WaitForResourceHealthyAsync("kafka", cts.Token);
        await notifier.WaitForResourceHealthyAsync("redis", cts.Token);

        _rabbitMqConnectionString = await _app.GetConnectionStringAsync("rmq");
        _kafkaBootstrapServers = await _app.GetConnectionStringAsync("kafka");
        _redisConnectionString = await _app.GetConnectionStringAsync("redis");
    }

    public string GetRabbitMqConnectionString()
    {
        return _rabbitMqConnectionString
            ?? throw new InvalidOperationException("RabbitMQ connection string not available");
    }

    /// <summary>
    /// Returns the connection string of the second RabbitMQ broker, pinned to RabbitMQ 4.4, used by tests
    /// that need features absent from the default broker image (e.g. <c>x-opt-delivery-time</c> on quorum
    /// queues). The broker is started with the AppHost but awaited only on first use, so suites that do not
    /// need it pay no extra startup wait.
    /// </summary>
    public async Task<string> GetRabbitMq44ConnectionStringAsync(CancellationToken cancellationToken = default)
    {
        if (_rabbitMq44ConnectionString is { } cached)
        {
            return cached;
        }

        DistributedApplication app = _app
            ?? throw new InvalidOperationException("The Aspire application is not started");

        await _rabbitMq44Gate.WaitAsync(cancellationToken);
        try
        {
            if (_rabbitMq44ConnectionString is null)
            {
                var notifier = app.Services.GetRequiredService<ResourceNotificationService>();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(StartupTimeout);
                await notifier.WaitForResourceHealthyAsync("rmq44", cts.Token);
                _rabbitMq44ConnectionString = await app.GetConnectionStringAsync("rmq44", cts.Token)
                    ?? throw new InvalidOperationException("RabbitMQ 4.4 connection string not available");
            }

            return _rabbitMq44ConnectionString;
        }
        finally
        {
            _rabbitMq44Gate.Release();
        }
    }

    /// <summary>
    /// Returns the Kafka bootstrap-server list (e.g. <c>localhost:9092</c>) for the broker
    /// provisioned by the AppHost. The Aspire connection string for a Kafka resource is the
    /// bootstrap-server list expected by <c>KafkaTransportOptions.BootstrapServers</c>.
    /// </summary>
    public string GetKafkaBootstrapServers()
    {
        return _kafkaBootstrapServers
            ?? throw new InvalidOperationException("Kafka bootstrap servers not available");
    }

    /// <summary>
    /// Returns the Redis connection string for the container provisioned by the AppHost.
    /// The Aspire connection string for a Redis resource is a full StackExchange.Redis
    /// configuration string (e.g. <c>host:port,password=…,ssl=true</c>) and must be parsed
    /// via <c>StackExchange.Redis.ConfigurationOptions.Parse(...)</c> before use — it is NOT
    /// a bare endpoint suitable for <c>EndPointCollection.Add(...)</c>/<c>RedisConnectionOptions.Endpoints.Add(...)</c>,
    /// which accept only <c>host</c> or <c>host:port</c>.
    /// </summary>
    public string GetRedisConnectionString()
    {
        return _redisConnectionString
            ?? throw new InvalidOperationException("Redis connection string not available");
    }

    public async ValueTask DisposeAsync()
    {
        _rabbitMq44Gate.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
