using Microsoft.EntityFrameworkCore;

namespace EnterpriseCommerce.Order.Infrastructure.Persistence;

/// <summary>
/// The Order database (database per service, ADR-003 and ADR-011). It holds no foreign key or reference to any other
/// service's database: carts, products, variants, reservations, tenants and subjects are opaque external identifiers.
/// </summary>
internal sealed class OrderDbContext(DbContextOptions<OrderDbContext> options) : DbContext(options)
{
}
