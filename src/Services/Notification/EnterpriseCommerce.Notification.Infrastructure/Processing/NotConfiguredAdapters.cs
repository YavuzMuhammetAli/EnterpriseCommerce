using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;

namespace EnterpriseCommerce.Notification.Infrastructure.Processing;

/// <summary>
/// The ports of the delivery worker that M4 and M5 implement (the email adapter, the renderer, the service clients). Until
/// then they are registered as "not configured" so the host starts, and every one of them <b>refuses</b>: none returns a
/// success. A notification that reaches one is deferred or needs an operator, and is never reported as sent.
/// </summary>
/// <remarks>
/// Each is registered with <c>TryAdd</c> after the real adapters, so registering a real adapter first replaces it.
/// </remarks>
internal sealed class NotConfiguredEmailSender : IEmailSender
{
    public const string Code = "email-provider-not-configured";

    public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken) =>
        Task.FromResult(EmailSendResult.ConfigurationError(Code, TimeSpan.Zero));
}

internal sealed class NotConfiguredTemplateRenderer : ITemplateRenderer
{
    public RenderedEmail Render(NotificationKind kind, int templateVersion, string culture, IReadOnlyDictionary<string, string> data, string? link) =>
        throw new TemplateRenderException("No template renderer is configured.");
}

internal sealed class NotConfiguredOrderContextClient : IOrderNotificationContextClient
{
    public Task<OrderContextAnswer> GetAsync(Guid orderId, string? correlationId, CancellationToken cancellationToken) =>
        Task.FromResult(OrderContextAnswer.Unavailable);
}

internal sealed class NotConfiguredAddressResolver : IRecipientAddressResolver
{
    public Task<AddressAnswer> ResolveAsync(string subject, string? correlationId, CancellationToken cancellationToken) =>
        Task.FromResult(AddressAnswer.Of(AddressKind.Unavailable));
}

internal sealed class NotConfiguredMerchantDirectory : IMerchantRecipientDirectory
{
    public Task<MerchantRecipientsAnswer> GetAsync(Guid tenantId, string? correlationId, CancellationToken cancellationToken) =>
        Task.FromResult(MerchantRecipientsAnswer.Unavailable);
}
