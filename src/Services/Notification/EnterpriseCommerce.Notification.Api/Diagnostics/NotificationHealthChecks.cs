using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Notification.Infrastructure;
using EnterpriseCommerce.Notification.Infrastructure.Email;
using EnterpriseCommerce.Notification.Infrastructure.Messaging;
using EnterpriseCommerce.Notification.Infrastructure.Processing;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EnterpriseCommerce.Notification.Api.Diagnostics;

/// <summary>
/// The health endpoints. Responses carry the status word only, never descriptions, exceptions or configuration;
/// <c>Degraded</c> answers 200. They are anonymous.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>/health</c> and <c>/health/live</c>: process liveness only; no dependency outage fails them.</item>
/// <item><c>/health/ready</c>: the database is reachable and its schema has every migration applied, and the email
/// configuration is valid (ADR-041 section 6: validity, never reachability; Development with no provider is valid). Kafka, the
/// email provider's server and the services Notification calls are never part of it.</item>
/// </list>
/// <c>/health/delivery</c> reports the delivery worker (disabled, failing, silent, a stale backlog, or a notification that needs
/// an operator) as <c>Degraded</c>; it is never part of readiness. <c>/health/consumer</c> reports the three inbox consumers
/// (<c>notification.orders</c>, <c>notification.payments</c> and <c>notification.fulfillments</c>, ADR-044 section 1) as
/// <c>Degraded</c> when an enabled one is not running, has not polled lately or is retrying a message; it is never part of readiness.
/// </remarks>
internal static class NotificationHealthChecks
{
    public static IServiceCollection AddNotificationHealthChecks(this IServiceCollection services)
    {
        var checks = services.AddHealthChecks()
            .AddCheck<NotificationDatabaseHealthCheck>(
                "notification-database", failureStatus: HealthStatus.Unhealthy, tags: [NotificationInfrastructureHealth.ReadyTag], timeout: NotificationInfrastructureHealth.CheckTimeout)
            .AddCheck<EmailConfigurationHealthCheck>(
                "notification-email-configuration", failureStatus: HealthStatus.Unhealthy, tags: [NotificationInfrastructureHealth.ReadyTag])
            .AddCheck<DeliveryHealthCheck>("notification-delivery", failureStatus: HealthStatus.Degraded, tags: [DeliveryHealthCheck.Tag]);

        foreach (var (profile, name) in new[]
        {
            (NotificationConsumers.Orders, "consumer-orders"),
            (NotificationConsumers.Payments, "consumer-payments"),
            (NotificationConsumers.Fulfillments, "consumer-fulfillments"),
        })
        {
            checks.Add(InboxServiceCollectionExtensions.ConsumerHealthCheck(
                profile, name, HealthStatus.Degraded, [NotificationInfrastructureHealth.ConsumerTag], NotificationInfrastructureHealth.CheckTimeout));
        }

        return services;
    }

    public static IEndpointRouteBuilder MapNotificationHealthChecks(this IEndpointRouteBuilder endpoints)
    {
        var liveness = new HealthCheckOptions { Predicate = _ => false };
        endpoints.MapHealthChecks("/health", liveness).AllowAnonymous();
        endpoints.MapHealthChecks("/health/live", liveness).AllowAnonymous();
        endpoints.MapHealthChecks("/health/delivery", new HealthCheckOptions { Predicate = check => check.Tags.Contains(DeliveryHealthCheck.Tag) }).AllowAnonymous();
        endpoints.MapHealthChecks("/health/consumer", new HealthCheckOptions { Predicate = check => check.Tags.Contains(NotificationInfrastructureHealth.ConsumerTag) }).AllowAnonymous();
        endpoints.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains(NotificationInfrastructureHealth.ReadyTag) }).AllowAnonymous();
        return endpoints;
    }
}
