using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseCommerce.Notification.Infrastructure.Persistence;

/// <summary>
/// The Notification database (database per service, ADR-003 and ADR-011). It holds no foreign key or reference to any
/// other service's database: orders, tenants and subjects are opaque external identifiers.
/// </summary>
/// <remarks>
/// Notification publishes nothing (ADR-040 section 1), so the context has no outbox. M1 holds the processed-event
/// records of the inbox consumers (ADR-044); the notification tables arrive with the persistence milestone (M3).
/// </remarks>
internal sealed class NotificationDbContext(DbContextOptions<NotificationDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.MapProcessedEvents();
    }
}
