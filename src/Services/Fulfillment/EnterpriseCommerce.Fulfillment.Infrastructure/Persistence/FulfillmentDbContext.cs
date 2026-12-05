using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Domain.Common;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using EnterpriseCommerce.Fulfillment.Domain.Intakes;
using EnterpriseCommerce.Fulfillment.Infrastructure.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using FulfillmentAggregate = EnterpriseCommerce.Fulfillment.Domain.Fulfillments.Fulfillment;

namespace EnterpriseCommerce.Fulfillment.Infrastructure.Persistence;

/// <summary>
/// The Fulfillment database (database per service, ADR-003 and ADR-011). It holds no foreign key or reference to any
/// other service's database: orders, tenants and subjects are opaque external identifiers.
/// </summary>
/// <remarks>
/// <para>
/// The invariants of ADR-037 are database constraints as well as domain rules: the allowed names, the limits, one
/// fulfillment per order, one shipment per fulfillment, and the version as the concurrency token. The lines are
/// immutable and the history is append-only (triggers).
/// </para>
/// <para>
/// Saving adds the outbox rows of every tracked aggregate's domain events, so a transition, its history row and its
/// integration events commit together or not at all (ADR-023 section 5). Events need message metadata; a save with events
/// and no metadata fails closed and writes nothing.
/// </para>
/// </remarks>
internal sealed class FulfillmentDbContext(
    DbContextOptions<FulfillmentDbContext> options,
    IOptions<OutboxOptions>? outboxOptions = null) : DbContext(options)
{
    public const string OrderIndex = "UX_Fulfillments_OrderId";
    public const string ListIndex = "IX_Fulfillments_TenantId_Status_CreatedAt";
    public const string ShipmentIndex = "UX_Shipments_FulfillmentId";
    public const string IntakeDueIndex = "IX_OrderIntakes_NextAttemptAt";

    /// <summary>Refuses updates and deletes of the lines (error 50401).</summary>
    public const string LinesImmutableTrigger = "TR_FulfillmentLines_Immutable";

    /// <summary>Refuses updates and deletes of the transition history (error 50402).</summary>
    public const string HistoryAppendOnlyTrigger = "TR_FulfillmentTransitions_AppendOnly";

    public const string RowVersion = "RowVersion";

    private readonly string _outboxTopic = outboxOptions?.Value.Topic is { Length: > 0 } topic ? topic : FulfillmentOutbox.DefaultTopic;
    private MessageMetadata? _messageMetadata;

    public DbSet<FulfillmentAggregate> Fulfillments => Set<FulfillmentAggregate>();

    public DbSet<OrderIntake> OrderIntakes => Set<OrderIntake>();

    /// <summary>The transactional outbox (ADR-023 section 5). Written only by the save, read only by the relay.</summary>
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    /// <summary>The correlation and causation IDs of the integration events this context's next saves write.</summary>
    public void UseMessageMetadata(MessageMetadata? metadata) => _messageMetadata = metadata;

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StageOutbox();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        StageOutbox();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// Adds the outbox rows of the tracked aggregates' domain events, then forgets the events. If the save then fails,
    /// nothing was written; a retry in the same context writes them once, because they are already staged.
    /// </summary>
    private void StageOutbox()
    {
        foreach (var aggregate in ChangeTracker.Entries<IHasDomainEvents>().Select(entry => entry.Entity).Where(aggregate => aggregate.DomainEvents.Count > 0).ToList())
        {
            var metadata = _messageMetadata
                ?? throw new InvalidOperationException("Fulfillment integration events need message metadata (correlation and causation IDs); nothing was saved.");
            foreach (var domainEvent in aggregate.DomainEvents)
            {
                OutboxMessages.AddRange(FulfillmentIntegrationEvents.ToOutboxMessages(domainEvent, metadata, _outboxTopic));
            }

            aggregate.ClearDomainEvents();
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        MapFulfillments(modelBuilder);
        MapLines(modelBuilder);
        MapShipments(modelBuilder);
        MapTransitions(modelBuilder);
        MapIntakes(modelBuilder);
        modelBuilder.MapOutboxMessages();
        modelBuilder.MapProcessedEvents();
    }

    private static string InList<TEnum>()
        where TEnum : struct, Enum => string.Join(", ", Enum.GetNames<TEnum>().Select(name => $"'{name}'"));

    private static void MapFulfillments(ModelBuilder modelBuilder)
    {
        var fulfillment = modelBuilder.Entity<FulfillmentAggregate>();
        fulfillment.ToTable("Fulfillments", table =>
        {
            table.HasCheckConstraint("CK_Fulfillments_Status", $"[Status] IN ({InList<FulfillmentStatus>()})");
            table.HasCheckConstraint("CK_Fulfillments_Version", "[Version] >= 1");
            table.HasCheckConstraint("CK_Fulfillments_OrderNumber", "[OrderNumber] LIKE 'EC-[0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9]'");
            table.HasCheckConstraint("CK_Fulfillments_CustomerSubject", "LEN([CustomerSubject]) > 0");
            table.HasCheckConstraint("CK_Fulfillments_Currency", "[Currency] IN ('EUR', 'GBP', 'TRY', 'USD')");
            table.HasCheckConstraint(
                "CK_Fulfillments_Intervention",
                "([InterventionRequired] = 1 AND [InterventionReason] IS NOT NULL AND [Status] IN ('Shipped', 'Delivered'))"
                + " OR ([InterventionRequired] = 0 AND [InterventionReason] IS NULL)");
        });

        fulfillment.HasKey(f => f.Id);
        fulfillment.Property(f => f.Id).ValueGeneratedNever();
        fulfillment.Property(f => f.OrderNumber).HasMaxLength(13).IsUnicode(false).IsRequired();
        fulfillment.Property(f => f.CustomerSubject).HasMaxLength(OrderSnapshot.MaxCustomerSubjectLength).IsRequired();
        fulfillment.Property(f => f.Currency).HasColumnType("char(3)").IsRequired();
        fulfillment.Property(f => f.Status).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
        fulfillment.Property(f => f.InterventionReason).HasMaxLength(FulfillmentTransition.MaxDetailLength);
        fulfillment.Property(f => f.Version).IsConcurrencyToken();
        fulfillment.Property<byte[]>(RowVersion).IsRowVersion();
        fulfillment.Ignore(f => f.DomainEvents);

        fulfillment.HasIndex(f => f.OrderId).IsUnique().HasDatabaseName(OrderIndex);
        fulfillment.HasIndex(f => new { f.TenantId, f.Status, f.CreatedAt }).HasDatabaseName(ListIndex);

        // No cascade into the immutable and append-only tables: SQL Server refuses an INSTEAD OF DELETE trigger on a
        // cascading foreign key, and a fulfillment is never deleted anyway.
        fulfillment.HasMany(f => f.Lines).WithOne().HasForeignKey("FulfillmentId").IsRequired().OnDelete(DeleteBehavior.Restrict);
        fulfillment.Navigation(f => f.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
        fulfillment.HasMany(f => f.Transitions).WithOne().HasForeignKey("FulfillmentId").IsRequired().OnDelete(DeleteBehavior.Restrict);
        fulfillment.Navigation(f => f.Transitions).UsePropertyAccessMode(PropertyAccessMode.Field);
        fulfillment.HasOne(f => f.Shipment).WithOne().HasForeignKey<Shipment>("FulfillmentId").IsRequired().OnDelete(DeleteBehavior.Restrict);
    }

    private static void MapLines(ModelBuilder modelBuilder)
    {
        var line = modelBuilder.Entity<FulfillmentLine>();
        line.ToTable("FulfillmentLines", table =>
        {
            table.HasTrigger(LinesImmutableTrigger);
            table.HasCheckConstraint("CK_FulfillmentLines_LineNumber", "[LineNumber] >= 1");
            table.HasCheckConstraint("CK_FulfillmentLines_Quantity", $"[Quantity] >= 1 AND [Quantity] <= {LineLimits.MaxQuantity}");
            table.HasCheckConstraint("CK_FulfillmentLines_Text", "LEN([Sku]) > 0 AND LEN([Name]) > 0");
            table.HasCheckConstraint("CK_FulfillmentLines_Options", "ISJSON([Options]) = 1");
        });
        line.Property<Guid>("FulfillmentId");
        line.HasKey("FulfillmentId", nameof(FulfillmentLine.LineNumber));
        line.Property(l => l.LineNumber).ValueGeneratedNever();
        line.Property(l => l.Sku).HasMaxLength(LineLimits.MaxSkuLength).IsRequired();
        line.Property(l => l.Name).HasMaxLength(LineLimits.MaxNameLength).IsRequired();
        line.OwnsMany(l => l.Options, options => options.ToJson());
        line.Navigation(l => l.Options).UsePropertyAccessMode(PropertyAccessMode.Field);
    }

    private static void MapShipments(ModelBuilder modelBuilder)
    {
        var shipment = modelBuilder.Entity<Shipment>();
        shipment.ToTable("Shipments", table =>
        {
            table.HasCheckConstraint("CK_Shipments_Status", $"[Status] IN ({InList<ShipmentStatus>()})");
            table.HasCheckConstraint("CK_Shipments_ProviderKind", $"[ProviderKind] IN ({InList<ShipmentProviderKind>()})");
            table.HasCheckConstraint("CK_Shipments_Carrier", $"LEN([CarrierName]) >= 1 AND LEN([CarrierName]) <= {ShipmentDraft.MaxCarrierNameLength}");
            table.HasCheckConstraint(
                "CK_Shipments_Tracking",
                "[TrackingReference] IS NULL OR (LEN([TrackingReference]) >= 1 AND [TrackingReference] COLLATE Latin1_General_BIN2 NOT LIKE '%[^A-Za-z0-9-]%')");
            table.HasCheckConstraint(
                "CK_Shipments_Timestamps",
                "([Status] = 'Registered' AND [DispatchedAt] IS NULL AND [DeliveredAt] IS NULL)"
                + " OR ([Status] = 'Dispatched' AND [DispatchedAt] IS NOT NULL AND [DeliveredAt] IS NULL)"
                + " OR ([Status] = 'Delivered' AND [DispatchedAt] IS NOT NULL AND [DeliveredAt] IS NOT NULL)");
        });
        shipment.Property<long>("Id").ValueGeneratedOnAdd();
        shipment.HasKey("Id");
        shipment.Property<Guid>("FulfillmentId");
        shipment.HasIndex("FulfillmentId").IsUnique().HasDatabaseName(ShipmentIndex);
        shipment.Property(s => s.ProviderKind).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
        shipment.Property(s => s.Status).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
        shipment.Property(s => s.CarrierName).HasMaxLength(ShipmentDraft.MaxCarrierNameLength).IsRequired();
        shipment.Property(s => s.TrackingReference).HasMaxLength(ShipmentDraft.MaxTrackingReferenceLength).IsUnicode(false);
        shipment.Property(s => s.Note).HasMaxLength(ShipmentDraft.MaxNoteLength);
    }

    private static void MapTransitions(ModelBuilder modelBuilder)
    {
        var transition = modelBuilder.Entity<FulfillmentTransition>();
        transition.ToTable("FulfillmentTransitions", table =>
        {
            table.HasTrigger(HistoryAppendOnlyTrigger);
            table.HasCheckConstraint("CK_FulfillmentTransitions_Action", $"[Action] IN ({InList<FulfillmentAction>()})");
            table.HasCheckConstraint("CK_FulfillmentTransitions_ToStatus", $"[ToStatus] IN ({InList<FulfillmentStatus>()})");
            table.HasCheckConstraint("CK_FulfillmentTransitions_FromStatus", $"[FromStatus] IS NULL OR [FromStatus] IN ({InList<FulfillmentStatus>()})");
            table.HasCheckConstraint("CK_FulfillmentTransitions_ActorType", $"[ActorType] IN ({InList<ActorType>()})");
            table.HasCheckConstraint(
                "CK_FulfillmentTransitions_Actor",
                "([ActorType] = 'Merchant' AND [ActorSubject] IS NOT NULL) OR ([ActorType] = 'System' AND [ActorSubject] IS NULL)");
        });
        transition.Property<long>("Id").ValueGeneratedOnAdd();
        transition.HasKey("Id");
        transition.Property<Guid>("FulfillmentId");
        transition.HasIndex("FulfillmentId").HasDatabaseName("IX_FulfillmentTransitions_FulfillmentId");
        transition.Property(t => t.Action).HasConversion<string>().HasMaxLength(24).IsUnicode(false);
        transition.Property(t => t.FromStatus).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
        transition.Property(t => t.ToStatus).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
        transition.Property(t => t.ActorType).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
        transition.Property(t => t.ActorSubject).HasMaxLength(OrderSnapshot.MaxCustomerSubjectLength);
        transition.Property(t => t.CorrelationId).HasMaxLength(64).IsUnicode(false);
        transition.Property(t => t.Detail).HasMaxLength(FulfillmentTransition.MaxDetailLength);
    }

    private static void MapIntakes(ModelBuilder modelBuilder)
    {
        var intake = modelBuilder.Entity<OrderIntake>();
        intake.ToTable("OrderIntakes", table =>
        {
            table.HasCheckConstraint("CK_OrderIntakes_State", $"[State] IN ({InList<IntakeState>()})");
            table.HasCheckConstraint("CK_OrderIntakes_Attempts", "[Attempts] >= 0");
        });
        intake.HasKey(i => i.OrderId);
        intake.Property(i => i.OrderId).ValueGeneratedNever();
        intake.Property(i => i.OrderNumber).HasMaxLength(13).IsUnicode(false).IsRequired();
        intake.Property(i => i.State).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
        intake.Property(i => i.CorrelationId).HasMaxLength(64).IsUnicode(false);
        intake.Property(i => i.LastError).HasMaxLength(OrderIntake.MaxErrorLength).IsUnicode(false);
        intake.HasIndex(i => i.NextAttemptAt).HasFilter("[State] = 'AwaitingSnapshot'").HasDatabaseName(IntakeDueIndex);
    }
}
