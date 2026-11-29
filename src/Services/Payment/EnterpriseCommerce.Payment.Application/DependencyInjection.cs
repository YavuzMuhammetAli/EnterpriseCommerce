using EnterpriseCommerce.Payment.Application.Payments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EnterpriseCommerce.Payment.Application;

/// <summary>Registers the Application-layer use cases. No mediator is used (CLAUDE.md, ADR-009).</summary>
public static class DependencyInjection
{
    public static IServiceCollection AddPaymentApplication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<CreatePaymentHandler>();
        services.AddScoped<IPaymentStepRunner, PaymentStepRunner>();
        return services;
    }
}
