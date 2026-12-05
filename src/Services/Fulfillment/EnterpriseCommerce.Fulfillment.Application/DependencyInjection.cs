using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EnterpriseCommerce.Fulfillment.Application;

/// <summary>Registers the Application-layer use cases. No mediator is used (CLAUDE.md, ADR-009).</summary>
public static class DependencyInjection
{
    public static IServiceCollection AddFulfillmentApplication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        return services;
    }
}
