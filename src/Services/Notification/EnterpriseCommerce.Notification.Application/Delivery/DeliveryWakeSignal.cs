namespace EnterpriseCommerce.Notification.Application.Delivery;

/// <summary>
/// Tells this instance's delivery worker that a notification was just staged, so it need not wait for its next poll. It
/// improves latency only: the database is the queue, and a lost signal costs at most one poll interval. It never crosses a
/// process.
/// </summary>
public interface IDeliveryWakeSignal
{
    void Wake();
}
