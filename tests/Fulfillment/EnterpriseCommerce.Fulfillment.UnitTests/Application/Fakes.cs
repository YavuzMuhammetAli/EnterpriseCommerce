using EnterpriseCommerce.Fulfillment.Application.Authorization;
using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Application.Fulfillments;
using EnterpriseCommerce.Fulfillment.Application.Intakes;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using EnterpriseCommerce.Fulfillment.Domain.Intakes;
using Microsoft.Extensions.Logging.Abstractions;
using FulfillmentAggregate = EnterpriseCommerce.Fulfillment.Domain.Fulfillments.Fulfillment;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Application;

/// <summary>An in-memory store shared by the fake gate and the fake queries: no EF, no database.</summary>
internal sealed class FakeStore
{
    public List<FulfillmentAggregate> Fulfillments { get; } = [];

    public List<OrderIntake> Intakes { get; } = [];

    public FulfillmentAggregate Add(FulfillmentAggregate fulfillment)
    {
        Fulfillments.Add(fulfillment);
        return fulfillment;
    }
}

/// <summary>
/// A write gate over a <see cref="FakeStore"/>. It records the order of the session's calls and whether the work was
/// committed. A rolled-back decision must not have changed anything: the tests assert versions, not undo.
/// </summary>
internal sealed class FakeWriteGate(FakeStore store) : IFulfillmentWriteGate
{
    public int Executions { get; private set; }

    public int Commits { get; private set; }

    public List<string> Calls { get; } = [];

    public MessageMetadata? Metadata { get; private set; }

    public DateTimeOffset Now { get; set; } = TestData.T0.AddHours(3);

    public Exception? ThrowOnExecute { get; set; }

    public List<FulfillmentAggregate> Added { get; } = [];

    public List<OrderIntake> AddedIntakes { get; } = [];

    public async Task<TResult> ExecuteAsync<TResult>(
        string operation,
        Func<IFulfillmentWriteSession, CancellationToken, Task<WriteDecision<TResult>>> work,
        CancellationToken cancellationToken)
    {
        Executions++;
        Calls.Add($"gate:{operation}");
        if (ThrowOnExecute is not null)
        {
            throw ThrowOnExecute;
        }

        var decision = await work(new Session(this, store), cancellationToken);
        if (decision.ShouldCommit)
        {
            Commits++;
        }

        return decision.Result;
    }

    private sealed class Session(FakeWriteGate gate, FakeStore store) : IFulfillmentWriteSession
    {
        public DateTimeOffset Now => gate.Now;

        public void UseMessageMetadata(MessageMetadata metadata) => gate.Metadata = metadata;

        public Task<FulfillmentAggregate?> LockFulfillmentAsync(Guid tenantId, Guid fulfillmentId, CancellationToken cancellationToken)
        {
            gate.Calls.Add("lock-fulfillment");
            return Task.FromResult(store.Fulfillments.SingleOrDefault(f => f.Id == fulfillmentId && f.TenantId == tenantId));
        }

        public Task<FulfillmentAggregate?> LockFulfillmentByOrderAsync(Guid orderId, CancellationToken cancellationToken)
        {
            gate.Calls.Add("lock-fulfillment-by-order");
            return Task.FromResult(store.Fulfillments.SingleOrDefault(f => f.OrderId == orderId));
        }

        public Task<OrderIntake?> LockIntakeAsync(Guid orderId, CancellationToken cancellationToken)
        {
            gate.Calls.Add("lock-intake");
            return Task.FromResult(store.Intakes.SingleOrDefault(i => i.OrderId == orderId));
        }

        public void Add(FulfillmentAggregate fulfillment)
        {
            store.Fulfillments.Add(fulfillment);
            gate.Added.Add(fulfillment);
        }

        public void Add(OrderIntake intake)
        {
            store.Intakes.Add(intake);
            gate.AddedIntakes.Add(intake);
        }
    }
}

internal sealed class FakeMembershipVerifier : IMembershipVerifier
{
    public MembershipVerdict Verdict { get; set; } = new(true, "MerchantOwner");

    public bool Unavailable { get; set; }

    public List<(Guid TenantId, string Subject, string? Correlation)> Requests { get; } = [];

    public Task<MembershipVerdict> VerifyAsync(Guid tenantId, string subjectId, string? correlationId, CancellationToken cancellationToken)
    {
        Requests.Add((tenantId, subjectId, correlationId));
        return Unavailable ? throw new MembershipUnavailableException("down") : Task.FromResult(Verdict);
    }
}

internal sealed class FakeSnapshotClient : IOrderSnapshotClient
{
    public SnapshotAnswer Answer { get; set; } = new(SnapshotAnswerKind.Unavailable);

    public Func<Task>? BeforeAnswer { get; set; }

    public List<(Guid OrderId, string? Correlation)> Requests { get; } = [];

    public async Task<SnapshotAnswer> GetAsync(Guid orderId, string? correlationId, CancellationToken cancellationToken)
    {
        Requests.Add((orderId, correlationId));
        if (BeforeAnswer is not null)
        {
            await BeforeAnswer();
        }

        return Answer;
    }
}

internal sealed class FakeQueries(FakeStore store) : IFulfillmentQueries
{
    public Task<Page<FulfillmentSummary>> ListAsync(Guid tenantId, FulfillmentStatus? status, Guid? orderId, PageRequest page, CancellationToken cancellationToken)
    {
        var all = store.Fulfillments
            .Where(f => f.TenantId == tenantId && (status is null || f.Status == status) && (orderId is null || f.OrderId == orderId))
            .OrderBy(f => f.CreatedAt).ThenBy(f => f.Id)
            .ToList();
        var items = all.Skip(page.Skip).Take(page.PageSize)
            .Select(f => new FulfillmentSummary(
                f.Id, f.OrderId, f.OrderNumber, f.Version, f.Status.ToString(), f.Lines.Count, f.Shipment?.CarrierName, f.Shipment?.TrackingReference,
                f.InterventionRequired, f.CreatedAt, f.UpdatedAt))
            .ToList();
        return Task.FromResult(new Page<FulfillmentSummary>(items, page.Page, page.PageSize, all.Count));
    }

    public Task<FulfillmentAggregate?> FindAsync(Guid tenantId, Guid fulfillmentId, CancellationToken cancellationToken) =>
        Task.FromResult(store.Fulfillments.SingleOrDefault(f => f.Id == fulfillmentId && f.TenantId == tenantId));

    public Task<Page<FulfillmentTransition>?> HistoryAsync(Guid tenantId, Guid fulfillmentId, PageRequest page, CancellationToken cancellationToken)
    {
        var fulfillment = store.Fulfillments.SingleOrDefault(f => f.Id == fulfillmentId && f.TenantId == tenantId);
        Page<FulfillmentTransition>? result = fulfillment is null
            ? null
            : new Page<FulfillmentTransition>([.. fulfillment.Transitions.Skip(page.Skip).Take(page.PageSize)], page.Page, page.PageSize, fulfillment.Transitions.Count);
        return Task.FromResult(result);
    }

    public Task<FulfillmentAggregate?> FindByOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        Task.FromResult(store.Fulfillments.SingleOrDefault(f => f.OrderId == orderId));
}

/// <summary>Wires the application services over the fakes.</summary>
internal sealed class Harness
{
    public Harness()
    {
        Gate = new FakeWriteGate(Store);
        Authorizer = new FulfillmentAccessAuthorizer(Verifier, NullLogger<FulfillmentAccessAuthorizer>.Instance);
        Commands = new FulfillmentCommands(Gate, Authorizer);
        Queries = new FulfillmentQueryService(new FakeQueries(Store), Authorizer);
    }

    public FakeStore Store { get; } = new();

    public FakeWriteGate Gate { get; }

    public FakeMembershipVerifier Verifier { get; } = new();

    public FulfillmentAccessAuthorizer Authorizer { get; }

    public FulfillmentCommands Commands { get; }

    public FulfillmentQueryService Queries { get; }

    public MerchantCaller Caller { get; } = new(TestData.MerchantSubject, "corr-request");

    public FulfillmentAggregate Seed(FulfillmentStatus status, bool withShipment = false) => Store.Add(TestData.At(status, withShipment));
}
