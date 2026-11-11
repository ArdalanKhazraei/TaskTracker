
namespace TaskTracker.Contracts;

public sealed record TaskCreatedNotification(
    int TaskId,
    string Title,
    DateTime CreatedAtUtc);
