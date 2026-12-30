using Bss.Platform.Events.Abstractions;

using DotNetCore.CAP;

namespace Bss.Platform.Events.Publishers;

/// <summary>Assembly-based registration publisher: the routing key is the CLR type name.</summary>
public class IntegrationEventPublisher(ICapPublisher capPublisher, ICapTransaction capTransaction) : IIntegrationEventPublisher
{
    public Task PublishAsync(IIntegrationEvent @event, CancellationToken cancellationToken)
    {
        capPublisher.EnlistTransaction(capTransaction);
        return capPublisher.PublishAsync(@event.GetType().Name, @event, cancellationToken: cancellationToken);
    }
}

/// <summary>Fluent registration publisher: routing keys come from <see cref="IEventTypeProvider" />.</summary>
public class IntegrationEventPublisherNew<T>(ICapPublisher capPublisher, ICapTransaction capTransaction, IEventTypeProvider eventTypeProvider)
    : IntegrationEventPublisherBase<T>(capPublisher, capTransaction)
    where T : notnull
{
    private readonly ICapPublisher capPublisher = capPublisher;

    protected override async Task PublishInternalAsync(T @event, CancellationToken cancellationToken)
    {
        if (eventTypeProvider.InputEvents.TryGetValue(@event.GetType(), out var internalRoutingKey))
        {
            await this.capPublisher.PublishAsync(internalRoutingKey, @event, cancellationToken: cancellationToken);
        }

        if (eventTypeProvider.OutputEvents.TryGetValue(@event.GetType(), out var externalRoutingKey)
            && externalRoutingKey != internalRoutingKey)
        {
            await this.capPublisher.PublishAsync(externalRoutingKey, @event, cancellationToken: cancellationToken);
        }

        if (internalRoutingKey == null && externalRoutingKey == null)
        {
            throw new($"No routing key found for event type {@event.GetType().FullName}");
        }
    }
}

public abstract class IntegrationEventPublisherBase<T>(ICapPublisher capPublisher, ICapTransaction capTransaction)
    : IIntegrationEventPublisher<T>
{
    public Task PublishAsync(T @event, CancellationToken cancellationToken)
    {
        capPublisher.EnlistTransaction(capTransaction);
        return this.PublishInternalAsync(@event, cancellationToken);
    }

    protected abstract Task PublishInternalAsync(T @event, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IIntegrationEventPublisher" /> for the fluent registration:
/// routes through <see cref="IIntegrationEventPublisher{T}" /> so configured routing keys apply.
/// </summary>
internal sealed class RoutedIntegrationEventPublisher(IIntegrationEventPublisher<IIntegrationEvent> publisher) : IIntegrationEventPublisher
{
    public Task PublishAsync(IIntegrationEvent @event, CancellationToken cancellationToken) => publisher.PublishAsync(@event, cancellationToken);
}

internal static class CapPublisherExtensions
{
    public static void EnlistTransaction(this ICapPublisher capPublisher, ICapTransaction capTransaction)
    {
        if (capPublisher.Transaction is not null && capPublisher.Transaction != capTransaction)
        {
            throw new InvalidOperationException("There cannot be different CAP transactions within the same scope");
        }

        capPublisher.Transaction = capTransaction;
    }
}
