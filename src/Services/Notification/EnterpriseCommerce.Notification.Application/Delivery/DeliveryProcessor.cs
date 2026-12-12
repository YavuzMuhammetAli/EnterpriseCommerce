using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Domain.Preferences;
using Microsoft.Extensions.Logging;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.Application.Delivery;

/// <summary>A notification the worker claimed under a lease. The worker's claim batch is Infrastructure.</summary>
public sealed record ClaimedNotification(Guid NotificationId, string LeaseOwner);

/// <summary>What processing one claimed notification did.</summary>
public enum DeliveryOutcome
{
    /// <summary>The provider accepted the message.</summary>
    Sent = 0,

    /// <summary>A transient failure, an ambiguous first outcome or a resolution outage: the next attempt is scheduled.</summary>
    Retry = 1,

    Failed = 2,

    /// <summary>Deliberately not sent (a preference, an ineligible recipient, a closed tenant).</summary>
    Suppressed = 3,

    /// <summary>A merchant parent was expanded into its children.</summary>
    FannedOut = 4,

    RequiresIntervention = 5,

    /// <summary>The notification was no longer this worker's, or the lease was lost on the way: the result was discarded.</summary>
    Discarded = 6,
}

/// <summary>
/// One delivery of ADR-040 section 4: resolve the recipient, check the preference, render, send, record. It owns the decisions
/// and none of the technology: the ports hold the database, HTTP and SMTP. <b>No transaction is open while a port calls out</b>:
/// each write is one short <see cref="INotificationWorkStore.SaveAsync" /> conditional on the lease owner, and a worker that
/// lost its lease discards its result.
/// </summary>
/// <remarks>
/// An address, a link and a body live in local variables only. They are never stored, logged or put in a metric, and the
/// records that hold them do not print themselves. A <see cref="DataStoreUnavailableException" /> from a port is not caught:
/// the lease expires and the row is recovered (an in-flight attempt then counts as ambiguous).
/// </remarks>
public sealed partial class DeliveryProcessor(
    INotificationWorkStore store,
    IPreferenceStore preferences,
    IDatabaseClock clock,
    IOrderNotificationContextClient orders,
    IRecipientAddressResolver addresses,
    IMerchantRecipientDirectory directory,
    ISecurityContentProtector protector,
    ITemplateRenderer renderer,
    IEmailSender sender,
    RetryPolicy policy,
    IJitterSource jitter,
    ILogger<DeliveryProcessor> logger)
{
    public async Task<DeliveryOutcome> ProcessAsync(ClaimedNotification claim, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var owner = claim.LeaseOwner;

        var notification = await store.LoadAsync(claim.NotificationId, cancellationToken);
        if (notification is not { Status: NotificationStatus.Processing } || !string.Equals(notification.LeaseOwner, owner, StringComparison.Ordinal))
        {
            LogDiscarded(logger, claim.NotificationId);
            return DeliveryOutcome.Discarded;
        }

        var now = await clock.GetUtcNowAsync(cancellationToken);
        if (now >= notification.ExpiresAt)
        {
            return await ConcludeAsync(notification, owner, DeliveryOutcome.Failed, "max-age", n => n.Fail(owner, "max-age", now), cancellationToken);
        }

        if (notification.IsFanOutParent)
        {
            return await FanOutAsync(notification, owner, now, cancellationToken);
        }

        string recipient;
        string? link = null;

        if (notification.Kind.IsSecurityEmail)
        {
            var content = await ReadContentAsync(notification, cancellationToken);
            if (content is null)
            {
                return await ConcludeAsync(notification, owner, DeliveryOutcome.Failed, "content-unavailable", n => n.Fail(owner, "content-unavailable", now), cancellationToken);
            }

            recipient = content.Recipient;
            link = content.Link;
        }
        else
        {
            if (notification.RecipientSubject is null)
            {
                // A customer notification: Order names the subject, once.
                if (await ResolveSubjectAsync(notification, owner, now, cancellationToken) is { } resolved)
                {
                    return resolved;
                }
            }

            var subject = notification.RecipientSubject!;
            if (!PreferencePolicy.IsMandatory(notification.Category)
                && !(await preferences.GetAsync(subject, cancellationToken)).IsEnabled(notification.Category))
            {
                return await ConcludeAsync(notification, owner, DeliveryOutcome.Suppressed, "preference-disabled", n => n.Suppress(owner, "preference-disabled", now), cancellationToken);
            }

            var address = await addresses.ResolveAsync(subject, notification.CorrelationId, cancellationToken);
            switch (address.Kind)
            {
                case AddressKind.Deliverable when IsUsableAddress(address.Email):
                    recipient = address.Email!;
                    break;
                case AddressKind.Deliverable:
                    return await ConcludeAsync(notification, owner, DeliveryOutcome.RequiresIntervention, "recipient-contract-violation", n => n.RequireIntervention(owner, "recipient-contract-violation", now), cancellationToken);
                case AddressKind.Unverified or AddressKind.Inactive or AddressKind.NotFound:
                    return await ConcludeAsync(notification, owner, DeliveryOutcome.Suppressed, "recipient-ineligible", n => n.Suppress(owner, "recipient-ineligible", now), cancellationToken);
                default:
                    return await DeferAsync(notification, owner, "address-unavailable", now, cancellationToken);
            }
        }

        RenderedEmail rendered;
        try
        {
            rendered = renderer.Render(notification.Kind, notification.TemplateVersion, notification.Culture, notification.TemplateData.Values, link);
        }
        catch (TemplateRenderException)
        {
            return await ConcludeAsync(notification, owner, DeliveryOutcome.RequiresIntervention, "template-error", n => n.RequireIntervention(owner, "template-error", now), cancellationToken);
        }

        if (!policy.HasSendAttemptsLeft(notification.BudgetAttempts))
        {
            // A safety net: the domain never schedules a send past the budget.
            return await ConcludeAsync(notification, owner, DeliveryOutcome.Failed, "attempts-exhausted", n => n.Fail(owner, "attempts-exhausted", now), cancellationToken);
        }

        notification.StartAttempt(owner, now, policy);
        if (!await store.SaveAsync(notification, owner, [], cancellationToken))
        {
            LogLeaseLost(logger, notification.Id);
            return DeliveryOutcome.Discarded;
        }

        var message = new EmailMessage(notification.Id, recipient, rendered.Subject, rendered.TextBody, rendered.HtmlBody);
        var result = await SendAsync(message, cancellationToken);
        NotificationMetrics.RecordAttempt(result.Outcome.ToString().ToLowerInvariant());
        NotificationMetrics.RecordProviderDuration(result.Duration);

        var completedAt = await clock.GetUtcNowAsync(cancellationToken);
        notification.RecordOutcome(owner, result.ToAttemptResult(), completedAt, policy, jitter);
        if (!await store.SaveAsync(notification, owner, [], cancellationToken))
        {
            LogLeaseLost(logger, notification.Id);
            return DeliveryOutcome.Discarded;
        }

        return Report(notification);
    }

    private async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        EmailSendResult result;
        try
        {
            result = await sender.SendAsync(message, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // An adapter must not throw. If one does, nothing is known about the message, so the safe reading is ambiguous.
            LogSenderThrew(logger, message.NotificationId, exception.GetType().Name);
            return EmailSendResult.Ambiguous("sender-exception", TimeSpan.Zero);
        }

        if (result is null || !Enum.IsDefined(result.Outcome) || result.Outcome == AttemptOutcome.InFlight)
        {
            return EmailSendResult.Ambiguous("sender-invalid-result", TimeSpan.Zero);
        }

        var providerMessageId = result.Outcome == AttemptOutcome.Accepted && result.ProviderMessageId is { } id
            ? id[..Math.Min(id.Length, NotificationAggregate.MaxProviderMessageIdLength)]
            : null;
        var code = result.Outcome == AttemptOutcome.Accepted ? null : NormalizeCode(result.ErrorCode, result.Outcome);
        return result with { ErrorCode = code, ProviderMessageId = providerMessageId };
    }

    private async Task<DeliveryOutcome?> ResolveSubjectAsync(NotificationAggregate notification, string owner, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var answer = await orders.GetAsync(notification.OrderId!.Value, notification.CorrelationId, cancellationToken);

        switch (answer.Kind)
        {
            case ResolutionKind.Unavailable:
                return await DeferAsync(notification, owner, "order-unavailable", now, cancellationToken);

            case ResolutionKind.NotFound:
                return await ConcludeAsync(notification, owner, DeliveryOutcome.RequiresIntervention, "order-not-found", n => n.RequireIntervention(owner, "order-not-found", now), cancellationToken);
        }

        var context = answer.Context;
        if (context is null
            || context.OrderId != notification.OrderId
            || context.TenantId != notification.TenantId
            || !IsValidSubject(context.CustomerSubject, allowColon: true))
        {
            // The tenant on the event and the tenant on the order must agree (ADR-014, ADR-043 section 1).
            return await ConcludeAsync(notification, owner, DeliveryOutcome.RequiresIntervention, "recipient-contract-violation", n => n.RequireIntervention(owner, "recipient-contract-violation", now), cancellationToken);
        }

        notification.AssignRecipientSubject(owner, context.CustomerSubject);
        if (!await store.SaveAsync(notification, owner, [], cancellationToken))
        {
            LogLeaseLost(logger, notification.Id);
            return DeliveryOutcome.Discarded;
        }

        return null;
    }

    private async Task<DeliveryOutcome> FanOutAsync(NotificationAggregate parent, string owner, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var answer = await directory.GetAsync(parent.TenantId!.Value, parent.CorrelationId, cancellationToken);

        switch (answer.Kind)
        {
            case DirectoryKind.Unavailable:
                return await DeferAsync(parent, owner, "recipients-unavailable", now, cancellationToken);

            case DirectoryKind.TenantInactive:
                return await ConcludeAsync(parent, owner, DeliveryOutcome.Suppressed, "tenant-inactive", n => n.Suppress(owner, "tenant-inactive", now), cancellationToken);
        }

        if (answer.Recipients.Any(recipient => recipient is null || !IsValidSubject(recipient.SubjectId, allowColon: false)))
        {
            return await ConcludeAsync(parent, owner, DeliveryOutcome.RequiresIntervention, "recipient-contract-violation", n => n.RequireIntervention(owner, "recipient-contract-violation", now), cancellationToken);
        }

        var children = answer.Recipients
            .Select(recipient => recipient.SubjectId)
            .Distinct(StringComparer.Ordinal)
            .Select(subject => NotificationAggregate.CreateMerchantChild(parent, subject, Guid.CreateVersion7(), now))
            .ToList();

        var code = children.Count == 0 ? "no-recipients" : "fanned-out";
        parent.Suppress(owner, code, now);
        if (!await store.SaveAsync(parent, owner, children, cancellationToken))
        {
            LogLeaseLost(logger, parent.Id);
            return DeliveryOutcome.Discarded;
        }

        if (children.Count == 0)
        {
            NotificationMetrics.RecordSuppressed(code);
        }

        LogFannedOut(logger, parent.Id, children.Count);
        return DeliveryOutcome.FannedOut;
    }

    private async Task<DeliveryOutcome> DeferAsync(NotificationAggregate notification, string owner, string code, DateTimeOffset now, CancellationToken cancellationToken)
    {
        notification.DeferForResolution(owner, code, now, policy, jitter);
        if (!await store.SaveAsync(notification, owner, [], cancellationToken))
        {
            LogLeaseLost(logger, notification.Id);
            return DeliveryOutcome.Discarded;
        }

        LogDeferred(logger, notification.Id, code);
        return DeliveryOutcome.Retry;
    }

    private async Task<DeliveryOutcome> ConcludeAsync(
        NotificationAggregate notification,
        string owner,
        DeliveryOutcome outcome,
        string code,
        Func<NotificationAggregate, bool> mutation,
        CancellationToken cancellationToken)
    {
        mutation(notification);
        if (!await store.SaveAsync(notification, owner, [], cancellationToken))
        {
            LogLeaseLost(logger, notification.Id);
            return DeliveryOutcome.Discarded;
        }

        if (outcome == DeliveryOutcome.Suppressed)
        {
            NotificationMetrics.RecordSuppressed(code);
        }

        LogConcluded(logger, notification.Id, outcome.ToString(), code);
        return outcome;
    }

    private async Task<SecurityEmailContent?> ReadContentAsync(NotificationAggregate notification, CancellationToken cancellationToken)
    {
        var ciphertext = await store.GetProtectedContentAsync(notification.Id, cancellationToken);
        if (ciphertext is null)
        {
            return null;
        }

        var opened = protector.Unprotect(ciphertext);
        return opened.Failed || !IsUsableAddress(opened.Content!.Recipient) || string.IsNullOrWhiteSpace(opened.Content.Link)
            ? null
            : opened.Content;
    }

    private DeliveryOutcome Report(NotificationAggregate notification)
    {
        var outcome = notification.Status switch
        {
            NotificationStatus.Sent => DeliveryOutcome.Sent,
            NotificationStatus.RetryScheduled => DeliveryOutcome.Retry,
            NotificationStatus.Failed => DeliveryOutcome.Failed,
            NotificationStatus.RequiresIntervention => DeliveryOutcome.RequiresIntervention,
            _ => throw new InvalidOperationException("An attempt ended in an unexpected status."),
        };

        LogConcluded(logger, notification.Id, outcome.ToString(), notification.LastErrorCode ?? "none");
        return outcome;
    }

    private static bool IsUsableAddress(string? email) =>
        !string.IsNullOrWhiteSpace(email) && email.Length <= 254 && !email.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));

    private static bool IsValidSubject(string? subject, bool allowColon) =>
        !string.IsNullOrWhiteSpace(subject)
        && subject.Length <= NotificationAggregate.MaxSubjectLength
        && !subject.Any(char.IsControl)
        && (allowColon || !subject.Contains(':', StringComparison.Ordinal));

    private static string NormalizeCode(string? code, AttemptOutcome outcome)
    {
        var chars = (code ?? string.Empty)
            .ToLowerInvariant()
            .Select(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) ? c : '-')
            .Take(NotificationAggregate.MaxCodeLength)
            .ToArray();
        return chars.Length == 0 ? outcome.ToString().ToLowerInvariant() : new string(chars);
    }

    [LoggerMessage(EventId = 10000, Level = LogLevel.Debug, Message = "Notification {NotificationId} is no longer held by this worker; its processing is discarded.")]
    private static partial void LogDiscarded(ILogger logger, Guid notificationId);

    [LoggerMessage(EventId = 10001, Level = LogLevel.Warning, Message = "Notification {NotificationId} lost its lease; the result is discarded.")]
    private static partial void LogLeaseLost(ILogger logger, Guid notificationId);

    [LoggerMessage(EventId = 10002, Level = LogLevel.Information, Message = "Notification {NotificationId} ended as {Outcome} ({Code}).")]
    private static partial void LogConcluded(ILogger logger, Guid notificationId, string outcome, string code);

    [LoggerMessage(EventId = 10003, Level = LogLevel.Information, Message = "Notification {NotificationId} is deferred: {Code}.")]
    private static partial void LogDeferred(ILogger logger, Guid notificationId, string code);

    [LoggerMessage(EventId = 10004, Level = LogLevel.Information, Message = "Merchant notification {NotificationId} was expanded into {ChildCount} children.")]
    private static partial void LogFannedOut(ILogger logger, Guid notificationId, int childCount);

    [LoggerMessage(EventId = 10005, Level = LogLevel.Error, Message = "The email sender threw {ExceptionType} for notification {NotificationId}'s message; the outcome is treated as ambiguous.")]
    private static partial void LogSenderThrew(ILogger logger, Guid notificationId, string exceptionType);
}
