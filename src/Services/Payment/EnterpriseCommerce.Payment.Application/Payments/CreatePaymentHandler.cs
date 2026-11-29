using System.Globalization;
using EnterpriseCommerce.Payment.Application.Common;
using EnterpriseCommerce.Payment.Domain.Payments;
using Microsoft.Extensions.Logging;

namespace EnterpriseCommerce.Payment.Application.Payments;

/// <summary>The internal create request, as the API bound it (PAYMENT_API_CONTRACT.md section 3).</summary>
public sealed record CreatePaymentCommand(
    string ClientId,
    string IdempotencyKey,
    string CorrelationId,
    Guid? OrderId,
    Guid? TenantId,
    string? OrderNumber,
    string? CustomerSubject,
    decimal? Amount,
    string? Currency,
    DateTimeOffset? PayBy,
    string? PaymentMethod);

public enum CreatePaymentStatus
{
    /// <summary>Created; its first charge attempt ran inline (<c>201</c>).</summary>
    Created,

    /// <summary>A repeat with the same key and body (<c>200</c>).</summary>
    Replayed,

    /// <summary>A member is invalid (<c>400</c>).</summary>
    Invalid,

    /// <summary>The key was used with another body (<c>422</c>).</summary>
    IdempotencyKeyReused,

    /// <summary>Another key created the order's payment (<c>409 payment-exists</c>).</summary>
    PaymentExists,

    /// <summary>Payment recorded the order's closure (<c>409 order-closed</c>).</summary>
    OrderClosed,

    /// <summary><c>payBy</c> is not in the future (<c>409 payment-window-elapsed</c>).</summary>
    PaymentWindowElapsed,
}

public sealed record CreatePaymentResult(
    CreatePaymentStatus Status,
    PaymentView? Payment = null,
    IReadOnlyDictionary<string, string[]>? Errors = null,
    Guid? ExistingPaymentId = null);

/// <summary>
/// Creates an order's payment for Order's checkout saga (ADR-034 sections 2 and 6, ADR-035 section 3): validates the
/// request, applies the client's idempotency, records the payment with its charge operation in one short transaction,
/// then runs the first charge attempt inline under the request's lease. A refusal stores nothing.
/// </summary>
/// <remarks>
/// The amount, currency and deadline are Order's, trusted because the caller is the allow-listed Order service client;
/// a customer never reaches this handler. The create path locks the order's key range of <c>Payments</c> and then of
/// <c>OrderClosures</c>, the closure path locks the same <c>Payments</c> range first: a create and a closure of one
/// order never both miss each other.
/// </remarks>
public sealed partial class CreatePaymentHandler(
    IPaymentWriteGate gate,
    IPaymentQueries queries,
    IPaymentStepRunner steps,
    PaymentSettings settings,
    TimeProvider time,
    ILogger<CreatePaymentHandler> logger)
{
    /// <summary>The lease of the inline first attempt: longer than the provider call it covers.</summary>
    public static readonly TimeSpan InlineLease = TimeSpan.FromSeconds(60);

    public async Task<CreatePaymentResult> CreateAsync(CreatePaymentCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrEmpty(command.ClientId);
        ArgumentException.ThrowIfNullOrEmpty(command.IdempotencyKey);
        ArgumentException.ThrowIfNullOrEmpty(command.CorrelationId);

        if (Validate(command) is { Count: > 0 } errors)
        {
            PaymentMetrics.RecordCreation("invalid");
            return new CreatePaymentResult(CreatePaymentStatus.Invalid, Errors: errors);
        }

        var fingerprint = Fingerprint(command);
        if (await ReplayAsync(command, fingerprint, cancellationToken) is { } replay)
        {
            return replay;
        }

        var leaseOwner = $"request:{Guid.NewGuid():N}";
        (CreatePaymentStatus Status, Guid? PaymentId) outcome;
        try
        {
            outcome = await gate.ExecuteAsync<(CreatePaymentStatus, Guid?)>("create", async (session, token) =>
            {
                // The order's Payments range first, then its OrderClosures range: the lock order of the closure path too.
                if (await session.LockByOrderAsync(command.OrderId!.Value, token) is { } existing)
                {
                    return WriteDecision.Rollback<(CreatePaymentStatus, Guid?)>((CreatePaymentStatus.PaymentExists, existing.Id));
                }

                if (await session.IsOrderClosedAsync(command.OrderId.Value, token))
                {
                    return WriteDecision.Rollback<(CreatePaymentStatus, Guid?)>((CreatePaymentStatus.OrderClosed, null));
                }

                if (command.PayBy!.Value <= session.Now)
                {
                    return WriteDecision.Rollback<(CreatePaymentStatus, Guid?)>((CreatePaymentStatus.PaymentWindowElapsed, null));
                }

                var payment = OrderPayment.Create(
                    new CreatePayment(
                        Guid.CreateVersion7(session.Now),
                        command.OrderId.Value,
                        command.TenantId!.Value,
                        command.OrderNumber!,
                        command.CustomerSubject!,
                        command.Amount!.Value,
                        command.Currency!,
                        command.PayBy.Value,
                        command.PaymentMethod!,
                        command.ClientId,
                        command.IdempotencyKey,
                        fingerprint,
                        command.CorrelationId),
                    session.Now,
                    leaseOwner,
                    session.Now + InlineLease);
                session.UseMessageMetadata(MessageMetadata.ForRequest(command.CorrelationId)!);
                session.Add(payment);
                return WriteDecision.Commit<(CreatePaymentStatus, Guid?)>((CreatePaymentStatus.Created, payment.Id));
            }, cancellationToken);
        }
        catch (PaymentWriteConflictException conflict) when (conflict.Conflict is PaymentWriteConflict.IdempotencyKey or PaymentWriteConflict.Order)
        {
            // A concurrent request won: the same key replays it; another key for the order is refused.
            if (await ReplayAsync(command, fingerprint, cancellationToken) is { } concurrent)
            {
                return concurrent;
            }

            var winner = await gate.ExecuteAsync("create-winner", async (session, token) =>
                WriteDecision.Rollback((await session.LockByOrderAsync(command.OrderId!.Value, token))?.Id), cancellationToken);
            return Refused("payment_exists", new CreatePaymentResult(CreatePaymentStatus.PaymentExists, ExistingPaymentId: winner));
        }

        switch (outcome.Status)
        {
            case CreatePaymentStatus.PaymentExists:
                // A concurrent request may have created it with this very key while this one waited for the order's lock:
                // the same key replays it, and only another key is refused.
                return await ReplayAsync(command, fingerprint, cancellationToken)
                    ?? Refused("payment_exists", new CreatePaymentResult(CreatePaymentStatus.PaymentExists, ExistingPaymentId: outcome.PaymentId));
            case CreatePaymentStatus.OrderClosed:
                return Refused("order_closed", new CreatePaymentResult(CreatePaymentStatus.OrderClosed));
            case CreatePaymentStatus.PaymentWindowElapsed:
                return Refused("payment_window_elapsed", new CreatePaymentResult(CreatePaymentStatus.PaymentWindowElapsed));
        }

        var paymentId = outcome.PaymentId!.Value;
        LogCreated(logger, paymentId, command.CorrelationId);

        // The first charge attempt inline; the worker takes over after the lease if it is cut off.
        await steps.RunAsync(paymentId, leaseOwner, cancellationToken);

        var view = (await queries.GetForClientAsync(command.ClientId, paymentId, CancellationToken.None))!;
        PaymentMetrics.RecordCreation("created");
        return new CreatePaymentResult(CreatePaymentStatus.Created, view);
    }

    /// <summary>SHA-256 of the canonical request: a version tag and every member, in a fixed order and format.</summary>
    public static byte[] Fingerprint(CreatePaymentCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return CanonicalRequestHash.Compute(
            "payment-create/v1",
            command.OrderId!.Value.ToString("D"),
            command.TenantId!.Value.ToString("D"),
            command.OrderNumber!,
            command.CustomerSubject!,
            command.Amount!.Value.ToString("0.00", CultureInfo.InvariantCulture),
            command.Currency!,
            command.PayBy!.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            command.PaymentMethod!);
    }

    private Dictionary<string, string[]> Validate(CreatePaymentCommand command)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (command.OrderId is not { } orderId || orderId == Guid.Empty)
        {
            errors["orderId"] = ["The order ID is required."];
        }

        if (command.TenantId is not { } tenantId || tenantId == Guid.Empty)
        {
            errors["tenantId"] = ["The tenant ID is required."];
        }

        if (!PaymentReferences.IsValidOrderNumber(command.OrderNumber))
        {
            errors["orderNumber"] = ["The order number is EC- and 10 digits."];
        }

        if (!PaymentReferences.IsValidSubject(command.CustomerSubject))
        {
            errors["customerSubject"] = [$"The customer subject is 1 to {PaymentReferences.MaxSubjectLength} characters, with no control characters or surrounding whitespace."];
        }

        if (command.Amount is not { } amount || !PaymentMoney.IsValidAmount(amount))
        {
            errors["amount.amount"] = ["The amount is greater than 0, at most the order maximum, with at most 2 decimals."];
        }

        if (!PaymentMoney.IsSupportedCurrency(command.Currency))
        {
            errors["amount.currency"] = ["The currency is EUR, USD, GBP or TRY."];
        }

        if (command.PayBy is not { } payBy)
        {
            errors["payBy"] = ["The deadline is required."];
        }
        else if (payBy > time.GetUtcNow() + settings.MaxPaymentWindow)
        {
            errors["payBy"] = ["The deadline is further away than any payment window."];
        }

        if (!PaymentReferences.IsValidPaymentMethod(command.PaymentMethod))
        {
            errors["paymentMethod"] = ["The payment method is a synthetic token: 1 to 64 of a-z, 0-9 and '-'. Card data is never accepted."];
        }

        return errors;
    }

    private async Task<CreatePaymentResult?> ReplayAsync(CreatePaymentCommand command, byte[] fingerprint, CancellationToken cancellationToken)
    {
        if (await queries.FindByIdempotencyKeyAsync(command.ClientId, command.IdempotencyKey, cancellationToken) is not { } existing)
        {
            return null;
        }

        if (!existing.Fingerprint.AsSpan().SequenceEqual(fingerprint))
        {
            return Refused("idempotency_key_reused", new CreatePaymentResult(CreatePaymentStatus.IdempotencyKeyReused));
        }

        PaymentMetrics.RecordCreation("replayed");
        return new CreatePaymentResult(CreatePaymentStatus.Replayed, existing.View);
    }

    private static CreatePaymentResult Refused(string outcome, CreatePaymentResult result)
    {
        PaymentMetrics.RecordCreation(outcome);
        return result;
    }

    [LoggerMessage(EventId = 6000, Level = LogLevel.Information, Message = "Payment {PaymentId} created as initiated (correlation {CorrelationId})")]
    private static partial void LogCreated(ILogger logger, Guid paymentId, string correlationId);
}
