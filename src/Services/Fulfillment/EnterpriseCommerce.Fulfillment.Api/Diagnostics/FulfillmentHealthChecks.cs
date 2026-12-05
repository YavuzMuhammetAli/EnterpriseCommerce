using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Fulfillment.Infrastructure;
using EnterpriseCommerce.Fulfillment.Infrastructure.Messaging;
using EnterpriseCommerce.Fulfillment.Infrastructure.Processing;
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
/// never part of it.</item>
/// <item><c>/health/outbox</c>: the integration event relay (ADR-023 section 6). Never part of readiness.</item>
/// <item><c>/health/consumer</c>: the <c>fulfillment.orders</c> consumer (ADR-039 section 4). Never part of readiness.</item>
/// <item><c>/health/intake</c>: the intake worker and the oldest intake awaiting its snapshot (ADR-038 section 3,
/// ADR-037 section 10). Never part of readiness.</item>
/// </list>
/// </remarks>
internal static class FulfillmentHealthChecks
{
    public static IServiceCollection AddFulfillmentHealthChecks(this IServiceCollection services)
    {
        services.AddHealthChecks()
            .AddCheck<FulfillmentDatabaseHealthCheck>(
                "fulfillment-database", failureStatus: HealthStatus.Unhealthy, tags: [FulfillmentInfrastructureHealth.ReadyTag], timeout: FulfillmentInfrastructureHealth.CheckTimeout)
            .AddCheck<OutboxHealthCheck>("outbox", failureStatus: HealthStatus.Degraded, tags: [FulfillmentInfrastructureHealth.OutboxTag], timeout: FulfillmentInfrastructureHealth.CheckTimeout)
            .Add(InboxServiceCollectionExtensions.ConsumerHealthCheck(
                FulfillmentConsumer.Profile, "consumer", HealthStatus.Degraded, [FulfillmentInfrastructureHealth.ConsumerTag], FulfillmentInfrastructureHealth.CheckTimeout))
            .AddCheck<IntakeHealthCheck>("intake", failureStatus: HealthStatus.Degraded, tags: [FulfillmentInfrastructureHealth.IntakeTag], timeout: FulfillmentInfrastructureHealth.CheckTimeout);
        return services;
    }

    public static IEndpointRouteBuilder MapFulfillmentHealthChecks(this IEndpointRouteBuilder endpoints)
    {
        var liveness = new HealthCheckOptions { Predicate = _ => false };
        endpoints.MapHealthChecks("/health", liveness).AllowAnonymous();
        endpoints.MapHealthChecks("/health/live", liveness).AllowAnonymous();
        endpoints.MapHealthChecks("/health/ready", Tagged(FulfillmentInfrastructureHealth.ReadyTag)).AllowAnonymous();
        endpoints.MapHealthChecks("/health/outbox", Tagged(FulfillmentInfrastructureHealth.OutboxTag)).AllowAnonymous();
        endpoints.MapHealthChecks("/health/consumer", Tagged(FulfillmentInfrastructureHealth.ConsumerTag)).AllowAnonymous();
        endpoints.MapHealthChecks("/health/intake", Tagged(FulfillmentInfrastructureHealth.IntakeTag)).AllowAnonymous();
        return endpoints;
    }

    private static HealthCheckOptions Tagged(string tag) => new() { Predicate = check => check.Tags.Contains(tag) };
}
