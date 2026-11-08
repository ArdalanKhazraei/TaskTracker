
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
        
        var deadLetterExchange =
            _configuration["RabbitMq:DeadLetterExchange"]
            ?? "tasktracker.dead";

        var deadLetterQueue =
            _configuration["RabbitMq:DeadLetterQueue"]
            ?? "task-created.dead";

        var deadLetterRoutingKey =
            _configuration["RabbitMq:DeadLetterRoutingKey"]
            ?? "task.created.dead";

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
                    "Rejecting it so RabbitMQ can dead-letter it.");

                await channel.BasicNackAsync(
                    deliveryTag: eventArgs.DeliveryTag,
                    multiple: false,
                    requeue: false);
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
