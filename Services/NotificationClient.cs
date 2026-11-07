using System.Net.Http.Json;
using TaskTracker.Contracts;

namespace TaskTracker.Services;

public sealed class NotificationClient
{
    private readonly HttpClient _httpClient;

    public NotificationClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task SendTaskCreatedAsync(
        TaskCreatedNotification notification,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsJsonAsync(
            "internal/notifications/task-created",
            notification,
            cancellationToken);

        response.EnsureSuccessStatusCode();
    }
}