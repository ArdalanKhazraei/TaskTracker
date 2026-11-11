namespace TaskTracker.Middleware;

public sealed class CorrelationIdMiddleware
{
    public const string HeaderName = "X-Correlation-ID";

    private readonly RequestDelegate _next;
    private readonly ILogger<CorrelationIdMiddleware> _logger;

    public CorrelationIdMiddleware(
        RequestDelegate next,
        ILogger<CorrelationIdMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var suppliedId = context.Request.Headers[HeaderName].FirstOrDefault();

        var correlationId = IsValid(suppliedId)
            ? suppliedId!
            : Guid.NewGuid().ToString("N");

        // Make the ID available to downstream ASP.NET Core components.
        context.TraceIdentifier = correlationId;

        // Return it to the HTTP caller.
        context.Response.Headers[HeaderName] = correlationId;

        // Add it to every log entry written inside this request scope.
        using (_logger.BeginScope(
            new Dictionary<string, object>
            {
                ["CorrelationId"] = correlationId
            }))
        {
            await _next(context);
        }
    }

    private static bool IsValid(string? value)
    {
        return !string.IsNullOrWhiteSpace(value)
            && value.Length <= 128
            && value.All(character =>
                !char.IsControl(character));
    }
}