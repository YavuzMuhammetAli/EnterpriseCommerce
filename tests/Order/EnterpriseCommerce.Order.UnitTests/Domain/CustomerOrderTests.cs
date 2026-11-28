using EnterpriseCommerce.Order.Domain.Orders;
using static EnterpriseCommerce.Order.UnitTests.Domain.OrderFixtures;

namespace EnterpriseCommerce.Order.UnitTests.Domain;

/// <summary>The order's invariants, money and status lifecycle (ADR-031 sections 2, 4 and 5).</summary>
public sealed class CustomerOrderTests
{
    [Fact]
    public void APlacedOrder_IsPending_WithExactServerSideTotals_AndOneHistoryEntry()
    {
        var order = Place((19.99m, 3), (0.01m, 99), (1_000_000_000m, 1));

        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal([59.97m, 0.99m, 1_000_000_000m], order.Lines.Select(line => line.LineTotal));
        Assert.Equal(1_000_000_060.96m, order.Subtotal);
        Assert.Equal(order.Subtotal, order.Total);
        Assert.Equal(3, order.LineCount);
        Assert.Equal([1, 2, 3], order.Lines.Select(line => line.LineNumber));
        Assert.Equal(1, order.Version);
        Assert.True(order.CartClaimActive);
        var change = Assert.Single(order.History);
        Assert.Equal((OrderStatus.Pending, 1, (string?)null), (change.Status, change.OrderVersion, change.Reason));
        Assert.Empty(order.DomainEvents);
    }

    [Fact]
    public void ThePersistedReservationRequest_IsDeterministic()
    {
        var order = Place();

        Assert.Equal($"order-{order.Id:D}", order.Reservation.IdempotencyKey);
        Assert.Equal(order.Reservation.IdempotencyKey, order.Reservation.Reference);
        Assert.Equal(900, order.Reservation.ExpiresInSeconds);
        Assert.Equal(ReservationState.Unknown, order.Reservation.Status);
        Assert.Equal(order.Id, OrderReservation.OrderIdOf(order.Reservation.Reference));
        Assert.Null(OrderReservation.OrderIdOf("order-42"));
        Assert.Null(OrderReservation.OrderIdOf(null));
    }

    [Fact]
    public void AnOrderWithoutLines_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => CustomerOrder.Place(Command([]), Now));
    }

    [Fact]
    public void MoreThanFiftyLines_AreRefused()
    {
        var lines = Enumerable.Range(0, CustomerOrder.MaxLines + 1).Select(_ => (Snapshot(), 1)).ToList();

        Assert.Throws<ArgumentException>(() => CustomerOrder.Place(Command(lines), Now));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(100)]
    public void AQuantityOutsideOneToNinetyNine_IsRefused(int quantity)
    {
        Assert.Throws<ArgumentException>(() => CustomerOrder.Place(Command([(Snapshot(), quantity)]), Now));
    }

    [Fact]
    public void TwoLinesOfOneVariant_AreRefused()
    {
        var variant = Guid.CreateVersion7();

        Assert.Throws<ArgumentException>(() => CustomerOrder.Place(Command([(Snapshot(variantId: variant), 1), (Snapshot(variantId: variant), 2)]), Now));
    }

    [Fact]
    public void ALinePricedInAnotherCurrency_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => CustomerOrder.Place(Command([(Snapshot(), 1), (Snapshot(currency: "USD"), 1)]), Now));
    }

    [Fact]
    public void AnUnsupportedOrderCurrency_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => CustomerOrder.Place(Command(currency: "JPY"), Now));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" customer")]
    [InlineData("customer\n")]
    public void AnInvalidOwner_IsRefused(string subject)
    {
        Assert.Throws<ArgumentException>(() => CustomerOrder.Place(Command() with { CustomerSubject = subject }, Now));
    }

    [Fact]
    public void AwaitingPayment_NeedsAnActiveRecordedReservation_AndPublishesTheFact()
    {
        var order = Place((19.99m, 3));
        Assert.Throws<InvalidOperationException>(() => order.MarkAwaitingPayment(Now));

        var answer = Answer(order);
        Assert.True(order.RecordReservation(answer, Now));
        order.MarkAwaitingPayment(Now);

        Assert.Equal((OrderStatus.AwaitingPayment, 2, answer.ExpiresAt), (order.Status, order.Version, order.PaymentDueAt));
        var fact = Assert.IsType<OrderAwaitingPayment>(Assert.Single(order.DomainEvents));
        Assert.Equal((order.Id, Merchant, 59.97m, "EUR", 1, answer.ExpiresAt, 2), (fact.OrderId, fact.MerchantTenantId, fact.Total, fact.Currency, fact.LineCount, fact.PaymentDueAt, fact.OrderVersion));
    }

    [Fact]
    public void AFailedCheckout_GivesItsCartClaimUp_AndPublishesNothing()
    {
        var order = Place();

        Assert.True(order.FailCheckout(CheckoutFailureReason.InsufficientStock, Now));

        Assert.Equal((OrderStatus.CheckoutFailed, CheckoutFailureReason.InsufficientStock, false, Now), (order.Status, order.FailureReason, order.CartClaimActive, order.ClosedAt));
        Assert.Equal("InsufficientStock", order.History[^1].Reason);
        Assert.Empty(order.DomainEvents);
        Assert.False(order.FailCheckout(CheckoutFailureReason.InventoryUnavailable, Now), "A terminal order never fails again.");
        Assert.Equal(CheckoutFailureReason.InsufficientStock, order.FailureReason);
    }

    [Fact]
    public void Cancellation_IsAllowedWhileAwaitingPaymentOnly_AndIsIdempotent()
    {
        var pending = Place();
        Assert.Equal(CancelOutcome.NotCancellable, pending.Cancel(Now));
        Assert.Equal(OrderStatus.Pending, pending.Status);

        var (order, _, _) = Awaiting();
        order.ClearDomainEvents();
        Assert.Equal(CancelOutcome.Cancelled, order.Cancel(Now));
        Assert.Equal((OrderStatus.Cancelled, OrderClosedReason.CustomerRequested), (order.Status, order.ClosedReason));
        Assert.IsType<OrderCancelled>(Assert.Single(order.DomainEvents));

        var version = order.Version;
        Assert.Equal(CancelOutcome.AlreadyCancelled, order.Cancel(Now));
        Assert.Equal(version, order.Version);
        Assert.Single(order.DomainEvents);
    }

    [Fact]
    public void TerminalOrders_NeverReopen()
    {
        var (cancelled, _, _) = Awaiting();
        cancelled.Cancel(Now);
        var (expired, _, _) = Awaiting();
        expired.Expire(OrderClosedReason.PaymentWindowElapsed, Now);
        var failed = Place();
        failed.FailCheckout(CheckoutFailureReason.InsufficientStock, Now);

        foreach (var order in new[] { cancelled, expired, failed })
        {
            var (status, version) = (order.Status, order.Version);
            Assert.False(order.Expire(OrderClosedReason.ReservationExpired, Now));
            Assert.False(order.FailCheckout(CheckoutFailureReason.InventoryUnavailable, Now));
            Assert.NotEqual(CancelOutcome.Cancelled, order.Cancel(Now));
            Assert.Throws<InvalidOperationException>(() => order.MarkAwaitingPayment(Now));
            Assert.Equal((status, version), (order.Status, order.Version));
        }
    }

    [Fact]
    public void AnExpiry_ClosesAnAwaitingOrder_WithItsReason()
    {
        var (order, _, _) = Awaiting();
        order.ClearDomainEvents();

        Assert.True(order.Expire(OrderClosedReason.ReservationExpired, Now));

        Assert.Equal((OrderStatus.Expired, OrderClosedReason.ReservationExpired, 3), (order.Status, order.ClosedReason, order.Version));
        var fact = Assert.IsType<OrderExpired>(Assert.Single(order.DomainEvents));
        Assert.Equal((OrderClosedReason.ReservationExpired, 3), (fact.Reason, fact.OrderVersion));
    }

    [Fact]
    public void TheReservation_IsRecordedOnce_ForExactlyTheRequestedLines()
    {
        var order = Place((19.99m, 3), (5m, 1));
        var answer = Answer(order);
        var otherLines = answer with { Lines = [.. answer.Lines.Take(1)] };
        var otherQuantity = answer with { Lines = [.. answer.Lines.Select(line => line with { Quantity = line.Quantity + 1 })] };

        Assert.False(order.RecordReservation(otherLines, Now));
        Assert.False(order.RecordReservation(otherQuantity, Now));
        Assert.True(order.RecordReservation(answer, Now));
        Assert.False(order.RecordReservation(Answer(order), Now), "Another reservation never replaces the recorded one.");
        Assert.Equal(answer.ReservationId, order.Reservation.ReservationId);
        Assert.Equal(2, order.Reservation.Lines.Count);
    }

    [Fact]
    public void AnEndedReservation_NeverBecomesActiveAgain()
    {
        var order = Place();
        var answer = Answer(order);
        order.RecordReservation(answer, Now);

        order.RecordReservationStatus(ReservationState.Expired, 2, Now);
        order.RecordReservationStatus(ReservationState.Active, 3, Now);
        Assert.True(order.RecordReservation(answer with { Status = ReservationState.Active }, Now));

        Assert.Equal((ReservationState.Expired, 2L), (order.Reservation.Status, order.Reservation.InventoryVersion));
    }

    [Fact]
    public void TheOrderNumber_HasTenDigits_FromThePositiveSequence()
    {
        Assert.Equal("EC-0000000042", OrderNumbers.Format(42));
        Assert.Equal("EC-9999999999", OrderNumbers.Format(9_999_999_999));
        Assert.Throws<ArgumentOutOfRangeException>(() => OrderNumbers.Format(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => OrderNumbers.Format(10_000_000_000));
    }
}
