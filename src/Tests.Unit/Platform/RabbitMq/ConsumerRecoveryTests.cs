using System.Collections.Concurrent;
using System.Text;

using Bss.Platform.RabbitMq;
using Bss.Platform.RabbitMq.Base;
using Bss.Platform.RabbitMq.Consumer;
using Bss.Platform.RabbitMq.Consumer.BackgroundServices;
using Bss.Platform.RabbitMq.Consumer.Interfaces;
using Bss.Platform.RabbitMq.Consumer.Services;
using Bss.Platform.RabbitMq.Consumer.Settings;
using Bss.Platform.RabbitMq.Interfaces;
using Bss.Platform.RabbitMq.Services;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

using Xunit;

namespace Tests.Unit.Platform.RabbitMq;

public class ConsumerRecoveryTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    public static TheoryData<string> Failures => ["closed", "timeout", "pipelining"];

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Failed_channel_is_replaced_and_consuming_continues(string failure)
    {
        // Arrange
        var broken = new FakeChannel(_ => throw Failure(failure));
        var healthy = new FakeChannel(call => call == 1 ? Message("payload") : null);
        var broker = new FakeBroker(broken, healthy);
        await using var app = new App(new QueueClient(broker));

        // Act
        await app.StartAsync();
        var received = await app.Processor.Received.Task.WaitAsync(Deadline);

        // Assert
        Assert.Equal("payload", received);
        Assert.Contains(broken.Proxy.Calls, x => x.Method == nameof(IDisposable.Dispose));
        Assert.DoesNotContain(broker.Proxy.Calls, x => x.Method == nameof(IDisposable.Dispose));
        Assert.False(app.Consumer.ExecuteTask!.IsCompleted);
    }

    [Fact]
    public async Task Lost_connection_is_replaced_and_reconnecting_is_retried()
    {
        // Arrange
        var first = new FakeBroker(new FakeChannel(_ => throw Failure("closed")));
        first.IsOpen = false;
        var second = new FakeBroker(new FakeChannel(call => call == 1 ? Message("payload") : null));
        var client = new QueueClient(first, null, null, second);
        await using var app = new App(client);

        // Act
        await app.StartAsync();
        var received = await app.Processor.Received.Task.WaitAsync(Deadline);

        // Assert
        Assert.Equal("payload", received);
        Assert.Contains(first.Proxy.Calls, x => x.Method == nameof(IDisposable.Dispose));
        Assert.Equal(0, client.Remaining);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replaced_channel_declares_the_consumer_topology_unless_it_was_removed(bool ownsTopology)
    {
        // Arrange
        var healthy = new FakeChannel(call => call == 1 ? Message("payload") : null);
        var broker = new FakeBroker(new FakeChannel(_ => throw Failure("closed")), healthy);
        await using var app = new App(
            new QueueClient(broker),
            services =>
            {
                if (!ownsTopology)
                {
                    services.RemoveRabbitMqInitializer<ConsumerTopologyInitializer>();
                }
            });

        // Act
        await app.StartAsync();
        await app.Processor.Received.Task.WaitAsync(Deadline);

        // Assert
        Assert.Equal(ownsTopology, healthy.Proxy.Calls.Any(x => x.Method == nameof(IModel.QueueDeclare)));
    }

    [Fact]
    public async Task Failure_while_replacing_the_channel_is_retried()
    {
        // Arrange
        var notReady = new FakeChannel(_ => null) { DeclareFailure = Interrupted(404) };
        var healthy = new FakeChannel(call => call == 1 ? Message("payload") : null);
        var broker = new FakeBroker(new FakeChannel(_ => throw Failure("closed")), notReady, healthy);
        await using var app = new App(new QueueClient(broker));

        // Act
        await app.StartAsync();
        var received = await app.Processor.Received.Task.WaitAsync(Deadline);

        // Assert
        Assert.Equal("payload", received);
        Assert.Contains(notReady.Proxy.Calls, x => x.Method == nameof(IDisposable.Dispose));
    }

    [Fact]
    public async Task Stopping_during_recovery_ends_the_consumer()
    {
        // Arrange
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var broker = new FakeBroker(
            new FakeChannel(
                _ =>
                {
                    failed.TrySetResult();
                    throw Failure("closed");
                }));
        await using var app = new App(new QueueClient(broker), retryDelay: TimeSpan.FromMinutes(5));
        await app.StartAsync();
        await failed.Task.WaitAsync(Deadline);

        // Act
        await app.Consumer.StopAsync(default).WaitAsync(Deadline);

        // Assert
        Assert.True(app.Consumer.ExecuteTask!.IsCompleted);
        Assert.False(app.Consumer.ExecuteTask.IsFaulted);
    }

    [Fact]
    public async Task Single_active_consumer_reports_a_read_failure_and_gives_up_its_lock()
    {
        // Arrange
        var locks = new RecordingLock();
        using var consumer = new OfflineConsumer(locks, new FailingReader());
        var (channel, _) = RecordingProxy<IModel>.Create();

        // Act
        var first = await Record.ExceptionAsync(() => consumer.ConsumeAsync(channel, default).WaitAsync(Deadline));
        var second = await Record.ExceptionAsync(() => consumer.ConsumeAsync(channel, default).WaitAsync(Deadline));

        // Assert
        Assert.IsType<AlreadyClosedException>(first);
        Assert.IsType<AlreadyClosedException>(second);
        Assert.Equal(["obtain", "release", "obtain", "release"], locks.Calls);
    }

    private static Exception Failure(string kind) => kind switch
    {
        "closed" => new AlreadyClosedException(Reason(406)),
        "timeout" => new TimeoutException(),
        _ => new NotSupportedException("Pipelining of requests forbidden")
    };

    private static OperationInterruptedException Interrupted(ushort code) => new(Reason(code));

    private static ShutdownEventArgs Reason(ushort code) => new(ShutdownInitiator.Peer, code, "closed by the broker");

    private static BasicGetResult Message(string body) =>
        new(1, false, "events", "Event", 0, RecordingProxy<IBasicProperties>.Create().Object, Encoding.UTF8.GetBytes(body));

    private sealed class FakeChannel
    {
        private int reads;

        public FakeChannel(Func<int, BasicGetResult?> read)
        {
            (this.Model, this.Proxy) = RecordingProxy<IModel>.Create();
            this.Proxy.Handler = (method, _) => method.Name switch
            {
                nameof(IModel.BasicGet) => read(Interlocked.Increment(ref this.reads)),
                nameof(IModel.QueueDeclare) when this.DeclareFailure is { } failure => throw failure,
                _ => method.ReturnType != typeof(void) && method.ReturnType.IsValueType ? Activator.CreateInstance(method.ReturnType) : null
            };
        }

        public IModel Model { get; }

        public RecordingProxy<IModel> Proxy { get; }

        public Exception? DeclareFailure { get; init; }
    }

    private sealed class FakeBroker
    {
        public FakeBroker(params FakeChannel[] channels)
        {
            var remaining = new ConcurrentQueue<FakeChannel>(channels);
            (this.Connection, this.Proxy) = RecordingProxy<IConnection>.Create();
            this.Proxy.Handler = (method, _) => method.Name switch
            {
                nameof(IConnection.CreateModel) => remaining.TryDequeue(out var next) ? next.Model : throw new InvalidOperationException("No more channels"),
                "get_IsOpen" => this.IsOpen,
                _ => null
            };
        }

        public bool IsOpen { get; set; } = true;

        public IConnection Connection { get; }

        public RecordingProxy<IConnection> Proxy { get; }
    }

    private sealed class QueueClient(params FakeBroker?[] brokers) : IRabbitMqClient
    {
        private readonly ConcurrentQueue<FakeBroker?> remaining = new(brokers);

        public int Remaining => this.remaining.Count;

        public Task<IConnection?> TryConnectAsync(int? attempts, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(this.remaining.TryDequeue(out var next) ? next?.Connection : null);
        }
    }

    private sealed class ReceivingProcessor : IRabbitMqMessageProcessor
    {
        public TaskCompletionSource<string> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ProcessAsync(IBasicProperties properties, string routingKey, string message, CancellationToken token)
        {
            this.Received.TrySetResult(message);
            return Task.CompletedTask;
        }
    }

    private sealed class App : IAsyncDisposable
    {
        private readonly ServiceProvider provider;

        public App(IRabbitMqClient client, Action<IServiceCollection>? setup = null, TimeSpan? retryDelay = null)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["RabbitMQ:Exchange"] = "events",
                    ["RabbitMQ:Server:Host"] = "localhost",
                    ["RabbitMQ:Consumer:Queue"] = "input",
                    ["RabbitMQ:Consumer:ReceiveMessageDelayMilliseconds"] = "10"
                }).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddPlatformRabbitMqClient(configuration).AddPlatformRabbitMqConsumer<ReceivingProcessor>(configuration);
            setup?.Invoke(services);

            // Startup topology uses its own connection, so only the consumer sees the scripted one.
            var (startup, startupProxy) = RecordingProxy<IConnection>.Create();
            startupProxy.Handler = (method, _) => method.Name == nameof(IConnection.CreateModel) ? RecordingProxy<IModel>.Create().Object : null;
            services.AddSingleton<IRabbitMqClient>(new InitializationTests.FakeClient(startup));
            this.provider = services.BuildServiceProvider();
            this.Processor = (ReceivingProcessor)this.provider.GetRequiredService<IRabbitMqMessageProcessor>();
            this.Consumer = ActivatorUtilities.CreateInstance<RabbitMqBackgroundService>(this.provider, client);
            this.Consumer.RetryDelay = retryDelay ?? TimeSpan.FromMilliseconds(10);
        }

        public ReceivingProcessor Processor { get; }

        public RabbitMqBackgroundService Consumer { get; }

        public async Task StartAsync()
        {
            await this.provider.GetRequiredService<RabbitMqInitializationService>().StartAsync(default);
            await this.Consumer.StartAsync(default);
        }

        public async ValueTask DisposeAsync()
        {
            await this.Consumer.StopAsync(default);
            this.Consumer.Dispose();
            await this.provider.DisposeAsync();
        }
    }

    private sealed class RecordingLock : IRabbitMqConsumerLockService
    {
        public List<string> Calls { get; } = [];

        public bool TryObtainLock(SqlConnection connection)
        {
            this.Calls.Add("obtain");
            return true;
        }

        public void TryReleaseLock(SqlConnection connection) => this.Calls.Add("release");
    }

    private sealed class FailingReader : IRabbitMqMessageReader
    {
        public Task ReadAsync(IModel channel, CancellationToken token) => throw Failure("closed");
    }

    private sealed class OfflineConsumer(IRabbitMqConsumerLockService locks, IRabbitMqMessageReader reader)
        : SynchronizedConsumer(
            new SqlConnectionStringProvider(string.Empty),
            locks,
            NullLogger<SynchronizedConsumer>.Instance,
            reader,
            Options.Create(new RabbitMqConsumerSettings { Queue = "input" }))
    {
        protected override Task OpenAsync(SqlConnection sqlConnection, CancellationToken token) => Task.CompletedTask;
    }
}
