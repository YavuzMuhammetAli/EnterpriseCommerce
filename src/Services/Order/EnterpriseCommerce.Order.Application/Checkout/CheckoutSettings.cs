using EnterpriseCommerce.Order.Domain.Checkout;

namespace EnterpriseCommerce.Order.Application.Checkout;

/// <summary>
/// The checkout settings (ADR-031 sections 3, 5 and 6). Configuration section <c>Order:Checkout</c>, bound and
/// validated at startup by the Infrastructure. Every value is validated; the defaults are the ADR's.
/// </summary>
public sealed class CheckoutSettings
{
    public const string SectionName = "Order:Checkout";

    /// <summary>
    /// The reservation lifetime requested from Inventory: the payment window. 1 minute to 1 hour, at most Inventory's
    /// <c>MaxLifetime</c> (1 hour by default): a longer window is a production gate, not an extension (ADR-031 section 10).
    /// </summary>
    public TimeSpan PaymentWindow { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>How long a reservation may stay without a definitive answer before the checkout fails.</summary>
    public TimeSpan ReservationTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Waited after the reservation's expiry before Order closes the payment window.</summary>
    public TimeSpan ExpiryGrace { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Catalog reads of one checkout in parallel. 1 to 8.</summary>
    public int CatalogParallelism { get; set; } = 4;

    public TimeSpan InitialBackoff { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Attempts of one saga state before it is stuck.</summary>
    public int MaxAttempts { get; set; } = 50;

    /// <summary>Attempts of the best-effort cart completion.</summary>
    public int CartCompletionMaxAttempts { get; set; } = 5;

    /// <summary>
    /// How long before the payment deadline no charge may start (ADR-035 section 2): <c>payBy</c> = <c>paymentDueAt</c>
    /// minus this margin, which leaves time for the result to arrive and the reservation to be committed. 0 to 10 minutes,
    /// and shorter than the payment window.
    /// </summary>
    public TimeSpan PaymentSubmissionMargin { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The lifetime in whole seconds, as the reservation request sends it.</summary>
    public int ReservationLifetimeSeconds => (int)PaymentWindow.TotalSeconds;

    public CheckoutPolicy Policy() => new()
    {
        ReservationTimeout = ReservationTimeout,
        ExpiryGrace = ExpiryGrace,
        InitialBackoff = InitialBackoff,
        MaxBackoff = MaxBackoff,
        MaxAttempts = MaxAttempts,
        CartCompletionMaxAttempts = CartCompletionMaxAttempts,
    };

    public IEnumerable<string> Validate()
    {
        if (PaymentWindow < TimeSpan.FromMinutes(1) || PaymentWindow > TimeSpan.FromHours(1) || PaymentWindow.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            yield return $"{SectionName}:PaymentWindow must be whole seconds, 1 minute to 1 hour (Inventory's MaxLifetime).";
        }

        if (CatalogParallelism is < 1 or > 8)
        {
            yield return $"{SectionName}:CatalogParallelism must be 1 to 8.";
        }

        if (PaymentSubmissionMargin < TimeSpan.Zero || PaymentSubmissionMargin > TimeSpan.FromMinutes(10) || PaymentSubmissionMargin >= PaymentWindow)
        {
            yield return $"{SectionName}:PaymentSubmissionMargin must be 0 to 10 minutes, and shorter than the payment window.";
        }

        foreach (var problem in Policy().Validate())
        {
            yield return $"{SectionName}:{problem}";
        }
    }
}
