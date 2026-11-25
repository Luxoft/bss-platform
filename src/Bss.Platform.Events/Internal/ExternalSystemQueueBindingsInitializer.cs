using Bss.Platform.RabbitMq.Base;
using Bss.Platform.Events.Models;

using Microsoft.Extensions.Options;

using RabbitMQ.Client;

namespace Bss.Platform.Events.Internal;

internal sealed class ExternalSystemQueueBindingsInitializer(
    IExternalSystemBindingsResolver bindingsResolver,
    IOptions<RabbitIntegrationEventsOptions> eventOptions,
    IQueueDeclarationPolicy queuePolicy) : ICapRabbitInitializer
{
    public bool IsEnabled => bindingsResolver.ResolveQueueBindings().Count > 0;

    public Task InitializeAsync(IModel model, CancellationToken cancellationToken)
    {
        var exchangeName = eventOptions.Value.MessageQueue.ExchangeName;
        var bindings = bindingsResolver.ResolveQueueBindings();
        if (bindings.Count == 0) return Task.CompletedTask;

        OutputQueueBindings.Declare(model, exchangeName, bindings, queuePolicy, cancellationToken);

        return Task.CompletedTask;
    }
}
