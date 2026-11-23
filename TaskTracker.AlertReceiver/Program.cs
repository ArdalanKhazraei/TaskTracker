
var builder = WebApplication.CreateBuilder(args);

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new
{
    status = "Healthy"
}));

app.MapPost("/api/alerts", async (
    HttpRequest request,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    using var reader = new StreamReader(request.Body);

    var payload = await reader.ReadToEndAsync(cancellationToken);

    logger.LogInformation(
        "Received Alertmanager webhook payload: {Payload}",
        payload);

    return Results.Ok(new
    {
        status = "Received"
    });
});

app.Run();
