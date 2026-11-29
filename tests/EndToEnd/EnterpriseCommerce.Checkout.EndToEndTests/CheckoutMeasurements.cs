using System.Diagnostics;
using System.Globalization;
using System.Net;

namespace EnterpriseCommerce.Checkout.EndToEndTests;

/// <summary>
/// The payment completion latency, end to end (PHASE_8_PAYMENT.md, measurements): opt-in with <c>EC_TEST_MEASURE=true</c>.
/// From the customer's payment request to the order's <c>Confirmed</c>: the inline create at Payment, the inline charge,
/// Payment's outbox relay, Kafka, Order's consumer, Order's saga worker and the Inventory commit (a stub). The relays and
/// workers poll every 100 to 200 ms here, which bounds the figure from below; deployments set their own intervals.
/// </summary>
public sealed class CheckoutMeasurements(CheckoutFixture fixture) : IClassFixture<CheckoutFixture>
{
    [Fact]
    public async Task PaymentCompletion_FromTheRequestToConfirmed()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("EC_TEST_MEASURE"), "true", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Skip("A local measurement: set EC_TEST_MEASURE=true to run it.");
        }

        fixture.RequireAvailable();
        const int Orders = 30;
        var latencies = new List<double>();
        var confirmed = 0;
        for (var i = 0; i < Orders; i++)
        {
            var (_, customer, cartVersion, _) = fixture.OpenShop();
            var orderId = await fixture.CheckoutAsync(customer, cartVersion);
            var began = Stopwatch.GetTimestamp();
            using (var pay = await fixture.PayAsync(customer, orderId, "sim-approve"))
            {
                Assert.Equal(HttpStatusCode.Accepted, pay.StatusCode);
            }

            await fixture.WaitForOrderAsync(customer, orderId, "Confirmed");
            latencies.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
            confirmed++;
        }

        latencies.Sort();
        string Percentile(double p) => latencies[Math.Clamp((int)Math.Ceiling(p * latencies.Count) - 1, 0, latencies.Count - 1)].ToString("0.0", CultureInfo.InvariantCulture);
        var line = string.Create(
            CultureInfo.InvariantCulture,
            $"| payment request to Confirmed, end to end (sequential) | 1 | {Orders} | {latencies.Sum() / 1000:0.00} s | - | {Percentile(0.5)} | {Percentile(0.95)} | {Percentile(0.99)} | confirmed {confirmed} |");
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        if (Environment.GetEnvironmentVariable("EC_TEST_MEASURE_OUTPUT") is { Length: > 0 } path)
        {
            await File.AppendAllTextAsync(path, line + Environment.NewLine, TestContext.Current.CancellationToken);
        }
    }
}
