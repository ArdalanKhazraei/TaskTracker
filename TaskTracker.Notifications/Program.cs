
using Npgsql;
using TaskTracker.Notifications.Messaging;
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

var app = builder.Build();

// Liveness: the application process is running.
app.MapGet("/health/live", () =>
    Results.Ok(new
    {
        status = "Healthy"
    }));

// Readiness: the worker application has started.
app.MapGet("/health/ready", () =>
    Results.Ok(new
    {
        status = "Ready"
    }));

app.Run();
