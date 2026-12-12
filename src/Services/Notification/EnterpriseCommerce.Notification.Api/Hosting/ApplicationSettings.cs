using EnterpriseCommerce.Notification.Application.Events;
using EnterpriseCommerce.Notification.Application.Intake;

namespace EnterpriseCommerce.Notification.Api.Hosting;

/// <summary>
/// Binds the settings the Application use cases are built from (they are plain objects, so the Application layer knows no
/// configuration). Binding only: the intake endpoint and the consumers (M5, M6) add their own validation, for example the
/// rule that the allowed link origins are required outside Development. Without origins every security-email link is
/// refused (ADR-042 section 2): the defaults fail closed.
/// </summary>
internal static class ApplicationSettings
{
    public const string SecurityEmailsSection = "Notification:SecurityEmails";

    public const string ConsumersSection = "Notification:Consumers";

    public const string DefaultCultureKey = "Notification:Templates:DefaultCulture";

    public static IServiceCollection AddNotificationApplicationSettings(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var culture = configuration[DefaultCultureKey] is { Length: > 0 } configured ? configured : "en";
        var intake = new SecurityEmailIntakeSettings();
        var section = configuration.GetSection(SecurityEmailsSection);
        services.AddSingleton(new SecurityEmailIntakeSettings
        {
            AllowedLinkOrigins = section.GetSection("AllowedLinkOrigins").Get<string[]>() ?? [],
            ConfirmationPath = section["ConfirmationPath"] is { Length: > 0 } confirmation ? confirmation : intake.ConfirmationPath,
            ResetPath = section["ResetPath"] is { Length: > 0 } reset ? reset : intake.ResetPath,
            DefaultCulture = culture,
        });

        var defaults = new EventStagingSettings();
        services.AddSingleton(new EventStagingSettings
        {
            MaxFactAge = configuration.GetSection(ConsumersSection).GetValue<TimeSpan?>("MaxFactAge") ?? defaults.MaxFactAge,
            DefaultCulture = culture,
        });
        return services;
    }
}
