using DotNetCore.CAP.RabbitMQ;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bss.Platform.Events.Internal;

internal sealed partial class RabbitInitializersHostedService(
    IConnectionChannelPool connectionChannelPool,
    IEnumerable<ICapRabbitInitializer> initializers,
    ILogger<RabbitInitializersHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var initializer in initializers.OrderBy(x => x.Order))
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!initializer.IsEnabled) continue;
                using var channel = connectionChannelPool.Rent();
                await initializer.InitializeAsync(channel, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                this.LogInitializerFailed(initializer.GetType().Name, ex);
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(LogLevel.Error, Message = "Rabbit initializer {InitializerName} failed to run")]
    partial void LogInitializerFailed(string initializerName, Exception ex);
}
