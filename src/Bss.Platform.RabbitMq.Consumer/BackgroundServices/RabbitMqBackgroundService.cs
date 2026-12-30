using Bss.Platform.RabbitMq.Base;
using Bss.Platform.RabbitMq.Consumer.Interfaces;
using Bss.Platform.RabbitMq.Consumer.Services;
using Bss.Platform.RabbitMq.Consumer.Settings;
using Bss.Platform.RabbitMq.Interfaces;
using Bss.Platform.RabbitMq.Services;
using Bss.Platform.RabbitMq.Settings;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using RabbitMQ.Client;

namespace Bss.Platform.RabbitMq.Consumer.BackgroundServices;

internal class RabbitMqBackgroundService(
    IRabbitMqClient client,
    RabbitMqInitializationService initialization,
    IEnumerable<IRabbitInitializer> initializers,
    IRabbitMqConsumer consumer,
    IOptions<RabbitMqServerSettings> serverSettings,
    IOptions<RabbitMqSettings> commonSettings,
    IOptions<RabbitMqConsumerSettings> consumerSettings,
    ILogger<RabbitMqBackgroundService> logger)
    : BackgroundService
{
    private IModel? channel;

    private IConnection? connection;

    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = commonSettings.Value;
        if (!await initialization.WaitForStartupAsync(stoppingToken))
        {
            if (settings.RequireBrokerOnStartup)
            {
                return;
            }

            await initialization.WaitForInitializationAsync(stoppingToken);
        }

        while ((this.connection = await client.TryConnectAsync(settings.ConnectionAttemptCount, stoppingToken)) is null)
        {
            if (settings.RequireBrokerOnStartup)
            {
                logger.LogInformation("Listening RabbitMQ events wasn't started");
                return;
            }

            await Task.Delay(this.RetryDelay, stoppingToken);
        }

        logger.LogInformation(
            "Listening RabbitMQ events has started on {Address}. Queue name is {Queue}. Consumer mode is {Mode}",
            serverSettings.Value.Address,
            consumerSettings.Value.Queue,
            consumerSettings.Value.Mode);

        await this.ConsumeAsync(stoppingToken);
    }

    /// <summary>
    /// Handler errors never get here, so any failure means the channel is closed or out of step with the broker.
    /// The client does not reopen a channel that the broker closed, so it is always replaced.
    /// </summary>
    private async Task ConsumeAsync(CancellationToken stoppingToken)
    {
        var isReplacement = false;
        while (true)
        {
            try
            {
                this.channel = await this.OpenChannelAsync(stoppingToken);
                if (isReplacement)
                {
                    await this.DeclareTopologyAsync(this.channel, stoppingToken);
                    logger.LogInformation("Listening RabbitMQ events has resumed. Queue name is {Queue}", consumerSettings.Value.Queue);
                }

                await consumer.ConsumeAsync(this.channel, stoppingToken);
                return;
            }
            catch (Exception e) when (stoppingToken.IsCancellationRequested)
            {
                logger.LogDebug(e, "Consuming has been stopped");
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Consuming error. The RabbitMQ channel will be replaced");
                isReplacement = true;
                this.CloseChannel();
                if (this.connection is not { IsOpen: true })
                {
                    this.CloseConnection();
                }

                await Task.Delay(this.RetryDelay, stoppingToken);
            }
        }
    }

    private async Task<IModel> OpenChannelAsync(CancellationToken token)
    {
        while (this.connection is null)
        {
            this.connection = await client.TryConnectAsync(commonSettings.Value.ConnectionAttemptCount, token);
            if (this.connection is null)
            {
                await Task.Delay(this.RetryDelay, token);
            }
        }

        return this.connection.CreateModel();
    }

    private async Task DeclareTopologyAsync(IModel model, CancellationToken token)
    {
        foreach (var initializer in initializers.OfType<ConsumerTopologyInitializer>().Where(x => x.IsEnabled))
        {
            await initializer.InitializeAsync(model, token);
        }
    }

    private void CloseChannel()
    {
        this.Close(this.channel);
        this.channel = null;
    }

    private void CloseConnection()
    {
        this.Close(this.connection);
        this.connection = null;
    }

    private void Close(IDisposable? resource)
    {
        try
        {
            resource?.Dispose();
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "Failed to close a broken RabbitMQ resource");
        }
    }

    public override void Dispose()
    {
        consumer.Dispose();
        this.CloseChannel();
        this.CloseConnection();
        base.Dispose();
        GC.SuppressFinalize(this);
    }
}
