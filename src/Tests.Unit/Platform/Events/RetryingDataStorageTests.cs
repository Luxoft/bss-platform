using System.Data.Common;
using System.Reflection;

using Bss.Platform.Events;
using Bss.Platform.Events.Abstractions;
using Bss.Platform.Events.Interfaces;
using Bss.Platform.Events.Internal;

using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Persistence;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Xunit;

namespace Tests.Unit.Platform.Events;

public class RetryingDataStorageTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private static readonly Message Received = new(new Dictionary<string, string?>(), null);

    [Fact]
    public async Task Received_message_is_held_until_the_storage_is_available()
    {
        // Arrange
        var (inner, fake) = CreateInner(failures: 30, () => new StorageException());
        var logger = new RecordingLogger();
        using var storage = Create(inner, logger);

        // Act
        var stored = await storage.StoreReceivedMessageAsync("name", "group", Received).WaitAsync(Deadline);

        // Assert
        Assert.Same(fake.Stored, stored);
        Assert.Equal(31, fake.Calls.Count);
        Assert.All(fake.Calls, call => Assert.Equal(nameof(IDataStorage.StoreReceivedMessageAsync), call));
        Assert.Equal([LogLevel.Error, LogLevel.Information], logger.Levels);
    }

    [Fact]
    public async Task Received_exception_message_is_held_until_the_storage_is_available()
    {
        // Arrange
        var (inner, fake) = CreateInner(failures: 2, () => new TimeoutException());
        using var storage = Create(inner, new RecordingLogger());

        // Act
        await storage.StoreReceivedExceptionMessageAsync("name", "group", "content").WaitAsync(Deadline);

        // Assert
        Assert.Equal(3, fake.Calls.Count);
        Assert.All(fake.Calls, call => Assert.Equal(nameof(IDataStorage.StoreReceivedExceptionMessageAsync), call));
    }

    [Fact]
    public async Task Error_unrelated_to_availability_is_not_retried()
    {
        // Arrange
        var (inner, fake) = CreateInner(failures: 1, () => new InvalidOperationException());
        using var storage = Create(inner, new RecordingLogger());

        // Act
        var error = await Record.ExceptionAsync(() => storage.StoreReceivedMessageAsync("name", "group", Received));

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Single(fake.Calls);
    }

    [Theory]
    [InlineData(2628, false)]
    [InlineData(8152, false)]
    [InlineData(208, true)]
    [InlineData(4060, true)]
    [InlineData(-2, true)]
    public void Only_a_message_that_does_not_fit_the_table_is_not_held(int sqlErrorNumber, bool expected)
    {
        // Arrange

        // Act
        var held = RetryingDataStorage.IsHeldOnSqlError(sqlErrorNumber);

        // Assert
        Assert.Equal(expected, held);
    }

    [Fact]
    public async Task Disposing_releases_a_held_message()
    {
        // Arrange
        var (inner, _) = CreateInner(failures: int.MaxValue, () => new StorageException());
        var storage = Create(inner, new RecordingLogger());
        var held = storage.StoreReceivedMessageAsync("name", "group", Received);

        // Act
        storage.Dispose();
        var error = await Record.ExceptionAsync(() => held.WaitAsync(Deadline));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(error);
    }

    [Fact]
    public async Task Publishing_still_fails_immediately()
    {
        // Arrange
        var (inner, fake) = CreateInner(failures: 1, () => new StorageException());
        using var storage = Create(inner, new RecordingLogger());

        // Act
        var error = await Record.ExceptionAsync(() => storage.StoreMessageAsync("name", Received));

        // Assert
        Assert.IsType<StorageException>(error);
        Assert.Single(fake.Calls);
    }

    [Fact]
    public async Task Other_operations_are_delegated()
    {
        // Arrange
        var (inner, fake) = CreateInner(failures: 0, () => new StorageException());
        using var storage = Create(inner, new RecordingLogger());
        var message = new MediumMessage { DbId = "1", Origin = Received, Content = "content" };

        // Act
        await storage.AcquireLockAsync("key", TimeSpan.Zero, "instance");
        await storage.ReleaseLockAsync("key", "instance");
        await storage.RenewLockAsync("key", TimeSpan.Zero, "instance");
        await storage.ChangePublishStateToDelayedAsync(["1"]);
        await storage.ChangePublishStateAsync(message, default);
        await storage.ChangeReceiveStateAsync(message, default);
        await storage.DeleteExpiresAsync("table", default);
        await storage.GetPublishedMessagesOfNeedRetry(default);
        await storage.ScheduleMessagesOfDelayedAsync((_, _) => Task.CompletedTask);
        await storage.GetReceivedMessagesOfNeedRetry(default);
        storage.GetMonitoringApi();

        // Assert
        Assert.Equal(
            [
                nameof(IDataStorage.AcquireLockAsync),
                nameof(IDataStorage.ReleaseLockAsync),
                nameof(IDataStorage.RenewLockAsync),
                nameof(IDataStorage.ChangePublishStateToDelayedAsync),
                nameof(IDataStorage.ChangePublishStateAsync),
                nameof(IDataStorage.ChangeReceiveStateAsync),
                nameof(IDataStorage.DeleteExpiresAsync),
                nameof(IDataStorage.GetPublishedMessagesOfNeedRetry),
                nameof(IDataStorage.ScheduleMessagesOfDelayedAsync),
                nameof(IDataStorage.GetReceivedMessagesOfNeedRetry),
                nameof(IDataStorage.GetMonitoringApi)
            ],
            fake.Calls);
    }

    [Fact]
    public void Integration_events_use_the_retrying_storage()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPlatformIntegrationEvents<Processor>(
            Assembly.GetExecutingAssembly(),
            options =>
            {
                options.SqlServer.ConnectionString = "Server=unused";
                options.MessageQueue.Enable = false;
            });
        using var provider = services.BuildServiceProvider();

        // Act
        var storages = provider.GetServices<IDataStorage>().ToArray();

        // Assert
        Assert.IsType<RetryingDataStorage>(Assert.Single(storages));
    }

    private static RetryingDataStorage Create(IDataStorage inner, ILogger<RetryingDataStorage> logger) =>
        new(inner, logger) { RetryDelay = TimeSpan.FromMilliseconds(5) };

    private static (IDataStorage Storage, FakeStorage Fake) CreateInner(int failures, Func<Exception> error)
    {
        var storage = DispatchProxy.Create<IDataStorage, FakeStorage>();
        var fake = (FakeStorage)(object)storage;
        fake.Failures = failures;
        fake.Error = error;
        return (storage, fake);
    }

    private sealed class StorageException() : DbException("Cannot open database");

    public class FakeStorage : DispatchProxy
    {
        public List<string> Calls { get; } = [];

        public MediumMessage Stored { get; } = new() { DbId = "1", Origin = Received, Content = "content" };

        public int Failures { get; set; }

        public Func<Exception> Error { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            this.Calls.Add(targetMethod!.Name);
            var error = this.Calls.Count <= this.Failures ? this.Error() : null;

            return targetMethod.ReturnType switch
            {
                var type when type == typeof(Task) => Complete<object?>(null, error),
                var type when type == typeof(Task<MediumMessage>) => Complete(this.Stored, error),
                var type when type == typeof(Task<bool>) => Complete(true, error),
                var type when type == typeof(Task<int>) => Complete(1, error),
                var type when type == typeof(Task<IEnumerable<MediumMessage>>) => Complete<IEnumerable<MediumMessage>>([], error),
                _ => null
            };
        }

        private static Task<T> Complete<T>(T result, Exception? error) =>
            error is null ? Task.FromResult(result) : Task.FromException<T>(error);
    }

    private sealed class RecordingLogger : ILogger<RetryingDataStorage>
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            this.Levels.Add(logLevel);
    }

    private sealed class Processor : IIntegrationEventProcessor
    {
        public Task ProcessAsync(IIntegrationEvent @event, CancellationToken token) => Task.CompletedTask;
    }
}
