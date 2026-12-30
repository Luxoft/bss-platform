using DotNetCore.CAP;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Transport;

namespace Bss.Platform.Events.Internal;

/// <summary>
/// Holds CAP outbox sending until the CAP RabbitMQ topology (external queue bindings, dead letters) is initialized,
/// so messages are not dropped by an exchange without bound queues. When the topology is not ready within
/// <see cref="ReadinessTimeout" />, the send fails and the message stays in the outbox for the CAP retry processor.
/// </summary>
internal sealed class TopologyAwareTransport(ITransport inner, CapRabbitTopology topology) : ITransport
{
    internal TimeSpan ReadinessTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public BrokerAddress BrokerAddress => inner.BrokerAddress;

    public async Task<OperateResult> SendAsync(TransportMessage message)
    {
        if (!topology.Ready.IsCompleted)
        {
            try
            {
                await topology.Ready.WaitAsync(this.ReadinessTimeout);
            }
            catch (TimeoutException exception)
            {
                return OperateResult.Failed(
                    new PublisherSentFailedException("CAP RabbitMQ topology is not initialized yet.", exception));
            }
        }

        return await inner.SendAsync(message);
    }
}
