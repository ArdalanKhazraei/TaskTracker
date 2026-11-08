
using System.Text.Json;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using TaskTracker.Contracts;

namespace TaskTracker.Notifications.Messaging;

public sealed class TaskCreatedConsumer : BackgroundService
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<TaskCreatedConsumer> _logger;

    public TaskCreatedConsumer(
        IConfiguration configuration,
        ILogger<TaskCreatedConsumer> logger)
    {
        _configuration = configuration;
        _logger = logger;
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

        var queue = _configuration["RabbitMq:Queue"]
            ?? "task-created";

        var routingKey = _configuration["RabbitMq:RoutingKey"]
            ?? "task.created";

        await using var connection =
            await factory.CreateConnectionAsync(
                "TaskTracker Notifications",
                stoppingToken);

        await using var channel =
            await connection.CreateChannelAsync(
                cancellationToken: stoppingToken);

        // Declare the same messaging topology as the publisher.
        await channel.ExchangeDeclareAsync(
            exchange: exchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            arguments: null,
            cancellationToken: stoppingToken);

        await channel.QueueDeclareAsync(
            queue: queue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null,
            cancellationToken: stoppingToken);

        await channel.QueueBindAsync(
            queue: queue,
            exchange: exchange,
            routingKey: routingKey,
            arguments: null,
            cancellationToken: stoppingToken);

        // Process one unacknowledged message at a time.
        await channel.BasicQosAsync(
            prefetchSize: 0,
            prefetchCount: 1,
            global: false,
            cancellationToken: stoppingToken);

        var consumer = new AsyncEventingBasicConsumer(channel);

        consumer.ReceivedAsync += async (_, eventArgs) =>
        {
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
                
                _logger.LogWarning(
                    "TEST: Received TaskId {TaskId}. Redelivered: {Redelivered}",
                    notification.TaskId,
                    eventArgs.Redelivered);

                // TEST ONLY:
                // Simulate an unexpected process crash before acknowledgement.
                // RabbitMQ should redeliver this message after the worker restarts.
                if (!eventArgs.Redelivered)
                {
                    _logger.LogCritical(
                        "TEST: Simulating a worker crash before acknowledging TaskId {TaskId}",
                        notification.TaskId);

                    Environment.FailFast(
                        "TEST: Simulated worker crash before message acknowledgement.");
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
            catch (Exception exception)
            {
                _logger.LogError(
                    exception,
                    "Failed to process a TaskCreated message. " +
                    "The message will be requeued.");

                // Do not lose the message when processing fails.
                await channel.BasicNackAsync(
                    deliveryTag: eventArgs.DeliveryTag,
                    multiple: false,
                    requeue: true);
            }
        };

        await channel.BasicConsumeAsync(
            queue: queue,
            autoAck: false,
            consumer: consumer,
            cancellationToken: stoppingToken);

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
}
