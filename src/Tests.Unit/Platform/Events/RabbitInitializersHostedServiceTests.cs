using Bss.Platform.Events.Internal;
using Bss.Platform.Events.Models;

using DotNetCore.CAP;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Transport;

using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

using Xunit;

namespace Tests.Unit.Platform.Events;

public class RabbitInitializersHostedServiceTests
{
    private sealed class RecordingInitializer(int order = 0, bool enabled = true, Exception? failure = null) : ICapRabbitInitializer
    {
        public int Calls { get; private set; }

        public int Order => order;

        public bool IsEnabled => enabled;

        public Task InitializeAsync(IModel model, CancellationToken cancellationToken)
        {
            this.Calls++;
            return failure is null ? Task.CompletedTask : Task.FromException(failure);
        }
    }

    private static CapRabbitTopology Topology(FakeConnectionChannelPool pool, params ICapRabbitInitializer[] initializers) =>
        new(pool, initializers, NullLogger<CapRabbitTopology>.Instance);

    private static RabbitInitializersHostedService Service(CapRabbitTopology topology, bool requireBroker = false) =>
        new(topology, Options.Create(new RabbitIntegrationEventsOptions { RequireBrokerOnStartup = requireBroker }),
            NullLogger<RabbitInitializersHostedService>.Instance)
        {
            RetryDelay = TimeSpan.FromMilliseconds(1)
        };

    private static Exception Unreachable() => new BrokerUnreachableException(new IOException("down"));

    private static Exception PreconditionFailed() =>
        new OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 406, "PRECONDITION_FAILED", 50, 10));

    [Fact]
    public async Task Runs_enabled_initializers_and_completes_readiness()
    {
        var first = new RecordingInitializer(order: 1);
        var disabled = new RecordingInitializer(enabled: false);
        var last = new RecordingInitializer(order: 1000);
        var topology = Topology(new FakeConnectionChannelPool(), last, disabled, first);

        await Service(topology).StartAsync(CancellationToken.None);

        topology.Ready.IsCompletedSuccessfully.Should().BeTrue();
        (first.Calls, last.Calls, disabled.Calls).Should().Be((1, 1, 0));
    }

    [Fact]
    public async Task Retries_connection_failures_during_startup_without_rerunning_completed_initializers()
    {
        // the first initializer gets a channel, the second one cannot rent a channel twice
        var pool = new FakeConnectionChannelPool();
        pool.RentFailures.Enqueue(null);
        pool.RentFailures.Enqueue(Unreachable());
        pool.RentFailures.Enqueue(Unreachable());
        var first = new RecordingInitializer(order: 1);
        var second = new RecordingInitializer(order: 2);
        var topology = Topology(pool, first, second);

        await Service(topology).StartAsync(CancellationToken.None);

        topology.Ready.IsCompletedSuccessfully.Should().BeTrue();
        first.Calls.Should().Be(1);
        second.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Aborts_startup_when_broker_is_required_and_unreachable()
    {
        var pool = new FakeConnectionChannelPool();
        for (var i = 0; i < RabbitInitializersHostedService.StartupAttempts; i++)
        {
            pool.RentFailures.Enqueue(Unreachable());
        }

        var topology = Topology(pool, new RecordingInitializer());

        var act = () => Service(topology, requireBroker: true).StartAsync(CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        pool.RentCount.Should().Be(RabbitInitializersHostedService.StartupAttempts);
        topology.Ready.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task Starts_degraded_and_initializes_in_background_when_broker_is_optional()
    {
        var pool = new FakeConnectionChannelPool();
        for (var i = 0; i < RabbitInitializersHostedService.StartupAttempts + 2; i++)
        {
            pool.RentFailures.Enqueue(Unreachable());
        }

        var initializer = new RecordingInitializer();
        var topology = Topology(pool, initializer);
        using var service = Service(topology);

        await service.StartAsync(CancellationToken.None);

        topology.Ready.IsCompleted.Should().BeFalse();
        await topology.Ready.WaitAsync(TimeSpan.FromSeconds(5));
        initializer.Calls.Should().Be(1);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Aborts_startup_on_topology_errors_regardless_of_broker_requirement()
    {
        var failing = new RecordingInitializer(order: 1, failure: PreconditionFailed());
        var later = new RecordingInitializer(order: 2);
        var topology = Topology(new FakeConnectionChannelPool(), failing, later);

        var act = () => Service(topology).StartAsync(CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithInnerException(typeof(OperationInterruptedException));
        later.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Connection_loss_inside_an_initializer_is_retried()
    {
        var connectionLost = new OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "CONNECTION_FORCED"));
        var initializer = new FailOnceInitializer(connectionLost);
        var topology = Topology(new FakeConnectionChannelPool(), initializer);

        await Service(topology).StartAsync(CancellationToken.None);

        topology.Ready.IsCompletedSuccessfully.Should().BeTrue();
        initializer.Calls.Should().Be(2);
    }

    [Fact]
    public async Task Transport_holds_sending_until_topology_is_ready()
    {
        var inner = new RecordingTransport();
        var topology = Topology(new FakeConnectionChannelPool(), new RecordingInitializer());
        var transport = new TopologyAwareTransport(inner, topology) { ReadinessTimeout = TimeSpan.FromSeconds(5) };
        var message = new TransportMessage(new Dictionary<string, string?>(), null);

        var sending = transport.SendAsync(message);
        await Task.Delay(50);
        sending.IsCompleted.Should().BeFalse();

        await topology.TryInitializeAsync(CancellationToken.None);

        (await sending).Succeeded.Should().BeTrue();
        inner.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task Transport_fails_without_sending_when_topology_is_not_ready_in_time()
    {
        var inner = new RecordingTransport();
        var topology = Topology(new FakeConnectionChannelPool(), new RecordingInitializer());
        var transport = new TopologyAwareTransport(inner, topology) { ReadinessTimeout = TimeSpan.FromMilliseconds(10) };

        var result = await transport.SendAsync(new TransportMessage(new Dictionary<string, string?>(), null));

        result.Succeeded.Should().BeFalse();
        inner.Sent.Should().BeEmpty();
    }

    private sealed class FailOnceInitializer(Exception failure) : ICapRabbitInitializer
    {
        public int Calls { get; private set; }

        public Task InitializeAsync(IModel model, CancellationToken cancellationToken) =>
            ++this.Calls == 1 ? Task.FromException(failure) : Task.CompletedTask;
    }

    private sealed class RecordingTransport : ITransport
    {
        public List<TransportMessage> Sent { get; } = [];

        public BrokerAddress BrokerAddress => new("RabbitMQ", "localhost");

        public Task<OperateResult> SendAsync(TransportMessage message)
        {
            this.Sent.Add(message);
            return Task.FromResult(OperateResult.Success);
        }
    }
}
