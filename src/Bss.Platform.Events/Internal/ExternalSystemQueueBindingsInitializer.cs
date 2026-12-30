using Bss.Platform.RabbitMq.Base;

using DotNetCore.CAP.RabbitMQ;

using RabbitMQ.Client;

namespace Bss.Platform.Events.Internal;

/// <summary>Binds external system queues to the effective CAP exchange (including the CAP version suffix).</summary>
internal sealed class ExternalSystemQueueBindingsInitializer(
    IExternalSystemBindingsResolver bindingsResolver,
    IConnectionChannelPool connectionChannelPool,
    IQueueDeclarationPolicy queuePolicy) : ICapRabbitInitializer
{
    public bool IsEnabled => bindingsResolver.ResolveQueueBindings().Count > 0;

    public Task InitializeAsync(IModel model, CancellationToken cancellationToken)
    {
        var bindings = bindingsResolver.ResolveQueueBindings();
        if (bindings.Count > 0)
        {
            OutputQueueBindings.Declare(model, connectionChannelPool.Exchange, bindings, queuePolicy, cancellationToken);
        }

        return Task.CompletedTask;
    }
}
