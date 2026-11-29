using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Payment.Infrastructure;
using EnterpriseCommerce.Payment.Infrastructure.Messaging;
using EnterpriseCommerce.Payment.Infrastructure.Processing;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EnterpriseCommerce.Payment.Api.Diagnostics;

/// <summary>
/// The health endpoints (PAYMENT_OPERATIONS.md section 3). Responses carry the status word only, never descriptions,
/// exceptions or configuration; <c>Degraded</c> answers 200. They are anonymous.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>/health</c> and <c>/health/live</c>: process liveness only; no dependency outage fails them.</item>
/// <item><c>/health/ready</c>: the database is reachable and its schema has every migration applied. Neither Kafka nor
/// the provider is part of it: a payment's outcome is decided from SQL Server and the provider's answers.</item>
/// <item><c>/health/outbox</c>: the integration event relay (ADR-023 section 6). Never part of readiness.</item>
/// <item><c>/health/consumer</c>: the <c>payment.orders</c> consumer (ADR-036 section 5). Never part of readiness.</item>
/// <item><c>/health/payments</c>: the worker and the backlog (ADR-034 section 9): payments requiring intervention, stale
/// reconciliation, succeeded payments without an order outcome. Never part of readiness.</item>
/// </list>
/// </remarks>
internal static class PaymentHealthChecks
{
    public static IServiceCollection AddPaymentHealthChecks(this IServiceCollection services)
    {
        services.AddHealthChecks()
            .AddCheck<PaymentDatabaseHealthCheck>(
                "payment-database", failureStatus: HealthStatus.Unhealthy, tags: [PaymentInfrastructureHealth.ReadyTag], timeout: PaymentInfrastructureHealth.CheckTimeout)
            .AddCheck<OutboxHealthCheck>("outbox", failureStatus: HealthStatus.Degraded, tags: [PaymentInfrastructureHealth.OutboxTag], timeout: PaymentInfrastructureHealth.CheckTimeout)
            .Add(InboxServiceCollectionExtensions.ConsumerHealthCheck(
                PaymentConsumer.Profile, "consumer", HealthStatus.Degraded, [PaymentInfrastructureHealth.ConsumerTag], PaymentInfrastructureHealth.CheckTimeout))
            .AddCheck<PaymentsHealthCheck>("payments", failureStatus: HealthStatus.Degraded, tags: [PaymentInfrastructureHealth.PaymentsTag], timeout: PaymentInfrastructureHealth.CheckTimeout);
        return services;
    }

    public static IEndpointRouteBuilder MapPaymentHealthChecks(this IEndpointRouteBuilder endpoints)
    {
        var liveness = new HealthCheckOptions { Predicate = _ => false };
        endpoints.MapHealthChecks("/health", liveness).AllowAnonymous();
        endpoints.MapHealthChecks("/health/live", liveness).AllowAnonymous();
        endpoints.MapHealthChecks("/health/ready", Tagged(PaymentInfrastructureHealth.ReadyTag)).AllowAnonymous();
        endpoints.MapHealthChecks("/health/outbox", Tagged(PaymentInfrastructureHealth.OutboxTag)).AllowAnonymous();
        endpoints.MapHealthChecks("/health/consumer", Tagged(PaymentInfrastructureHealth.ConsumerTag)).AllowAnonymous();
        endpoints.MapHealthChecks("/health/payments", Tagged(PaymentInfrastructureHealth.PaymentsTag)).AllowAnonymous();
        return endpoints;
    }

    private static HealthCheckOptions Tagged(string tag) => new() { Predicate = check => check.Tags.Contains(tag) };
}
