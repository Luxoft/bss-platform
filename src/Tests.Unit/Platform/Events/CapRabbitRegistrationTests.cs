using System.Reflection;

using Bss.Platform.Events;
using Bss.Platform.Events.Abstractions;
using Bss.Platform.Events.Interfaces;
using Bss.Platform.Events.Internal;
using Bss.Platform.Events.Models;
using Bss.Platform.Events.Publishers;
using Bss.Platform.RabbitMq.Schemas;

using DotNetCore.CAP;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.RabbitMQ;
using DotNetCore.CAP.Transport;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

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
                Broker(options.MessageQueue);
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

    [Fact]
    public void Message_queue_defaults_survive_replacing_the_options_object()
    {
        var options = new RabbitIntegrationEventsOptions { MessageQueue = new IntegrationEventsMessageQueueOptions { Enable = true } };

        Assert.Equal(5672, options.MessageQueue.Port);
        Assert.True(options.MessageQueue.EnableSchemaExport);
        Assert.Equal(5672, new RabbitIntegrationEventsOptions().MessageQueue.Port);
    }

    [Fact]
    public async Task Untyped_publisher_of_the_fluent_registration_uses_configured_routing_keys()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPlatformIntegrationEvents<LegacyProcessor>(
            events => events.AddOutputEvent<LegacyOutput>("EXT.custom.route"),
            options => Broker(options.MessageQueue));
        var (publisher, published) = RecordingProxy<ICapPublisher>.Create();
        published.Handler = (method, _) => method.ReturnType == typeof(Task) ? Task.CompletedTask : null;
        var (transaction, _) = RecordingProxy<ICapTransaction>.Create();
        services.AddSingleton(publisher);
        services.AddSingleton(transaction);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        await scope.ServiceProvider.GetRequiredService<IIntegrationEventPublisher>().PublishAsync(new LegacyOutput(), CancellationToken.None);

        var sent = Assert.Single(published.Calls, x => x.Method == nameof(ICapPublisher.PublishAsync));
        Assert.Equal("EXT.custom.route", sent.Arguments[0]);
    }

    [Fact]
    public async Task Bindings_and_schema_export_use_the_effective_Cap_exchange_including_version_suffix()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var schemas = new RecordingSchemaSender();
        services.AddSingleton<IRabbitSchemaSender>(schemas);
        services.AddPlatformIntegrationEvents<Processor, Input, Output>(
            events => events.AddInputEvent<Input>("in.order").AddOutputEvent<Output>("out.order"),
            options =>
            {
                Broker(options.MessageQueue);
                options.OverrideCapOptions = cap => cap.Version = "v2";
            });
        using var provider = services.BuildServiceProvider();

        Assert.Equal("orders.v2", provider.GetRequiredService<IConnectionChannelPool>().Exchange);
        var export = Assert.Single(provider.GetServices<ICapRabbitInitializer>().OfType<RabbitExportEventsSchemaInitializer>());
        await export.InitializeAsync(null!, CancellationToken.None);
        Assert.Equal("orders.v2", schemas.Source!.Exchange);
    }

    [Fact]
    public async Task Schema_export_suppresses_export_errors_but_propagates_connection_failures()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var schemas = new RecordingSchemaSender();
        services.AddSingleton<IRabbitSchemaSender>(schemas);
        services.AddPlatformIntegrationEvents<Processor, Input, Output>(
            events => events.AddInputEvent<Input>("in.order"),
            options => Broker(options.MessageQueue));
        using var provider = services.BuildServiceProvider();
        var export = Assert.Single(provider.GetServices<ICapRabbitInitializer>().OfType<RabbitExportEventsSchemaInitializer>());

        schemas.Failure = new InvalidOperationException("broken schema");
        await export.InitializeAsync(null!, CancellationToken.None);

        schemas.Failure = new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Library, 0, "connection lost"));
        await Assert.ThrowsAsync<AlreadyClosedException>(() => export.InitializeAsync(null!, CancellationToken.None));
    }

    [Fact]
    public void Fluent_registration_fails_on_conflicting_routing_keys()
    {
        var services = new ServiceCollection();

        var act = () => services.AddPlatformIntegrationEvents<Processor, Input, object>(
            events => events.AddOutputEvent<Output>("orders").AddOutputEvent<Input>("orders"),
            _ => { });

        Assert.Throws<InvalidOperationException>(act);
    }

    [Fact]
    public void Fluent_registration_holds_Cap_transport_until_topology_is_ready()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPlatformIntegrationEvents<Processor, Input, Output>(
            events => events.AddInputEvent<Input>("in.order"),
            options => Broker(options.MessageQueue));
        using var provider = services.BuildServiceProvider();

        Assert.IsType<TopologyAwareTransport>(provider.GetRequiredService<ITransport>());
        Assert.Single(provider.GetServices<IHostedService>().OfType<RabbitInitializersHostedService>());
    }

    [Fact]
    public void Assembly_registration_keeps_its_Cap_settings()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPlatformIntegrationEvents<GenericProcessorTests.LegacyProcessor>(
            typeof(GenericProcessorTests).Assembly,
            options =>
            {
                Broker(options.MessageQueue);
                options.MessageQueue.Host = "rabbit";
                options.MessageQueue.QueueName = "ignored-by-legacy";
                options.SqlServer.ConnectionString = "Server=.";
            });
        using var provider = services.BuildServiceProvider();

        var cap = provider.GetRequiredService<IOptions<CapOptions>>().Value;
        var rabbit = provider.GetRequiredService<IOptions<RabbitMQOptions>>().Value;
        Assert.Equal("orders", cap.DefaultGroupName);
        Assert.Equal(("rabbit", 5672, "orders", "quorum"), (rabbit.HostName, rabbit.Port, rabbit.ExchangeName, rabbit.QueueArguments.QueueType));
        Assert.Equal((ushort)1, rabbit.BasicQosOptions!.PrefetchCount);
        Assert.Equal(typeof(IntegrationEventPublisher), services.Single(x => x.ServiceType == typeof(IIntegrationEventPublisher)).ImplementationType);
        Assert.IsNotType<TopologyAwareTransport>(provider.GetRequiredService<ITransport>());
        Assert.Empty(provider.GetServices<IHostedService>().OfType<RabbitInitializersHostedService>());
    }

    private static void Broker(IntegrationEventsMessageQueueOptions queue)
    {
        queue.Host = "localhost";
        queue.UserName = "guest";
        queue.Secret = "guest";
        queue.VirtualHost = "/";
        queue.ExchangeName = "orders";
    }

    private sealed record LegacyOutput : IIntegrationEvent;

    public class LegacyProcessor : IIntegrationEventProcessor<IIntegrationEvent>
    {
        public Task ProcessAsync(IIntegrationEvent message, CancellationToken token) => Task.CompletedTask;
    }

    private sealed class RecordingSchemaSender : IRabbitSchemaSender
    {
        public IRabbitSchemaTypeProvider? Types { get; private set; }
        public RabbitSchemaSource? Source { get; private set; }
        public Exception? Failure { get; set; }

        public Task SendAsync(IModel channel, IRabbitSchemaTypeProvider types, RabbitSchemaSource source, CancellationToken cancellationToken)
        {
            this.Types = types;
            this.Source = source;
            return this.Failure is null ? Task.CompletedTask : Task.FromException(this.Failure);
        }
    }
}
