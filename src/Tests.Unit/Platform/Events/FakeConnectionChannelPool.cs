using DotNetCore.CAP.RabbitMQ;

using RabbitMQ.Client;

using Tests.Unit.Platform.RabbitMq;

namespace Tests.Unit.Platform.Events;

internal sealed class FakeConnectionChannelPool(string exchange = "orders") : IConnectionChannelPool
{
    /// <summary>Outcomes of the next <see cref="Rent" /> calls, in order (<c>null</c> returns a channel); afterwards a channel is returned.</summary>
    public Queue<Exception?> RentFailures { get; } = new();

    public int RentCount { get; private set; }

    public string HostAddress => "localhost";

    public string Exchange => exchange;

    public IConnection GetConnection() => throw new NotSupportedException();

    public IModel Rent()
    {
        this.RentCount++;
        if (this.RentFailures.TryDequeue(out var failure) && failure is not null)
        {
            throw failure;
        }

        return RecordingProxy<IModel>.Create().Object;
    }

    public bool Return(IModel context) => true;
}
