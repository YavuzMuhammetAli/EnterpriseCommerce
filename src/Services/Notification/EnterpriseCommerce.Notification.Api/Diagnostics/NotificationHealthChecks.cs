using EnterpriseCommerce.Notification.Infrastructure;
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
/// <item><c>/health/ready</c>: the database is reachable and its schema has every migration applied. Kafka, the email
/// provider and the services Notification calls are never part of it.</item>
/// </list>
/// The delivery and consumer checks (ADR-040 section 11) arrive with the worker and the consumers.
/// </remarks>
internal static class NotificationHealthChecks
{
    public static IServiceCollection AddNotificationHealthChecks(this IServiceCollection services)
    {
        services.AddHealthChecks()
            .AddCheck<NotificationDatabaseHealthCheck>(
                "notification-database", failureStatus: HealthStatus.Unhealthy, tags: [NotificationInfrastructureHealth.ReadyTag], timeout: NotificationInfrastructureHealth.CheckTimeout);
        return services;
    }

    public static IEndpointRouteBuilder MapNotificationHealthChecks(this IEndpointRouteBuilder endpoints)
    {
        var liveness = new HealthCheckOptions { Predicate = _ => false };
        endpoints.MapHealthChecks("/health", liveness).AllowAnonymous();
        endpoints.MapHealthChecks("/health/live", liveness).AllowAnonymous();
        endpoints.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains(NotificationInfrastructureHealth.ReadyTag) }).AllowAnonymous();
        return endpoints;
    }
}
