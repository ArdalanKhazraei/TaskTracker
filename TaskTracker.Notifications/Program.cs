
using Npgsql;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using OpenTelemetry.Exporter;
using System.Diagnostics;
using TaskTracker.Notifications;
using TaskTracker.Notifications.Messaging;
using TaskTracker.Contracts.Telemetry;

Activity.DefaultIdFormat = ActivityIdFormat.W3C;
Activity.ForceDefaultIdFormat = true;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddOpenTelemetry()
    .ConfigureResource(resource => resource
        .AddService(
            serviceName: "tasktracker-notifications",
            serviceVersion: "1.0.0"))
    .WithTracing(tracing => tracing
        .AddSource(TaskTrackerActivitySource.Name)
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddOtlpExporter(options =>
        {
            options.Endpoint = new Uri(
                "http://tempo.observability.svc.cluster.local:4317");
            options.Protocol = OtlpExportProtocol.Grpc;
        })
        .AddConsoleExporter());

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
