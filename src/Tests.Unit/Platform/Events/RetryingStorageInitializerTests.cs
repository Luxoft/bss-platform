using System.Data.Common;
using System.Reflection;

using Bss.Platform.Events;
using Bss.Platform.Events.Abstractions;
using Bss.Platform.Events.Interfaces;
using Bss.Platform.Events.Internal;

using DotNetCore.CAP.Persistence;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Xunit;

namespace Tests.Unit.Platform.Events;

public class RetryingStorageInitializerTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Available_storage_is_initialized_once()
    {
        // Arrange
        var storage = new FakeStorage(failures: 0);
        var logger = new RecordingLogger();
        var initializer = Create(storage, logger);

        // Act
        await initializer.InitializeAsync(default);
        await initializer.Recovery;

        // Assert
        Assert.Equal(1, storage.Attempts);
        Assert.Empty(logger.Levels);
    }

    [Fact]
    public async Task Unavailable_storage_does_not_block_startup_and_is_initialized_later()
    {
        // Arrange
        var storage = new FakeStorage(failures: 3);
        var logger = new RecordingLogger();
        var initializer = Create(storage, logger);

        // Act
        await initializer.InitializeAsync(default).WaitAsync(Deadline);
        await initializer.Recovery.WaitAsync(Deadline);

        // Assert
        Assert.Equal(4, storage.Attempts);
        Assert.Equal([LogLevel.Error, LogLevel.Warning, LogLevel.Warning, LogLevel.Information], logger.Levels);
    }

    [Fact]
    public async Task Stopping_ends_the_retries()
    {
        // Arrange
        var storage = new FakeStorage(failures: int.MaxValue);
        var initializer = Create(storage, new RecordingLogger());
        using var stopping = new CancellationTokenSource();
        await initializer.InitializeAsync(stopping.Token);

        // Act
        await stopping.CancelAsync();
        await initializer.Recovery.WaitAsync(Deadline);

        // Assert
        Assert.True(initializer.Recovery.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Invalid_configuration_still_fails_startup()
    {
        // Arrange
        var storage = new FakeStorage(failures: 1, () => new InvalidOperationException("No connection string"));
        var initializer = Create(storage, new RecordingLogger());

        // Act
        var error = await Record.ExceptionAsync(() => initializer.InitializeAsync(default));

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(1, storage.Attempts);
    }

    [Fact]
    public void Integration_events_use_the_retrying_initializer_with_the_configured_tables()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPlatformIntegrationEvents<Processor>(
            Assembly.GetExecutingAssembly(),
            options =>
            {
                options.SqlServer.ConnectionString = "Server=unused";
                options.SqlServer.Schema = "events";
                options.MessageQueue.Enable = false;
            });
        using var provider = services.BuildServiceProvider();

        // Act
        var initializer = provider.GetRequiredService<IStorageInitializer>();

        // Assert
        Assert.IsType<RetryingStorageInitializer>(initializer);
        Assert.Equal("events.Published", initializer.GetPublishedTableName());
        Assert.Equal("events.Received", initializer.GetReceivedTableName());
        Assert.Equal("events.Lock", initializer.GetLockTableName());
    }

    private static RetryingStorageInitializer Create(IStorageInitializer storage, ILogger<RetryingStorageInitializer> logger) =>
        new(storage, logger) { RetryDelay = TimeSpan.FromMilliseconds(10) };

    private sealed class StorageException() : DbException("Cannot open database");

    private sealed class FakeStorage(int failures, Func<Exception>? error = null) : IStorageInitializer
    {
        public int Attempts { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken) =>
            ++this.Attempts <= failures ? Task.FromException(error?.Invoke() ?? new StorageException()) : Task.CompletedTask;

        public string GetPublishedTableName() => "Published";

        public string GetReceivedTableName() => "Received";

        public string GetLockTableName() => "Lock";
    }

    private sealed class RecordingLogger : ILogger<RetryingStorageInitializer>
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
