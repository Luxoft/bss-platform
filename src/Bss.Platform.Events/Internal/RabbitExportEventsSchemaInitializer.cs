using Bss.Platform.Events.Abstractions;
using Bss.Platform.RabbitMq.Schemas;

using DotNetCore.CAP;
using DotNetCore.CAP.RabbitMQ;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using RabbitMQ.Client;

namespace Bss.Platform.Events.Internal;

/// <summary>
/// Exports CAP input/output contracts. Export errors are logged and suppressed;
/// connection failures propagate so the startup policy retries the export.
/// </summary>
internal sealed partial class RabbitExportEventsSchemaInitializer(
    IRabbitSchemaSender sender,
    IOptions<RabbitSchemaOptions> schemaOptions,
    IConnectionChannelPool connectionChannelPool,
    IOptions<CapOptions> capOptions,
    IEventTypeProvider types,
    IExternalSystemBindingsResolver bindings,
    ILogger<RabbitExportEventsSchemaInitializer> logger) : ICapRabbitInitializer
{
    public int Order => 1000;

    public bool IsEnabled
    {
        get
        {
            try
            {
                return schemaOptions.Value.Enabled && this.Contracts.HasContracts;
            }
            catch (Exception exception)
            {
                this.LogExportFailed(exception);
                return false;
            }
        }
    }

    private IRabbitSchemaTypeProvider Contracts => new ContractTypes(types, bindings);

    public async Task InitializeAsync(IModel channel, CancellationToken cancellationToken)
    {
        try
        {
            await sender.SendAsync(
                channel,
                this.Contracts,
                new RabbitSchemaSource(connectionChannelPool.Exchange, capOptions.Value.DefaultGroupName),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (!RabbitFailures.IsConnectionFailure(exception))
        {
            this.LogExportFailed(exception);
        }
    }

    [LoggerMessage(LogLevel.Error, Message = "Failed to export RabbitMQ event schemas")]
    partial void LogExportFailed(Exception exception);

    private sealed class ContractTypes(IEventTypeProvider types, IExternalSystemBindingsResolver bindings) : IRabbitSchemaTypeProvider
    {
        public IReadOnlyDictionary<string, Type> InputEvents => types.InputEvents.ToDictionary(x => x.Value, x => x.Key, StringComparer.Ordinal);

        public IReadOnlyDictionary<string, Type> OutputEvents => bindings.ResolveOutputEventsForExport();
    }
}
