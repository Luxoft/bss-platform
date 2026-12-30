using System.Net.Sockets;

using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Bss.Platform.Events.Internal;

internal static class RabbitFailures
{
    // AMQP channel-level (soft) errors: the broker rejected a declaration/publication, the connection itself is fine.
    private static readonly HashSet<ushort> ChannelErrorCodes = [311, 312, 313, 403, 404, 405, 406];

    /// <summary>
    /// <c>true</c> when the broker is unreachable or the connection was lost, so the operation may succeed on retry;
    /// <c>false</c> for configuration errors such as a queue redeclared with different arguments.
    /// </summary>
    public static bool IsConnectionFailure(Exception exception) =>
        exception switch
        {
            BrokerUnreachableException or ConnectFailureException or IOException or SocketException => true,
            OperationInterruptedException { ShutdownReason: { } reason } =>
                !(reason.Initiator == ShutdownInitiator.Peer && ChannelErrorCodes.Contains(reason.ReplyCode)),
            OperationInterruptedException => true,
            _ => exception.InnerException is { } inner && IsConnectionFailure(inner)
        };
}
