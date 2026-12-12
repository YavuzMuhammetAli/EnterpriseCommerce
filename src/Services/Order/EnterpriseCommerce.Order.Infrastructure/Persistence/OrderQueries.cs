using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Application.Orders;
using EnterpriseCommerce.Order.Domain.Orders;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseCommerce.Order.Infrastructure.Persistence;

/// <summary>
/// The customer's reads, without tracking or locks. Every read is scoped by the subject, so another customer's order
/// is never found, and no read touches the saga or the reservation.
/// </summary>
internal sealed class OrderQueries(OrderDbContext context) : IOrderQueries
{
    public Task<OrderView?> GetAsync(string customerSubject, Guid orderId, CancellationToken cancellationToken) =>
        SqlServerErrors.GuardAsync("read order", async () =>
        {
            var order = await context.Orders.AsNoTracking()
                .Include(o => o.Lines)
                .Include(o => o.History)
                .Include(o => o.Payment)
                .AsSplitQuery()
                .SingleOrDefaultAsync(o => o.Id == orderId && o.CustomerSubject == customerSubject, cancellationToken);
            return order is null ? null : OrderView.Of(order);
        });

    public Task<IdempotentCheckout?> FindByIdempotencyKeyAsync(string customerSubject, string idempotencyKey, CancellationToken cancellationToken) =>
        SqlServerErrors.GuardAsync("read checkout", async () =>
        {
            var order = await context.Orders.AsNoTracking()
                .Include(o => o.Lines)
                .Include(o => o.History)
                .Include(o => o.Payment)
                .AsSplitQuery()
                .SingleOrDefaultAsync(o => o.CustomerSubject == customerSubject && o.IdempotencyKey == idempotencyKey, cancellationToken);
            return order is null ? null : new IdempotentCheckout(OrderView.Of(order), order.RequestFingerprint);
        });

    public Task<FulfillmentSnapshotResult> GetFulfillmentSnapshotAsync(Guid orderId, CancellationToken cancellationToken) =>
        SqlServerErrors.GuardAsync("read fulfillment snapshot", async () =>
        {
            var order = await context.Orders.AsNoTracking()
                .Include(o => o.Lines)
                .Include(o => o.History)
                .AsSplitQuery()
                .SingleOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (order is null)
            {
                return new FulfillmentSnapshotResult(FulfillmentSnapshotOutcome.NotFound, null);
            }

            var confirmedAt = order.History.Where(change => change.Status == OrderStatus.Confirmed).Select(change => (DateTimeOffset?)change.At).FirstOrDefault();
            if (order.Status != OrderStatus.Confirmed || confirmedAt is null)
            {
                return new FulfillmentSnapshotResult(FulfillmentSnapshotOutcome.NotConfirmed, null);
            }

            return new FulfillmentSnapshotResult(
                FulfillmentSnapshotOutcome.Found,
                new FulfillmentSnapshotView(
                    order.Id,
                    order.MerchantTenantId,
                    order.OrderNumber,
                    order.CustomerSubject,
                    order.Currency,
                    confirmedAt.Value,
                    order.Version,
                    [.. order.Lines.OrderBy(line => line.LineNumber).Select(line => new FulfillmentSnapshotLine(
                        line.LineNumber, line.ProductId, line.VariantId, line.Sku, line.Name, line.Options, line.Quantity))]));
        });

    public Task<NotificationContextView?> GetNotificationContextAsync(Guid orderId, CancellationToken cancellationToken) =>
        SqlServerErrors.GuardAsync("read notification context", async () =>
            await context.Orders.AsNoTracking()
                .Where(o => o.Id == orderId)
                .Select(o => new NotificationContextView(o.Id, o.MerchantTenantId, o.OrderNumber, o.CustomerSubject, o.Status, o.Currency, o.Total, o.LineCount))
                .SingleOrDefaultAsync(cancellationToken));

    public Task<Page<OrderSummaryView>> ListAsync(string customerSubject, PageRequest page, CancellationToken cancellationToken) =>
        SqlServerErrors.GuardAsync("list orders", async () =>
        {
            ArgumentNullException.ThrowIfNull(page);
            var mine = context.Orders.AsNoTracking().Where(o => o.CustomerSubject == customerSubject);
            var total = await mine.LongCountAsync(cancellationToken);
            var items = await mine
                .OrderByDescending(o => o.CreatedAt)
                .ThenByDescending(o => o.Id)
                .Skip(page.Skip)
                .Take(page.PageSize)
                .Select(o => new OrderSummaryView(o.Id, o.OrderNumber, o.Status, o.MerchantTenantId, o.Total, o.Currency, o.LineCount, o.CreatedAt, o.UpdatedAt))
                .ToListAsync(cancellationToken);
            return new Page<OrderSummaryView>(items, page.Page, page.PageSize, total);
        });
}
