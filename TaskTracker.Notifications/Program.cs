
using Npgsql;
using TaskTracker.Notifications;
using TaskTracker.Notifications.Messaging;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHostedService<TaskCreatedConsumer>();

var connectionString =
    builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException(
        "ConnectionStrings:DefaultConnection is not configured.");

builder.Services.AddSingleton(
    NpgsqlDataSource.Create(connectionString));

builder.Services.AddSingleton<ProcessedTaskStore>();

builder.Services.AddSingleton<NotificationsWorkerStatus>();

var app = builder.Build();

// Liveness: the application process is running.
app.MapGet("/health/live", () =>
    Results.Ok(new
    {
        status = "Healthy"
    }));

// Readiness: the worker application has started.
app.MapGet("/health/ready", (
    NotificationsWorkerStatus workerStatus) =>
{
    return workerStatus.IsReady
        ? Results.Ok(new { status = "Ready" })
        : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
});

app.Run();
