using EnterpriseCommerce.Payment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EnterpriseCommerce.Payment.Infrastructure;

/// <summary>The tags and bound of the Infrastructure health checks (PAYMENT_OPERATIONS.md section 3).</summary>
public static class PaymentInfrastructureHealth
{
    /// <summary>Checks that decide readiness: the service cannot answer any request without them.</summary>
    public const string ReadyTag = "ready";

    /// <summary>The outbox relay check, on its own endpoint, never part of readiness (ADR-023 section 6).</summary>
    public const string OutboxTag = "outbox";

    /// <summary>The inbox consumer check, on its own endpoint, never part of readiness (ADR-036 section 4).</summary>
    public const string ConsumerTag = "consumer";

    /// <summary>The payments check (worker, intervention, stale reconciliation), on its own endpoint, never part of readiness (ADR-034 section 9).</summary>
    public const string PaymentsTag = "payments";

    /// <summary>Every dependency check gives up after this long, so a hanging dependency cannot hang the probe.</summary>
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Readiness: the Payment database is reachable and has every migration of this build applied. A database behind the
/// code (a deployment that forgot its migration step) is not ready, so no request runs against a missing constraint.
/// </summary>
internal sealed class PaymentDatabaseHealthCheck(PaymentDbContext context) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext healthContext, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!await context.Database.CanConnectAsync(cancellationToken))
            {
                return HealthCheckResult.Unhealthy("The Payment database is unreachable.");
            }

            return (await context.Database.GetPendingMigrationsAsync(cancellationToken)).Any()
                ? HealthCheckResult.Unhealthy("The Payment database has pending migrations.")
                : HealthCheckResult.Healthy();
        }
        catch (Exception exception) when (exception is not OperationCanceledException && SqlServerErrors.IsSqlServerFailure(exception))
        {
            return HealthCheckResult.Unhealthy("The Payment database is unreachable.");
        }
    }
}
