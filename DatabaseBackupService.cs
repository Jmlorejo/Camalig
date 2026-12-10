using Microsoft.Data.Sqlite;

namespace Camalig;

public sealed class DatabaseBackupService(AppDatabase database, ILogger<DatabaseBackupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(24));
        await BackupAsync(stoppingToken);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await BackupAsync(stoppingToken);
    }

    private async Task BackupAsync(CancellationToken cancellationToken)
    {
        try
        {
            await database.CreateBackupAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Database backup failed.");
        }
    }
}
