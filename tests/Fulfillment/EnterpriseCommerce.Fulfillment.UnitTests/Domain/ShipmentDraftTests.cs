using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Domain;

public sealed class ShipmentDraftTests
{
    private static IReadOnlyDictionary<string, string[]> ErrorsOf(string? carrier, string? tracking = null, string? note = null)
    {
        Assert.Null(ShipmentDraft.TryCreate(carrier, tracking, note, out var errors));
        return errors;
    }

    [Fact]
    public void ADraftWithOnlyACarrier_IsValid()
    {
        var draft = ShipmentDraft.TryCreate("Example Post", null, null, out var errors);

        Assert.NotNull(draft);
        Assert.Empty(errors);
        Assert.Null(draft.TrackingReference);
        Assert.Null(draft.Note);
    }

    [Fact]
    public void EveryFieldAtItsLimit_IsValid()
    {
        var draft = ShipmentDraft.TryCreate(
            new string('c', ShipmentDraft.MaxCarrierNameLength),
            new string('T', ShipmentDraft.MaxTrackingReferenceLength),
            new string('n', ShipmentDraft.MaxNoteLength),
            out _);

        Assert.NotNull(draft);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" Example")]
    [InlineData("Example ")]
    [InlineData("Exa\tmple")]
    [InlineData("Exa\nmple")]
    public void ABadCarrier_IsRefusedByName(string? carrier) =>
        Assert.Contains("carrierName", ErrorsOf(carrier).Keys);

    [Fact]
    public void ACarrierOver100Characters_IsRefused() =>
        Assert.Contains("carrierName", ErrorsOf(new string('c', ShipmentDraft.MaxCarrierNameLength + 1)).Keys);

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("under_score")]
    [InlineData("dot.dot")]
    [InlineData("ünï")]
    [InlineData("tab\t")]
    public void ABadTrackingReference_IsRefusedByName(string tracking) =>
        Assert.Contains("trackingReference", ErrorsOf("Carrier", tracking).Keys);

    [Fact]
    public void ATrackingReferenceOver64Characters_IsRefused() =>
        Assert.Contains("trackingReference", ErrorsOf("Carrier", new string('A', ShipmentDraft.MaxTrackingReferenceLength + 1)).Keys);

    [Fact]
    public void ANoteOver500Characters_IsRefused() =>
        Assert.Contains("note", ErrorsOf("Carrier", null, new string('n', ShipmentDraft.MaxNoteLength + 1)).Keys);

    [Fact]
    public void ANoteMayHaveLineBreaks_ButNoOtherControlCharacter()
    {
        Assert.NotNull(ShipmentDraft.TryCreate("Carrier", null, "line one\r\nline two", out _));
        Assert.Contains("note", ErrorsOf("Carrier", null, "bell\u0007").Keys);
        Assert.Contains("note", ErrorsOf("Carrier", null, "tab\there").Keys);
    }

    [Fact]
    public void EveryBrokenMemberIsNamed_InOneAnswer()
    {
        var errors = ErrorsOf("", "bad ref", new string('n', 501));

        Assert.Equal(["carrierName", "note", "trackingReference"], errors.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AMegabyteOfInput_IsRefusedWithoutHarm()
    {
        var huge = new string('x', 1_000_000);

        var errors = ErrorsOf(huge, huge, huge);

        Assert.Equal(3, errors.Count);
    }
}
