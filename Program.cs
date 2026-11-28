
using Microsoft.EntityFrameworkCore;
using Prometheus;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using OpenTelemetry.Exporter;
using System.Diagnostics;
using TaskTracker.Data;
using TaskTracker.Outbox;
using TaskTracker.Middleware;
using TaskTracker.Contracts.Telemetry;

const string migrationArgument = "--migrate";

var runMigrations = args.Contains(
    migrationArgument,
    StringComparer.OrdinalIgnoreCase);

var builderArgs = args
    .Where(argument => !string.Equals(
        argument,
        migrationArgument,
        StringComparison.OrdinalIgnoreCase))
    .ToArray();

Activity.DefaultIdFormat = ActivityIdFormat.W3C;
Activity.ForceDefaultIdFormat = true;

var builder = WebApplication.CreateBuilder(builderArgs);

builder.Services.AddControllers();

builder.Services.AddProblemDetails();

builder.Services
    .AddOpenTelemetry()
    .ConfigureResource(resource => resource
        .AddService(
            serviceName: "tasktracker-api",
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

builder.Services.AddOpenApi();

var connectionString =
    builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException(
        "Database connection string is missing.");

builder.Services.AddDbContext<TaskTrackerDbContext>(options =>
    options.UseNpgsql(connectionString));

builder.Services.AddHostedService<OutboxPublisher>();

var app = builder.Build();

if (runMigrations)
{
    // Apply pending database migrations.
    await using (var scope = app.Services.CreateAsyncScope())
    {
        var db = scope.ServiceProvider
            .GetRequiredService<TaskTrackerDbContext>();

        await db.Database.MigrateAsync();
    }

    Console.WriteLine("Database migrations completed successfully.");

    await app.DisposeAsync();
    return;
}

app.UseMiddleware<CorrelationIdMiddleware>();

// Collect HTTP request metrics, including handled exceptions.
app.UseHttpMetrics();

// Convert unhandled exceptions into HTTP 500 responses.
app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapControllers();

// Liveness: the application process is running.
app.MapGet("/health/live", () =>
    Results.Ok(new
    {
        status = "Healthy",
        version = "2.1"
    }));

// Readiness: the application can communicate with its database.
app.MapGet("/health/ready", async (
    TaskTrackerDbContext db,
    CancellationToken cancellationToken) =>
{
    try
    {
        var canConnect = await db.Database.CanConnectAsync(
            cancellationToken);

        return canConnect
            ? Results.Ok(new { status = "Ready" })
            : Results.StatusCode(503);
    }
    catch
    {
        return Results.StatusCode(503);
    }
});

// Prometheus scrape endpoint.
app.MapMetrics();

app.Run();
