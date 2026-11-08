
using Microsoft.EntityFrameworkCore;
using TaskTracker.Data;
using TaskTracker.Messaging;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();

builder.Services.AddOpenApi();

builder.Services.AddSingleton<TaskCreatedPublisher>();

builder.Services.AddSingleton<IHostedService>(serviceProvider =>
    serviceProvider.GetRequiredService<TaskCreatedPublisher>());

var connectionString =
    builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException(
        "Database connection string is missing.");

builder.Services.AddDbContext<TaskTrackerDbContext>(options =>
    options.UseNpgsql(connectionString));

var app = builder.Build();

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
        version = "1.3"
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

app.Run();
