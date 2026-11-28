using EnterpriseCommerce.Order.Domain.Checkout;

namespace EnterpriseCommerce.Order.UnitTests.Domain;

/// <summary>The bounded exponential backoff with jitter and the validation of the saga's timing rules.</summary>
public sealed class CheckoutPolicyTests
{
    [Fact]
    public void TheBackoff_DoublesFromTheInitialDelay_AndIsCapped()
    {
        var policy = new CheckoutPolicy();

        Assert.Equal(TimeSpan.FromSeconds(1), policy.Backoff(1, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(8), policy.Backoff(4, 0.5));
        Assert.Equal(policy.MaxBackoff, policy.Backoff(20, 0.5));
        Assert.Equal(policy.MaxBackoff, policy.Backoff(int.MaxValue, 0.5));
    }

    [Fact]
    public void TheJitter_StaysWithinTwentyPercent()
    {
        var policy = new CheckoutPolicy();

        Assert.Equal(TimeSpan.FromSeconds(8 * 0.8), policy.Backoff(4, 0));
        Assert.Equal(TimeSpan.FromSeconds(8 * 1.2), policy.Backoff(4, 1));
        Assert.Equal(policy.Backoff(4, 1), policy.Backoff(4, 7));
        Assert.Equal(policy.Backoff(4, 0), policy.Backoff(4, -3));
    }

    [Fact]
    public void TheDefaults_AreValid()
    {
        Assert.Empty(new CheckoutPolicy().Validate());
    }

    [Fact]
    public void OutOfRangeValues_AreRefused()
    {
        var policy = new CheckoutPolicy
        {
            ReservationTimeout = TimeSpan.FromSeconds(1),
            ExpiryGrace = TimeSpan.FromMinutes(10),
            InitialBackoff = TimeSpan.FromMilliseconds(1),
            MaxBackoff = TimeSpan.FromHours(2),
            MaxAttempts = 0,
            CartCompletionMaxAttempts = 0,
        };

        Assert.Equal(6, policy.Validate().Count());
    }
}
