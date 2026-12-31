using System.Data.Common;

using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Monitoring;
using DotNetCore.CAP.Persistence;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Bss.Platform.Events.Internal;

/// <summary>
/// CAP rejects a received message it cannot store. The broker redelivers it at once, and RabbitMQ 4 drops it
/// after 20 rejections. This keeps the message unacknowledged instead, until the database is available.
/// </summary>
internal sealed class RetryingDataStorage(IDataStorage storage, ILogger<RetryingDataStorage> logger) : IDataStorage, IDisposable
{
    private readonly CancellationTokenSource stopping = new();

    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    public Task<MediumMessage> StoreReceivedMessageAsync(string name, string group, Message content) =>
        this.HoldAsync(name, group, () => storage.StoreReceivedMessageAsync(name, group, content));

    public Task StoreReceivedExceptionMessageAsync(string name, string group, string content) =>
        this.HoldAsync(
            name,
            group,
            async () =>
            {
                await storage.StoreReceivedExceptionMessageAsync(name, group, content);
                return true;
            });

    public Task<bool> AcquireLockAsync(string key, TimeSpan ttl, string instance, CancellationToken token = default) =>
        storage.AcquireLockAsync(key, ttl, instance, token);

    public Task ReleaseLockAsync(string key, string instance, CancellationToken token = default) =>
        storage.ReleaseLockAsync(key, instance, token);

    public Task RenewLockAsync(string key, TimeSpan ttl, string instance, CancellationToken token = default) =>
        storage.RenewLockAsync(key, ttl, instance, token);

    public Task ChangePublishStateToDelayedAsync(string[] ids) => storage.ChangePublishStateToDelayedAsync(ids);

    public Task ChangePublishStateAsync(MediumMessage message, StatusName state, object? transaction = null) =>
        storage.ChangePublishStateAsync(message, state, transaction);

    public Task ChangeReceiveStateAsync(MediumMessage message, StatusName state) => storage.ChangeReceiveStateAsync(message, state);

    public Task<MediumMessage> StoreMessageAsync(string name, Message content, object? transaction = null) =>
        storage.StoreMessageAsync(name, content, transaction);

    public Task<int> DeleteExpiresAsync(string table, DateTime timeout, int batchCount = 1000, CancellationToken token = default) =>
        storage.DeleteExpiresAsync(table, timeout, batchCount, token);

    public Task<IEnumerable<MediumMessage>> GetPublishedMessagesOfNeedRetry(TimeSpan lookbackSeconds) =>
        storage.GetPublishedMessagesOfNeedRetry(lookbackSeconds);

    public Task ScheduleMessagesOfDelayedAsync(
        Func<object, IEnumerable<MediumMessage>, Task> scheduleTask,
        CancellationToken token = default) =>
        storage.ScheduleMessagesOfDelayedAsync(scheduleTask, token);

    public Task<IEnumerable<MediumMessage>> GetReceivedMessagesOfNeedRetry(TimeSpan lookbackSeconds) =>
        storage.GetReceivedMessagesOfNeedRetry(lookbackSeconds);

    public IMonitoringApi GetMonitoringApi() => storage.GetMonitoringApi();

    public void Dispose() => this.stopping.Cancel();

    /// <summary>
    /// A value that does not fit its column (2628, 8152) never will, and holding it would block the queue.
    /// </summary>
    internal static bool IsHeldOnSqlError(int number) => number is not (2628 or 8152);

    private static bool IsUnavailable(Exception exception) =>
        exception switch
        {
            SqlException e => IsHeldOnSqlError(e.Number),
            DbException or TimeoutException => true,
            _ => false
        };

    private async Task<T> HoldAsync<T>(string name, string group, Func<Task<T>> store)
    {
        var held = false;
        while (true)
        {
            try
            {
                var result = await store();
                if (held)
                {
                    logger.LogInformation("CAP storage is available again, held message '{Name}' of group '{Group}' has been stored", name, group);
                }

                return result;
            }
            catch (Exception e) when (IsUnavailable(e))
            {
                if (!held)
                {
                    held = true;
                    logger.LogError(
                        e,
                        "CAP storage is unavailable, message '{Name}' of group '{Group}' is held and will be stored again every {RetryDelay}",
                        name,
                        group,
                        this.RetryDelay);
                }
            }

            await Task.Delay(this.RetryDelay, this.stopping.Token);
        }
    }
}
