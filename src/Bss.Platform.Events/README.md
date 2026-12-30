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

Implement `IIntegrationEventProcessor<OrderReceived>` and inject `IIntegrationEventPublisher<OrderAccepted>`. The fluent publisher uses configured routing keys and the scoped CAP transaction. When input and output registrations share a type, it publishes to both distinct routing keys. The non-generic overload also registers `IIntegrationEventPublisher`, which routes through the same configured keys. The fluent consumer uses `MessageQueue.QueueName` or falls back to `ExchangeName`. Use the existing broker queue name explicitly when migrating from the assembly-based registration.

## Routing keys

`AddInputEvents`/`AddOutputEvents` register every matching type in bulk as `prefix + type name`. `AddInputEvent`/`AddOutputEvent` set the routing key of one type and override a bulk registration of that type, regardless of call order. A repeated bulk registration of a type keeps the first key. Registration fails when a type is registered individually twice, or when two different types share a routing key within input or within output events (for example, equally named types from different namespaces in one bulk registration). One type may use the same key as input and output.

## Dead letters, bindings and schemas

The RabbitMQ transport supplies CAP headers for external messages. With `UseFailedEventProcessor` enabled, failures on the final CAP attempt and deserialization failures are forwarded to the configured `DeadLetterOptions`. The dead letter includes the raw payload and failure metadata. Additional processors can implement `IFailedEventProcessor<TInput>`.

`MessageQueue.ExternalSystemBindingsSectionPath` binds `ExternalSystemBindingsOptions`. For each queue in `SystemBindings`, use an explicit route list or null/empty to bind all output routes except those matching `ExcludeOutputEvents`. Queue declarations use the shared quorum policy. Bindings target the effective CAP exchange, including the CAP version suffix when `CapOptions.Version` is not `v1`.

The fluent registration exports its CAP input and output contracts through the shared schema sender. With destination queues configured, output includes the union of registered routes selected by those bindings. With zero configured queues, it includes all registered output contracts. The schema payload includes `schemaHash` and identifies the effective CAP exchange and group. `MessageQueue.SchemaExportSettings` controls the destination queue and routing key (defaults `ToDocumenter` and `RabbitEventSchemas`) and optional system name. Set it to null to disable schema export. `MessageQueue.Port` defaults to 5672; both defaults also apply to a newly created `MessageQueue` object.

## Starting without RabbitMQ

The fluent registration initializes its topology (dead letters, external system queues and bindings, schema export) on channels from the CAP connection pool before CAP sends outbox messages. Host startup makes up to five attempts, five seconds apart. If RabbitMQ is still unreachable, `RequireBrokerOnStartup = false` (the default) lets the host start and retries the remaining initializers in the background every five seconds; `true` aborts startup. Initializers that already succeeded are not rerun.

Until the topology is ready, CAP sending waits up to ten seconds and then fails, so the message stays in the outbox for the CAP retry processor instead of being dropped by an exchange without bound queues. Such failures count towards `FailedRetryCount`, as any send failure while the broker is down.

Declaration errors, such as a queue redeclared with different arguments, abort startup regardless of `RequireBrokerOnStartup`; in the background they stop the application. Schema export logs and suppresses its own errors, except connection failures, which are retried.

The assembly-based overloads register none of the above.

## Follow-up tasks after the merge

- Compare the old assembly-based registration in `main` with this version using an application that changes only the package version. Verify effective queue and routing keys, CAP envelope, serialization, SQL outbox, retry, and dispatch. Include an upgrade against a pre-existing queue and prove that the old registration activates none of the fluent features.
