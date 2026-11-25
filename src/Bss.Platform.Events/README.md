# CAP integration events

The assembly-based `AddPlatformIntegrationEvents` overloads use the existing CAP publisher, assembly discovery, and CAP queue naming. For the legacy registration, CAP applies its version suffix to the default group. Verify the effective broker queue name before migrating an existing service.

Use a fluent overload to consume and publish RabbitMQ events through CAP, including types that do not implement `IIntegrationEvent`. The input and output base types can differ.

```csharp
services.AddPlatformIntegrationEvents<OrderProcessor, OrderReceived, OrderAccepted>(
    events => events
        .AddInputEvent<OrderReceived>("orders.received")
        .AddOutputEvent<OrderAccepted>("orders.accepted"),
    options =>
    {
        options.SqlServer.ConnectionString = connectionString;
        options.MessageQueue.Host = rabbitHost;
        options.MessageQueue.UserName = rabbitUser;
        options.MessageQueue.Secret = rabbitPassword;
        options.MessageQueue.VirtualHost = "/";
        options.MessageQueue.ExchangeName = "orders";
        options.MessageQueue.QueueName = "order-processor";
    });
```

Implement `IIntegrationEventProcessor<OrderReceived>` and inject `IIntegrationEventPublisher<OrderAccepted>`. The fluent publisher uses configured routing keys and the scoped CAP transaction. When input and output registrations share a type, it publishes to both distinct routing keys. The fluent consumer uses `MessageQueue.QueueName` or falls back to `ExchangeName`. Use the existing broker queue name explicitly when migrating from the assembly-based registration.

The RabbitMQ transport supplies CAP headers for external messages. With `UseFailedEventProcessor` enabled, failures on the final CAP attempt and deserialization failures are forwarded to the configured `DeadLetterOptions`. The dead letter includes the raw payload and failure metadata. Additional processors can implement `IFailedEventProcessor<TInput>`. RabbitMQ initialization logs per-initializer failures and continues.

`MessageQueue.ExternalSystemBindingsSectionPath` binds `ExternalSystemBindingsOptions`. For each queue in `SystemBindings`, use an explicit route list or null/empty to bind all output routes except those matching `ExcludeOutputEvents`. Queue declarations use the shared quorum policy.

The fluent registration exports its CAP input and output contracts through the shared schema sender. With destination queues configured, output includes the union of registered routes selected by those bindings. With zero configured queues, it includes all registered output contracts. The schema payload includes `schemaHash` and identifies the CAP exchange and group. `MessageQueue.SchemaExportSettings` controls the destination queue and routing key (defaults `ToDocumenter` and `RabbitEventSchemas`) and optional system name. Set it to null to disable schema export.

## Follow-up tasks after the merge

- Compare the old assembly-based registration in `main` with this version using an application that changes only the package version. Verify effective queue and routing keys, CAP envelope, serialization, SQL outbox, retry, and dispatch. Include an upgrade against a pre-existing queue and prove that the old registration activates none of the fluent features.
- Assess whether CAP should adopt the exporter startup policy. Decide which CAP initializers must succeed before consuming and whether to share the bounded retry and degraded-start controls. Validate against the CAP connection pool and startup order before changing the current best-effort policy.
