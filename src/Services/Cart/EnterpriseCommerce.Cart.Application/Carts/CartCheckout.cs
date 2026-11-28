using EnterpriseCommerce.Cart.Application.Common;

namespace EnterpriseCommerce.Cart.Application.Carts;

/// <summary>The answer to a checkout snapshot request (ADR-032 section 2).</summary>
public enum CheckoutSnapshotStatus
{
    /// <summary>The cart is at the expected version: <see cref="CheckoutSnapshotResult.Cart"/> is it.</summary>
    Snapshot,

    /// <summary>The cart is at another version (<c>409 cart-version-mismatch</c>).</summary>
    VersionMismatch,

    /// <summary>No cart, an expired cart, or a cart without lines (<c>422 cart-empty</c>).</summary>
    Empty,
}

public sealed record CheckoutSnapshotResult(CheckoutSnapshotStatus Status, CartView? Cart = null, int CurrentVersion = 0);

/// <summary>The outcome of a checkout completion (ADR-032 section 3). Every outcome is a <c>200</c>.</summary>
public enum CheckoutCompletionOutcome
{
    /// <summary>The cart was at the checked-out version, and it is now empty.</summary>
    Cleared,

    /// <summary>The cart is at another version, or it is another cart: nothing changed.</summary>
    CartChanged,

    /// <summary>The customer has no cart, or it expired.</summary>
    NoCart,
}

/// <summary>
/// Cart's side of the checkout hand-off to Order (ADR-032): a version-checked snapshot and a version-conditional
/// completion, for the allow-listed service client that names the customer. No lock and no checkout state exist.
/// </summary>
/// <remarks>
/// The snapshot is read from SQL Server, never from the cache: the version a checkout accepts is the committed one
/// (ADR-030 lets the cache lag a commit until its repair). The completion runs the same write as the customer's own
/// clear, with its version check, cache write-through and concurrency retries.
/// </remarks>
public sealed class CartCheckout(ICartQueries queries, CartCommands commands, CartLifecycleSettings lifecycle, TimeProvider time)
{
    public async Task<CheckoutSnapshotResult> SnapshotAsync(string customerSubject, int cartVersion, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(customerSubject);
        var stored = await queries.FindAsync(customerSubject, cancellationToken);
        if (stored is null || lifecycle.IsExpired(stored.UpdatedAt, time.GetUtcNow()) || stored.Items.Count == 0)
        {
            CartMetrics.RecordCommand("checkout_snapshot", "empty");
            return new CheckoutSnapshotResult(CheckoutSnapshotStatus.Empty);
        }

        if (stored.Version != cartVersion)
        {
            CartMetrics.RecordCommand("checkout_snapshot", "refused");
            return new CheckoutSnapshotResult(CheckoutSnapshotStatus.VersionMismatch, CurrentVersion: stored.Version);
        }

        CartMetrics.RecordCommand("checkout_snapshot", "applied");
        return new CheckoutSnapshotResult(CheckoutSnapshotStatus.Snapshot, stored, stored.Version);
    }

    public async Task<CheckoutCompletionOutcome> CompleteAsync(string customerSubject, Guid cartId, int cartVersion, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(customerSubject);
        var stored = await queries.FindAsync(customerSubject, cancellationToken);
        if (stored is null || lifecycle.IsExpired(stored.UpdatedAt, time.GetUtcNow()))
        {
            return CheckoutCompletionOutcome.NoCart;
        }

        var result = await commands.ClearForCheckoutAsync(customerSubject, cartId, cartVersion, cancellationToken);
        return result.Status == CartStatus.Ok ? CheckoutCompletionOutcome.Cleared : CheckoutCompletionOutcome.CartChanged;
    }
}
