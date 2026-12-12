using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using MimeKit;

namespace EnterpriseCommerce.Checkout.EndToEndTests;

/// <summary>
/// Notification end to end (ADR-040 to ADR-044): a real checkout, payment and fulfillment at the real Order, Payment and
/// Fulfillment hosts write real events to the real broker; the real Notification host consumes them, resolves the customer
/// through the real Order host (a real service token), and sends through its real SMTP adapter. <b>Stubs and fakes, labelled:</b>
/// Identity's notification address and Tenant &amp; Merchant's notification recipients are stubs at the HTTP level
/// (<see cref="NotificationStubs"/>), and the SMTP server is the scripted <see cref="FakeSmtpServer"/>, not a provider. Every
/// assertion reads the persisted rows and the messages the fake received, not only HTTP answers. The retry backoff is
/// 30 seconds by design (ADR-040 section 5): a scenario that waits for a retry brings the due time forward in SQL.
/// </summary>
public sealed class NotificationScenarioTests(CheckoutNotificationFixture fixture) : IClassFixture<CheckoutNotificationFixture>
{
    private const string Base = "/api/v1/fulfillment/tenants/";

    private sealed record Shop(Guid Tenant, string Owner, string Admin, string Staff);

    private sealed record Mail(string To, string Subject, string Text, string Html);

    [Fact]
    public async Task N01_AConfirmedCheckout_SendsOneCustomerEmail_AndOneMerchantEmailPerOwnerAndAdmin_NeverToStaff()
    {
        fixture.RequireAvailable();
        var shop = NewShop();
        var customer = NewSubject();

        var (_, _, orderId) = await fixture.ConfirmedOrderAsync(customer, shop.Tenant);
        var number = await OrderNumberAsync(customer, orderId);
        await SettledAsync(orderId, "order-confirmed", "merchant-order-received");

        var mails = await MailsAsync(number);
        Assert.Equal(3, mails.Count);
        var confirmation = Assert.Single(mails, mail => mail.To == NotificationStubs.EmailOf(customer));
        Assert.Equal($"Your order {number} is confirmed", confirmation.Subject);
        Assert.Contains(number, confirmation.Text, StringComparison.Ordinal);
        Assert.Contains("39.98 EUR", confirmation.Text, StringComparison.Ordinal);
        var merchantMails = mails.Where(mail => mail.To != NotificationStubs.EmailOf(customer)).ToList();
        Assert.Equal(
            new[] { shop.Admin, shop.Owner }.Select(NotificationStubs.EmailOf).Order(StringComparer.Ordinal).ToList(),
            merchantMails.Select(mail => mail.To).Order(StringComparer.Ordinal).ToList());
        Assert.All(merchantMails, mail =>
        {
            Assert.Equal($"New order {number}", mail.Subject);
            Assert.Contains(number, mail.Text, StringComparison.Ordinal);
            Assert.Contains("39.98 EUR", mail.Text, StringComparison.Ordinal);
        });
        Assert.DoesNotContain(mails, mail => mail.To == NotificationStubs.EmailOf(shop.Staff));

        // The rows: one customer row, the fan-out parent and one child per recipient, all concluded.
        var rows = await RowsAsync(orderId);
        Assert.Equal(
            new[]
            {
                $"merchant-order-received|Sent|-|{shop.Admin}",
                $"merchant-order-received|Sent|-|{shop.Owner}",
                "merchant-order-received|Suppressed|fanned-out|-",
                $"order-confirmed|Sent|-|{customer}",
            }.Order(StringComparer.Ordinal).ToList(),
            rows);
        Assert.Equal(3, await CheckoutFixture.ScalarAsync<int>(fixture.NotificationDatabase, "SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND Status = 'Sent' AND ProviderMessageId IS NOT NULL", ("@o", orderId)));
    }

    [Fact]
    public async Task N02_ADeclinedPayment_SendsOnePaymentDeclinedEmail_AndNoConfirmation()
    {
        fixture.RequireAvailable();
        var shop = NewShop();
        var customer = NewSubject();
        var (_, _, cartVersion, _) = fixture.OpenShop(customer, shop.Tenant);
        var orderId = await fixture.CheckoutAsync(customer, cartVersion);
        var number = await OrderNumberAsync(customer, orderId);

        using (await fixture.PayAsync(customer, orderId, "sim-decline"))
        {
        }

        await fixture.WaitForOrderAsync(customer, orderId, "CheckoutFailed");
        await SettledAsync(orderId, "payment-declined");

        var mail = Assert.Single(await MailsAsync(number));
        Assert.Equal((NotificationStubs.EmailOf(customer), $"Payment declined for order {number}"), (mail.To, mail.Subject));
        Assert.Contains(number, mail.Text, StringComparison.Ordinal);
        Assert.Equal([$"payment-declined|Sent|-|{customer}"], await RowsAsync(orderId));
    }

    [Fact]
    public async Task N03_AnExpiredOrder_SendsOneOrderExpiredEmail()
    {
        fixture.RequireAvailable();
        var shop = NewShop();
        var customer = NewSubject();
        var (_, _, cartVersion, _) = fixture.OpenShop(customer, shop.Tenant);
        var orderId = await fixture.CheckoutAsync(customer, cartVersion);
        var number = await OrderNumberAsync(customer, orderId);

        // The payment window ends while the provider's result is still pending (as in the checkout scenarios).
        using (await fixture.PayAsync(customer, orderId, "sim-delayed-approve"))
        {
        }

        await ExpireWindowAsync(orderId);
        await fixture.WaitForOrderAsync(customer, orderId, "Expired");
        await SettledAsync(orderId, "order-expired");

        var mail = Assert.Single(await MailsAsync(number));
        Assert.Equal((NotificationStubs.EmailOf(customer), $"Your order {number} has expired"), (mail.To, mail.Subject));
        Assert.Equal([$"order-expired|Sent|-|{customer}"], await RowsAsync(orderId));
    }

    [Fact]
    public async Task N04_DispatchAndDelivery_SendTheShipmentAndDeliveryEmails_WithAndWithoutATrackingReference()
    {
        fixture.RequireAvailable();
        foreach (var tracking in new string?[] { "EX123456789", null })
        {
            var shop = NewShop();
            var customer = NewSubject();
            var (_, _, orderId) = await fixture.ConfirmedOrderAsync(customer, shop.Tenant);
            var number = await OrderNumberAsync(customer, orderId);
            await SettledAsync(orderId, "order-confirmed");
            var id = await fixture.WaitForFulfillmentAsync(orderId);
            var root = $"{Base}{shop.Tenant}/fulfillments/{id}";

            await Step(shop.Owner, $"{root}/preparation", "\"1\"");
            await Step(shop.Owner, $"{root}/packing", "\"2\"");
            var shipment = tracking is null ? "{\"carrierName\":\"Example Post\"}" : $"{{\"carrierName\":\"Example Post\",\"trackingReference\":\"{tracking}\"}}";
            using (var put = await fixture.FulfillmentAsync(shop.Owner, null, HttpMethod.Put, $"{root}/shipment", shipment, "\"3\""))
            {
                Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            }

            await Step(shop.Owner, $"{root}/dispatch", "\"4\"");
            await SettledAsync(orderId, "shipment-dispatched");
            await Step(shop.Owner, $"{root}/delivery", "\"5\"");
            await SettledAsync(orderId, "order-delivered");

            var toCustomer = (await MailsAsync(number)).Where(mail => mail.To == NotificationStubs.EmailOf(customer)).ToList();
            Assert.Equal(
                new[] { $"Your order {number} is confirmed", $"Your order {number} has shipped", $"The merchant reports order {number} as delivered" }.Order(StringComparer.Ordinal).ToList(),
                toCustomer.Select(mail => mail.Subject).Order(StringComparer.Ordinal).ToList());
            var shipped = Assert.Single(toCustomer, mail => mail.Subject.EndsWith("has shipped", StringComparison.Ordinal));
            Assert.Contains("Carrier: Example Post", shipped.Text, StringComparison.Ordinal);
            if (tracking is null)
            {
                Assert.DoesNotContain("Tracking reference", shipped.Text, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains($"Tracking reference: {tracking}", shipped.Text, StringComparison.Ordinal);
            }

            var delivered = Assert.Single(toCustomer, mail => mail.Subject.StartsWith("The merchant reports", StringComparison.Ordinal));
            Assert.Contains(number, delivered.Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task N05_ADuplicateDeliveryAndAReplayOfTheWholeTopic_SendNothingTwice()
    {
        fixture.RequireAvailable();
        var shop = NewShop();
        var customer = NewSubject();
        var (_, _, orderId) = await fixture.ConfirmedOrderAsync(customer, shop.Tenant);
        var number = await OrderNumberAsync(customer, orderId);
        await SettledAsync(orderId, "order-confirmed", "merchant-order-received");
        Assert.Equal(3, (await MailsAsync(number)).Count);
        var rows = await RowsAsync(orderId);

        // A broker redelivery: the same messages again on the topic.
        var republished = await fixture.RepublishAsync(fixture.OrderEventsTopic, orderId);
        Assert.True(republished >= 2, "The order's events were republished.");
        await MarkerAsync(shop.Tenant);
        Assert.Equal(3, (await MailsAsync(number)).Count);
        Assert.Equal(rows, await RowsAsync(orderId));

        // The documented gap replay: the stopped consumers' offsets move back to the beginning, and the host starts again.
        await fixture.StopNotificationAsync();
        await fixture.ResetToEarliestAsync(fixture.NotificationOrderGroup, fixture.OrderEventsTopic);
        await fixture.ResetToEarliestAsync(fixture.NotificationPaymentGroup, fixture.PaymentEventsTopic);
        await fixture.ResetToEarliestAsync(fixture.NotificationFulfillmentGroup, fixture.FulfillmentEventsTopic);
        fixture.StartNotificationAgain();
        await MarkerAsync(shop.Tenant);
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        Assert.Equal(3, (await MailsAsync(number)).Count);
        Assert.Equal(rows, await RowsAsync(orderId));
        Assert.Equal(1, await CheckoutFixture.ScalarAsync<int>(fixture.NotificationDatabase, "SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND Kind = 'order-confirmed'", ("@o", orderId)));
    }

    [Fact]
    public async Task N06_AMerchantWhoOptedOutOfMerchantOrderActivity_GetsNoMerchantEmail_AndTheCustomerStillGetsOne()
    {
        fixture.RequireAvailable();
        var tenant = Guid.CreateVersion7();
        var owner = NewSubject();
        fixture.NotificationStubs.AddMember(tenant, owner, "MerchantOwner");
        var customer = NewSubject();

        // The preference is the owner's own, set through Notification's public API with a real merchant token.
        using (var current = await fixture.NotificationAsMerchantAsync(owner, HttpMethod.Get, "/api/v1/notifications/preferences"))
        {
            Assert.Equal(HttpStatusCode.OK, current.StatusCode);
            using var change = await fixture.NotificationAsMerchantAsync(owner, HttpMethod.Put, "/api/v1/notifications/preferences/MerchantOrderActivity", "{\"enabled\":false}", current.Headers.ETag!.Tag);
            Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        }

        var (_, _, orderId) = await fixture.ConfirmedOrderAsync(customer, tenant);
        var number = await OrderNumberAsync(customer, orderId);
        await SettledAsync(orderId, "order-confirmed", "merchant-order-received");

        var mail = Assert.Single(await MailsAsync(number));
        Assert.Equal((NotificationStubs.EmailOf(customer), $"Your order {number} is confirmed"), (mail.To, mail.Subject));
        Assert.Equal(
            new[]
            {
                $"merchant-order-received|Suppressed|preference-disabled|{owner}",
                "merchant-order-received|Suppressed|fanned-out|-",
                $"order-confirmed|Sent|-|{customer}",
            }.Order(StringComparer.Ordinal).ToList(),
            await RowsAsync(orderId));
    }

    [Fact]
    public async Task N07_AnUnverifiedCustomerAddress_IsSuppressed_AndNoCustomerEmailIsSent()
    {
        fixture.RequireAvailable();
        var shop = NewShop();
        var customer = NewSubject();
        fixture.NotificationStubs.SetVerdict(customer, "Unverified");

        var (_, _, orderId) = await fixture.ConfirmedOrderAsync(customer, shop.Tenant);
        var number = await OrderNumberAsync(customer, orderId);
        await SettledAsync(orderId, "order-confirmed", "merchant-order-received");

        var mails = await MailsAsync(number);
        Assert.DoesNotContain(mails, mail => mail.To == NotificationStubs.EmailOf(customer));
        Assert.Equal(2, mails.Count);
        Assert.Contains($"order-confirmed|Suppressed|recipient-ineligible|{customer}", await RowsAsync(orderId));
    }

    [Fact]
    public async Task N08_AnSmtpOutageOfFourHundredTwentyOne_DefersTheDelivery_AndRecoveryDeliversEachMessageOnce()
    {
        fixture.RequireAvailable();
        var shop = NewShop();
        var customer = NewSubject();
        fixture.Smtp.Script.Greeting = "421 4.3.2 Service not available";
        Guid orderId;
        string number;
        try
        {
            (_, _, orderId) = await fixture.ConfirmedOrderAsync(customer, shop.Tenant);
            number = await OrderNumberAsync(customer, orderId);

            // Retries are scheduled and nothing is lost: the customer's row and both merchant children wait.
            await CheckoutFixture.EventuallyAsync(
                async () => await CheckoutFixture.ScalarAsync<int>(fixture.NotificationDatabase, "SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND Status = 'RetryScheduled'", ("@o", orderId)) == 3,
                "the three deliveries are scheduled for a retry");
            Assert.Empty(await MailsAsync(number));
        }
        finally
        {
            fixture.Smtp.Script.Greeting = "220 fake.test ESMTP ready";
        }

        await BringRetriesForwardAsync(orderId);
        await SettledAsync(orderId, "order-confirmed", "merchant-order-received");

        var mails = await MailsAsync(number);
        Assert.Equal(3, mails.Count);
        Assert.Equal(3, mails.Select(mail => mail.To).Distinct().Count());
        Assert.Equal(3, await CheckoutFixture.ScalarAsync<int>(fixture.NotificationDatabase, "SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND Status = 'Sent'", ("@o", orderId)));
    }

    [Fact]
    public async Task N09_ARefusedConnection_ThenARestartedHostOnTheRightPort_DeliversOnceAfterTheRetry()
    {
        fixture.RequireAvailable();
        var shop = NewShop();
        var customer = NewSubject();

        // The provider's port is closed: the connection is refused.
        await fixture.RestartNotificationAsync(builder => builder.UseSetting("Notification:Email:Port", FreeClosedPort().ToString(CultureInfo.InvariantCulture)));
        var (_, _, orderId) = await fixture.ConfirmedOrderAsync(customer, shop.Tenant);
        var number = await OrderNumberAsync(customer, orderId);
        await CheckoutFixture.EventuallyAsync(
            async () => await CheckoutFixture.ScalarAsync<int>(fixture.NotificationDatabase, "SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND Status = 'RetryScheduled'", ("@o", orderId)) == 3,
            "the three deliveries are scheduled for a retry");
        Assert.Empty(await MailsAsync(number));

        // The provider is reachable again (the host is deployed with the right settings): the rows were durable.
        await fixture.RestartNotificationAsync();
        await BringRetriesForwardAsync(orderId);
        await SettledAsync(orderId, "order-confirmed", "merchant-order-received");

        Assert.Equal(3, (await MailsAsync(number)).Count);
        Assert.Equal(3, await CheckoutFixture.ScalarAsync<int>(fixture.NotificationDatabase, "SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND Status = 'Sent'", ("@o", orderId)));
    }

    [Fact]
    public async Task N10_AnAmbiguousTimeoutAfterDataTwice_NeedsAnOperator_WithAtMostTwoSends()
    {
        fixture.RequireAvailable();
        var tenant = Guid.CreateVersion7();
        var customer = NewSubject();
        fixture.Smtp.Script.AfterData = AfterData.Drop;
        Guid orderId;
        string number;
        try
        {
            (_, _, orderId) = await fixture.ConfirmedOrderAsync(customer, tenant);
            number = await OrderNumberAsync(customer, orderId);
            await CheckoutFixture.EventuallyAsync(
                async () => await CheckoutFixture.ScalarAsync<int>(fixture.NotificationDatabase, "SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND Status = 'RetryScheduled' AND LastErrorCode = 'ambiguous'", ("@o", orderId)) == 1,
                "the first ambiguous outcome is scheduled for one retry");

            await BringRetriesForwardAsync(orderId);
            await CheckoutFixture.EventuallyAsync(
                async () => await CheckoutFixture.ScalarAsync<int>(fixture.NotificationDatabase, "SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND Status = 'RequiresIntervention' AND LastErrorCode = 'ambiguous-twice'", ("@o", orderId)) == 1,
                "the second ambiguous outcome needs an operator");
        }
        finally
        {
            fixture.Smtp.Script.AfterData = AfterData.Reply;
        }

        // At most two sends reached the provider, both with the same Message-ID, and nothing is sent after the operator state.
        var mails = await MailsAsync(number);
        Assert.Equal(2, mails.Count);
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal(2, (await MailsAsync(number)).Count);
        Assert.Equal(2, await CheckoutFixture.ScalarAsync<int>(fixture.NotificationDatabase, "SELECT COUNT(*) FROM DeliveryAttempts a JOIN Notifications n ON n.Id = a.NotificationId WHERE n.OrderId = @o AND a.Outcome = 'Ambiguous'", ("@o", orderId)));
    }

    [Fact]
    public async Task N11_ARestartedNotificationHost_LosesNothingAndRepeatsNothing()
    {
        fixture.RequireAvailable();
        var shop = NewShop();

        // Phase 1: the host is down while the order is confirmed: the events wait on the broker.
        await fixture.StopNotificationAsync();
        var firstCustomer = NewSubject();
        var (_, _, firstOrder) = await fixture.ConfirmedOrderAsync(firstCustomer, shop.Tenant);
        var firstNumber = await OrderNumberAsync(firstCustomer, firstOrder);
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Empty(await MailsAsync(firstNumber));
        fixture.StartNotificationAgain();
        await SettledAsync(firstOrder, "order-confirmed", "merchant-order-received");
        Assert.Equal(3, (await MailsAsync(firstNumber)).Count);

        // Phase 2: the host restarts while deliveries wait for a retry; the retry runs once after the restart.
        var secondCustomer = NewSubject();
        Guid secondOrder;
        string secondNumber;
        fixture.Smtp.Script.Greeting = "421 4.3.2 Service not available";
        try
        {
            (_, _, secondOrder) = await fixture.ConfirmedOrderAsync(secondCustomer, shop.Tenant);
            secondNumber = await OrderNumberAsync(secondCustomer, secondOrder);
            await CheckoutFixture.EventuallyAsync(
                async () => await CheckoutFixture.ScalarAsync<int>(fixture.NotificationDatabase, "SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND Status = 'RetryScheduled'", ("@o", secondOrder)) == 3,
                "the deliveries wait for a retry");
            await fixture.RestartNotificationAsync();
        }
        finally
        {
            fixture.Smtp.Script.Greeting = "220 fake.test ESMTP ready";
        }

        await BringRetriesForwardAsync(secondOrder);
        await SettledAsync(secondOrder, "order-confirmed", "merchant-order-received");
        Assert.Equal(3, (await MailsAsync(secondNumber)).Count);

        // Nothing of the first order was repeated by the restarts.
        Assert.Equal(3, (await MailsAsync(firstNumber)).Count);
        Assert.Equal(1, await CheckoutFixture.ScalarAsync<int>(fixture.NotificationDatabase, "SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND Kind = 'order-confirmed'", ("@o", firstOrder)));
    }

    [Fact]
    public async Task N12_TwoTenantsOrders_NotifyOnlyTheirOwnCustomerAndMerchant()
    {
        fixture.RequireAvailable();
        var first = NewShop();
        var second = NewShop();
        var firstCustomer = NewSubject();
        var secondCustomer = NewSubject();

        var (_, _, firstOrder) = await fixture.ConfirmedOrderAsync(firstCustomer, first.Tenant);
        var (_, _, secondOrder) = await fixture.ConfirmedOrderAsync(secondCustomer, second.Tenant);
        var firstNumber = await OrderNumberAsync(firstCustomer, firstOrder);
        var secondNumber = await OrderNumberAsync(secondCustomer, secondOrder);
        await SettledAsync(firstOrder, "order-confirmed", "merchant-order-received");
        await SettledAsync(secondOrder, "order-confirmed", "merchant-order-received");

        Assert.NotEqual(firstNumber, secondNumber);
        var firstMails = await MailsAsync(firstNumber);
        var secondMails = await MailsAsync(secondNumber);
        Assert.Equal(
            new[] { first.Admin, first.Owner, firstCustomer }.Select(NotificationStubs.EmailOf).Order(StringComparer.Ordinal).ToList(),
            firstMails.Select(mail => mail.To).Order(StringComparer.Ordinal).ToList());
        Assert.Equal(
            new[] { second.Admin, second.Owner, secondCustomer }.Select(NotificationStubs.EmailOf).Order(StringComparer.Ordinal).ToList(),
            secondMails.Select(mail => mail.To).Order(StringComparer.Ordinal).ToList());

        // Every row of each order names only that tenant's customer and members.
        Assert.Equal(0, await CheckoutFixture.ScalarAsync<int>(fixture.NotificationDatabase, "SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND TenantId <> @t", ("@o", firstOrder), ("@t", first.Tenant)));
        Assert.Equal(0, await CheckoutFixture.ScalarAsync<int>(fixture.NotificationDatabase, "SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND TenantId <> @t", ("@o", secondOrder), ("@t", second.Tenant)));
    }

    [Fact]
    public async Task N13_AnInactiveTenant_SendsNoMerchantEmail_ButTheCustomerStillGetsOne()
    {
        fixture.RequireAvailable();
        var shop = NewShop();
        fixture.NotificationStubs.SetTenantInactive(shop.Tenant, true);
        var customer = NewSubject();

        var (_, _, orderId) = await fixture.ConfirmedOrderAsync(customer, shop.Tenant);
        var number = await OrderNumberAsync(customer, orderId);
        await SettledAsync(orderId, "order-confirmed", "merchant-order-received");

        var mail = Assert.Single(await MailsAsync(number));
        Assert.Equal(NotificationStubs.EmailOf(customer), mail.To);
        Assert.Equal(["merchant-order-received|Suppressed|tenant-inactive|-", $"order-confirmed|Sent|-|{customer}"], (await RowsAsync(orderId)).Order(StringComparer.Ordinal).ToList());
    }

    // ---- helpers ----

    private static string NewSubject() => Guid.NewGuid().ToString("D");


    /// <summary>A tenant with an Owner, an Admin and a Staff member at the stubbed Tenant &amp; Merchant (and the Owner at the membership stub Fulfillment calls).</summary>
    private Shop NewShop()
    {
        var shop = new Shop(Guid.CreateVersion7(), NewSubject(), NewSubject(), NewSubject());
        fixture.NotificationStubs.AddMember(shop.Tenant, shop.Owner, "MerchantOwner");
        fixture.NotificationStubs.AddMember(shop.Tenant, shop.Admin, "MerchantAdmin");
        fixture.NotificationStubs.AddMember(shop.Tenant, shop.Staff, "MerchantStaff");
        fixture.SetMember(shop.Tenant, shop.Owner, "MerchantOwner");
        return shop;
    }

    private async Task<string> OrderNumberAsync(string customer, Guid orderId) => (await fixture.OrderAsync(customer, orderId)).GetProperty("orderNumber").GetString()!;

    /// <summary>The messages the fake SMTP server received that are about the order (every subject names the order number).</summary>
    private Task<List<Mail>> MailsAsync(string orderNumber)
    {
        var mails = new List<Mail>();
        foreach (var raw in fixture.Smtp.Messages.ToArray())
        {
            using var stream = new MemoryStream(raw);
            var mime = MimeMessage.Load(stream);
            var subject = mime.Subject ?? string.Empty;
            if (subject.Contains(orderNumber, StringComparison.Ordinal))
            {
                mails.Add(new Mail(((MailboxAddress)mime.To.Single()).Address, subject, mime.TextBody ?? string.Empty, mime.HtmlBody ?? string.Empty));
            }
        }

        return Task.FromResult(mails);
    }

    /// <summary>The order's notifications as <c>kind|status|code|recipient</c>, sorted.</summary>
    private async Task<List<string>> RowsAsync(Guid orderId)
    {
        var joined = await CheckoutFixture.ScalarAsync<string?>(
            fixture.NotificationDatabase,
            "SELECT STRING_AGG(CONCAT(Kind, '|', Status, '|', COALESCE(LastErrorCode, '-'), '|', COALESCE(RecipientSubject COLLATE DATABASE_DEFAULT, '-')), ';') WITHIN GROUP (ORDER BY Kind, RecipientSubject, Status) FROM Notifications WHERE OrderId = @o",
            ("@o", orderId));
        return joined is null ? [] : [.. joined.Split(';').Order(StringComparer.Ordinal)];
    }

    /// <summary>Waits until the order has a notification of each kind and none is still open (pending, processing or waiting for a retry).</summary>
    private Task SettledAsync(Guid orderId, params string[] kinds) =>
        CheckoutFixture.EventuallyAsync(
            async () =>
            {
                foreach (var kind in kinds)
                {
                    if (await CheckoutFixture.ScalarAsync<int>(fixture.NotificationDatabase, "SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND Kind = @k", ("@o", orderId), ("@k", kind)) == 0)
                    {
                        return false;
                    }
                }

                return await CheckoutFixture.ScalarAsync<int>(fixture.NotificationDatabase, "SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND Status IN ('Pending', 'Processing', 'RetryScheduled')", ("@o", orderId)) == 0;
            },
            $"the notifications of order {orderId} ({string.Join(", ", kinds)}) are concluded");

    private Task BringRetriesForwardAsync(Guid orderId) =>
        CheckoutFixture.ExecuteAsync(
            fixture.NotificationDatabase,
            "UPDATE Notifications SET NextAttemptAt = DATEADD(MINUTE, -1, SYSDATETIMEOFFSET()) WHERE OrderId = @o AND Status = 'RetryScheduled'",
            ("@o", orderId));

    private Task ExpireWindowAsync(Guid orderId) =>
        CheckoutFixture.ExecuteAsync(
            fixture.OrderDatabase,
            "UPDATE Orders SET PaymentDueAt = DATEADD(MINUTE, -5, SYSUTCDATETIME()) WHERE Id = @order; "
            + "UPDATE CheckoutSagas SET NextAttemptAt = DATEADD(SECOND, -1, SYSUTCDATETIME()), DueAt = DATEADD(SECOND, -1, SYSUTCDATETIME()) WHERE OrderId = @order AND State = 'AwaitingPaymentResult';",
            ("@order", orderId));

    private async Task Step(string owner, string path, string etag)
    {
        using var response = await fixture.FulfillmentAsync(owner, null, HttpMethod.Post, path, null, etag);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>
    /// Publishes a closure of an unknown order on the tenant's key (one partition, so after everything published before it) and
    /// waits until Notification's order consumer has processed it: it has caught up past all earlier messages of that key.
    /// </summary>
    private async Task MarkerAsync(Guid tenant)
    {
        var eventId = Guid.CreateVersion7();
        var marker = new JsonObject
        {
            ["eventId"] = eventId.ToString("D"),
            ["eventType"] = "OrderExpired",
            ["eventVersion"] = 1,
            ["publishedVersions"] = new JsonArray(1),
            ["producer"] = "order",
            ["aggregateId"] = Guid.CreateVersion7().ToString("D"),
            ["tenantId"] = tenant.ToString("D"),
            ["occurredAtUtc"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            ["correlationId"] = "corr-e2e-marker",
            ["causationId"] = "corr-e2e-marker",
            ["payload"] = new JsonObject { ["orderNumber"] = "EC-0000000042", ["status"] = "Expired", ["reason"] = "PaymentWindowElapsed", ["orderVersion"] = 3 },
        };
        await fixture.PublishAsync(fixture.OrderEventsTopic, tenant.ToString("D"), marker.ToJsonString());
        await CheckoutFixture.EventuallyAsync(
            async () => await CheckoutFixture.ScalarAsync<int>(fixture.NotificationDatabase, "SELECT COUNT(*) FROM ProcessedEvents WHERE EventId = @e", ("@e", eventId)) >= 1,
            $"Notification's consumer processed marker {eventId}");
    }

    /// <summary>A loopback port nobody listens on.</summary>
    private static int FreeClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
