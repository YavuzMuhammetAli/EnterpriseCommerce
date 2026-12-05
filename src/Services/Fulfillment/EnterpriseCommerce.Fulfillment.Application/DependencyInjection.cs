using EnterpriseCommerce.Fulfillment.Application.Authorization;
using EnterpriseCommerce.Fulfillment.Application.Fulfillments;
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

        // Scoped: the authorizer uses the membership verifier, a typed HTTP client.
        services.AddScoped<FulfillmentAccessAuthorizer>();
        services.AddScoped<FulfillmentCommands>();
        services.AddScoped<FulfillmentQueryService>();
        return services;
    }
}
