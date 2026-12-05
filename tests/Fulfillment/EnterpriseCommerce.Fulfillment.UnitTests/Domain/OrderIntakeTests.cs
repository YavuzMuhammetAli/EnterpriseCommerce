using EnterpriseCommerce.Fulfillment.Domain.Intakes;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Domain;

public sealed class OrderIntakeTests
{
    private static readonly DateTimeOffset Now = TestData.T0;
    private static readonly Guid EventId = Guid.Parse("0193c0a0-1111-7000-8000-00000000000a");

    private static OrderIntake Awaiting() => OrderIntake.Await(TestData.OrderId, TestData.TenantId, "EC-0000000042", EventId, "corr", Now);

    [Fact]
    public void AnAwaitingIntake_IsDueNowWithoutAttempts()
    {
        var intake = Awaiting();

        Assert.Equal(IntakeState.AwaitingSnapshot, intake.State);
        Assert.Equal(Now, intake.NextAttemptAt);
        Assert.Equal(0, intake.Attempts);
        Assert.Equal(EventId, intake.ConfirmedEventId);
        Assert.Null(intake.LeaseUntil);
    }

    [Fact]
    public void ATombstone_IsClosedFromTheStart()
    {
        var tombstone = OrderIntake.Tombstone(TestData.OrderId, TestData.TenantId, Now);

        Assert.Equal(IntakeState.Closed, tombstone.State);
        Assert.Null(tombstone.ConfirmedEventId);
    }

    [Fact]
    public void AnIntakeNeedsItsOrderTenantAndEvent()
    {
        Assert.Throws<ArgumentException>(() => OrderIntake.Await(Guid.Empty, TestData.TenantId, "EC-1", EventId, null, Now));
        Assert.Throws<ArgumentException>(() => OrderIntake.Await(TestData.OrderId, Guid.Empty, "EC-1", EventId, null, Now));
        Assert.Throws<ArgumentException>(() => OrderIntake.Await(TestData.OrderId, TestData.TenantId, "EC-1", Guid.Empty, null, Now));
        Assert.Throws<ArgumentException>(() => OrderIntake.Tombstone(Guid.Empty, TestData.TenantId, Now));
    }

    [Fact]
    public void ATenantMismatch_IsDetected()
    {
        var intake = Awaiting();

        Assert.True(intake.BelongsTo(TestData.TenantId));
        Assert.False(intake.BelongsTo(TestData.OtherTenantId));
    }

    [Fact]
    public void Fulfilling_IsTerminal()
    {
        var intake = Awaiting();

        intake.MarkFulfilled(Now.AddSeconds(1));

        Assert.Equal(IntakeState.Fulfilled, intake.State);
        Assert.False(intake.Close(Now));
        Assert.False(intake.Requeue(Now));
        Assert.Throws<InvalidOperationException>(() => intake.MarkFulfilled(Now));
        Assert.Throws<InvalidOperationException>(() => intake.Reject("x", Now));
        Assert.Throws<InvalidOperationException>(() => intake.RecordUnavailable("x", Now, Now));
    }

    [Fact]
    public void ClosingAnAwaitingIntake_Succeeds_AndANeverClosesAgain()
    {
        var intake = Awaiting();

        Assert.True(intake.Close(Now));
        Assert.Equal(IntakeState.Closed, intake.State);
        Assert.False(intake.Close(Now));
        Assert.Throws<InvalidOperationException>(() => intake.MarkFulfilled(Now));
        Assert.False(intake.Requeue(Now));
    }

    [Fact]
    public void ARejectedIntake_LeavesByRequeueOrByClosure_AndAClosedOneIsNeverRequeued()
    {
        var intake = Awaiting();
        intake.Reject("tenant_mismatch", Now);

        Assert.Equal(IntakeState.Rejected, intake.State);
        Assert.Equal("tenant_mismatch", intake.LastError);

        var closed = Awaiting();
        closed.Reject("x", Now);
        Assert.True(closed.Close(Now));
        Assert.Equal(IntakeState.Closed, closed.State);
        Assert.False(closed.Requeue(Now));

        Assert.True(intake.Requeue(Now.AddHours(1)));
        Assert.Equal(IntakeState.AwaitingSnapshot, intake.State);
        Assert.Equal(Now.AddHours(1), intake.NextAttemptAt);
    }

    [Fact]
    public void AnUnavailableAttempt_CountsAndSchedulesTheNext()
    {
        var intake = Awaiting();

        intake.RecordUnavailable("snapshot_unavailable", Now.AddSeconds(2), Now);
        intake.RecordUnavailable("snapshot_unavailable", Now.AddSeconds(6), Now);

        Assert.Equal(IntakeState.AwaitingSnapshot, intake.State);
        Assert.Equal(2, intake.Attempts);
        Assert.Equal(Now.AddSeconds(6), intake.NextAttemptAt);
        Assert.Null(intake.LeaseUntil);
    }

    [Fact]
    public void AnErrorCode_IsBounded()
    {
        var intake = Awaiting();

        intake.Reject(new string('e', 500), Now);

        Assert.Equal(OrderIntake.MaxErrorLength, intake.LastError!.Length);
    }
}
