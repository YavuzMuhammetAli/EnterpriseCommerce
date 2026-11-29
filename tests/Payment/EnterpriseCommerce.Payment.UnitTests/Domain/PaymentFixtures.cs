using System.Security.Cryptography;
using EnterpriseCommerce.Payment.Domain.Payments;

namespace EnterpriseCommerce.Payment.UnitTests.Domain;

/// <summary>Valid payments and provider answers for the domain tests, on a fixed clock.</summary>
internal static class PaymentFixtures
{
    public static readonly DateTimeOffset Now = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
    public static readonly Guid Merchant = Guid.Parse("019ab9a1-2c3d-7e4f-8a5b-6c7d8e9f0a1b");
    public const string Customer = "customer-1";
    public const string Lease = "worker-1";

    /// <summary>A policy with short, round timings, so the tests can step over them.</summary>
    public static readonly PaymentPolicy Policy = new()
    {
        InitialBackoff = TimeSpan.FromSeconds(1),
        MaxBackoff = TimeSpan.FromMinutes(1),
        ReconciliationTimeout = TimeSpan.FromHours(1),
        SubmissionSettleTime = TimeSpan.FromMinutes(1),
        RefundMaxAttempts = 3,
    };

    public static CreatePayment Command(decimal amount = 59.97m, string currency = "EUR", string method = "sim-approve", TimeSpan? window = null) => new(
        Guid.CreateVersion7(Now),
        Guid.CreateVersion7(Now),
        Merchant,
        "EC-0000000042",
        Customer,
        amount,
        currency,
        Now + (window ?? TimeSpan.FromMinutes(13)),
        method,
        "svc-order",
        "order-key",
        SHA256.HashData("request"u8),
        "corr-1");

    public static OrderPayment New(TimeSpan? window = null) => OrderPayment.Create(Command(window: window), Now, Lease, Now.AddMinutes(1));

    /// <summary>A payment whose charge was sent once and whose answer is now applied.</summary>
    public static OrderPayment Sent(ProviderAnswer answer, DateTimeOffset? at = null, TimeSpan? window = null)
    {
        var payment = New(window);
        var when = at ?? Now;
        Assert.True(payment.MarkSending(payment.Charge, when));
        payment.ApplyChargeAnswer(payment.Charge, answer, wasQuery: false, when, Policy, 0.5);
        return payment;
    }

    /// <summary>A succeeded payment whose order then closed: a refund attempt is open.</summary>
    public static OrderPayment Refunding()
    {
        var payment = Sent(new ProviderAnswer.Succeeded("sim_ch_1"));
        Assert.True(payment.RecordOrderClosed(Now.AddSeconds(1), Policy));
        Assert.Equal(PaymentStatus.RefundPending, payment.Status);
        return payment;
    }

    public static ProviderAnswer.Succeeded Charged => new("sim_ch_1");
}
