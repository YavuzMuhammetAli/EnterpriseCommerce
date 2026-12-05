using System.Reflection;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using FulfillmentAggregate = EnterpriseCommerce.Fulfillment.Domain.Fulfillments.Fulfillment;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Domain;

/// <summary>The snapshot's limits mirror Order's (ADR-037 section 2), and a fulfillment's lines are an immutable copy.</summary>
public sealed class OrderSnapshotTests
{
    private static OrderSnapshot? Create(
        IReadOnlyList<SnapshotLine>? lines = null,
        string? orderNumber = "EC-0000000042",
        string? customer = TestData.Customer,
        string? currency = "EUR",
        Guid? orderId = null,
        Guid? tenantId = null) =>
        OrderSnapshot.TryCreate(orderId ?? TestData.OrderId, tenantId ?? TestData.TenantId, orderNumber, customer, currency, TestData.T0, lines ?? [TestData.Line()], out _);

    private static string ProblemOf(IReadOnlyList<SnapshotLine>? lines = null, string? orderNumber = "EC-0000000042", string? customer = TestData.Customer, string? currency = "EUR")
    {
        var snapshot = OrderSnapshot.TryCreate(TestData.OrderId, TestData.TenantId, orderNumber, customer, currency, TestData.T0, lines ?? [TestData.Line()], out var problem);
        Assert.Null(snapshot);
        return problem!;
    }

    private static SnapshotLine With(
        int number = 1,
        string? sku = "SKU-1",
        string? name = "Name",
        int quantity = 1,
        IReadOnlyList<LineOption>? options = null,
        Guid? productId = null) =>
        new(number, productId ?? Guid.NewGuid(), Guid.NewGuid(), sku!, name!, options ?? [], quantity);

    [Fact]
    public void ALineAtEveryLimit_IsValid()
    {
        var options = Enumerable.Range(0, LineLimits.MaxOptions)
            .Select(i => new LineOption(new string('k', LineLimits.MaxOptionKeyLength), new string('v', LineLimits.MaxOptionValueLength)))
            .ToList();
        var line = With(sku: new string('s', LineLimits.MaxSkuLength), name: new string('n', LineLimits.MaxNameLength), quantity: LineLimits.MaxQuantity, options: options);

        Assert.NotNull(Create([line]));
    }

    [Fact]
    public void FiftyLines_AreValid_AndFiftyOneAreNot()
    {
        var fifty = Enumerable.Range(1, LineLimits.MaxLines).Select(n => TestData.Line(n)).ToList();

        Assert.NotNull(Create(fifty));
        Assert.Equal("too_many_lines", ProblemOf([.. fifty, TestData.Line(51)]));
    }

    [Fact]
    public void NoLines_AreRefused()
    {
        Assert.Equal("no_lines", ProblemOf([]));
        Assert.Null(OrderSnapshot.TryCreate(TestData.OrderId, TestData.TenantId, "EC-0000000042", TestData.Customer, "EUR", TestData.T0, null, out var problem));
        Assert.Equal("no_lines", problem);
    }

    public static TheoryData<string, SnapshotLine> BrokenLines() => new()
    {
        { "quantity 0", With(quantity: 0) },
        { "quantity 100", With(quantity: LineLimits.MaxQuantity + 1) },
        { "negative quantity", With(quantity: -1) },
        { "line number 0", With(number: 0) },
        { "empty sku", With(sku: "") },
        { "whitespace sku", With(sku: "  ") },
        { "sku 65", With(sku: new string('s', LineLimits.MaxSkuLength + 1)) },
        { "empty name", With(name: "") },
        { "name 201", With(name: new string('n', LineLimits.MaxNameLength + 1)) },
        { "11 options", With(options: [.. Enumerable.Range(0, LineLimits.MaxOptions + 1).Select(i => new LineOption("k", "v"))]) },
        { "option key 41", With(options: [new LineOption(new string('k', LineLimits.MaxOptionKeyLength + 1), "v")]) },
        { "option value 101", With(options: [new LineOption("k", new string('v', LineLimits.MaxOptionValueLength + 1))]) },
        { "empty option key", With(options: [new LineOption("", "v")]) },
        { "empty product", With(productId: Guid.Empty) },
    };

    [Theory]
    [MemberData(nameof(BrokenLines))]
    public void ALineOverALimit_IsRefused(string reason, SnapshotLine line)
    {
        Assert.True(ProblemOf([line]) == "invalid_line", reason);
    }

    [Fact]
    public void RepeatedLineNumbers_AreRefused() =>
        Assert.Equal("duplicate_line_number", ProblemOf([With(number: 1), With(number: 1)]));

    [Theory]
    [InlineData("EC-000000004")]
    [InlineData("EC-00000000421")]
    [InlineData("XX-0000000042")]
    [InlineData("EC-00000000A2")]
    [InlineData("")]
    [InlineData(null)]
    public void AnOrderNumberOtherThanECAndTenDigits_IsRefused(string? number) =>
        Assert.Equal("invalid_order_number", ProblemOf(orderNumber: number));

    [Theory]
    [InlineData("")]
    [InlineData(" lead")]
    [InlineData("trail ")]
    [InlineData("with\u0007control")]
    [InlineData(null)]
    public void ABadCustomerSubject_IsRefused(string? subject) =>
        Assert.Equal("invalid_customer_subject", ProblemOf(customer: subject));

    [Fact]
    public void ASubjectOver200Characters_IsRefused_AndOneAt200IsNot()
    {
        Assert.NotNull(Create(customer: new string('a', OrderSnapshot.MaxCustomerSubjectLength)));
        Assert.Equal("invalid_customer_subject", ProblemOf(customer: new string('a', OrderSnapshot.MaxCustomerSubjectLength + 1)));
    }

    [Theory]
    [InlineData("JPY")]
    [InlineData("eur")]
    [InlineData("")]
    [InlineData(null)]
    public void AnUnsupportedCurrency_IsRefused(string? currency) =>
        Assert.Equal("unsupported_currency", ProblemOf(currency: currency));

    [Fact]
    public void EmptyIdentities_AreRefused()
    {
        Assert.Null(Create(orderId: Guid.Empty));
        Assert.Null(Create(tenantId: Guid.Empty));
    }

    [Fact]
    public void TheSnapshotLines_AreOrderedByLineNumber()
    {
        var snapshot = Create([TestData.Line(3), TestData.Line(1), TestData.Line(2)])!;

        Assert.Equal([1, 2, 3], snapshot.Lines.Select(line => line.LineNumber));
    }

    [Fact]
    public void AFulfillmentsLines_AreACopy_LaterChangesToTheSourceDoNotReachThem()
    {
        var options = new List<LineOption> { new("size", "M") };
        var source = new List<SnapshotLine> { With(options: options, sku: "ORIGINAL") };
        var fulfillment = FulfillmentFactory(Create(source)!);

        source.Clear();
        options.Clear();

        var line = Assert.Single(fulfillment.Lines);
        Assert.Equal("ORIGINAL", line.Sku);
        Assert.Single(line.Options);
    }

    [Fact]
    public void ALineHasNoPublicSetterAndNoPublicMutatingMethod()
    {
        var type = typeof(FulfillmentLine);

        Assert.All(type.GetProperties(), property => Assert.True(property.SetMethod is null || !property.SetMethod.IsPublic, property.Name));
        Assert.All(
            type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly),
            method => Assert.StartsWith("get_", method.Name, StringComparison.Ordinal));
    }

    [Fact]
    public void NoPriceOrAmountIsStoredAnywhereInTheAggregate()
    {
        var names = new[] { typeof(FulfillmentLine), typeof(OrderSnapshot), typeof(SnapshotLine) }
            .Concat([typeof(Shipment), typeof(FulfillmentTransition)])
            .SelectMany(type => type.GetProperties().Select(property => property.Name))
            .Concat(typeof(FulfillmentAggregate).GetProperties().Select(property => property.Name));

        Assert.DoesNotContain(names, name => name.Contains("Price", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Amount", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Total", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Address", StringComparison.OrdinalIgnoreCase));
    }

    private static FulfillmentAggregate FulfillmentFactory(OrderSnapshot snapshot) =>
        FulfillmentAggregate.Create(Guid.NewGuid(), snapshot, "c", TestData.T0);
}
