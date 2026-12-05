using System.Text.RegularExpressions;

namespace EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

/// <summary>
/// What a merchant states about a shipment (ADR-037 section 4): the carrier, an optional tracking reference, and an
/// optional merchant-only note. A tracking reference is a reference the merchant entered, not proof of delivery.
/// </summary>
public sealed partial record ShipmentDraft
{
    public const int MaxCarrierNameLength = 100;
    public const int MaxTrackingReferenceLength = 64;
    public const int MaxNoteLength = 500;

    private ShipmentDraft(string carrierName, string? trackingReference, string? note)
    {
        CarrierName = carrierName;
        TrackingReference = trackingReference;
        Note = note;
    }

    public string CarrierName { get; }

    public string? TrackingReference { get; }

    public string? Note { get; }

    /// <summary>Validates a draft; the errors are keyed by the request member's name.</summary>
    public static ShipmentDraft? TryCreate(string? carrierName, string? trackingReference, string? note, out IReadOnlyDictionary<string, string[]> errors)
    {
        var problems = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (carrierName is not { Length: > 0 and <= MaxCarrierNameLength } || carrierName.Any(char.IsControl) || carrierName.Trim().Length != carrierName.Length)
        {
            problems["carrierName"] = [$"carrierName is required: 1 to {MaxCarrierNameLength} characters, without control characters or surrounding whitespace."];
        }

        if (trackingReference is not null && !IsTrackingReference(trackingReference))
        {
            problems["trackingReference"] = [TrackingReferenceMessage];
        }

        if (note is not null && (note.Length > MaxNoteLength || note.Any(character => char.IsControl(character) && character is not ('\n' or '\r'))))
        {
            problems["note"] = [$"note must be at most {MaxNoteLength} characters, without control characters other than line breaks."];
        }

        errors = problems;
        return problems.Count == 0 ? new ShipmentDraft(carrierName!, trackingReference, note) : null;
    }

    public const string TrackingReferenceMessage = "trackingReference must be 1 to 64 characters of A-Z, a-z, 0-9 and '-'.";

    public static bool IsTrackingReference(string? value) =>
        value is { Length: > 0 and <= MaxTrackingReferenceLength } && TrackingPattern().IsMatch(value);

    [GeneratedRegex("^[A-Za-z0-9-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex TrackingPattern();
}

/// <summary>The one shipment of a fulfillment (ADR-037 section 4). It follows its fulfillment's status.</summary>
public sealed class Shipment
{
    internal Shipment(ShipmentDraft draft, DateTimeOffset now)
    {
        ProviderKind = ShipmentProviderKind.Manual;
        CarrierName = draft.CarrierName;
        TrackingReference = draft.TrackingReference;
        Note = draft.Note;
        Status = ShipmentStatus.Registered;
        RegisteredAt = now;
        UpdatedAt = now;
    }

    /// <summary>For the persistence layer only.</summary>
    private Shipment()
    {
        CarrierName = string.Empty;
    }

    public ShipmentProviderKind ProviderKind { get; private set; }

    public string CarrierName { get; private set; }

    public string? TrackingReference { get; private set; }

    /// <summary>Visible to merchants only: no customer endpoint and no event carries it.</summary>
    public string? Note { get; private set; }

    public ShipmentStatus Status { get; private set; }

    public DateTimeOffset RegisteredAt { get; private set; }

    public DateTimeOffset? DispatchedAt { get; private set; }

    public DateTimeOffset? DeliveredAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    internal bool Matches(ShipmentDraft draft) =>
        string.Equals(CarrierName, draft.CarrierName, StringComparison.Ordinal)
        && string.Equals(TrackingReference, draft.TrackingReference, StringComparison.Ordinal)
        && string.Equals(Note, draft.Note, StringComparison.Ordinal);

    internal void Amend(ShipmentDraft draft, DateTimeOffset now)
    {
        CarrierName = draft.CarrierName;
        TrackingReference = draft.TrackingReference;
        Note = draft.Note;
        UpdatedAt = now;
    }

    internal void ReplaceTracking(string trackingReference, DateTimeOffset now)
    {
        TrackingReference = trackingReference;
        UpdatedAt = now;
    }

    internal void Dispatch(DateTimeOffset now)
    {
        Status = ShipmentStatus.Dispatched;
        DispatchedAt = now;
        UpdatedAt = now;
    }

    internal void Deliver(DateTimeOffset now)
    {
        Status = ShipmentStatus.Delivered;
        DeliveredAt = now;
        UpdatedAt = now;
    }
}
