using System.Data.Common;

using DotNetCore.CAP.Persistence;

using Microsoft.Extensions.Logging;

namespace Bss.Platform.Events.Internal;

/// <summary>
/// CAP creates its tables once, at startup, and never retries. This keeps retrying in the background
/// until the database is available. CAP itself must not wait: it already accepts messages at this point.
/// </summary>
internal sealed class RetryingStorageInitializer(IStorageInitializer storage, ILogger<RetryingStorageInitializer> logger)
    : IStorageInitializer
{
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    internal Task Recovery { get; private set; } = Task.CompletedTask;

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await storage.InitializeAsync(cancellationToken);
        }
        catch (Exception e) when (IsUnavailable(e))
        {
            logger.LogError(e, "CAP storage is unavailable, its initialization will be retried every {RetryDelay}", this.RetryDelay);
            this.Recovery = Task.Run(() => this.RetryAsync(cancellationToken), CancellationToken.None);
        }
    }

    public string GetPublishedTableName() => storage.GetPublishedTableName();

    public string GetReceivedTableName() => storage.GetReceivedTableName();

    public string GetLockTableName() => storage.GetLockTableName();

    private async Task RetryAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await Task.Delay(this.RetryDelay, cancellationToken);
                await storage.InitializeAsync(cancellationToken);
                logger.LogInformation("CAP storage is available again and has been initialized");
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "CAP storage is still unavailable");
            }
        }
    }

    private static bool IsUnavailable(Exception exception) => exception is DbException or TimeoutException;
}
