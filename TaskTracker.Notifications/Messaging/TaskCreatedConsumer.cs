
using System.Text.Json;
using System.Diagnostics;
using System.Text;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using TaskTracker.Contracts;
using TaskTracker.Contracts.Telemetry;

namespace TaskTracker.Notifications.Messaging;

public sealed class TaskCreatedConsumer : BackgroundService
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<TaskCreatedConsumer> _logger;
    private const string RetryCountHeader = "x-retry-count";
    private const int DefaultRetryDelayMilliseconds = 10000;
    private const int DefaultMaxRetries = 2;
    private readonly ProcessedTaskStore _processedTaskStore;
    private readonly NotificationsWorkerStatus _workerStatus;

    public TaskCreatedConsumer(
        IConfiguration configuration,
        ILogger<TaskCreatedConsumer> logger,
        ProcessedTaskStore processedTaskStore,
    NotificationsWorkerStatus workerStatus)
    {
        _configuration = configuration;
        _logger = logger;
        _processedTaskStore = processedTaskStore;
        _workerStatus = workerStatus;
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        _workerStatus.SetReady(false);

        await _processedTaskStore.InitializeAsync(stoppingToken);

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

        var queue = _configuration["RabbitMq:Queue"]
            ?? "task-created";

        var routingKey = _configuration["RabbitMq:RoutingKey"]
            ?? "task.created";
        
        var deadLetterExchange =
            _configuration["RabbitMq:DeadLetterExchange"]
            ?? "tasktracker.dead";

        var deadLetterQueue =
            _configuration["RabbitMq:DeadLetterQueue"]
            ?? "task-created.dead";

        var deadLetterRoutingKey =
            _configuration["RabbitMq:DeadLetterRoutingKey"]
            ?? "task.created.dead";
        
        var retryExchange =
            _configuration["RabbitMq:RetryExchange"]
            ?? "tasktracker.retry";

        var retryQueue =
            _configuration["RabbitMq:RetryQueue"]
            ?? "task-created.retry";

        var retryRoutingKey =
            _configuration["RabbitMq:RetryRoutingKey"]
            ?? "task.created.retry";

        var retryDelayMilliseconds =
            _configuration.GetValue<int?>("RabbitMq:RetryDelayMilliseconds")
            ?? DefaultRetryDelayMilliseconds;

        var maxRetries =
            _configuration.GetValue<int?>("RabbitMq:MaxRetries")
            ?? DefaultMaxRetries;

        await using var connection =
            await factory.CreateConnectionAsync(
                "TaskTracker Notifications",
                stoppingToken);

        connection.ConnectionShutdownAsync += (_, _) =>
        {
            _workerStatus.SetReady(false);

            _logger.LogWarning(
                "RabbitMQ connection shut down. Notifications worker is not ready.");

            return Task.CompletedTask;
        };

        var consumerStarted = 0;

        connection.RecoverySucceededAsync += (_, _) =>
        {
            if (Volatile.Read(ref consumerStarted) == 1)
            {
                _workerStatus.SetReady(true);

                _logger.LogInformation(
                    "RabbitMQ connection recovered. Notifications worker is ready.");
            }

            return Task.CompletedTask;
        };

        connection.ConnectionRecoveryErrorAsync += (_, _) =>
        {
            _workerStatus.SetReady(false);

            _logger.LogWarning(
                "RabbitMQ connection recovery failed. Notifications worker remains not ready.");

            return Task.CompletedTask;
        };

        await using var channel =
            await connection.CreateChannelAsync(
                cancellationToken: stoppingToken);
        
        await using var retryPublisherChannel =
            await connection.CreateChannelAsync(
                new CreateChannelOptions(
                    publisherConfirmationsEnabled: true,
                    publisherConfirmationTrackingEnabled: true),
                stoppingToken);

        // Declare the same messaging topology as the publisher.
        await channel.ExchangeDeclareAsync(
            exchange: exchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            arguments: null,
            cancellationToken: stoppingToken);
        
        await channel.ExchangeDeclareAsync(
            exchange: deadLetterExchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            arguments: null,
            cancellationToken: stoppingToken);

        var queueArguments = new Dictionary<string, object?>
        {
            ["x-dead-letter-exchange"] = deadLetterExchange,
            ["x-dead-letter-routing-key"] = deadLetterRoutingKey
        };

        await channel.QueueDeclareAsync(
            queue: queue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: queueArguments,
            cancellationToken: stoppingToken);

        await channel.QueueBindAsync(
            queue: queue,
            exchange: exchange,
            routingKey: routingKey,
            arguments: null,
            cancellationToken: stoppingToken);
        
        await channel.QueueDeclareAsync(
            queue: deadLetterQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null,
            cancellationToken: stoppingToken);

        await channel.QueueBindAsync(
            queue: deadLetterQueue,
            exchange: deadLetterExchange,
            routingKey: deadLetterRoutingKey,
            arguments: null,
            cancellationToken: stoppingToken);

        // Process one unacknowledged message at a time.
        await channel.BasicQosAsync(
            prefetchSize: 0,
            prefetchCount: 1,
            global: false,
            cancellationToken: stoppingToken);
        
        await retryPublisherChannel.ExchangeDeclareAsync(
            exchange: retryExchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            arguments: null,
            cancellationToken: stoppingToken);
        
        var retryQueueArguments = new Dictionary<string, object?>
        {
            ["x-queue-type"] = "quorum",
            ["x-message-ttl"] = retryDelayMilliseconds,
            ["x-dead-letter-exchange"] = exchange,
            ["x-dead-letter-routing-key"] = routingKey,
            ["x-dead-letter-strategy"] = "at-least-once",
            ["x-overflow"] = "reject-publish",
            ["x-max-length"] = 10000
        };

        await retryPublisherChannel.QueueDeclareAsync(
            queue: retryQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: retryQueueArguments,
            cancellationToken: stoppingToken);

        var consumer = new AsyncEventingBasicConsumer(channel);

        await retryPublisherChannel.QueueBindAsync(
            queue: retryQueue,
            exchange: retryExchange,
            routingKey: retryRoutingKey,
            arguments: null,
            cancellationToken: stoppingToken);

        consumer.ReceivedAsync += async (_, eventArgs) =>
        {
            var headers = eventArgs.BasicProperties.Headers;

            var traceParent = GetHeaderString(headers, "traceparent");
            var traceState = GetHeaderString(headers, "tracestate");

            var hasParentContext = ActivityContext.TryParse(
                traceParent,
                traceState,
                isRemote: true,
                out var parentContext);

            using var processingActivity =
                TaskTrackerActivitySource.Instance.StartActivity(
                    "rabbitmq.process",
                    ActivityKind.Consumer,
                    hasParentContext ? parentContext : default);

            processingActivity?.SetTag("messaging.system", "rabbitmq");
            processingActivity?.SetTag("messaging.destination.name", queue);
            processingActivity?.SetTag("messaging.operation.name", "process");
            processingActivity?.SetTag(
                "messaging.message.id",
                eventArgs.BasicProperties.MessageId);

            var correlationId = eventArgs.BasicProperties.CorrelationId;

            using var logScope = _logger.BeginScope(
                "CorrelationId: {CorrelationId}",
                correlationId ?? "missing");

            try
            {
                // RabbitMQ.Client 7 owns the incoming memory.
                // Copy it before doing anything asynchronous.
                var body = eventArgs.Body.ToArray();

                var notification =
                    JsonSerializer.Deserialize<TaskCreatedNotification>(
                        body)
                    ?? throw new InvalidOperationException(
                        "Received an empty TaskCreated message.");
                
                var isNewMessage = await _processedTaskStore.TryRecordAsync(
                    notification.TaskId,
                    stoppingToken);

                if (!isNewMessage)
                {
                    _logger.LogWarning(
                        "Duplicate TaskCreated message for TaskId {TaskId}. " +
                        "Skipping processing.",
                        notification.TaskId);

                    await channel.BasicAckAsync(
                        deliveryTag: eventArgs.DeliveryTag,
                        multiple: false);

                    return;
                }

                // This is where the actual notification work will happen.
                // For now, demonstrate successful message processing.
                _logger.LogInformation(
                    "Processed TaskCreated message. " +
                    "TaskId: {TaskId}, Title: {Title}, CreatedAtUtc: {CreatedAtUtc}",
                    notification.TaskId,
                    notification.Title,
                    notification.CreatedAtUtc);

                // Acknowledge only after processing succeeds.
                await channel.BasicAckAsync(
                    deliveryTag: eventArgs.DeliveryTag,
                    multiple: false);
            }
            catch (JsonException exception)
            {
                processingActivity?.SetStatus(
                    ActivityStatusCode.Error,
                    exception.Message);

                _logger.LogError(
                    exception,
                    "Invalid TaskCreated message. Sending it to the dead-letter queue.");

                await channel.BasicNackAsync(
                    deliveryTag: eventArgs.DeliveryTag,
                    multiple: false,
                    requeue: false);
            }
            catch (Exception exception)
            {
                var retryCount = GetRetryCount(eventArgs.BasicProperties.Headers);

                if (retryCount >= maxRetries)
                {
                    _logger.LogError(
                        exception,
                        "TaskCreated message failed after {MaxRetries} retries. " +
                        "Sending it to the dead-letter queue.",
                        maxRetries);

                    await channel.BasicNackAsync(
                        deliveryTag: eventArgs.DeliveryTag,
                        multiple: false,
                        requeue: false);

                    return;
                }

                // Create a producer span for publishing the retry.
                // Its parent is the current consumer span.
                using var retryActivity =
                    TaskTrackerActivitySource.Instance.StartActivity(
                        "rabbitmq.publish.retry",
                        ActivityKind.Producer);

                retryActivity?.SetTag("messaging.system", "rabbitmq");
                retryActivity?.SetTag("messaging.destination.name", retryQueue);
                retryActivity?.SetTag("messaging.operation.name", "publish");
                retryActivity?.SetTag(
                    "messaging.message.id",
                    eventArgs.BasicProperties.MessageId);

                var updatedHeaders = eventArgs.BasicProperties.Headers is null
                    ? new Dictionary<string, object?>()
                    : new Dictionary<string, object?>(
                        eventArgs.BasicProperties.Headers);

                updatedHeaders[RetryCountHeader] = retryCount + 1;

                // Propagate the retry producer's context.
                // Fall back to the current consumer context if no new span was created.
                var retryTraceParent =
                    retryActivity?.Id ?? processingActivity?.Id ?? traceParent;

                var retryTraceState =
                    retryActivity?.TraceStateString ??
                    processingActivity?.TraceStateString ??
                    traceState;

                if (retryTraceParent is not null)
                {
                    updatedHeaders["traceparent"] =
                        Encoding.UTF8.GetBytes(retryTraceParent);
                }

                if (retryTraceState is not null)
                {
                    updatedHeaders["tracestate"] =
                        Encoding.UTF8.GetBytes(retryTraceState);
                }

                var retryProperties = new BasicProperties
                {
                    ContentType = eventArgs.BasicProperties.ContentType,
                    DeliveryMode = DeliveryModes.Persistent,
                    MessageId = eventArgs.BasicProperties.MessageId,
                    CorrelationId = eventArgs.BasicProperties.CorrelationId,
                    Headers = updatedHeaders
                };

                _logger.LogWarning(
                    exception,
                    "TaskCreated processing failed. Scheduling retry {RetryNumber} of {MaxRetries}.",
                    retryCount + 1,
                    maxRetries);

                // First publish the retry copy and wait for RabbitMQ's confirmation.
                await retryPublisherChannel.BasicPublishAsync(
                    exchange: retryExchange,
                    routingKey: retryRoutingKey,
                    mandatory: true,
                    basicProperties: retryProperties,
                    body: eventArgs.Body,
                    cancellationToken: stoppingToken);

                // Only acknowledge the original after the retry publication succeeds.
                await channel.BasicAckAsync(
                    deliveryTag: eventArgs.DeliveryTag,
                    multiple: false);
            }
        };

        await channel.BasicConsumeAsync(
            queue: queue,
            autoAck: false,
            consumer: consumer,
            cancellationToken: stoppingToken);
        
        Interlocked.Exchange(ref consumerStarted, 1);

        _workerStatus.SetReady(true);

        _logger.LogInformation(
            "Notifications worker is consuming from RabbitMQ queue {Queue}",
            queue);

        _logger.LogInformation(
            "Notifications worker is consuming from RabbitMQ queue {Queue}",
            queue);

        // Keep the BackgroundService alive while the consumer is active.
        await Task.Delay(
            Timeout.InfiniteTimeSpan,
            stoppingToken);
    }

    private string RequiredSetting(string key)
    {
        return _configuration[key]
            ?? throw new InvalidOperationException(
                $"Missing required configuration: {key}");
    }

    private static string? GetHeaderString(
        IDictionary<string, object?>? headers,
        string name)
    {
        if (headers is null ||
            !headers.TryGetValue(name, out var value))
        {
            return null;
        }

        return value switch
        {
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            ReadOnlyMemory<byte> memory =>
                Encoding.UTF8.GetString(memory.Span),
            string text => text,
            _ => null
        };
    }

    private static int GetRetryCount(
        IDictionary<string, object?>? headers)
    {
        if (headers is null ||
            !headers.TryGetValue(RetryCountHeader, out var value))
        {
            return 0;
        }

        return value switch
        {
            int count => count,
            long count => checked((int)count),
            byte count => count,
            _ => 0
        };
    }

    public override Task StopAsync(
        CancellationToken cancellationToken)
    {
        _workerStatus.SetReady(false);

        return base.StopAsync(cancellationToken);
    }
}
