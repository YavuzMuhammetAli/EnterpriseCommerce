using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Order.Infrastructure;
using EnterpriseCommerce.Order.Infrastructure.Checkout;
using EnterpriseCommerce.Order.Infrastructure.Messaging;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EnterpriseCommerce.Order.Api.Diagnostics;

/// <summary>
/// The health endpoints (ORDER_OPERATIONS.md section 3). Responses carry the status word only, never descriptions,
/// exceptions or configuration; <c>Degraded</c> answers 200. They are anonymous.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>/health</c> and <c>/health/live</c>: process liveness only; no dependency outage fails them.</item>
/// <item><c>/health/ready</c>: the database is reachable and its schema has every migration applied. Neither Kafka, Cart,
/// Catalog nor Inventory is part of it: orders are read from SQL Server alone, and a checkout answers its dependencies'
/// outages itself (ADR-031 section 7, ADR-033 section 6).</item>
/// <item><c>/health/outbox</c>: the integration event relay (ADR-023 section 6). Never part of readiness: a Kafka outage
/// never takes the API out of rotation.</item>
/// <item><c>/health/consumer</c>: the <c>order.inventory-reservations</c> and <c>order.payments</c> consumers (ADR-033
/// section 4, ADR-036 section 5). Never part of readiness: the saga ends every order by its own deadline.</item>
/// <item><c>/health/checkout</c>: the saga backlog (ADR-031 section 6): stuck sagas, steps in progress for too long, a
/// failing or silent worker. Never part of readiness.</item>
/// </list>
/// </remarks>
internal static class OrderHealthChecks
{
    public static IServiceCollection AddOrderHealthChecks(this IServiceCollection services)
    {
        services.AddHealthChecks()
            .AddCheck<OrderDatabaseHealthCheck>(
                "order-database", failureStatus: HealthStatus.Unhealthy, tags: [OrderInfrastructureHealth.ReadyTag], timeout: OrderInfrastructureHealth.CheckTimeout)
            .AddCheck<OutboxHealthCheck>("outbox", failureStatus: HealthStatus.Degraded, tags: [OrderInfrastructureHealth.OutboxTag], timeout: OrderInfrastructureHealth.CheckTimeout)
            .Add(InboxServiceCollectionExtensions.ConsumerHealthCheck(
                OrderConsumer.Profile, "consumer", HealthStatus.Degraded, [OrderInfrastructureHealth.ConsumerTag], OrderInfrastructureHealth.CheckTimeout))
            .Add(InboxServiceCollectionExtensions.ConsumerHealthCheck(
                OrderPaymentConsumer.Profile, "payment-consumer", HealthStatus.Degraded, [OrderInfrastructureHealth.ConsumerTag], OrderInfrastructureHealth.CheckTimeout))
            .AddCheck<CheckoutHealthCheck>("checkout", failureStatus: HealthStatus.Degraded, tags: [OrderInfrastructureHealth.CheckoutTag], timeout: OrderInfrastructureHealth.CheckTimeout);
        return services;
    }

    public static IEndpointRouteBuilder MapOrderHealthChecks(this IEndpointRouteBuilder endpoints)
    {
        var liveness = new HealthCheckOptions { Predicate = _ => false };
        endpoints.MapHealthChecks("/health", liveness).AllowAnonymous();
        endpoints.MapHealthChecks("/health/live", liveness).AllowAnonymous();
        endpoints.MapHealthChecks("/health/ready", Tagged(OrderInfrastructureHealth.ReadyTag)).AllowAnonymous();
        endpoints.MapHealthChecks("/health/outbox", Tagged(OrderInfrastructureHealth.OutboxTag)).AllowAnonymous();
        endpoints.MapHealthChecks("/health/consumer", Tagged(OrderInfrastructureHealth.ConsumerTag)).AllowAnonymous();
        endpoints.MapHealthChecks("/health/checkout", Tagged(OrderInfrastructureHealth.CheckoutTag)).AllowAnonymous();
        return endpoints;
    }

    private static HealthCheckOptions Tagged(string tag) => new() { Predicate = check => check.Tags.Contains(tag) };
}
