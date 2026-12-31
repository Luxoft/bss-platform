namespace Bss.Platform.RabbitMq.Services;

internal sealed class RabbitMqStartupConnectionException(Exception? innerException = null)
    : InvalidOperationException(
        innerException is null
            ? "RabbitMQ initialization could not establish a connection."
            : "RabbitMQ initialization failed because the broker is not ready.",
        innerException);
