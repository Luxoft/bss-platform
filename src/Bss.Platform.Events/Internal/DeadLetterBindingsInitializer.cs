using Bss.Platform.RabbitMq.Base;

using RabbitMQ.Client;

namespace Bss.Platform.Events.Internal;

internal sealed class DeadLetterBindingsInitializer(string exchange, string queue, IQueueDeclarationPolicy queuePolicy) : ICapRabbitInitializer
{
    public Task InitializeAsync(IModel model, CancellationToken cancellationToken)
    {
        model.ExchangeDeclare(exchange, ExchangeType.Fanout, true);
        queuePolicy.Declare(model, queue);
        model.QueueBind(queue, exchange, string.Empty);
        return Task.CompletedTask;
    }
}
