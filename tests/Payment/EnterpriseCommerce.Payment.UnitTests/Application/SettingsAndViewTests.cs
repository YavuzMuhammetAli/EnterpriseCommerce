using EnterpriseCommerce.Payment.Application.Payments;
using EnterpriseCommerce.Payment.Domain.Payments;
using EnterpriseCommerce.Payment.Infrastructure.Processing;
using EnterpriseCommerce.Payment.Infrastructure.Providers;
using EnterpriseCommerce.Payment.UnitTests.Domain;
using static EnterpriseCommerce.Payment.UnitTests.Domain.PaymentFixtures;

namespace EnterpriseCommerce.Payment.UnitTests.Application;

/// <summary>The validated settings, the explicit provider selection, the fingerprint and the public view.</summary>
public sealed class SettingsAndViewTests
{
    [Fact]
    public void TheDefaults_AreTheAdrs_AndValid()
    {
        var settings = new PaymentSettings();

        Assert.Empty(settings.Validate());
        Assert.Equal((TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5), TimeSpan.FromHours(24), TimeSpan.FromMinutes(1), 5),
            (settings.InitialBackoff, settings.MaxBackoff, settings.ReconciliationTimeout, settings.SubmissionSettleTime, settings.RefundMaxAttempts));
        Assert.Empty(new PaymentWorkerOptions().Validate());
    }

    [Fact]
    public void OutOfRangeSettings_AreRefused()
    {
        var settings = new PaymentSettings
        {
            InitialBackoff = TimeSpan.Zero,
            ReconciliationTimeout = TimeSpan.FromSeconds(1),
            RefundMaxAttempts = 0,
            MaxPaymentWindow = TimeSpan.FromDays(2),
        };

        Assert.Equal(4, settings.Validate().Count());
        Assert.NotEmpty(new PaymentWorkerOptions { BatchSize = 0, LeaseDuration = TimeSpan.FromHours(1) }.Validate());
    }

    [Fact]
    public void TheBackoff_IsExponential_Capped_AndJittered()
    {
        var policy = new PaymentPolicy();

        Assert.Equal(TimeSpan.FromSeconds(1), policy.Backoff(1, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(8), policy.Backoff(4, 0.5));
        Assert.Equal(TimeSpan.FromMinutes(5), policy.Backoff(50, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(0.8), policy.Backoff(1, 0));
        Assert.Equal(TimeSpan.FromSeconds(1.2), policy.Backoff(1, 1));
    }

    [Fact]
    public void TheProviderKind_IsRequired_AndExplicit()
    {
        Assert.Single(new PaymentProviderOptions().Validate(isProduction: false));
        Assert.Single(new PaymentProviderOptions { Kind = "RealGateway" }.Validate(isProduction: false));
        Assert.Single(new PaymentProviderOptions { Kind = "simulated" }.Validate(isProduction: false));
        Assert.Empty(new PaymentProviderOptions { Kind = PaymentProviderOptions.SimulatedKind }.Validate(isProduction: false));
    }

    [Fact]
    public void TheSimulator_IsRefusedInProduction()
    {
        var problems = new PaymentProviderOptions { Kind = PaymentProviderOptions.SimulatedKind }.Validate(isProduction: true).ToList();

        Assert.Contains(problems, problem => problem.Contains("refused in Production", StringComparison.Ordinal));
    }

    [Fact]
    public void TheFingerprint_CoversEveryMember_InAFixedFormat()
    {
        var command = new CreatePaymentCommand("svc-order", "order-1", "corr", Guid.CreateVersion7(), Merchant, "EC-0000000042", Customer, 59.97m, "EUR", Now.AddMinutes(13), "sim-approve");

        var fingerprint = CreatePaymentHandler.Fingerprint(command);

        Assert.Equal(32, fingerprint.Length);
        Assert.Equal(fingerprint, CreatePaymentHandler.Fingerprint(command with { CorrelationId = "another", IdempotencyKey = "another" }));
        Assert.Equal(fingerprint, CreatePaymentHandler.Fingerprint(command with { Amount = 59.970m, PayBy = command.PayBy!.Value.ToOffset(TimeSpan.FromHours(3)) }));
        foreach (var changed in new[]
        {
            command with { Amount = 59.98m },
            command with { Currency = "USD" },
            command with { PaymentMethod = "sim-decline" },
            command with { PayBy = command.PayBy!.Value.AddSeconds(1) },
            command with { CustomerSubject = "customer-2" },
            command with { OrderId = Guid.CreateVersion7() },
            command with { TenantId = Guid.CreateVersion7() },
            command with { OrderNumber = "EC-0000000043" },
        })
        {
            Assert.NotEqual(fingerprint, CreatePaymentHandler.Fingerprint(changed));
        }
    }

    [Theory]
    [InlineData(PaymentStatus.Initiated, null, "Processing")]
    [InlineData(PaymentStatus.Processing, null, "Processing")]
    [InlineData(PaymentStatus.Unresolved, null, "Processing")]
    [InlineData(PaymentStatus.Succeeded, null, "Succeeded")]
    [InlineData(PaymentStatus.Failed, null, "Failed")]
    [InlineData(PaymentStatus.RefundPending, null, "RefundPending")]
    [InlineData(PaymentStatus.Refunded, null, "Refunded")]
    [InlineData(PaymentStatus.RequiresIntervention, PaymentStatus.Unresolved, "Processing")]
    [InlineData(PaymentStatus.RequiresIntervention, PaymentStatus.RefundPending, "RefundPending")]
    public void ThePublicStatus_FoldsTheInternalOnes(PaymentStatus status, PaymentStatus? resume, string expected) =>
        Assert.Equal(expected, PaymentView.PublicStatusOf(status, resume));

    [Fact]
    public void TheView_ShowsPublicChangesOnly_AndTheRefund()
    {
        var payment = PaymentFixtures.Sent(new ProviderAnswer.Unknown());
        payment.ApplyChargeAnswer(payment.Charge, Charged, wasQuery: true, Now.AddSeconds(2), Policy, 0.5);
        payment.RecordOrderClosed(Now.AddSeconds(3), Policy);

        var view = PaymentView.From(payment);

        Assert.Equal(("RefundPending", PaymentStatus.RefundPending), (view.PublicStatus, view.Status));
        Assert.Equal(["Processing", "Succeeded", "RefundPending"], view.History.Select(change => change.Status));
        Assert.Equal(("Pending", Now.AddSeconds(3)), (view.Refund!.Status, view.Refund.RequestedAt));
        Assert.All(view.History, change => Assert.Null(change.Reason));
    }

    [Fact]
    public void TheView_ShowsAFailureReason_ButNeverAnInterventionReason()
    {
        var failed = PaymentView.From(PaymentFixtures.Sent(new ProviderAnswer.Refused("card-declined")));
        Assert.Equal(("Failed", "Declined"), (failed.PublicStatus, failed.History[^1].Reason));

        var stopped = PaymentFixtures.Sent(new ProviderAnswer.Pending("sim_ch_1"));
        stopped.ApplyChargeAnswer(stopped.Charge, new ProviderAnswer.NotFound(), wasQuery: true, Now.AddSeconds(2), Policy, 0.5);
        var view = PaymentView.From(stopped);
        Assert.Equal("Processing", view.PublicStatus);
        Assert.Equal(["Processing"], view.History.Select(change => change.Status));
    }
}
