using System.Text;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using TaskTracker.Data;
using TaskTracker.Contracts.Telemetry;

namespace TaskTracker.Outbox;

public sealed class OutboxPublisher : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<OutboxPublisher> _logger;

    private readonly int _batchSize;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _reconnectDelay;

    public OutboxPublisher(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<OutboxPublisher> logger)
    {
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _logger = logger;

        _batchSize = configuration.GetValue<int?>(
            "Outbox:BatchSize") ?? 10;

        _pollInterval = TimeSpan.FromSeconds(
            configuration.GetValue<int?>(
                "Outbox:PollIntervalSeconds") ?? 2);

        _reconnectDelay = TimeSpan.FromSeconds(
            configuration.GetValue<int?>(
                "Outbox:ReconnectDelaySeconds") ?? 5);
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = RequiredSetting("RabbitMq:HostName"),
            Port = int.Parse(RequiredSetting("RabbitMq:Port")),
            UserName = RequiredSetting("RabbitMq:UserName"),
            Password = RequiredSetting("RabbitMq:Password"),
            VirtualHost = _configuration["RabbitMq:VirtualHost"] ?? "/",

            AutomaticRecoveryEnabled = true,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5)
        };

        var exchange = _configuration["RabbitMq:Exchange"]
            ?? "tasktracker.events";

        var routingKey = _configuration["RabbitMq:RoutingKey"]
            ?? "task.created";

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection =
                    await factory.CreateConnectionAsync(
                        "TaskTracker Outbox Publisher",
                        stoppingToken);

                await using var channel =
                    await connection.CreateChannelAsync(
                        new CreateChannelOptions(
                            publisherConfirmationsEnabled: true,
                            publisherConfirmationTrackingEnabled: true),
                        stoppingToken);

                await channel.ExchangeDeclareAsync(
                    exchange: exchange,
                    type: ExchangeType.Direct,
                    durable: true,
                    autoDelete: false,
                    arguments: null,
                    cancellationToken: stoppingToken);

                _logger.LogInformation(
                    "Outbox publisher connected to RabbitMQ. Exchange: {Exchange}",
                    exchange);

                while (!stoppingToken.IsCancellationRequested)
                {
                    var publishedCount =
                        await PublishPendingBatchAsync(
                            channel,
                            exchange,
                            routingKey,
                            stoppingToken);

                    if (publishedCount == 0)
                    {
                        await Task.Delay(
                            _pollInterval,
                            stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException)
                when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(
                    exception,
                    "Outbox publisher encountered an error. " +
                    "It will reconnect and retry.");

                await Task.Delay(
                    _reconnectDelay,
                    stoppingToken);
            }
        }
    }

    private async Task<int> PublishPendingBatchAsync(
        IChannel channel,
        string exchange,
        string routingKey,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();

        var db = scope.ServiceProvider
            .GetRequiredService<TaskTrackerDbContext>();

        await using var transaction =
            await db.Database.BeginTransactionAsync(
                cancellationToken);

        // Lock pending records so other publisher replicas
        // skip the records currently being processed.
        var messages = await db.OutboxMessages
            .FromSqlRaw(
                """
                SELECT *
                FROM "OutboxMessages"
                WHERE "ProcessedAtUtc" IS NULL
                ORDER BY "OccurredAtUtc"
                LIMIT {0}
                FOR UPDATE SKIP LOCKED
                """,
                _batchSize)
            .ToListAsync(cancellationToken);

        if (messages.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return 0;
        }

        foreach (var message in messages)
        {
            try
            {
                // Recover the originating HTTP request's trace context.
                var hasParentContext = ActivityContext.TryParse(
                    message.TraceParent,
                    message.TraceState,
                    isRemote: true,
                    out var parentContext);

                // Create a producer span linked to the originating request.
                using var publishActivity =
                    TaskTrackerActivitySource.Instance.StartActivity(
                        "rabbitmq.publish",
                        ActivityKind.Producer,
                        hasParentContext ? parentContext : default);

                publishActivity?.SetTag("messaging.system", "rabbitmq");
                publishActivity?.SetTag("messaging.destination.name", exchange);
                publishActivity?.SetTag("messaging.operation.name", "publish");
                publishActivity?.SetTag("messaging.message.id", message.Id.ToString("N"));

                var body = Encoding.UTF8.GetBytes(message.Payload);

                // Prefer the producer span's context. If it wasn't sampled,
                // preserve the original request context instead.
                var traceParent =
                    publishActivity?.Id ??
                    (hasParentContext ? message.TraceParent : null);

                var traceState =
                    publishActivity?.TraceStateString ??
                    (hasParentContext ? message.TraceState : null);

                var headers = new Dictionary<string, object?>();

                if (traceParent is not null)
                {
                    headers["traceparent"] = Encoding.UTF8.GetBytes(traceParent);
                }

                if (traceState is not null)
                {
                    headers["tracestate"] = Encoding.UTF8.GetBytes(traceState);
                }

                var properties = new BasicProperties
                {
                    ContentType = "application/json",
                    DeliveryMode = DeliveryModes.Persistent,
                    MessageId = message.Id.ToString("N"),
                    Type = message.Type,
                    CorrelationId = message.CorrelationId,
                    Headers = headers
                };

                // Wait for RabbitMQ's publisher confirmation.
                await channel.BasicPublishAsync(
                    exchange: exchange,
                    routingKey: routingKey,
                    mandatory: true,
                    basicProperties: properties,
                    body: body,
                    cancellationToken: cancellationToken);

                message.Attempts++;
                message.ProcessedAtUtc = DateTime.UtcNow;
                message.LastError = null;

                _logger.LogInformation(
                    "Published outbox event {EventId} of type {EventType} " +
                    "with correlation ID {CorrelationId}",
                    message.Id,
                    message.Type,
                    message.CorrelationId);
            }
            catch (Exception exception)
                when (!cancellationToken.IsCancellationRequested)
            {
                message.Attempts++;
                message.LastError = exception.Message;

                // Persist the failed attempt while leaving the
                // record pending for another publishing attempt.
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                _logger.LogError(
                    exception,
                    "Failed to publish outbox event {EventId}. " +
                    "Attempt {Attempt}. It remains pending.",
                    message.Id,
                    message.Attempts);

                throw;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return messages.Count;
    }

    private string RequiredSetting(string key)
    {
        return _configuration[key]
            ?? throw new InvalidOperationException(
                $"Missing required configuration: {key}");
    }
}