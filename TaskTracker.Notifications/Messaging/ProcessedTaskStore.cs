using Npgsql;

namespace TaskTracker.Notifications.Messaging;

public sealed class ProcessedTaskStore
{
    private readonly NpgsqlDataSource _dataSource;

    public ProcessedTaskStore(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    public async Task InitializeAsync(
        CancellationToken cancellationToken)
    {
        const string sql = """
            CREATE SCHEMA IF NOT EXISTS notifications;

            CREATE TABLE IF NOT EXISTS
                notifications.processed_task_created
            (
                task_id BIGINT PRIMARY KEY,
                processed_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            """;

        await using var command = _dataSource.CreateCommand(sql);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> TryRecordAsync(
        long taskId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO notifications.processed_task_created
                (task_id)
            VALUES
                (@taskId)
            ON CONFLICT (task_id) DO NOTHING
            RETURNING task_id;
            """;

        await using var command = _dataSource.CreateCommand(sql);

        command.Parameters.AddWithValue("taskId", taskId);

        var result = await command.ExecuteScalarAsync(cancellationToken);

        return result is not null;
    }
}