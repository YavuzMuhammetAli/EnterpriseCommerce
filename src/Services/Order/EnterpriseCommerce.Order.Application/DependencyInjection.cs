using EnterpriseCommerce.Order.Application.Checkout;
using EnterpriseCommerce.Order.Application.Orders;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Order.Application;

/// <summary>Registers the Application-layer use cases. No mediator is used (CLAUDE.md, ADR-009).</summary>
public static class DependencyInjection
{
    public static IServiceCollection AddOrderApplication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<CheckoutHandler>();
        services.AddScoped<ICheckoutStepRunner, CheckoutStepRunner>();
        services.AddScoped<CancelOrderHandler>();
        services.AddScoped<RequestPaymentHandler>();
        return services;
    }
}
