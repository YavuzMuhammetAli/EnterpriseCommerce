using EnterpriseCommerce.Notification.Application.Delivery;

namespace EnterpriseCommerce.Notification.Infrastructure.Processing;

/// <summary>
/// The ports of the delivery worker that have no adapter configured (the email sender without a provider, and, until M5, the
/// service clients). They are registered as "not configured" so the host starts, and every one of them <b>refuses</b>: none
/// returns a success. A notification that reaches one is deferred or needs an operator, and is never reported as sent.
/// </summary>
/// <remarks>
/// Each is registered with <c>TryAdd</c>, so registering a real adapter first replaces it.
/// </remarks>
internal sealed class NotConfiguredEmailSender : IEmailSender
{
    public const string Code = "email-provider-not-configured";

    public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken) =>
        Task.FromResult(EmailSendResult.ConfigurationError(Code, TimeSpan.Zero));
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
