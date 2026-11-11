using System.Text;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using TaskTracker.Data;

namespace TaskTracker.Outbox;

public sealed class OutboxPublisher : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<OutboxPublisher> _logger;

    private readonly int _batchSize;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _reconnectDelay;
    private readonly bool _pauseAfterPublishForTesting;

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
        
        _pauseAfterPublishForTesting = configuration.GetValue<bool>(
            "Outbox:PauseAfterPublishForTesting");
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
                var body = Encoding.UTF8.GetBytes(message.Payload);

                var properties = new BasicProperties
                {
                    ContentType = "application/json",
                    DeliveryMode = DeliveryModes.Persistent,

                    // Stable identity: retries of this outbox record
                    // always publish the same event ID.
                    MessageId = message.Id.ToString("N"),

                    Type = message.Type,

                    // Transport metadata: links this event to its originating HTTP request.
                    CorrelationId = message.CorrelationId
                };

                // Wait for RabbitMQ's publisher confirmation.
                await channel.BasicPublishAsync(
                    exchange: exchange,
                    routingKey: routingKey,
                    mandatory: true,
                    basicProperties: properties,
                    body: body,
                    cancellationToken: cancellationToken);
                
                if (_pauseAfterPublishForTesting)
                {
                    _logger.LogWarning(
                        "TEST MODE: RabbitMQ confirmed message {MessageId}. " +
                        "Pausing before marking the outbox message as processed.",
                        message.Id);

                    await Task.Delay(
                        Timeout.InfiniteTimeSpan,
                        cancellationToken);
                }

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