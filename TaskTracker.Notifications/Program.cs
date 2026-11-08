
using TaskTracker.Notifications.Messaging;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHostedService<TaskCreatedConsumer>();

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
