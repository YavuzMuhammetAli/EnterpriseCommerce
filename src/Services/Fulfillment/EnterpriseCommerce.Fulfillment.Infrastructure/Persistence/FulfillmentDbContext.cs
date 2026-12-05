using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseCommerce.Fulfillment.Infrastructure.Persistence;

/// <summary>
/// The Fulfillment database (database per service, ADR-003 and ADR-011). It holds no foreign key or reference to any
/// other service's database: orders, tenants and subjects are opaque external identifiers.
/// </summary>
/// <remarks>
/// The foundation holds the transactional outbox and the inbox's processed-event records (ADR-023, ADR-039). The
/// fulfillment aggregate, its lines, shipment, history and the order intakes (ADR-037 section 9, ADR-038) are mapped by the
/// persistence milestone, together with the staging of history and outbox rows on save.
/// </remarks>
internal sealed class FulfillmentDbContext(DbContextOptions<FulfillmentDbContext> options) : DbContext(options)
{
    /// <summary>The transactional outbox (ADR-023 section 5). Written only by the save, read only by the relay.</summary>
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.MapOutboxMessages();
        modelBuilder.MapProcessedEvents();
    }
}
