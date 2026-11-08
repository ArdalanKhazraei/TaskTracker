
using System.Text.Json;
using RabbitMQ.Client;
using TaskTracker.Contracts;

namespace TaskTracker.Messaging;

public sealed class TaskCreatedPublisher : IHostedService, IAsyncDisposable
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<TaskCreatedPublisher> _logger;
    private readonly SemaphoreSlim _publishLock = new(1, 1);

    private IConnection? _connection;
    private IChannel? _channel;

    private string _exchange = string.Empty;
    private string _queue = string.Empty;
    private string _routingKey = string.Empty;

    public TaskCreatedPublisher(
        IConfiguration configuration,
        ILogger<TaskCreatedPublisher> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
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

        _exchange = _configuration["RabbitMq:Exchange"]
            ?? "tasktracker.events";

        _queue = _configuration["RabbitMq:Queue"]
            ?? "task-created";

        _routingKey = _configuration["RabbitMq:RoutingKey"]
            ?? "task.created";

        _connection = await factory.CreateConnectionAsync(
            "TaskTracker API",
            cancellationToken);

        _channel = await _connection.CreateChannelAsync(
            cancellationToken: cancellationToken);

        // Declare the exchange.
        await _channel.ExchangeDeclareAsync(
            exchange: _exchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken);

        // Declare a durable queue.
        await _channel.QueueDeclareAsync(
            queue: _queue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken);

        // Connect the queue to the exchange.
        await _channel.QueueBindAsync(
            queue: _queue,
            exchange: _exchange,
            routingKey: _routingKey,
            arguments: null,
            cancellationToken: cancellationToken);

        _logger.LogInformation(
            "Connected to RabbitMQ. Exchange: {Exchange}, Queue: {Queue}, RoutingKey: {RoutingKey}",
            _exchange,
            _queue,
            _routingKey);
    }

    public async Task PublishTaskCreatedAsync(
        TaskCreatedNotification notification,
        CancellationToken cancellationToken)
    {
        if (_channel is null)
        {
            throw new InvalidOperationException(
                "RabbitMQ channel has not been initialized.");
        }

        await _publishLock.WaitAsync(cancellationToken);

        try
        {
            var messageBody =
                JsonSerializer.SerializeToUtf8Bytes(notification);

            var properties = new BasicProperties
            {
                ContentType = "application/json",
                DeliveryMode = (DeliveryModes)2,
                MessageId = Guid.NewGuid().ToString("N"),
                Type = "TaskCreated"
            };

            await _channel.BasicPublishAsync(
                exchange: _exchange,
                routingKey: _routingKey,
                mandatory: true,
                basicProperties: properties,
                body: messageBody,
                cancellationToken: cancellationToken);

            _logger.LogInformation(
                "Published TaskCreated message for task {TaskId}",
                notification.TaskId);
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel is not null)
        {
            await _channel.DisposeAsync();
        }

        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }

        _publishLock.Dispose();
    }

    private string RequiredSetting(string key)
    {
        return _configuration[key]
            ?? throw new InvalidOperationException(
                $"Missing required configuration: {key}");
    }
}
