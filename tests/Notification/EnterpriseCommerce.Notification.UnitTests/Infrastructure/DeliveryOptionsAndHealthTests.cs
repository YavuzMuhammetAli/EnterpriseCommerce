using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Infrastructure.Processing;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Notification.UnitTests.Infrastructure;

internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public sealed class NotificationDeliveryOptionsTests
{
    private static List<string> Errors(NotificationDeliveryOptions options, params OutboundTimeoutDeclaration[] declarations) =>
        [.. options.Validate(declarations)];

    [Fact]
    public void TheDefaults_AreValid()
    {
        var options = new NotificationDeliveryOptions();

        Assert.Empty(Errors(options));
        Assert.Equal((true, TimeSpan.FromSeconds(1), 20, TimeSpan.FromSeconds(60), 4), (options.Enabled, options.PollInterval, options.BatchSize, options.LeaseDuration, options.MaxParallelism));
    }

    public static TheoryData<string, string> Invalid() => new()
    {
        { "PollInterval", "00:00:00.099" },
        { "PollInterval", "00:02:00" },
        { "BatchSize", "0" },
        { "BatchSize", "201" },
        { "LeaseDuration", "00:00:09" },
        { "LeaseDuration", "00:11:00" },
        { "MaxParallelism", "0" },
        { "MaxParallelism", "33" },
        { "StaleAfter", "00:00:30" },
        { "StaleAfter", "8.00:00:00" },
        { "BacklogInterval", "00:00:00.500" },
        { "BacklogInterval", "00:11:00" },
        { "ContentSweepInterval", "00:00:05" },
        { "ContentSweepInterval", "02:00:00" },
    };

    private static void Set(NotificationDeliveryOptions options, string setting, string value)
    {
        switch (setting)
        {
            case "PollInterval": options.PollInterval = TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            case "BatchSize": options.BatchSize = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            case "LeaseDuration": options.LeaseDuration = TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            case "MaxParallelism": options.MaxParallelism = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            case "StaleAfter": options.StaleAfter = TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            case "BacklogInterval": options.BacklogInterval = TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            case "ContentSweepInterval": options.ContentSweepInterval = TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            default: throw new ArgumentOutOfRangeException(nameof(setting));
        }
    }

    [Theory]
    [MemberData(nameof(Invalid))]
    public void AnOutOfBoundsValue_IsNamed(string setting, string value)
    {
        var options = new NotificationDeliveryOptions();
        Set(options, setting, value);

        var error = Assert.Single(Errors(options));
        Assert.Contains($"Notification:Delivery:{setting}", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TheBounds_Include_TheirLimits()
    {
        var options = new NotificationDeliveryOptions
        {
            PollInterval = TimeSpan.FromMilliseconds(100),
            BatchSize = 200,
            LeaseDuration = TimeSpan.FromMinutes(10),
            MaxParallelism = 32,
            StaleAfter = TimeSpan.FromMinutes(1),
            BacklogInterval = TimeSpan.FromSeconds(1),
            ContentSweepInterval = TimeSpan.FromHours(1),
        };

        Assert.Empty(Errors(options));
    }

    [Fact]
    public void TheLease_MustAtLeastDoubleEveryDeclaredOutboundTimeout()
    {
        var options = new NotificationDeliveryOptions { LeaseDuration = TimeSpan.FromSeconds(60) };

        Assert.Empty(Errors(options, new OutboundTimeoutDeclaration("smtp", TimeSpan.FromSeconds(30)), new OutboundTimeoutDeclaration("order", TimeSpan.FromSeconds(5))));

        var error = Assert.Single(Errors(options, new OutboundTimeoutDeclaration("smtp", TimeSpan.FromSeconds(31)), new OutboundTimeoutDeclaration("order", TimeSpan.FromSeconds(5))));
        Assert.Contains("smtp", error, StringComparison.Ordinal);
        Assert.Contains("LeaseDuration", error, StringComparison.Ordinal);

        Assert.Equal(2, Errors(options, new OutboundTimeoutDeclaration("smtp", TimeSpan.FromMinutes(1)), new OutboundTimeoutDeclaration("identity", TimeSpan.FromMinutes(1))).Count);
    }
}

public sealed class DeliveryHealthCheckTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    private static async Task<HealthStatus> CheckAsync(DeliveryWorkerState state, NotificationDeliveryOptions options, ManualTime time) =>
        (await new DeliveryHealthCheck(state, Options.Create(options), time).CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken)).Status;

    private static (DeliveryWorkerState State, ManualTime Time) Cycled()
    {
        var time = new ManualTime(Start);
        var state = new DeliveryWorkerState(time);
        state.CycleCompleted();
        return (state, time);
    }

    [Fact]
    public async Task ACyclingWorker_WithAnEmptyBacklog_IsHealthy()
    {
        var (state, time) = Cycled();

        Assert.Equal(HealthStatus.Healthy, await CheckAsync(state, new NotificationDeliveryOptions(), time));
    }

    [Fact]
    public async Task ADisabledWorker_IsDegraded()
    {
        var (state, time) = Cycled();

        Assert.Equal(HealthStatus.Degraded, await CheckAsync(state, new NotificationDeliveryOptions { Enabled = false }, time));
    }

    [Fact]
    public async Task AWorkerThatNeverCycled_IsDegraded()
    {
        var time = new ManualTime(Start);

        Assert.Equal(HealthStatus.Degraded, await CheckAsync(new DeliveryWorkerState(time), new NotificationDeliveryOptions(), time));
    }

    [Fact]
    public async Task AFailingWorker_IsDegraded_UntilACycleCompletes()
    {
        var (state, time) = Cycled();
        state.CycleFailed();
        Assert.Equal(HealthStatus.Degraded, await CheckAsync(state, new NotificationDeliveryOptions(), time));

        state.CycleCompleted();
        Assert.Equal(HealthStatus.Healthy, await CheckAsync(state, new NotificationDeliveryOptions(), time));
    }

    [Fact]
    public async Task ASilentWorker_IsDegraded_AfterThePollPlusTheLease()
    {
        var (state, time) = Cycled();
        var options = new NotificationDeliveryOptions();

        time.Advance(options.PollInterval + options.LeaseDuration);
        Assert.Equal(HealthStatus.Healthy, await CheckAsync(state, options, time));

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HealthStatus.Degraded, await CheckAsync(state, options, time));
    }

    [Fact]
    public async Task AStaleBacklog_IsDegraded_OnlyPastTheThreshold()
    {
        var (state, time) = Cycled();
        var options = new NotificationDeliveryOptions { StaleAfter = TimeSpan.FromMinutes(5) };

        state.Observed(new NotificationBacklog(10, 299, 0));
        Assert.Equal(HealthStatus.Healthy, await CheckAsync(state, options, time));

        state.Observed(new NotificationBacklog(10, 301, 0));
        Assert.Equal(HealthStatus.Degraded, await CheckAsync(state, options, time));
    }

    [Fact]
    public async Task ANotificationThatNeedsAnOperator_IsDegraded()
    {
        var (state, time) = Cycled();
        state.Observed(new NotificationBacklog(0, 0, 1));

        Assert.Equal(HealthStatus.Degraded, await CheckAsync(state, new NotificationDeliveryOptions(), time));
    }

    [Fact]
    public async Task TheCheck_NeverReportsUnhealthy()
    {
        var time = new ManualTime(Start);
        var state = new DeliveryWorkerState(time);
        state.CycleFailed();
        state.Observed(new NotificationBacklog(1000, 1_000_000, 50));

        Assert.NotEqual(HealthStatus.Unhealthy, await CheckAsync(state, new NotificationDeliveryOptions { Enabled = false }, time));
        Assert.Equal("delivery", DeliveryHealthCheck.Tag);
    }
}

public sealed class DeliveryWakeSignalTests
{
    [Fact]
    public async Task AWake_ReleasesAWaiter_AndManyWakesCollapseIntoOne()
    {
        var signal = new DeliveryWakeSignal();
        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(30), TestContext.Current.CancellationToken));

        signal.Wake();
        signal.Wake();
        signal.Wake();

        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(30), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AWaiter_ObeysCancellation()
    {
        using var source = new CancellationTokenSource();
        var signal = new DeliveryWakeSignal();
        var wait = signal.WaitAsync(TimeSpan.FromMinutes(1), source.Token);

        await source.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }
}
