namespace EnterpriseCommerce.Payment.Domain.Payments;

/// <summary>
/// A provider's answer to a send or a query of one operation (ADR-034 section 4), as the payment decides on it. A
/// provider adapter maps its own protocol to these; nothing else crosses into the domain.
/// </summary>
public abstract record ProviderAnswer
{
    public const int MaxReferenceLength = 100;
    public const int MaxCodeLength = 40;

    private ProviderAnswer()
    {
    }

    /// <summary>The operation succeeded; <paramref name="Reference"/> is the provider's synthetic reference.</summary>
    public sealed record Succeeded(string Reference) : ProviderAnswer;

    /// <summary>A definitive refusal: a declined charge or a failed refund, with a bounded provider code.</summary>
    public sealed record Refused(string Code) : ProviderAnswer;

    /// <summary>The provider accepted the operation; its result is pending.</summary>
    public sealed record Pending(string Reference) : ProviderAnswer;

    /// <summary>A timeout or a lost answer: the outcome is unknown, and never taken as a failure.</summary>
    public sealed record Unknown : ProviderAnswer;

    /// <summary>The provider refused to process the request now.</summary>
    public sealed record Unavailable : ProviderAnswer;

    /// <summary>A query found no operation under the key.</summary>
    public sealed record NotFound : ProviderAnswer;

    /// <summary>A bounded label for logs and metrics.</summary>
    public string Label => this switch
    {
        Succeeded => "succeeded",
        Refused => "refused",
        Pending => "pending",
        Unknown => "unknown",
        Unavailable => "unavailable",
        NotFound => "not_found",
        _ => "other",
    };
}
