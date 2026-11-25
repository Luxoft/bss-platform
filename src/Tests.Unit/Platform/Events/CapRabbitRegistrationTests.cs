using System.Reflection;

using Bss.Platform.Events;
using Bss.Platform.Events.Abstractions;
using Bss.Platform.Events.Interfaces;
using Bss.Platform.Events.Internal;
using Bss.Platform.RabbitMq.Schemas;

using DotNetCore.CAP;
using DotNetCore.CAP.Internal;

using Microsoft.Extensions.DependencyInjection;

using RabbitMQ.Client;

using Tests.Unit.Platform.RabbitMq;

using Xunit;

namespace Tests.Unit.Platform.Events;

public class CapRabbitRegistrationTests
{
    public record Input(string Value);
    public record Output(string Value);

    public class Processor : IIntegrationEventProcessor<Input>
    {
        public Input? Received { get; private set; }

        public Task ProcessAsync(Input message, CancellationToken token)
        {
            this.Received = message;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Fluent_registration_dispatches_and_publishes_through_Cap_and_exports_registered_contracts()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var schemas = new RecordingSchemaSender();
        services.AddSingleton<IRabbitSchemaSender>(schemas);
        services.AddPlatformIntegrationEvents<Processor, Input, Output>(
            events => events.AddInputEvent<Input>("in.order").AddOutputEvent<Output>("out.order"),
            options =>
            {
                options.MessageQueue.ExchangeName = "orders";
                options.MessageQueue.QueueName = "order-service";
            });
        var (publisher, published) = RecordingProxy<ICapPublisher>.Create();
        published.Handler = (method, _) => method.ReturnType == typeof(Task) ? Task.CompletedTask : null;
        var (transaction, _) = RecordingProxy<ICapTransaction>.Create();
        services.AddSingleton(publisher);
        services.AddSingleton(transaction);

        using var provider = services.BuildServiceProvider();
        var selector = provider.GetRequiredService<IConsumerServiceSelector>();
        var findConsumers = typeof(CapConsumerServiceSelector).GetMethod(
            "FindConsumersFromInterfaceTypes", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var descriptor = Assert.Single((IEnumerable<ConsumerExecutorDescriptor>)findConsumers.Invoke(selector, [provider])!);
        Assert.Equal("in.order", descriptor.Attribute.Name);
        Assert.Equal("order-service", descriptor.Attribute.Group);
        var executor = ActivatorUtilities.CreateInstance(provider, descriptor.ImplTypeInfo.AsType());
        var input = new Input("received");
        await (Task)descriptor.MethodInfo.Invoke(executor, [input, CancellationToken.None])!;
        Assert.Same(input, Assert.IsType<Processor>(provider.GetRequiredService<IIntegrationEventProcessor<Input>>()).Received);

        using var scope = provider.CreateScope();
        var output = new Output("sent");
        await scope.ServiceProvider.GetRequiredService<IIntegrationEventPublisher<Output>>().PublishAsync(output, CancellationToken.None);
        var sent = Assert.Single(published.Calls, x => x.Method == nameof(ICapPublisher.PublishAsync));
        Assert.Equal("out.order", sent.Arguments[0]);
        Assert.Same(output, sent.Arguments[1]);

        var export = Assert.Single(provider.GetServices<ICapRabbitInitializer>().OfType<RabbitExportEventsSchemaInitializer>());
        Assert.True(export.IsEnabled);
        await export.InitializeAsync(null!, CancellationToken.None);
        Assert.Equal(new RabbitSchemaSource("orders", "order-service"), schemas.Source);
        Assert.Equal(typeof(Input), Assert.Single(schemas.Types!.InputEvents).Value);
        Assert.Equal(typeof(Output), Assert.Single(schemas.Types.OutputEvents).Value);
        Assert.Contains(provider.GetServices<ICapRabbitInitializer>(), initializer => initializer is DeadLetterBindingsInitializer);
    }

    private sealed class RecordingSchemaSender : IRabbitSchemaSender
    {
        public IRabbitSchemaTypeProvider? Types { get; private set; }
        public RabbitSchemaSource? Source { get; private set; }

        public Task SendAsync(IModel channel, IRabbitSchemaTypeProvider types, RabbitSchemaSource source, CancellationToken cancellationToken)
        {
            this.Types = types;
            this.Source = source;
            return Task.CompletedTask;
        }
    }
}
