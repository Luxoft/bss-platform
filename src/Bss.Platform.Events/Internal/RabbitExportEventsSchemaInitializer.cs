using Bss.Platform.Events.Abstractions;
using Bss.Platform.RabbitMq.Schemas;

using DotNetCore.CAP;

using Microsoft.Extensions.Options;

using RabbitMQ.Client;

namespace Bss.Platform.Events.Internal;

internal sealed class RabbitExportEventsSchemaInitializer(
    IRabbitSchemaSender sender,
    IOptions<RabbitSchemaOptions> schemaOptions,
    IOptions<RabbitMQOptions> rabbitOptions,
    IOptions<CapOptions> capOptions,
    IEventTypeProvider types,
    IExternalSystemBindingsResolver bindings) : ICapRabbitInitializer
{
    private IRabbitSchemaTypeProvider Contracts => new ContractTypes(types, bindings);

    public int Order => 1000;
    public bool IsEnabled => schemaOptions.Value.Enabled && this.Contracts.HasContracts;

    public Task InitializeAsync(IModel channel, CancellationToken cancellationToken) =>
        sender.SendAsync(
            channel,
            this.Contracts,
            new RabbitSchemaSource(rabbitOptions.Value.ExchangeName, capOptions.Value.DefaultGroupName),
            cancellationToken);

    private sealed class ContractTypes(IEventTypeProvider types, IExternalSystemBindingsResolver bindings) : IRabbitSchemaTypeProvider
    {
        public IReadOnlyDictionary<string, Type> InputEvents => types.InputEvents.ToDictionary(x => x.Value, x => x.Key);
        public IReadOnlyDictionary<string, Type> OutputEvents => bindings.ResolveOutputEventsForExport();
    }
}
