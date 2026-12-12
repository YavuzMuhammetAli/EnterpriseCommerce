namespace EnterpriseCommerce.Notification.Domain.Notifications;

/// <summary>
/// The stale-fact rule (ADR-044 section 4): a fact older than <c>MaxFactAge</c> when a consumer applies it is staged
/// <c>Suppressed</c> with the code <c>stale-fact</c> and never sent. A replay or a redrive then records the decision and
/// sends no email.
/// </summary>
public static class StaleFactRule
{
    /// <summary>The default maximum age of a fact, <c>Notification:Consumers:MaxFactAge</c>.</summary>
    public static readonly TimeSpan DefaultMaxFactAge = TimeSpan.FromHours(72);

    /// <summary>The suppression code.</summary>
    public const string SuppressionCode = "stale-fact";

    /// <summary>A fact is stale when it is strictly older than the limit.</summary>
    public static bool IsStale(DateTimeOffset occurredAt, DateTimeOffset now, TimeSpan maxFactAge) => now - occurredAt > maxFactAge;
}
