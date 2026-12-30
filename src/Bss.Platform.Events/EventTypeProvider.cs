using System.Reflection;

using Bss.Platform.Events.Abstractions;
using Bss.Platform.Events.Interfaces;

namespace Bss.Platform.Events;

/// <summary>
/// Routing keys registered in bulk (<c>AddInputEvents</c>/<c>AddOutputEvents</c>) can be overridden for a concrete type
/// by a single registration (<c>AddInputEvent</c>/<c>AddOutputEvent</c>) regardless of call order.<br/>
/// A type registered by a single registration twice, or two different types sharing one routing key, is a configuration error.
/// </summary>
public class EventTypeProvider<TIn, TOut> : IEventTypeProvider, IIntegrationEventSetup<TIn, TOut>
{
    private readonly Registrations inputs = new("input");

    private readonly Registrations outputs = new("output");

    public IReadOnlyDictionary<Type, string> InputEvents => this.inputs.Routes;

    public IReadOnlyDictionary<Type, string> OutputEvents => this.outputs.Routes;

    public IIntegrationEventSetup<TIn, TOut> AddInputEvents<TEvent>(string prefix = "", params Assembly[] assemblies)
        where TEvent : TIn
    {
        this.inputs.AddBulk(this.FindTypes<TEvent>(assemblies), prefix);
        return this;
    }

    public IIntegrationEventSetup<TIn, TOut> AddInputEvent<TEvent>(string routingKey)
        where TEvent : class, TIn
    {
        this.inputs.AddSingle(typeof(TEvent), routingKey);
        return this;
    }

    public IIntegrationEventSetup<TIn, TOut> AddOutputEvents<TEvent>(string prefix = "", params Assembly[] assemblies)
        where TEvent : TOut
    {
        this.outputs.AddBulk(this.FindTypes<TEvent>(assemblies), prefix);
        return this;
    }

    public IIntegrationEventSetup<TIn, TOut> AddOutputEvent<TEvent>(string routingKey)
        where TEvent : class, TOut
    {
        this.outputs.AddSingle(typeof(TEvent), routingKey);
        return this;
    }

    public virtual bool IsAssignableAndSatisfyCondition<TAssignableTo>(TypeInfo typeInfo) =>
        typeInfo is { IsInterface: false, IsAbstract: false, IsNested: false }
        && typeof(TAssignableTo).IsAssignableFrom(typeInfo)
        && !typeInfo.Name.Contains('<');

    /// <summary>Throws when two different types share one routing key, within input or within output events.</summary>
    public void Validate()
    {
        this.inputs.Validate();
        this.outputs.Validate();
    }

    private IEnumerable<Type> FindTypes<TEvent>(Assembly[] assemblies) =>
        (assemblies.Length == 0 ? [typeof(TEvent).Assembly] : assemblies)
        .SelectMany(x => x.DefinedTypes)
        .Where(this.IsAssignableAndSatisfyCondition<TEvent>);

    private sealed class Registrations(string direction)
    {
        private readonly HashSet<Type> singles = [];

        public Dictionary<Type, string> Routes { get; } = [];

        public void AddBulk(IEnumerable<Type> types, string prefix)
        {
            foreach (var type in types.Where(x => !this.Routes.ContainsKey(x)))
            {
                this.Routes[type] = $"{prefix}{type.Name}";
            }
        }

        public void AddSingle(Type type, string routingKey)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(routingKey);
            if (!this.singles.Add(type))
            {
                throw new ArgumentException(
                    $"The {direction} event type '{type.FullName}' is already registered with routing key '{this.Routes[type]}'.",
                    nameof(routingKey));
            }

            this.Routes[type] = routingKey;
        }

        public void Validate()
        {
            var conflict = this.Routes
                .GroupBy(x => x.Value, StringComparer.Ordinal)
                .FirstOrDefault(x => x.Count() > 1);
            if (conflict is not null)
            {
                throw new InvalidOperationException(
                    $"The {direction} routing key '{conflict.Key}' is assigned to several types: "
                    + string.Join(", ", conflict.Select(x => $"'{x.Key.FullName}'")) + ".");
            }
        }
    }
}
