using TaskTracker.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();

builder.Services.AddOpenApi();

var notificationServiceBaseUrl =
    builder.Configuration["NotificationService:BaseUrl"]
    ?? "http://tasktracker-notifications";

builder.Services.AddHttpClient<NotificationClient>(client =>
{
    client.BaseAddress = new Uri(notificationServiceBaseUrl);

    // Avoid letting an unavailable notification service
    // hold up an API request indefinitely.
    client.Timeout = TimeSpan.FromSeconds(3);
});

var app = builder.Build();

// Liveness endpoint
app.MapGet("/health/live", () =>
    Results.Ok(new
    {
        status = "Healthy"
    }));

// Readiness endpoint
app.MapGet("/health/ready", () =>
    Results.Ok(new
    {
        status = "Ready"
    }));

// Receive task-created notifications
app.MapPost(
    "/internal/notifications/task-created",
    (
        TaskCreatedNotification notification,
        ILogger<Program> logger) =>
    {
        logger.LogInformation(
            "Received TaskCreated notification. " +
            "TaskId: {TaskId}, Title: {Title}, CreatedAtUtc: {CreatedAtUtc}",
            notification.TaskId,
            notification.Title,
            notification.CreatedAtUtc);

        return Results.Accepted();
    });

app.Run();

public sealed record TaskCreatedNotification(
    int TaskId,
    string Title,
    DateTime CreatedAtUtc);