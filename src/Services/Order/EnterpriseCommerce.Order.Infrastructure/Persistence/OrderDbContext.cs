using System.Text.Json;
using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Domain.Checkout;
using EnterpriseCommerce.Order.Domain.Common;
using EnterpriseCommerce.Order.Domain.Orders;
using EnterpriseCommerce.Order.Infrastructure.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Order.Infrastructure.Persistence;

/// <summary>
/// The Order database (database per service, ADR-003 and ADR-011). It holds no foreign key or reference to any other
/// service's database: carts, products, variants, reservations, tenants and subjects are opaque external identifiers.
/// </summary>
/// <remarks>
/// <para>
/// The invariants of ADR-031 are database constraints as well as domain rules: the allowed statuses and reasons and
/// their consistency, positive whole quantities, exact line totals (<c>LineTotal = UnitPrice * Quantity</c>), the
/// supported currencies, the unique order number, the idempotency scope (customer, key), and one active claim per
/// (customer, cart, cart version). Order lines and the status history are append-only (triggers).
/// </para>
/// <para>
/// Saving adds, before the base save, the outbox rows of every tracked aggregate's domain events and the saga attempts
/// recorded since loading, so a transition, its history, its attempt record and its integration events commit together
/// or not at all (ADR-023 section 5, ADR-031 section 7).
/// </para>
/// </remarks>
internal sealed class OrderDbContext(
    DbContextOptions<OrderDbContext> options,
    IOptions<OutboxOptions>? outboxOptions = null) : DbContext(options)
{
    public const string OrderNumberSequence = "OrderNumbers";
    public const string OrderNumberIndex = "UX_Orders_OrderNumber";
    public const string IdempotencyIndex = "UX_Orders_CustomerSubject_IdempotencyKey";
    public const string CartClaimIndex = "UX_Orders_ActiveCartClaim";
    public const string HistoryIndex = "IX_Orders_CustomerSubject_CreatedAt";
    public const string StatusIndex = "IX_Orders_Status_UpdatedAt";
    public const string LineVariantIndex = "UX_OrderLines_OrderId_VariantId";
    public const string LineNumberIndex = "UX_OrderLines_OrderId_LineNumber";
    public const string ReservationIdIndex = "IX_OrderReservations_ReservationId";
    public const string PaymentIdIndex = "UX_OrderPayments_PaymentId";
    public const string SagaDueIndex = "IX_CheckoutSagas_DueAt";
    public const string SagaStateIndex = "IX_CheckoutSagas_State";
    public const string AttemptOrderIndex = "IX_CheckoutSagaAttempts_OrderId";

    /// <summary>Refuses updates and deletes of order lines (error 50201): line snapshots are immutable (ADR-013 rule 5).</summary>
    public const string LinesImmutableTrigger = "TR_OrderLines_Immutable";

    /// <summary>Refuses updates and deletes of the status history (error 50202).</summary>
    public const string HistoryAppendOnlyTrigger = "TR_OrderStatusChanges_AppendOnly";

    public const string SagaRowVersion = "RowVersion";

    private static readonly JsonSerializerOptions OptionsJson = new(JsonSerializerDefaults.Web);

    private readonly string _outboxTopic = outboxOptions?.Value.Topic is { Length: > 0 } topic ? topic : OrderOutbox.DefaultTopic;
    private MessageMetadata? _messageMetadata;

    public DbSet<CustomerOrder> Orders => Set<CustomerOrder>();

    public DbSet<CheckoutSaga> CheckoutSagas => Set<CheckoutSaga>();

    public DbSet<CheckoutSagaAttempt> CheckoutSagaAttempts => Set<CheckoutSagaAttempt>();

    /// <summary>The transactional outbox (ADR-023 section 5). Written only by the save, read only by the relay.</summary>
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    /// <summary>
    /// The correlation and causation IDs of the integration events this context's next saves write. A save with domain
    /// events and no metadata fails closed.
    /// </summary>
    public void UseMessageMetadata(MessageMetadata? metadata) => _messageMetadata = metadata;

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StageOutboxAndAttempts();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        StageOutboxAndAttempts();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// Adds the outbox rows of the tracked aggregates and the new saga attempts, then forgets them. If the save then
    /// fails, nothing was written; a retry in the same context writes them once, because they are already staged.
    /// </summary>
    private void StageOutboxAndAttempts()
    {
        foreach (var saga in ChangeTracker.Entries<CheckoutSaga>().Select(entry => entry.Entity).ToList())
        {
            CheckoutSagaAttempts.AddRange(saga.NewAttempts);
            saga.ClearNewAttempts();
        }

        var aggregates = ChangeTracker.Entries<IHasDomainEvents>()
            .Select(entry => entry.Entity)
            .Where(aggregate => aggregate.DomainEvents.Count > 0)
            .ToList();
        if (aggregates.Count == 0)
        {
            return;
        }

        var metadata = _messageMetadata
            ?? throw new InvalidOperationException("Integration events need message metadata (correlation and causation IDs); nothing was saved.");
        foreach (var aggregate in aggregates)
        {
            foreach (var domainEvent in aggregate.DomainEvents)
            {
                OutboxMessages.AddRange(OrderIntegrationEvents.ToOutboxMessages(domainEvent, metadata, _outboxTopic));
            }

            aggregate.ClearDomainEvents();
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasSequence<long>(OrderNumberSequence).StartsAt(1).IncrementsBy(1);
        MapOrders(modelBuilder);
        MapLines(modelBuilder);
        MapHistory(modelBuilder);
        MapReservations(modelBuilder);
        MapPaymentRequests(modelBuilder);
        MapSagas(modelBuilder);
        modelBuilder.MapOutboxMessages();
        modelBuilder.MapProcessedEvents();
    }

    private static string InList<TEnum>()
        where TEnum : struct, Enum => string.Join(", ", Enum.GetNames<TEnum>().Select(name => $"'{name}'"));

    private static void MapOrders(ModelBuilder modelBuilder)
    {
        var order = modelBuilder.Entity<CustomerOrder>();
        order.ToTable("Orders", table =>
        {
            table.HasCheckConstraint("CK_Orders_Status", $"[Status] IN ({InList<OrderStatus>()})");
            table.HasCheckConstraint("CK_Orders_FailureReason", $"[FailureReason] IS NULL OR [FailureReason] IN ({InList<CheckoutFailureReason>()})");
            table.HasCheckConstraint("CK_Orders_ClosedReason", $"[ClosedReason] IS NULL OR [ClosedReason] IN ({InList<OrderClosedReason>()})");
            table.HasCheckConstraint("CK_Orders_FailedHasReason", "[Status] <> 'CheckoutFailed' OR ([FailureReason] IS NOT NULL AND [CartClaimActive] = 0 AND [ClosedAt] IS NOT NULL)");
            table.HasCheckConstraint("CK_Orders_ReasonMatchesStatus", "([FailureReason] IS NULL OR [Status] = 'CheckoutFailed') AND ([ClosedReason] IS NULL OR [Status] IN ('Cancelled', 'Expired'))");
            table.HasCheckConstraint("CK_Orders_Currency", $"[Currency] IN ({string.Join(", ", OrderMoney.SupportedCurrencies.Order().Select(code => $"'{code}'"))})");
            table.HasCheckConstraint("CK_Orders_Totals", $"[Subtotal] > 0 AND [Subtotal] <= {OrderMoney.MaxTotal} AND [Total] = [Subtotal]");
            table.HasCheckConstraint("CK_Orders_LineCount", $"[LineCount] BETWEEN 1 AND {CustomerOrder.MaxLines}");
            table.HasCheckConstraint("CK_Orders_CartVersion", "[CartVersion] >= 1");
            table.HasCheckConstraint("CK_Orders_Version", "[Version] >= 1");
            table.HasCheckConstraint("CK_Orders_OrderNumber", $"[OrderNumber] LIKE '{OrderNumbers.Prefix}{string.Concat(Enumerable.Repeat("[0-9]", OrderNumbers.Digits))}'");
            table.HasCheckConstraint("CK_Orders_CustomerSubject", "LEN([CustomerSubject]) > 0");
            table.HasCheckConstraint("CK_Orders_Fingerprint", "DATALENGTH([RequestFingerprint]) = 32");
        });

        order.HasKey(o => o.Id);
        order.Property(o => o.Id).ValueGeneratedNever();
        order.Property(o => o.OrderNumber).HasMaxLength(OrderNumbers.Length).IsUnicode(false).IsRequired();
        order.Property(o => o.CustomerSubject).HasMaxLength(CustomerSubject.MaxLength).IsRequired();
        order.Property(o => o.Status).HasConversion<string>().HasMaxLength(32).IsUnicode(false);
        order.Property(o => o.FailureReason).HasConversion<string>().HasMaxLength(32).IsUnicode(false);
        order.Property(o => o.ClosedReason).HasConversion<string>().HasMaxLength(32).IsUnicode(false);
        order.Property(o => o.Currency).HasColumnType("char(3)").IsRequired();
        order.Property(o => o.Subtotal).HasPrecision(19, 2);
        order.Property(o => o.Total).HasPrecision(19, 2);
        order.Property(o => o.IdempotencyKey).HasMaxLength(100).IsUnicode(false).IsRequired();
        order.Property(o => o.RequestFingerprint).HasMaxLength(32).IsFixedLength().IsRequired();
        order.Property(o => o.CorrelationId).HasMaxLength(CustomerOrder.MaxCorrelationIdLength).IsUnicode(false).IsRequired();
        order.Property(o => o.Version).IsConcurrencyToken();
        order.Ignore(o => o.DomainEvents);
        order.Ignore(o => o.IsTerminal);
        order.Ignore(o => o.SubtotalMoney);
        order.Ignore(o => o.TotalMoney);

        order.HasIndex(o => o.OrderNumber).IsUnique().HasDatabaseName(OrderNumberIndex);
        order.HasIndex(o => new { o.CustomerSubject, o.IdempotencyKey }).IsUnique().HasDatabaseName(IdempotencyIndex);
        order.HasIndex(o => new { o.CustomerSubject, o.CreatedAt, o.Id }).IsDescending(false, true, true).HasDatabaseName(HistoryIndex);
        order.HasIndex(o => new { o.CustomerSubject, o.CartId, o.CartVersion })
            .IsUnique()
            .HasFilter("[CartClaimActive] = 1")
            .HasDatabaseName(CartClaimIndex);
        order.HasIndex(o => new { o.Status, o.UpdatedAt }).HasDatabaseName(StatusIndex);

        // No cascade into the append-only tables: SQL Server refuses their INSTEAD OF DELETE triggers on a cascading
        // foreign key, and an order is never deleted anyway.
        order.HasMany(o => o.Lines).WithOne().HasForeignKey("OrderId").IsRequired().OnDelete(DeleteBehavior.Restrict);
        order.Navigation(o => o.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
        order.HasMany(o => o.History).WithOne().HasForeignKey(change => change.OrderId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        order.Navigation(o => o.History).UsePropertyAccessMode(PropertyAccessMode.Field);
        order.HasOne(o => o.Reservation).WithOne().HasForeignKey<OrderReservation>(reservation => reservation.OrderId).IsRequired().OnDelete(DeleteBehavior.Cascade);
        order.HasOne(o => o.Payment).WithOne().HasForeignKey<OrderPaymentRequest>(payment => payment.OrderId).IsRequired().OnDelete(DeleteBehavior.Cascade);
        order.Navigation(o => o.Payment).IsRequired(false);
    }

    private static void MapPaymentRequests(ModelBuilder modelBuilder)
    {
        var payment = modelBuilder.Entity<OrderPaymentRequest>();
        payment.ToTable("OrderPayments", table =>
        {
            table.HasCheckConstraint("CK_OrderPayments_State", $"[State] IN ({InList<OrderPaymentState>()})");
            table.HasCheckConstraint("CK_OrderPayments_PaymentMethod", "LEN([PaymentMethod]) > 0 AND [PaymentMethod] NOT LIKE '%[^a-z0-9-]%'");
            table.HasCheckConstraint("CK_OrderPayments_Accepted", "[State] = 'Requested' OR [PaymentId] IS NOT NULL");
        });
        payment.HasKey(p => p.OrderId);
        payment.Property(p => p.PaymentMethod).HasMaxLength(OrderPaymentRequest.MaxPaymentMethodLength).IsUnicode(false).IsRequired();
        payment.Property(p => p.IdempotencyKey).HasMaxLength(100).IsUnicode(false).IsRequired();
        payment.Property(p => p.State).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
        payment.HasIndex(p => p.PaymentId).IsUnique().HasFilter("[PaymentId] IS NOT NULL").HasDatabaseName(PaymentIdIndex);
    }

    private static void MapLines(ModelBuilder modelBuilder)
    {
        var line = modelBuilder.Entity<OrderLine>();
        line.ToTable("OrderLines", table =>
        {
            table.HasTrigger(LinesImmutableTrigger);
            table.HasCheckConstraint("CK_OrderLines_Quantity", $"[Quantity] BETWEEN {CustomerOrder.MinQuantity} AND {CustomerOrder.MaxQuantity}");
            table.HasCheckConstraint("CK_OrderLines_UnitPrice", $"[UnitPrice] > 0 AND [UnitPrice] <= {OrderMoney.MaxUnitPrice}");
            table.HasCheckConstraint("CK_OrderLines_LineTotal", "[LineTotal] = [UnitPrice] * [Quantity]");
            table.HasCheckConstraint("CK_OrderLines_Currency", $"[Currency] IN ({string.Join(", ", OrderMoney.SupportedCurrencies.Order().Select(code => $"'{code}'"))})");
            table.HasCheckConstraint("CK_OrderLines_LineNumber", $"[LineNumber] BETWEEN 1 AND {CustomerOrder.MaxLines}");
            table.HasCheckConstraint("CK_OrderLines_Name", "LEN([Name]) > 0");
            table.HasCheckConstraint("CK_OrderLines_Sku", "LEN([Sku]) > 0");
        });

        line.HasKey(l => l.Id);
        line.Property(l => l.Id).ValueGeneratedNever();
        line.Property(l => l.Name).HasMaxLength(ProductSnapshot.MaxNameLength).IsRequired();
        line.Property(l => l.Sku).HasMaxLength(ProductSnapshot.MaxSkuLength).IsRequired();
        line.Property(l => l.ImageUrl).HasMaxLength(ProductSnapshot.MaxImageUrlLength);
        line.Property(l => l.ImageAltText).HasMaxLength(ProductSnapshot.MaxImageAltTextLength);
        line.Property(l => l.UnitPrice).HasPrecision(19, 2);
        line.Property(l => l.LineTotal).HasPrecision(19, 2);
        line.Property(l => l.Currency).HasColumnType("char(3)").IsRequired();

        // At most 10 options of at most 40 and 100 characters: a small JSON array, never queried.
        line.Property<List<VariantOption>>("_options")
            .HasColumnName("Options")
            .HasMaxLength(4000)
            .IsRequired()
            .HasConversion(OptionsConverter, OptionsComparer);
        line.Ignore(l => l.Options);

        line.HasIndex("OrderId", nameof(OrderLine.VariantId)).IsUnique().HasDatabaseName(LineVariantIndex);
        line.HasIndex("OrderId", nameof(OrderLine.LineNumber)).IsUnique().HasDatabaseName(LineNumberIndex);
    }

    private static void MapHistory(ModelBuilder modelBuilder)
    {
        var change = modelBuilder.Entity<OrderStatusChange>();
        change.ToTable("OrderStatusChanges", table =>
        {
            table.HasTrigger(HistoryAppendOnlyTrigger);
            table.HasCheckConstraint("CK_OrderStatusChanges_Status", $"[Status] IN ({InList<OrderStatus>()})");
        });
        change.HasKey(c => new { c.OrderId, c.OrderVersion });
        change.Property(c => c.Status).HasConversion<string>().HasMaxLength(32).IsUnicode(false);
        change.Property(c => c.Reason).HasMaxLength(32).IsUnicode(false);
    }

    private static void MapReservations(ModelBuilder modelBuilder)
    {
        var reservation = modelBuilder.Entity<OrderReservation>();
        reservation.ToTable("OrderReservations", table =>
        {
            table.HasCheckConstraint("CK_OrderReservations_Status", $"[Status] IN ({InList<ReservationState>()})");
            table.HasCheckConstraint("CK_OrderReservations_Lifetime", "[ExpiresInSeconds] BETWEEN 60 AND 86400");
            table.HasCheckConstraint("CK_OrderReservations_Recorded", "([Status] = 'Unknown') OR ([ReservationId] IS NOT NULL AND [ExpiresAt] IS NOT NULL)");
        });
        reservation.HasKey(r => r.OrderId);
        reservation.Property(r => r.IdempotencyKey).HasMaxLength(100).IsUnicode(false).IsRequired();
        reservation.Property(r => r.Reference).HasMaxLength(64).IsUnicode(false).IsRequired();
        reservation.Property(r => r.Status).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
        reservation.HasIndex(r => r.ReservationId).HasFilter("[ReservationId] IS NOT NULL").HasDatabaseName(ReservationIdIndex);

        reservation.HasMany(r => r.Lines).WithOne().HasForeignKey("OrderId").IsRequired().OnDelete(DeleteBehavior.Cascade);
        reservation.Navigation(r => r.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);

        var line = modelBuilder.Entity<OrderReservationLine>();
        line.ToTable("OrderReservationLines", table => table.HasCheckConstraint("CK_OrderReservationLines_Quantity", "[Quantity] >= 1"));
        line.HasKey("OrderId", nameof(OrderReservationLine.VariantId));
    }

    private static void MapSagas(ModelBuilder modelBuilder)
    {
        var saga = modelBuilder.Entity<CheckoutSaga>();
        saga.ToTable("CheckoutSagas", table =>
        {
            table.HasCheckConstraint("CK_CheckoutSagas_State", $"[State] IN ({InList<CheckoutSagaState>()})");
            table.HasCheckConstraint("CK_CheckoutSagas_StuckInState", $"[StuckInState] IS NULL OR [StuckInState] IN ({InList<CheckoutSagaState>()})");
            table.HasCheckConstraint("CK_CheckoutSagas_CartCompletion", $"[CartCompletion] IN ({InList<CartCompletionState>()})");
            table.HasCheckConstraint("CK_CheckoutSagas_Attempts", "[Attempts] >= 0 AND [CartCompletionAttempts] >= 0");
            table.HasCheckConstraint("CK_CheckoutSagas_Completed", "[State] <> 'Completed' OR ([CompletedAt] IS NOT NULL AND [NextAttemptAt] IS NULL)");
        });
        saga.HasKey(s => s.OrderId);
        saga.Property(s => s.State).HasConversion<string>().HasMaxLength(40).IsUnicode(false);
        saga.Property(s => s.StuckInState).HasConversion<string>().HasMaxLength(40).IsUnicode(false);
        saga.Property(s => s.CartCompletion).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
        saga.Property(s => s.LastFailureCategory).HasMaxLength(64).IsUnicode(false);
        saga.Property(s => s.LeaseOwner).HasMaxLength(100).IsUnicode(false);
        saga.Property<byte[]>(SagaRowVersion).IsRowVersion();
        saga.Ignore(s => s.NewAttempts);
        saga.Ignore(s => s.IsFinished);
        saga.HasOne<CustomerOrder>().WithOne().HasForeignKey<CheckoutSaga>(s => s.OrderId).IsRequired().OnDelete(DeleteBehavior.Cascade);
        saga.HasIndex(s => s.DueAt).HasFilter("[DueAt] IS NOT NULL").HasDatabaseName(SagaDueIndex);
        saga.HasIndex(s => s.State).HasDatabaseName(SagaStateIndex);

        var attempt = modelBuilder.Entity<CheckoutSagaAttempt>();
        attempt.ToTable("CheckoutSagaAttempts", table => table.HasCheckConstraint("CK_CheckoutSagaAttempts_Result", $"[Result] IN ({InList<StepResult>()})"));
        attempt.HasKey(a => a.Id);
        attempt.Property(a => a.Id).UseIdentityColumn();
        attempt.Property(a => a.Step).HasMaxLength(40).IsUnicode(false);
        attempt.Property(a => a.Result).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
        attempt.Property(a => a.FailureCategory).HasMaxLength(64).IsUnicode(false);
        attempt.HasOne<CheckoutSaga>().WithMany().HasForeignKey(a => a.OrderId).IsRequired().OnDelete(DeleteBehavior.Cascade);
        attempt.HasIndex(a => new { a.OrderId, a.Id }).HasDatabaseName(AttemptOrderIndex);
    }

    private static readonly ValueConverter<List<VariantOption>, string> OptionsConverter = new(
        options => JsonSerializer.Serialize(options, OptionsJson),
        json => JsonSerializer.Deserialize<List<VariantOption>>(json, OptionsJson) ?? new List<VariantOption>());

    private static readonly ValueComparer<List<VariantOption>> OptionsComparer = new(
        (left, right) => left!.SequenceEqual(right!),
        options => options.Aggregate(0, (hash, option) => HashCode.Combine(hash, option.GetHashCode())),
        options => options.ToList());
}
