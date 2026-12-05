using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Application.Fulfillments;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using Microsoft.EntityFrameworkCore;
using FulfillmentAggregate = EnterpriseCommerce.Fulfillment.Domain.Fulfillments.Fulfillment;

namespace EnterpriseCommerce.Fulfillment.Infrastructure.Persistence;

/// <summary>The read side (ADR-009): no-tracking reads, each scoped to its owner. A database failure answers <c>503</c>.</summary>
internal sealed class FulfillmentQueries(FulfillmentDbContext context) : IFulfillmentQueries
{
    public Task<Page<FulfillmentSummary>> ListAsync(Guid tenantId, FulfillmentStatus? status, Guid? orderId, PageRequest page, CancellationToken cancellationToken) =>
        SqlServerErrors.GuardAsync("fulfillment-list", async () =>
        {
            var query = context.Fulfillments.AsNoTracking().Where(f => f.TenantId == tenantId);
            if (status is { } wanted)
            {
                query = query.Where(f => f.Status == wanted);
            }

            if (orderId is { } order)
            {
                query = query.Where(f => f.OrderId == order);
            }

            var total = await query.LongCountAsync(cancellationToken);
            var rows = await query
                .OrderBy(f => f.CreatedAt).ThenBy(f => f.Id)
                .Skip(page.Skip).Take(page.PageSize)
                .Select(f => new
                {
                    f.Id,
                    f.OrderId,
                    f.OrderNumber,
                    f.Version,
                    f.Status,
                    LineCount = f.Lines.Count,
                    CarrierName = f.Shipment == null ? null : f.Shipment.CarrierName,
                    TrackingReference = f.Shipment == null ? null : f.Shipment.TrackingReference,
                    f.InterventionRequired,
                    f.CreatedAt,
                    f.UpdatedAt,
                })
                .ToListAsync(cancellationToken);

            return new Page<FulfillmentSummary>(
                [.. rows.Select(r => new FulfillmentSummary(
                    r.Id, r.OrderId, r.OrderNumber, r.Version, r.Status.ToString(), r.LineCount, r.CarrierName, r.TrackingReference,
                    r.InterventionRequired, r.CreatedAt, r.UpdatedAt))],
                page.Page,
                page.PageSize,
                total);
        });

    public Task<FulfillmentAggregate?> FindAsync(Guid tenantId, Guid fulfillmentId, CancellationToken cancellationToken) =>
        SqlServerErrors.GuardAsync("fulfillment-read", () =>
            context.Fulfillments.AsNoTracking()
                .Include(f => f.Lines)
                .Include(f => f.Shipment)
                .AsSplitQuery()
                .SingleOrDefaultAsync(f => f.Id == fulfillmentId && f.TenantId == tenantId, cancellationToken));

    public Task<Page<FulfillmentTransition>?> HistoryAsync(Guid tenantId, Guid fulfillmentId, PageRequest page, CancellationToken cancellationToken) =>
        SqlServerErrors.GuardAsync<Page<FulfillmentTransition>?>("fulfillment-history", async () =>
        {
            if (!await context.Fulfillments.AsNoTracking().AnyAsync(f => f.Id == fulfillmentId && f.TenantId == tenantId, cancellationToken))
            {
                return null;
            }

            var history = context.Set<FulfillmentTransition>().AsNoTracking().Where(t => EF.Property<Guid>(t, "FulfillmentId") == fulfillmentId);
            var total = await history.LongCountAsync(cancellationToken);
            var items = await history.OrderBy(t => EF.Property<long>(t, "Id")).Skip(page.Skip).Take(page.PageSize).ToListAsync(cancellationToken);
            return new Page<FulfillmentTransition>(items, page.Page, page.PageSize, total);
        });

    public Task<FulfillmentAggregate?> FindByOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        SqlServerErrors.GuardAsync("fulfillment-read-by-order", () =>
            context.Fulfillments.AsNoTracking()
                .Include(f => f.Lines)
                .Include(f => f.Shipment)
                .Include(f => f.Transitions)
                .AsSplitQuery()
                .SingleOrDefaultAsync(f => f.OrderId == orderId, cancellationToken));
}
