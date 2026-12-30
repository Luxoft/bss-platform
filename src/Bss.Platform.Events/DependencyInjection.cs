using System.Data;
using System.Reflection;

using Bss.Platform.Events.Abstractions;
using Bss.Platform.Events.Interfaces;
using Bss.Platform.Events.Models;
using Bss.Platform.Events.Internal;
using Bss.Platform.RabbitMq.Base;
using Bss.Platform.RabbitMq.Schemas;
using Bss.Platform.Events.Publishers;

using DotNetCore.CAP;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Filter;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Serialization;
using DotNetCore.CAP.Transport;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using Savorboard.CAP.InMemoryMessageQueue;

namespace Bss.Platform.Events;

public static class DependencyInjection
{
    public static IServiceCollection AddPlatformDomainEvents(this IServiceCollection services) =>
        services.AddScoped<IDomainEventPublisher, DomainEventPublisher>();

    public static IServiceCollection AddPlatformIntegrationEvents<TEventProcessor>(
        this IServiceCollection services,
        Assembly eventsAssembly,
        Action<IntegrationEventsOptions>? setup = null)
        where TEventProcessor : class, IIntegrationEventProcessor
    {
        services
            .AddSingleton<IIntegrationEventProcessor, TEventProcessor>()
            .AddSingleton<IConsumerServiceSelector, CapConsumerServiceSelector>(x => new CapConsumerServiceSelector(x, eventsAssembly));

        return services.AddIntegrationEvents(setup);
    }

    public static IServiceCollection AddPlatformIntegrationEvents<TEventProcessor, TEvent>(
        this IServiceCollection services,
        Assembly eventsAssembly,
        Action<IntegrationEventsOptions>? setup = null)
        where TEventProcessor : class, IIntegrationEventProcessor<TEvent>
    {
        services
            .AddSingleton<IIntegrationEventProcessor<TEvent>, TEventProcessor>()
            .AddSingleton<IConsumerServiceSelector>(x => new CapConsumerServiceSelector<TEvent>(x, eventsAssembly));

        return services.AddIntegrationEvents(setup);
    }

    private static IServiceCollection AddIntegrationEvents(this IServiceCollection services, Action<IntegrationEventsOptions>? setup)
    {
        services
            .AddScoped<IIntegrationEventPublisher, IntegrationEventPublisher>()
            .AddCapTransaction()
            .AddCap(
                x =>
                {
                    var eventsOptions = IntegrationEventsOptions.Default;
                    setup?.Invoke(eventsOptions);

                    x.FailedRetryCount = eventsOptions.FailedRetryCount;
                    x.SucceedMessageExpiredAfter = (int)TimeSpan.FromDays(eventsOptions.RetentionDays).TotalSeconds;

                    x.UseSqlServer(o => ConfigureSqlServer(o, eventsOptions.SqlServer));
                    x.UseDashboard(o => ConfigureDashboard(o, eventsOptions, services, pathBase: null));

                    if (!eventsOptions.MessageQueue.Enable)
                    {
                        x.UseInMemoryMessageQueue();
                        return;
                    }

                    x.DefaultGroupName = eventsOptions.MessageQueue.ExchangeName;
                    x.UseRabbitMQ(o => ConfigureRabbitTransport(o, eventsOptions.MessageQueue));
                });

        return services;
    }

    /// <summary>
    /// A new way to register integration events, required to set up internal and external events<br/>
    /// Used <see cref="Bss.Platform.Mediation.Abstractions.IMediator">Bss.Platform.Mediation</see>
    /// </summary>
    /// <returns>Automatically registered Legacy IIntegrationEventPublisher</returns>
    public static IServiceCollection AddPlatformIntegrationEvents<TEventProcessor>(
        this IServiceCollection services,
        Action<IIntegrationEventSetup<IIntegrationEvent, IIntegrationEvent>> setupEvents,
        Action<RabbitIntegrationEventsOptions> setupOptions)
        where TEventProcessor : class, IIntegrationEventProcessor<IIntegrationEvent> =>
        services
            .AddPlatformIntegrationEvents<TEventProcessor, IIntegrationEvent, IIntegrationEvent>(setupEvents, setupOptions)
            .TryAddLegacyEventPublisher();

    /// <summary>
    /// A new way to register integration events, required to set up internal and external events
    /// </summary>
    /// <returns>Automatically registered IIntegrationEventPublisher&lt;TEvent&gt; wrap it if you need</returns>
    public static IServiceCollection AddPlatformIntegrationEvents<TEventProcessor, TEvent>(
        this IServiceCollection services,
        Action<IIntegrationEventSetup<TEvent, TEvent>> setupEvents,
        Action<RabbitIntegrationEventsOptions> setupOptions)
        where TEventProcessor : class, IIntegrationEventProcessor<TEvent>
        where TEvent : class =>
        services.AddPlatformIntegrationEvents<TEventProcessor, TEvent, TEvent>(setupEvents, setupOptions);

    /// <summary>
    /// A new way to register integration events, required to set up internal and external events
    /// </summary>
    /// <returns>Automatically registered IIntegrationEventPublisher&lt;TEvent&gt; wrap it if you need</returns>
    public static IServiceCollection AddPlatformIntegrationEvents<TEventProcessor, TInputEvent, TOutputEvent>(
        this IServiceCollection services,
        Action<IIntegrationEventSetup<TInputEvent, TOutputEvent>> setupEvents,
        Action<RabbitIntegrationEventsOptions> setupOptions)
        where TEventProcessor : class, IIntegrationEventProcessor<TInputEvent>
        where TInputEvent : class
        where TOutputEvent : notnull
    {
        var typeProvider = new EventTypeProvider<TInputEvent, TOutputEvent>();
        setupEvents.Invoke(typeProvider);
        typeProvider.Validate();

        services
            .AddSingleton<IEventTypeProvider>(typeProvider)
            .AddSingleton<IConsumerServiceSelector, CapConsumerServiceSelectorNew<TInputEvent>>();
        var eventsOptions = services.AddRabbitIntegrationEvents(setupOptions);
        services.Configure((RabbitMQOptions opt) =>
            {
                // NOTE: required for rabbit messages generated outside of CAP
                opt.CustomHeadersBuilder = (msg, sp) =>
                [
                    new(Headers.MessageId, sp.GetRequiredService<ISnowflakeId>().NextId().ToString()),
                    new(Headers.MessageName, msg.RoutingKey),
                    new(Headers.Type, typeof(TInputEvent).Name)
                ];
            })
            .TryAddScoped<IIntegrationEventPublisher<TOutputEvent>, IntegrationEventPublisherNew<TOutputEvent>>();

        services.AddSingleton<IIntegrationEventProcessor<TInputEvent>, TEventProcessor>();
        if (eventsOptions.UseFailedEventProcessor && eventsOptions.MessageQueue.Enable)
        {
            services.AddSingleton<DeadLetterProcessor>();
            var (exchange, queue) = eventsOptions.DeadLetterOptions;
            services.AddSingleton<ICapRabbitInitializer>(sp => new DeadLetterBindingsInitializer(exchange, queue, sp.GetRequiredService<IQueueDeclarationPolicy>()));
            services.AddSingleton<IFailedEventProcessor<TInputEvent>>(sp => sp.GetRequiredService<DeadLetterProcessor>());
            services.RemoveAll(typeof(ISerializer));
            services.AddSingleton<ISerializer, RawCapturingSerializer>();
            services.AddScoped<ISubscribeFilter, CapExceptionFilter<TInputEvent>>();
        }

        if (eventsOptions.MessageQueue.Enable)
        {
            services.AddRabbitMqBase();
            services.AddExternalSystemQueueBindings(eventsOptions.MessageQueue.ExternalSystemBindingsSectionPath);
            services.AddSingleton<IExternalSystemBindingsResolver, ExternalSystemBindingsResolver>();
            services.AddSingleton<ICapRabbitInitializer, ExternalSystemQueueBindingsInitializer>();
            if (eventsOptions.MessageQueue.SchemaExportSettings is { } export)
            {
                services.AddRabbitMqSchemas(options =>
                {
                    options.QueueName = export.QueueName;
                    options.RoutingKey = export.RoutingKey;
                    if (!string.IsNullOrWhiteSpace(export.System))
                    {
                        options.SystemName = export.System;
                    }
                });
                services.AddSingleton<ICapRabbitInitializer, RabbitExportEventsSchemaInitializer>();
            }

            services.AddCapRabbitTopology();
        }

        return services;
    }

    private static IServiceCollection TryAddLegacyEventPublisher(this IServiceCollection services)
    {
        services.TryAddScoped<IIntegrationEventPublisher, RoutedIntegrationEventPublisher>();
        return services;
    }

    private static void AddCapRabbitTopology(this IServiceCollection services)
    {
        services.AddSingleton<CapRabbitTopology>();
        services.AddHostedService<RabbitInitializersHostedService>();

        var transport = services.Last(x => x.ServiceType == typeof(ITransport));
        services.Replace(
            ServiceDescriptor.Singleton<ITransport>(sp =>
                new TopologyAwareTransport(CreateInstance<ITransport>(sp, transport), sp.GetRequiredService<CapRabbitTopology>())));
    }

    private static T CreateInstance<T>(IServiceProvider provider, ServiceDescriptor descriptor) =>
        (T)(descriptor.ImplementationInstance
            ?? descriptor.ImplementationFactory?.Invoke(provider)
            ?? ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!));

    private static RabbitIntegrationEventsOptions AddRabbitIntegrationEvents(
        this IServiceCollection services,
        Action<RabbitIntegrationEventsOptions> setupEventOptions)
    {
        var eventsOptions = new RabbitIntegrationEventsOptions();
        setupEventOptions(eventsOptions);
        services.AddSingleton<IOptions<RabbitIntegrationEventsOptions>>(Options.Create(eventsOptions));

        services
            .AddCapTransaction()
            .AddCap(x =>
            {
                x.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
                x.FailedRetryCount = eventsOptions.FailedRetryCount;
                x.SucceedMessageExpiredAfter = (int)TimeSpan.FromDays(eventsOptions.RetentionDays).TotalSeconds;

                if (!string.IsNullOrEmpty(eventsOptions.SqlServer.ConnectionString))
                {
                    x.UseSqlServer(o => ConfigureSqlServer(o, eventsOptions.SqlServer));
                }

                x.UseDashboard(o => ConfigureDashboard(o, eventsOptions, services, eventsOptions.GatewayPrefix));

                var rabbitSettings = eventsOptions.MessageQueue;
                if (rabbitSettings.Enable)
                {
                    x.DefaultGroupName = string.IsNullOrWhiteSpace(rabbitSettings.QueueName)
                        ? rabbitSettings.ExchangeName
                        : rabbitSettings.QueueName;

                    x.UseRabbitMQ(o => ConfigureRabbitTransport(o, rabbitSettings));
                }
                else
                {
                    x.UseInMemoryMessageQueue();
                }

                eventsOptions.OverrideCapOptions?.Invoke(x);
            });

        return eventsOptions;
    }

    private static IServiceCollection AddCapTransaction(this IServiceCollection services) =>
        services.AddScoped<ICapTransaction>(serviceProvider =>
        {
            var capTransaction = ActivatorUtilities.CreateInstance<SqlServerCapTransaction>(serviceProvider);
            capTransaction.DbTransaction = serviceProvider.GetRequiredService<IDbTransaction>();
            return capTransaction;
        });

    private static void ConfigureSqlServer(SqlServerOptions options, IntegrationEventsSqlServerOptions settings)
    {
        options.ConnectionString = settings.ConnectionString;
        options.Schema = settings.Schema;
    }

    private static void ConfigureDashboard(
        DashboardOptions options,
        IntegrationEventsOptions eventsOptions,
        IServiceCollection services,
        string? pathBase)
    {
        options.PathMatch = eventsOptions.DashboardPath;
        if (pathBase is not null)
        {
            options.PathBase = pathBase;
        }

        if (eventsOptions.AuthorizationPredicate is { } authPredicate)
        {
            options.AllowAnonymousExplicit = false;
            options.AuthorizationPolicy = AddDashboardAuthorizationPolicy(services, authPredicate);
        }
    }

    private static void ConfigureRabbitTransport(RabbitMQOptions options, IntegrationEventsMessageQueueOptions settings)
    {
        options.HostName = settings.Host;
        options.Port = settings.Port;
        options.VirtualHost = settings.VirtualHost;
        options.Password = settings.Secret;
        options.UserName = settings.UserName;
        options.ExchangeName = settings.ExchangeName;
        options.BasicQosOptions = new RabbitMQOptions.BasicQos(1);
        options.QueueArguments.QueueType = "quorum";
    }

    private static void AddExternalSystemQueueBindings(this IServiceCollection services, string? sectionPath)
    {
        var optionsBuilder = services.AddOptions<ExternalSystemBindingsOptions>();
        if (!string.IsNullOrWhiteSpace(sectionPath))
        {
            optionsBuilder.BindConfiguration(sectionPath);
            // ConfigurationBinder drops Dictionary entries whose bound value is null, and both `null` and `[]`
            // bind to null for an array value - so BindConfiguration above silently loses SystemBindings keys
            // that have no explicit routing keys. Rebuild that dictionary from IConfiguration directly instead.
            // Uses Configure (not PostConfigure) so consumers can still override via PostConfigure regardless
            // of call order relative to this setup method - PostConfigure always runs after every Configure.
            optionsBuilder.Configure<IConfiguration>((options, configuration) =>
                                                         options.SystemBindings = ResolveSystemBindings(configuration, sectionPath));
        }
    }

    internal static Dictionary<string, string[]?> ResolveSystemBindings(IConfiguration configuration, string sectionPath) =>
        configuration
            .GetSection(sectionPath)
            .GetSection(nameof(ExternalSystemBindingsOptions.SystemBindings))
            .GetChildren()
            .ToDictionary(section => section.Key, section => section.Get<string[]>());

    private static string AddDashboardAuthorizationPolicy(IServiceCollection services, Func<HttpContext, Task<bool>> authPredicate)
    {
        const string policyName = "bss-platform-dashboard-auth";
        services.AddAuthorizationBuilder()
            .AddPolicy(
                policyName,
                policy => policy.RequireAssertion(ctx =>
                {
                    var httpContext = ctx.Resource as HttpContext
                                      ?? (ctx.Resource as AuthorizationFilterContext)?.HttpContext
                                      ?? throw new("Can't authorize, http context is not available");

                    return authPredicate(httpContext);
                }));

        return policyName;
    }
}
