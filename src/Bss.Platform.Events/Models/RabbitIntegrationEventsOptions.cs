namespace Bss.Platform.Events.Models;

public class RabbitIntegrationEventsOptions : IntegrationEventsOptions
{
    public RabbitIntegrationEventsOptions()
    {
        var defaults = Default;
        this.DashboardPath = defaults.DashboardPath;
        this.FailedRetryCount = defaults.FailedRetryCount;
        this.RetentionDays = defaults.RetentionDays;
        this.SqlServer = defaults.SqlServer;
        this.MessageQueue = defaults.MessageQueue;
    }

    /// <summary>
    /// When enable will be registered CAP filter to handle failed event on the last attempt + deadlettering
    /// Allow registering multiple scoped implementations of
    /// <c>IFailedEventProcessor&lt;TInputEvent&gt;</c>
    /// </summary>
    public bool UseFailedEventProcessor { get; set; } = true;

    /// <summary>
    /// set exchange and queue names for deadlettering (routing key for deadletter message always empty) <br/>
    /// used only when <see cref="UseFailedEventProcessor" /> is true
    /// </summary>
    public (string ExchangeName, string QueueName) DeadLetterOptions { get; set; } = ("deadletters", "deadletters");

    /// <summary>
    /// When RabbitMQ is unreachable during startup topology initialization (five connection attempts),
    /// <c>false</c> (default) lets the host start and retries the topology in the background,
    /// <c>true</c> aborts the host startup.
    /// </summary>
    public bool RequireBrokerOnStartup { get; set; }
}
