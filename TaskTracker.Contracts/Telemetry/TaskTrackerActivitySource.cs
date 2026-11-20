using System.Diagnostics;

namespace TaskTracker.Contracts.Telemetry;

public static class TaskTrackerActivitySource
{
    public const string Name = "TaskTracker";

    public static readonly ActivitySource Instance =
        new(Name, "1.0.0");
}
