using EnterpriseCommerce.Fulfillment.Application.Authorization;
using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Application.Fulfillments;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Application;

/// <summary>The write pipeline and its exact order of checks (ADR-037 section 8, FULFILLMENT_API_CONTRACT.md section 2.3).</summary>
public sealed class FulfillmentCommandTests
{
    private static readonly ShipmentRequest GoodShipment = new("Example Post", "EX123456789", "Fragile");

    private readonly Harness _h = new();

    private static EntityTagPrecondition Tag(int version) => EntityTagPrecondition.ForVersion(version);

    // --- the order of checks -------------------------------------------------------------------------------

    [Fact]
    public async Task NoMembership_IsRefusedBeforeAnythingIsReadOrValidated()
    {
        _h.Verifier.Verdict = MembershipVerdict.Inactive;
        var f = _h.Seed(FulfillmentStatus.Packed);

        var result = await _h.Commands.RegisterShipmentAsync(_h.Caller, TestData.TenantId, f.Id, new ShipmentRequest("", null, null), EntityTagPrecondition.Missing, TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.TenantNotVisible, result.Status);
        Assert.Equal(0, _h.Gate.Executions);
    }

    [Fact]
    public async Task AnInsufficientRole_IsForbiddenBeforeValidation_EvenForARepeat()
    {
        _h.Verifier.Verdict = new MembershipVerdict(true, "MerchantStaff");
        var f = _h.Seed(FulfillmentStatus.Delivered);

        var result = await _h.Commands.ConfirmDeliveryAsync(_h.Caller, TestData.TenantId, f.Id, Tag(f.Version), TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.PermissionDenied, result.Status);
        Assert.Equal(0, _h.Gate.Executions);
    }

    [Fact]
    public async Task NoVerdict_ThrowsAndNothingIsRead()
    {
        _h.Verifier.Unavailable = true;
        var f = _h.Seed(FulfillmentStatus.Pending);

        await Assert.ThrowsAsync<MembershipUnavailableException>(
            () => _h.Commands.StartPreparationAsync(_h.Caller, TestData.TenantId, f.Id, Tag(f.Version), TestContext.Current.CancellationToken));

        Assert.Equal(0, _h.Gate.Executions);
    }

    [Fact]
    public async Task ABadShape_Is400_BeforeTheMissingHeader()
    {
        var f = _h.Seed(FulfillmentStatus.Packed);

        var result = await _h.Commands.RegisterShipmentAsync(_h.Caller, TestData.TenantId, f.Id, new ShipmentRequest(null, "bad ref", null), EntityTagPrecondition.Missing, TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.Invalid, result.Status);
        Assert.Contains("carrierName", result.Errors!.Keys);
        Assert.Contains("trackingReference", result.Errors.Keys);
        Assert.Equal(0, _h.Gate.Executions);
    }

    [Fact]
    public async Task AMissingBody_IsInvalid()
    {
        var f = _h.Seed(FulfillmentStatus.Packed);

        var result = await _h.Commands.RegisterShipmentAsync(_h.Caller, TestData.TenantId, f.Id, null, Tag(f.Version), TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.Invalid, result.Status);
    }

    [Fact]
    public async Task AMissingHeader_Is428_BeforeAnyLock()
    {
        var f = _h.Seed(FulfillmentStatus.Pending);

        var result = await _h.Commands.StartPreparationAsync(_h.Caller, TestData.TenantId, f.Id, EntityTagPrecondition.Missing, TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.PreconditionRequired, result.Status);
        Assert.Equal(0, _h.Gate.Executions);
        Assert.DoesNotContain("lock-fulfillment", _h.Gate.Calls);
    }

    [Fact]
    public async Task AMissingHeader_Is428_EvenForARepeat()
    {
        var f = _h.Seed(FulfillmentStatus.Preparing);

        var result = await _h.Commands.StartPreparationAsync(_h.Caller, TestData.TenantId, f.Id, EntityTagPrecondition.Missing, TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.PreconditionRequired, result.Status);
        Assert.Equal(0, _h.Gate.Executions);
    }

    [Fact]
    public async Task ARepeatWithAStaleTag_Is200_ChangesNothingAndCommitsNothing()
    {
        var f = _h.Seed(FulfillmentStatus.Preparing);
        var version = f.Version;

        var result = await _h.Commands.StartPreparationAsync(_h.Caller, TestData.TenantId, f.Id, Tag(1), TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.Ok, result.Status);
        Assert.Equal(version, result.Value!.Version);
        Assert.Equal(version, f.Version);
        Assert.Equal(0, _h.Gate.Commits);
        Assert.Empty(f.DomainEvents);
    }

    [Fact]
    public async Task ARepeatWithAMalformedTag_Is412_BecauseOnlyAStaleWellFormedTagIsLenient()
    {
        var f = _h.Seed(FulfillmentStatus.Preparing);

        var result = await _h.Commands.StartPreparationAsync(_h.Caller, TestData.TenantId, f.Id, EntityTagPrecondition.Malformed, TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.PreconditionFailed, result.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStaleOrMalformedTag_OnARealChange_Is412_AndChangesNothing(bool malformed)
    {
        var f = _h.Seed(FulfillmentStatus.Pending);

        var result = await _h.Commands.StartPreparationAsync(
            _h.Caller, TestData.TenantId, f.Id, malformed ? EntityTagPrecondition.Malformed : Tag(f.Version + 5), TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.PreconditionFailed, result.Status);
        Assert.Equal(FulfillmentStatus.Pending, f.Status);
        Assert.Equal(0, _h.Gate.Commits);
    }

    [Fact]
    public async Task AStaleTagAndAnIllegalTransition_AnswerTheTagFirst()
    {
        var f = _h.Seed(FulfillmentStatus.Pending);

        var result = await _h.Commands.DispatchAsync(_h.Caller, TestData.TenantId, f.Id, Tag(f.Version + 1), TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.PreconditionFailed, result.Status);
    }

    [Fact]
    public async Task ACurrentTagAndAnIllegalTransition_Is409WithTheStatusAndAction()
    {
        var f = _h.Seed(FulfillmentStatus.Pending);

        var result = await _h.Commands.DispatchAsync(_h.Caller, TestData.TenantId, f.Id, Tag(f.Version), TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.InvalidTransition, result.Status);
        Assert.Equal("Pending", result.CurrentStatus);
        Assert.Equal("Dispatch", result.Action);
        Assert.Equal(0, _h.Gate.Commits);
    }

    [Fact]
    public async Task ADispatchWithoutAShipment_Is409ShipmentRequired()
    {
        var f = _h.Seed(FulfillmentStatus.Packed);

        var result = await _h.Commands.DispatchAsync(_h.Caller, TestData.TenantId, f.Id, Tag(f.Version), TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.ShipmentRequired, result.Status);
        Assert.Equal("Packed", result.CurrentStatus);
    }

    [Fact]
    public async Task ATrackingUpdateWithoutAShipment_Is409ShipmentRequired()
    {
        var f = _h.Seed(FulfillmentStatus.Packed);

        var result = await _h.Commands.UpdateTrackingAsync(_h.Caller, TestData.TenantId, f.Id, "ABC-1", Tag(f.Version), TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.ShipmentRequired, result.Status);
    }

    [Fact]
    public async Task ABadTrackingReference_Is400_BeforeTheHeader()
    {
        var f = _h.Seed(FulfillmentStatus.Packed, withShipment: true);

        var result = await _h.Commands.UpdateTrackingAsync(_h.Caller, TestData.TenantId, f.Id, "no spaces", EntityTagPrecondition.Missing, TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.Invalid, result.Status);
        Assert.Contains("trackingReference", result.Errors!.Keys);
    }

    [Fact]
    public async Task AnUnknownFulfillment_Is404_AndSoIsAnotherTenants()
    {
        var f = _h.Seed(FulfillmentStatus.Pending);

        var unknown = await _h.Commands.StartPreparationAsync(_h.Caller, TestData.TenantId, Guid.NewGuid(), Tag(1), TestContext.Current.CancellationToken);
        var otherTenant = await _h.Commands.StartPreparationAsync(_h.Caller, TestData.OtherTenantId, f.Id, Tag(f.Version), TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.NotFound, unknown.Status);
        Assert.Equal(CommandStatus.NotFound, otherTenant.Status);
        Assert.Equal(FulfillmentStatus.Pending, f.Status);
    }

    [Fact]
    public async Task ALostRaceAtTheDatabase_IsAConcurrencyConflict()
    {
        var f = _h.Seed(FulfillmentStatus.Pending);
        _h.Gate.ThrowOnExecute = new FulfillmentWriteConflictException("race", new InvalidOperationException());

        var result = await _h.Commands.StartPreparationAsync(_h.Caller, TestData.TenantId, f.Id, Tag(f.Version), TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.ConcurrencyConflict, result.Status);
    }

    [Fact]
    public async Task ADataStoreOutage_PropagatesForTheApiToAnswer503()
    {
        var f = _h.Seed(FulfillmentStatus.Pending);
        _h.Gate.ThrowOnExecute = new DataStoreUnavailableException("down", new InvalidOperationException());

        await Assert.ThrowsAsync<DataStoreUnavailableException>(
            () => _h.Commands.StartPreparationAsync(_h.Caller, TestData.TenantId, f.Id, Tag(f.Version), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheLockIsTakenOnlyAfterAuthorizationShapeAndHeader_AndExactlyOnce()
    {
        var f = _h.Seed(FulfillmentStatus.Pending);

        await _h.Commands.StartPreparationAsync(_h.Caller, TestData.TenantId, f.Id, Tag(f.Version), TestContext.Current.CancellationToken);

        Assert.Single(_h.Verifier.Requests);
        Assert.Equal(["gate:fulfillment.StartPreparation", "lock-fulfillment"], _h.Gate.Calls);
    }

    // --- the happy path ------------------------------------------------------------------------------------

    [Fact]
    public async Task TheWholeLifecycle_RunsThroughTheCommandsWithTheNewVersionEachTime()
    {
        var f = _h.Seed(FulfillmentStatus.Pending);
        var id = f.Id;
        var t = TestData.TenantId;

        var started = await _h.Commands.StartPreparationAsync(_h.Caller, t, id, Tag(1), TestContext.Current.CancellationToken);
        var packed = await _h.Commands.MarkPackedAsync(_h.Caller, t, id, Tag(started.Value!.Version), TestContext.Current.CancellationToken);
        var registered = await _h.Commands.RegisterShipmentAsync(_h.Caller, t, id, GoodShipment, Tag(packed.Value!.Version), TestContext.Current.CancellationToken);
        var tracked = await _h.Commands.UpdateTrackingAsync(_h.Caller, t, id, "NEW-REF", Tag(registered.Value!.Version), TestContext.Current.CancellationToken);
        var dispatched = await _h.Commands.DispatchAsync(_h.Caller, t, id, Tag(tracked.Value!.Version), TestContext.Current.CancellationToken);
        var delivered = await _h.Commands.ConfirmDeliveryAsync(_h.Caller, t, id, Tag(dispatched.Value!.Version), TestContext.Current.CancellationToken);

        Assert.Equal([2, 3, 4, 5, 6, 7], new[] { started, packed, registered, tracked, dispatched, delivered }.Select(r => r.Value!.Version));
        Assert.Equal("Delivered", delivered.Value!.Status);
        Assert.Equal("Delivered", delivered.Value.Shipment!.Status);
        Assert.Equal("NEW-REF", delivered.Value.Shipment.TrackingReference);
        Assert.Equal(6, _h.Gate.Commits);
        Assert.Equal(TestData.MerchantSubject, f.Transitions[^1].ActorSubject);
        Assert.Equal("corr-request", f.Transitions[^1].CorrelationId);
    }

    [Fact]
    public async Task ADispatch_ProvidesTheMessageMetadataOfTheRequest()
    {
        var f = _h.Seed(FulfillmentStatus.Packed, withShipment: true);

        var result = await _h.Commands.DispatchAsync(_h.Caller, TestData.TenantId, f.Id, Tag(f.Version), TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.Ok, result.Status);
        Assert.Equal(new MessageMetadata("corr-request", "corr-request"), _h.Gate.Metadata);
        Assert.IsType<ShipmentDispatched>(Assert.Single(f.DomainEvents));
    }

    [Fact]
    public async Task TheDecisionsClock_IsTheDatabaseTimeOfTheSession()
    {
        var f = _h.Seed(FulfillmentStatus.Pending);
        _h.Gate.Now = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

        var result = await _h.Commands.StartPreparationAsync(_h.Caller, TestData.TenantId, f.Id, Tag(f.Version), TestContext.Current.CancellationToken);

        Assert.Equal(_h.Gate.Now, result.Value!.UpdatedAt);
    }

    [Fact]
    public async Task AStaffMember_ProcessesButCannotConfirmDelivery()
    {
        _h.Verifier.Verdict = new MembershipVerdict(true, "MerchantStaff");
        var f = _h.Seed(FulfillmentStatus.Shipped);

        var denied = await _h.Commands.ConfirmDeliveryAsync(_h.Caller, TestData.TenantId, f.Id, Tag(f.Version), TestContext.Current.CancellationToken);
        var tracked = await _h.Commands.UpdateTrackingAsync(_h.Caller, TestData.TenantId, f.Id, "STAFF-1", Tag(f.Version), TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.PermissionDenied, denied.Status);
        Assert.Equal(CommandStatus.Ok, tracked.Status);
        Assert.Equal(FulfillmentStatus.Shipped, f.Status);
    }

    [Fact]
    public async Task ALostAnswerRetry_AfterASuccessfulDispatch_GetsTheCurrentStateAndNoSecondEvent()
    {
        var f = _h.Seed(FulfillmentStatus.Packed, withShipment: true);
        var staleTag = Tag(f.Version);
        await _h.Commands.DispatchAsync(_h.Caller, TestData.TenantId, f.Id, staleTag, TestContext.Current.CancellationToken);
        f.ClearDomainEvents();
        var commits = _h.Gate.Commits;

        var retry = await _h.Commands.DispatchAsync(_h.Caller, TestData.TenantId, f.Id, staleTag, TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.Ok, retry.Status);
        Assert.Equal("Shipped", retry.Value!.Status);
        Assert.Empty(f.DomainEvents);
        Assert.Equal(commits, _h.Gate.Commits);
    }

    [Fact]
    public async Task ARepeatedShipmentWrite_EqualToTheCurrentContent_IsAnOkNoOpEvenWithAStaleTag()
    {
        var f = _h.Seed(FulfillmentStatus.Packed, withShipment: true);
        var version = f.Version;

        var result = await _h.Commands.RegisterShipmentAsync(_h.Caller, TestData.TenantId, f.Id, GoodShipment, Tag(1), TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.Ok, result.Status);
        Assert.Equal(version, f.Version);
    }

    [Fact]
    public async Task TheMerchantNote_IsInTheMerchantViewOnly()
    {
        var f = _h.Seed(FulfillmentStatus.Packed);

        var result = await _h.Commands.RegisterShipmentAsync(_h.Caller, TestData.TenantId, f.Id, GoodShipment, Tag(f.Version), TestContext.Current.CancellationToken);

        Assert.Equal("Fragile", result.Value!.Shipment!.Note);
    }
}
