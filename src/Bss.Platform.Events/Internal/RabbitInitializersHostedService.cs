using Bss.Platform.Events.Models;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bss.Platform.Events.Internal;

/// <summary>
/// Startup policy for CAP RabbitMQ topology: up to <see cref="StartupAttempts" /> attempts during host startup,
/// then either aborts startup (<see cref="RabbitIntegrationEventsOptions.RequireBrokerOnStartup" />)
/// or keeps retrying in the background. Topology errors other than connection failures abort startup;
/// in the background they stop the application.
/// </summary>
internal sealed partial class RabbitInitializersHostedService(
    CapRabbitTopology topology,
    IOptions<RabbitIntegrationEventsOptions> options,
    ILogger<RabbitInitializersHostedService> logger,
    IHostApplicationLifetime? applicationLifetime = null) : IHostedService, IDisposable
{
    internal const int StartupAttempts = 5;

    private readonly CancellationTokenSource stopping = new();

    private Task? background;

    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= StartupAttempts; attempt++)
        {
            if (await topology.TryInitializeAsync(cancellationToken))
            {
                return;
            }

            if (attempt < StartupAttempts)
            {
                await Task.Delay(this.RetryDelay, cancellationToken);
            }
        }

        if (options.Value.RequireBrokerOnStartup)
        {
            throw new InvalidOperationException(
                $"RabbitMQ is unreachable: CAP topology was not initialized after {StartupAttempts} attempts.");
        }

        this.LogDegradedStart(StartupAttempts);
        this.background = Task.Run(() => this.RetryInBackgroundAsync(this.stopping.Token), CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await this.stopping.CancelAsync();
        if (this.background is { } pending)
        {
            await Task.WhenAny(pending).WaitAsync(cancellationToken);
        }
    }

    public void Dispose() => this.stopping.Dispose();

    private async Task RetryInBackgroundAsync(CancellationToken cancellationToken)
    {
        try
        {
            do
            {
                await Task.Delay(this.RetryDelay, cancellationToken);
            }
            while (!await topology.TryInitializeAsync(cancellationToken));

            this.LogInitializedInBackground();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            this.LogBackgroundFailed(exception);
            applicationLifetime?.StopApplication();
        }
    }

    [LoggerMessage(LogLevel.Warning,
        Message = "RabbitMQ is unreachable after {Attempts} attempts; CAP topology initialization continues in the background")]
    partial void LogDegradedStart(int attempts);

    [LoggerMessage(LogLevel.Information, Message = "CAP RabbitMQ topology initialized in the background")]
    partial void LogInitializedInBackground();

    [LoggerMessage(LogLevel.Critical, Message = "CAP RabbitMQ topology initialization failed; stopping the application")]
    partial void LogBackgroundFailed(Exception exception);
}
