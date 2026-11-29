using EnterpriseCommerce.Payment.Domain.Payments;

namespace EnterpriseCommerce.Payment.Application.Payments;

/// <summary>
/// The processing settings (ADR-034 sections 5 and 7). Configuration section <c>Payment:Processing</c>, bound and
/// validated at startup by the Infrastructure. The defaults are the ADR's.
/// </summary>
public sealed class PaymentSettings
{
    public const string SectionName = "Payment:Processing";

    public TimeSpan InitialBackoff { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long a payment may stay without a definitive outcome before it requires intervention.</summary>
    public TimeSpan ReconciliationTimeout { get; set; } = TimeSpan.FromHours(24);

    /// <summary>How long a not-found charge must stay not found after its last send before it is final.</summary>
    public TimeSpan SubmissionSettleTime { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Refund attempts of one round before the payment requires intervention.</summary>
    public int RefundMaxAttempts { get; set; } = 5;

    /// <summary>
    /// The latest <c>payBy</c> accepted, from now: Order's window is at most Inventory's 1-hour lifetime. 1 minute to
    /// 1 day.
    /// </summary>
    public TimeSpan MaxPaymentWindow { get; set; } = TimeSpan.FromHours(1);

    public PaymentPolicy Policy() => new()
    {
        InitialBackoff = InitialBackoff,
        MaxBackoff = MaxBackoff,
        ReconciliationTimeout = ReconciliationTimeout,
        SubmissionSettleTime = SubmissionSettleTime,
        RefundMaxAttempts = RefundMaxAttempts,
    };

    public IEnumerable<string> Validate()
    {
        if (MaxPaymentWindow < TimeSpan.FromMinutes(1) || MaxPaymentWindow > TimeSpan.FromDays(1))
        {
            yield return $"{SectionName}:MaxPaymentWindow must be 1 minute to 1 day.";
        }

        foreach (var problem in Policy().Validate())
        {
            yield return $"{SectionName}:{problem}";
        }
    }
}
