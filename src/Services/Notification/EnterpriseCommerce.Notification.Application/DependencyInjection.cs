using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Application.Events;
using EnterpriseCommerce.Notification.Application.Intake;
using EnterpriseCommerce.Notification.Application.Notifications;
using EnterpriseCommerce.Notification.Application.Preferences;
using EnterpriseCommerce.Notification.Domain.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EnterpriseCommerce.Notification.Application;

/// <summary>Registers the Application-layer use cases. No mediator is used (CLAUDE.md, ADR-009).</summary>
/// <remarks>
/// The ports (the stores, the clock, the email sender, the renderer, the protector and the three resolution clients) and the
/// settings (<see cref="SecurityEmailIntakeSettings" />, <see cref="EventStagingSettings" />) are registered by the
/// Infrastructure and the host that implement and bind them.
/// </remarks>
public static class DependencyInjection
{
    public static IServiceCollection AddNotificationApplication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(RetryPolicy.Default);
        services.TryAddSingleton<IJitterSource, RandomJitterSource>();
        services.TryAddSingleton<NotificationStager>(provider => new NotificationStager(provider.GetRequiredService<EventStagingSettings>()));

        services.AddScoped<AcceptSecurityEmail>();
        services.AddScoped<EventNotificationRecorder>();
        services.AddScoped<DeliveryProcessor>();
        services.AddScoped<NotificationQueries>();
        services.AddScoped<PreferenceCommands>();
        return services;
    }
}
