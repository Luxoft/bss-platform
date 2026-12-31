using System.Data;
using System.Reflection;

using Bss.Platform.Events.Abstractions;
using Bss.Platform.Events.Interfaces;
using Bss.Platform.Events.Internal;
using Bss.Platform.Events.Models;
using Bss.Platform.Events.Publishers;

using DotNetCore.CAP;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.SqlServer;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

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
        services.AddScoped<IIntegrationEventPublisher, IntegrationEventPublisher>()
            .AddScoped<ICapTransaction>(
                serviceProvider =>
                {
                    var capTransaction = ActivatorUtilities.CreateInstance<SqlServerCapTransaction>(serviceProvider);
                    capTransaction.DbTransaction = serviceProvider.GetRequiredService<IDbTransaction>();
                    return capTransaction;
                })
            .AddCap(
                x =>
                {
                    var eventsOptions = IntegrationEventsOptions.Default;
                    setup?.Invoke(eventsOptions);

                    x.FailedRetryCount = eventsOptions.FailedRetryCount;
                    x.SucceedMessageExpiredAfter = (int)TimeSpan.FromDays(eventsOptions.RetentionDays).TotalSeconds;

                    x.UseSqlServer(
                        o =>
                        {
                            o.ConnectionString = eventsOptions.SqlServer.ConnectionString;
                            o.Schema = eventsOptions.SqlServer.Schema;
                        });

                    x.UseDashboard(o =>
                    {
                        o.PathMatch = eventsOptions.DashboardPath;
                        if (eventsOptions.AuthorizationPredicate is { } authPredicate)
                        {
                            o.AllowAnonymousExplicit = false;
                            o.AuthorizationPolicy = AddDashboardAuthorizationPolicy(services, authPredicate);
                        }
                    });

                    if (!eventsOptions.MessageQueue.Enable)
                    {
                        x.UseInMemoryMessageQueue();
                        return;
                    }

                    x.DefaultGroupName = eventsOptions.MessageQueue.ExchangeName;
                    x.UseRabbitMQ(
                        o =>
                        {
                            o.HostName = eventsOptions.MessageQueue.Host;
                            o.Port = eventsOptions.MessageQueue.Port;
                            o.VirtualHost = eventsOptions.MessageQueue.VirtualHost;
                            o.Password = eventsOptions.MessageQueue.Secret;
                            o.UserName = eventsOptions.MessageQueue.UserName;
                            o.ExchangeName = eventsOptions.MessageQueue.ExchangeName;
                            o.BasicQosOptions = new RabbitMQOptions.BasicQos(1);
                            o.QueueArguments.QueueType = "quorum";
                        });
                });

        return services
            .AddSingleton<SqlServerStorageInitializer>()
            .Replace(
                ServiceDescriptor.Singleton<IStorageInitializer>(
                    x => ActivatorUtilities.CreateInstance<RetryingStorageInitializer>(x, x.GetRequiredService<SqlServerStorageInitializer>())))
            .AddSingleton<SqlServerDataStorage>()
            .Replace(
                ServiceDescriptor.Singleton<IDataStorage>(
                    x => ActivatorUtilities.CreateInstance<RetryingDataStorage>(x, x.GetRequiredService<SqlServerDataStorage>())));
    }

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
