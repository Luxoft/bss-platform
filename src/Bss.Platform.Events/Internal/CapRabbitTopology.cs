using DotNetCore.CAP.RabbitMQ;

using Microsoft.Extensions.Logging;

using RabbitMQ.Client;

namespace Bss.Platform.Events.Internal;

/// <summary>
/// Runs CAP RabbitMQ initializers on channels rented from the CAP connection pool and tracks topology readiness.
/// Initializers that succeeded are not rerun by later attempts.
/// </summary>
internal sealed partial class CapRabbitTopology(
    IConnectionChannelPool connectionChannelPool,
    IEnumerable<ICapRabbitInitializer> initializers,
    ILogger<CapRabbitTopology> logger)
{
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly HashSet<ICapRabbitInitializer> completed = [];

    private readonly SemaphoreSlim sync = new(1, 1);

    /// <summary>Completes once every enabled initializer has succeeded.</summary>
    public Task Ready => this.ready.Task;

    /// <summary>
    /// Runs the pending initializers in <see cref="ICapRabbitInitializer.Order" />.
    /// Returns <c>false</c> when RabbitMQ is unreachable; other initializer errors propagate.
    /// </summary>
    public async Task<bool> TryInitializeAsync(CancellationToken cancellationToken)
    {
        await this.sync.WaitAsync(cancellationToken);
        try
        {
            foreach (var initializer in initializers.Where(x => !this.completed.Contains(x)).OrderBy(x => x.Order))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (initializer.IsEnabled && !await this.TryRunAsync(initializer, cancellationToken))
                {
                    return false;
                }

                this.completed.Add(initializer);
            }

            this.ready.TrySetResult();
            return true;
        }
        finally
        {
            this.sync.Release();
        }
    }

    private async Task<bool> TryRunAsync(ICapRabbitInitializer initializer, CancellationToken cancellationToken)
    {
        IModel channel;
        try
        {
            channel = connectionChannelPool.Rent();
        }
        catch (Exception exception)
        {
            // Renting only opens the pooled connection/channel, so any failure here means the broker is unavailable.
            this.LogConnectionFailed(initializer.GetType().Name, exception);
            return false;
        }

        try
        {
            using (channel)
            {
                await initializer.InitializeAsync(channel, cancellationToken);
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (RabbitFailures.IsConnectionFailure(exception))
        {
            this.LogConnectionFailed(initializer.GetType().Name, exception);
            return false;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"CAP RabbitMQ initializer {initializer.GetType().Name} failed.", exception);
        }
    }

    [LoggerMessage(LogLevel.Error, Message = "CAP RabbitMQ initializer {InitializerName} could not reach RabbitMQ")]
    partial void LogConnectionFailed(string initializerName, Exception exception);
}
