using EnterpriseCommerce.Identity.Infrastructure.SecurityEmails;

namespace EnterpriseCommerce.Identity.Api.SecurityEmails;

/// <summary>
/// Composition of security email delivery in the host (ADR-018 section 3, ADR-042). Identity has exactly one dispatcher, the
/// Notification integration registered by Infrastructure. The development mail sink of ADR-018 section 4 was retired in
/// Phase 10: in Development, mail reaches a local catcher through Notification's own development sink (ADR-041).
/// </summary>
internal static class SecurityEmailSetup
{
    public static WebApplicationBuilder AddSecurityEmailDelivery(this WebApplicationBuilder builder)
    {
        if (!builder.Environment.IsDevelopment())
        {
            // ADR-018: outside Development, Identity runs only with the Notification integration configured.
            var notification = builder.Configuration.GetSection(NotificationDeliveryOptions.SectionName).Get<NotificationDeliveryOptions>() ?? new();
            if (!notification.IsConfigured)
            {
                throw new InvalidOperationException(
                    $"{NotificationDeliveryOptions.SectionName} must be configured outside Development (BaseAddress, TokenEndpoint, Issuer, svc- ClientId, PrivateKeyPath).");
            }
        }

        return builder;
    }
}
