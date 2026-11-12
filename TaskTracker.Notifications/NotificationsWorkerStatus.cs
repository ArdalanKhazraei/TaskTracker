namespace TaskTracker.Notifications;

public sealed class NotificationsWorkerStatus
{
    private volatile bool _isReady;

    public bool IsReady => _isReady;

    public void SetReady(bool isReady)
    {
        _isReady = isReady;
    }
}