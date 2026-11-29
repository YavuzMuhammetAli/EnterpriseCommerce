namespace EnterpriseCommerce.Payment.Infrastructure.Providers;

/// <summary>
/// The provider selection (ADR-034 section 4). Configuration section <c>Payment:Provider</c>. The kind is required and
/// has no default; <c>Simulated</c> is the only kind, and it is refused in the <c>Production</c> environment, so the
/// simulator never silently becomes a production payment adapter. A real adapter is a production gate.
/// </summary>
internal sealed class PaymentProviderOptions
{
    public const string SectionName = "Payment:Provider";
    public const string SimulatedKind = "Simulated";

    public string? Kind { get; set; }

    public SimulatedProviderOptions Simulated { get; set; } = new();

    public IEnumerable<string> Validate(bool isProduction)
    {
        if (string.IsNullOrWhiteSpace(Kind))
        {
            yield return $"{SectionName}:Kind is required. The only kind is '{SimulatedKind}'.";
            yield break;
        }

        if (!string.Equals(Kind, SimulatedKind, StringComparison.Ordinal))
        {
            yield return $"{SectionName}:Kind '{Kind}' is not supported. The only kind is '{SimulatedKind}'.";
            yield break;
        }

        if (isProduction)
        {
            yield return $"{SectionName}:Kind '{SimulatedKind}' is refused in Production: the simulated provider never collects real money, and a real provider adapter is a production gate (ADR-034 section 4).";
        }

        foreach (var problem in Simulated.Validate())
        {
            yield return $"{SectionName}:Simulated:{problem}";
        }
    }
}

/// <summary>The simulated provider's settings (<c>Payment:Provider:Simulated</c>): deterministic timing only.</summary>
internal sealed class SimulatedProviderOptions
{
    /// <summary>When a delayed scenario's result becomes visible, after its first call. 0 to 10 minutes.</summary>
    public TimeSpan DelayedResultAfter { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>A fixed latency added to every call, for measurements. 0 to 10 seconds.</summary>
    public TimeSpan Latency { get; set; } = TimeSpan.Zero;

    /// <summary>How many first charge calls of <c>sim-unavailable-then-approve</c> answer unavailable. 1 to 10.</summary>
    public int UnavailableCalls { get; set; } = 2;

    public IEnumerable<string> Validate()
    {
        if (DelayedResultAfter < TimeSpan.Zero || DelayedResultAfter > TimeSpan.FromMinutes(10))
        {
            yield return "DelayedResultAfter must be 0 to 10 minutes.";
        }

        if (Latency < TimeSpan.Zero || Latency > TimeSpan.FromSeconds(10))
        {
            yield return "Latency must be 0 to 10 seconds.";
        }

        if (UnavailableCalls is < 1 or > 10)
        {
            yield return "UnavailableCalls must be 1 to 10.";
        }
    }
}
