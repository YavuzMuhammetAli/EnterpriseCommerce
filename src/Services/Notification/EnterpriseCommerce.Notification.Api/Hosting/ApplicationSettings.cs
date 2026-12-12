using EnterpriseCommerce.Notification.Application.Events;
using EnterpriseCommerce.Notification.Application.Intake;

namespace EnterpriseCommerce.Notification.Api.Hosting;

/// <summary>
/// Binds the settings the Application use cases are built from (they are plain objects, so the Application layer knows no
/// configuration). The allowed link origins are required outside Development and validated at startup (ADR-042 section 2).
/// Without origins every security-email link is refused: the defaults fail closed.
/// </summary>
internal static class ApplicationSettings
{
    public const string SecurityEmailsSection = "Notification:SecurityEmails";

    public const string ConsumersSection = "Notification:Consumers";

    public const string DefaultCultureKey = "Notification:Templates:DefaultCulture";

    public static IServiceCollection AddNotificationApplicationSettings(this IServiceCollection services, IConfiguration configuration, bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var culture = configuration[DefaultCultureKey] is { Length: > 0 } configured ? configured : "en";
        var intake = new SecurityEmailIntakeSettings();
        var section = configuration.GetSection(SecurityEmailsSection);
        var settings = new SecurityEmailIntakeSettings
        {
            AllowedLinkOrigins = section.GetSection("AllowedLinkOrigins").Get<string[]>() ?? [],
            ConfirmationPath = section["ConfirmationPath"] is { Length: > 0 } confirmation ? confirmation : intake.ConfirmationPath,
            ResetPath = section["ResetPath"] is { Length: > 0 } reset ? reset : intake.ResetPath,
            DefaultCulture = culture,
        };

        var problems = settings.Validate(isDevelopment).ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Invalid Notification security-email configuration: {string.Join(" ", problems)}");
        }

        services.AddSingleton(settings);

        var defaults = new EventStagingSettings();
        services.AddSingleton(new EventStagingSettings
        {
            MaxFactAge = configuration.GetSection(ConsumersSection).GetValue<TimeSpan?>("MaxFactAge") ?? defaults.MaxFactAge,
            DefaultCulture = culture,
        });
        return services;
    }
}
