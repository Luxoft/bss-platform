using Bss.Platform.Events.Abstractions;

using DotNetCore.CAP;

using Microsoft.Extensions.Options;

namespace Bss.Platform.Events.Internal;

internal sealed class CapConsumerServiceSelectorNew<TEvent>(
    IServiceProvider services,
    IEventTypeProvider types,
    IOptions<CapOptions> options)
    : CapConsumerServiceSelector<TEvent>(services, typeof(TEvent).Assembly)
{
    protected override IEnumerable<Type> GetEventTypes() => types.InputEvents.Keys;

    protected override CapSubscribeAttribute CreateSubscribeAttribute(Type eventType) =>
        new(types.InputEvents[eventType]) { Group = options.Value.DefaultGroupName };
}
