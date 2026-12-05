using EnterpriseCommerce.Fulfillment.Application.Authorization;
using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Application.Fulfillments;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using EnterpriseCommerce.Fulfillment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using FulfillmentAggregate = EnterpriseCommerce.Fulfillment.Domain.Fulfillments.Fulfillment;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;

/// <summary>Valid domain objects for the persistence tests.</summary>
internal static class Seed
{
    public static readonly Guid TenantA = Guid.Parse("0193b6a0-11aa-7bbb-8ccc-0d0e0f101112");
    public static readonly Guid TenantB = Guid.Parse("0193b6a0-22aa-7bbb-8ccc-0d0e0f101112");
    public const string Customer = "customer-subject-1";
    public const string Merchant = "merchant-user-1";
    public static readonly DateTimeOffset T0 = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);

    public static OrderSnapshot Snapshot(Guid? orderId = null, Guid? tenantId = null, string customer = Customer) =>
        OrderSnapshot.TryCreate(
            orderId ?? Guid.NewGuid(),
            tenantId ?? TenantA,
            "EC-0000000042",
            customer,
            "EUR",
            T0,
            [
                new SnapshotLine(1, Guid.NewGuid(), Guid.NewGuid(), "SKU-1", "Blue shirt é中", [new LineOption("size", "M"), new LineOption("color", "Blue")], 3),
                new SnapshotLine(2, Guid.NewGuid(), Guid.NewGuid(), "SKU-2", "Socks", [], 1),
            ],
            out _)!;

    private static long _tick;

    /// <summary>A new fulfillment; each one is created a millisecond after the previous, so "oldest first" is observable.</summary>
    public static FulfillmentAggregate Fulfillment(Guid? orderId = null, Guid? tenantId = null, string customer = Customer) =>
        FulfillmentAggregate.Create(Guid.NewGuid(), Snapshot(orderId, tenantId, customer), "corr-seed", T0.AddMilliseconds(Interlocked.Increment(ref _tick)));

    public static ShipmentDraft Draft() => ShipmentDraft.TryCreate("Example Post", "EX123456789", "Fragile", out _)!;
}

internal sealed class FakeVerifier : IMembershipVerifier
{
    public MembershipVerdict Verdict { get; set; } = new(true, "MerchantOwner");

    public Task<MembershipVerdict> VerifyAsync(Guid tenantId, string subjectId, string? correlationId, CancellationToken cancellationToken) =>
        Task.FromResult(Verdict);
}

/// <summary>
/// The Fulfillment persistence wired the way the host does, over a real SQL Server database: the context, the write gate
/// and the queries. Disposing it models a process stop; a new instance over the same database models a restart.
/// </summary>
internal sealed class PersistenceHarness : IAsyncDisposable
{
    private readonly ServiceProvider _provider;

    public PersistenceHarness(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<FulfillmentDbContext>(options => options.UseSqlServer(connectionString));
        services.AddSingleton<IFulfillmentWriteGate, FulfillmentWriteGate>();
        services.AddScoped<IFulfillmentQueries, FulfillmentQueries>();
        _provider = services.BuildServiceProvider();
        Gate = _provider.GetRequiredService<IFulfillmentWriteGate>();
        Verifier = new FakeVerifier();
        var authorizer = new FulfillmentAccessAuthorizer(Verifier, NullLogger<FulfillmentAccessAuthorizer>.Instance);
        Commands = new FulfillmentCommands(Gate, authorizer);
        Authorizer = authorizer;
    }

    public IFulfillmentWriteGate Gate { get; }

    public FakeVerifier Verifier { get; }

    public FulfillmentAccessAuthorizer Authorizer { get; }

    public FulfillmentCommands Commands { get; }

    public MerchantCaller Caller { get; } = new(Seed.Merchant, "corr-request");

    public IServiceScope Scope() => _provider.CreateScope();

    /// <summary>Runs a read-side action with the queries of a fresh scope, and the query service over them.</summary>
    public async Task<T> QueryAsync<T>(Func<IFulfillmentQueries, FulfillmentQueryService, Task<T>> action)
    {
        using var scope = _provider.CreateScope();
        var queries = scope.ServiceProvider.GetRequiredService<IFulfillmentQueries>();
        return await action(queries, new FulfillmentQueryService(queries, Authorizer));
    }

    /// <summary>Saves a new fulfillment, driven to a status through the public transitions, in one write.</summary>
    public async Task<FulfillmentAggregate> SaveAsync(FulfillmentAggregate fulfillment) =>
        await Gate.ExecuteAsync(
            "test.seed",
            (session, _) =>
            {
                session.UseMessageMetadata(new MessageMetadata("corr-seed", "corr-seed"));
                session.Add(fulfillment);
                return Task.FromResult(WriteDecision.Commit(fulfillment));
            },
            TestContext.Current.CancellationToken);

    public async Task<FulfillmentAggregate> SeedAtAsync(FulfillmentStatus status, Guid? orderId = null, Guid? tenantId = null)
    {
        var fulfillment = Seed.Fulfillment(orderId, tenantId);
        var actor = Actor.Merchant(Seed.Merchant);
        var now = Seed.T0;
        if (status >= FulfillmentStatus.Preparing)
        {
            fulfillment.StartPreparation(actor, "corr-seed", now.AddMinutes(1));
        }

        if (status >= FulfillmentStatus.Packed)
        {
            fulfillment.MarkPacked(actor, "corr-seed", now.AddMinutes(2));
            fulfillment.RegisterShipment(Seed.Draft(), actor, "corr-seed", now.AddMinutes(3));
        }

        if (status >= FulfillmentStatus.Shipped)
        {
            fulfillment.Dispatch(actor, "corr-seed", now.AddMinutes(4));
        }

        if (status == FulfillmentStatus.Delivered)
        {
            fulfillment.ConfirmDelivery(actor, "corr-seed", now.AddMinutes(5));
        }

        return await SaveAsync(fulfillment);
    }

    public ValueTask DisposeAsync() => _provider.DisposeAsync();
}
