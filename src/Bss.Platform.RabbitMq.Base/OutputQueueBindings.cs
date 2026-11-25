using RabbitMQ.Client;

namespace Bss.Platform.RabbitMq.Base;

public static class OutputQueueBindings
{
    public static void Declare(
        IModel channel,
        string exchange,
        IReadOnlyDictionary<string, IReadOnlyList<string>> bindings,
        IQueueDeclarationPolicy queuePolicy,
        CancellationToken cancellationToken)
    {
        channel.ExchangeDeclare(exchange, ExchangeType.Topic, true);
        foreach (var (queue, routes) in bindings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentException.ThrowIfNullOrWhiteSpace(queue);
            queuePolicy.Declare(channel, queue);
            foreach (var route in routes.Distinct(StringComparer.Ordinal))
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(route);
                channel.QueueBind(queue, exchange, route);
            }
        }
    }
}
