using EnterpriseCommerce.Fulfillment.Infrastructure;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EnterpriseCommerce.Fulfillment.Api.Diagnostics;

/// <summary>
/// The health endpoints. Responses carry the status word only, never descriptions, exceptions or configuration;
/// <c>Degraded</c> answers 200. They are anonymous.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>/health</c> and <c>/health/live</c>: process liveness only; no dependency outage fails them.</item>
/// <item><c>/health/ready</c>: the database is reachable and its schema has every migration applied. Kafka and Order are
/// never part of it. The outbox, consumer and intake checks have their own endpoints and arrive with the messaging
/// milestone (ADR-037 section 10).</item>
/// </list>
/// </remarks>
internal static class FulfillmentHealthChecks
{
    public static IServiceCollection AddFulfillmentHealthChecks(this IServiceCollection services)
    {
        services.AddHealthChecks()
            .AddCheck<FulfillmentDatabaseHealthCheck>(
                "fulfillment-database", failureStatus: HealthStatus.Unhealthy, tags: [FulfillmentInfrastructureHealth.ReadyTag], timeout: FulfillmentInfrastructureHealth.CheckTimeout);
        return services;
    }

    public static IEndpointRouteBuilder MapFulfillmentHealthChecks(this IEndpointRouteBuilder endpoints)
    {
        var liveness = new HealthCheckOptions { Predicate = _ => false };
        endpoints.MapHealthChecks("/health", liveness).AllowAnonymous();
        endpoints.MapHealthChecks("/health/live", liveness).AllowAnonymous();
        endpoints.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains(FulfillmentInfrastructureHealth.ReadyTag) }).AllowAnonymous();
        return endpoints;
    }
}
