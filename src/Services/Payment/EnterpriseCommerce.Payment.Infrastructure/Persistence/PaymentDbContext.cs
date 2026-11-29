using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Payment.Application.Common;
using EnterpriseCommerce.Payment.Domain.Common;
using EnterpriseCommerce.Payment.Domain.Payments;
using EnterpriseCommerce.Payment.Infrastructure.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Payment.Infrastructure.Persistence;

/// <summary>
/// The Payment database (database per service, ADR-003 and ADR-011). It holds no foreign key or reference to any other
/// service's database: orders, tenants and subjects are opaque external identifiers.
/// </summary>
/// <remarks>
/// <para>
/// The invariants of ADR-034 are database constraints as well as domain rules: the allowed statuses and reasons and their
/// consistency, positive exact amounts in the supported currencies, the unique order, the idempotency scope (client,
/// key), and one provider operation per idempotency key. The transition history is append-only (a trigger).
/// </para>
/// <para>
/// Saving stamps every new history record with the transaction's correlation and causation IDs and adds the outbox rows
/// of every tracked aggregate's domain events, so a transition, its history record, its operation change and its
/// integration events commit together or not at all (ADR-023 section 5, ADR-034 section 5).
/// </para>
/// </remarks>
internal sealed class PaymentDbContext(
    DbContextOptions<PaymentDbContext> options,
    IOptions<OutboxOptions>? outboxOptions = null) : DbContext(options)
{
    public const string OrderIndex = "UX_Payments_OrderId";
    public const string IdempotencyIndex = "UX_Payments_ClientId_IdempotencyKey";
    public const string DueIndex = "IX_Payments_NextAttemptAt";
    public const string StatusIndex = "IX_Payments_Status";
    public const string OperationKeyIndex = "UX_ProviderOperations_IdempotencyKey";
    public const string OperationSequenceIndex = "UX_ProviderOperations_PaymentId_Kind_Sequence";

    /// <summary>Refuses updates and deletes of the transition history (error 50301).</summary>
    public const string HistoryAppendOnlyTrigger = "TR_PaymentTransitions_AppendOnly";

    public const string RowVersion = "RowVersion";

    private readonly string _outboxTopic = outboxOptions?.Value.Topic is { Length: > 0 } topic ? topic : PaymentOutbox.DefaultTopic;
    private MessageMetadata? _messageMetadata;

    public DbSet<OrderPayment> Payments => Set<OrderPayment>();

    public DbSet<ProviderOperation> ProviderOperations => Set<ProviderOperation>();

    public DbSet<PaymentTransitionRecord> PaymentTransitions => Set<PaymentTransitionRecord>();

    public DbSet<OrderClosure> OrderClosures => Set<OrderClosure>();

    /// <summary>The transactional outbox (ADR-023 section 5). Written only by the save, read only by the relay.</summary>
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    /// <summary>
    /// The correlation and causation IDs of the history records and integration events this context's next saves write.
    /// A save with either and no metadata fails closed.
    /// </summary>
    public void UseMessageMetadata(MessageMetadata? metadata) => _messageMetadata = metadata;

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StageHistoryAndOutbox();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        StageHistoryAndOutbox();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// Stamps the new history records and adds the outbox rows of the tracked aggregates, then forgets them. If the save
    /// then fails, nothing was written; a retry in the same context writes them once, because they are already staged.
    /// </summary>
    private void StageHistoryAndOutbox()
    {
        var payments = ChangeTracker.Entries<OrderPayment>().Select(entry => entry.Entity).ToList();
        foreach (var payment in payments.Where(payment => payment.NewTransitions.Count > 0))
        {
            var metadata = RequireMetadata();
            foreach (var record in payment.NewTransitions)
            {
                record.Stamp(metadata.CorrelationId, metadata.CausationId);
            }

            payment.ClearNewTransitions();
        }

        foreach (var aggregate in ChangeTracker.Entries<IHasDomainEvents>().Select(entry => entry.Entity).Where(aggregate => aggregate.DomainEvents.Count > 0).ToList())
        {
            var metadata = RequireMetadata();
            foreach (var domainEvent in aggregate.DomainEvents)
            {
                OutboxMessages.AddRange(PaymentIntegrationEvents.ToOutboxMessages(domainEvent, metadata, _outboxTopic));
            }

            aggregate.ClearDomainEvents();
        }
    }

    private MessageMetadata RequireMetadata() =>
        _messageMetadata ?? throw new InvalidOperationException("Payment history and integration events need message metadata (correlation and causation IDs); nothing was saved.");

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        MapPayments(modelBuilder);
        MapOperations(modelBuilder);
        MapHistory(modelBuilder);
        MapClosures(modelBuilder);
        modelBuilder.MapOutboxMessages();
        modelBuilder.MapProcessedEvents();
    }

    private static string InList<TEnum>()
        where TEnum : struct, Enum => string.Join(", ", Enum.GetNames<TEnum>().Select(name => $"'{name}'"));

    private static string Currencies() => string.Join(", ", PaymentMoney.SupportedCurrencies.Order(StringComparer.Ordinal).Select(code => $"'{code}'"));

    private static void MapPayments(ModelBuilder modelBuilder)
    {
        var payment = modelBuilder.Entity<OrderPayment>();
        payment.ToTable("Payments", table =>
        {
            table.HasCheckConstraint("CK_Payments_Status", $"[Status] IN ({InList<PaymentStatus>()})");
            table.HasCheckConstraint("CK_Payments_FailureReason", $"[FailureReason] IS NULL OR [FailureReason] IN ({InList<PaymentFailureReason>()})");
            table.HasCheckConstraint("CK_Payments_FailedHasReason", "[Status] <> 'Failed' OR [FailureReason] IS NOT NULL");
            table.HasCheckConstraint("CK_Payments_ReasonMatchesStatus", "[FailureReason] IS NULL OR [Status] = 'Failed'");
            table.HasCheckConstraint("CK_Payments_InterventionReason", $"[InterventionReason] IS NULL OR [InterventionReason] IN ({InList<InterventionReason>()})");
            table.HasCheckConstraint(
                "CK_Payments_Intervention",
                "([Status] = 'RequiresIntervention' AND [InterventionReason] IS NOT NULL AND [ResumeStatus] IN ('Processing', 'Unresolved', 'RefundPending'))"
                + " OR ([Status] <> 'RequiresIntervention' AND [InterventionReason] IS NULL AND [ResumeStatus] IS NULL)");
            table.HasCheckConstraint("CK_Payments_OrderOutcome", $"[OrderOutcome] IN ({InList<OrderOutcome>()})");
            table.HasCheckConstraint("CK_Payments_Currency", $"[Currency] IN ({Currencies()})");
            table.HasCheckConstraint("CK_Payments_Amount", $"[Amount] > 0 AND [Amount] <= {PaymentMoney.MaxAmount}");
            table.HasCheckConstraint("CK_Payments_Version", "[Version] >= 1");
            table.HasCheckConstraint("CK_Payments_Attempts", "[Attempts] >= 0");
            table.HasCheckConstraint("CK_Payments_OrderNumber", "[OrderNumber] LIKE 'EC-[0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9]'");
            table.HasCheckConstraint("CK_Payments_CustomerSubject", "LEN([CustomerSubject]) > 0");
            table.HasCheckConstraint("CK_Payments_PaymentMethod", "LEN([PaymentMethod]) > 0 AND [PaymentMethod] NOT LIKE '%[^a-z0-9-]%'");
            table.HasCheckConstraint("CK_Payments_Fingerprint", "DATALENGTH([RequestFingerprint]) = 32");
            table.HasCheckConstraint("CK_Payments_Terminal", "[Status] NOT IN ('Failed', 'Refunded') OR ([CompletedAt] IS NOT NULL AND [NextAttemptAt] IS NULL)");
        });

        payment.HasKey(p => p.Id);
        payment.Property(p => p.Id).ValueGeneratedNever();
        payment.Property(p => p.OrderNumber).HasMaxLength(PaymentReferences.OrderNumberLength).IsUnicode(false).IsRequired();
        payment.Property(p => p.CustomerSubject).HasMaxLength(PaymentReferences.MaxSubjectLength).IsRequired();
        payment.Property(p => p.Amount).HasPrecision(19, 2);
        payment.Property(p => p.Currency).HasColumnType("char(3)").IsRequired();
        payment.Property(p => p.PaymentMethod).HasMaxLength(PaymentReferences.MaxPaymentMethodLength).IsUnicode(false).IsRequired();
        payment.Property(p => p.ClientId).HasMaxLength(PaymentReferences.MaxClientIdLength).IsUnicode(false).IsRequired();
        payment.Property(p => p.IdempotencyKey).HasMaxLength(PaymentReferences.MaxIdempotencyKeyLength).IsUnicode(false).IsRequired();
        payment.Property(p => p.RequestFingerprint).HasMaxLength(32).IsFixedLength().IsRequired();
        payment.Property(p => p.CorrelationId).HasMaxLength(PaymentReferences.MaxCorrelationIdLength).IsUnicode(false).IsRequired();
        payment.Property(p => p.Status).HasConversion<string>().HasMaxLength(32).IsUnicode(false);
        payment.Property(p => p.FailureReason).HasConversion<string>().HasMaxLength(32).IsUnicode(false);
        payment.Property(p => p.InterventionReason).HasConversion<string>().HasMaxLength(40).IsUnicode(false);
        payment.Property(p => p.ResumeStatus).HasConversion<string>().HasMaxLength(32).IsUnicode(false);
        payment.Property(p => p.OrderOutcome).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
        payment.Property(p => p.LeaseOwner).HasMaxLength(100).IsUnicode(false);
        payment.Property(p => p.Version).IsConcurrencyToken();
        payment.Property<byte[]>(RowVersion).IsRowVersion();
        payment.Ignore(p => p.DomainEvents);
        payment.Ignore(p => p.NewTransitions);
        payment.Ignore(p => p.Charge);
        payment.Ignore(p => p.CurrentRefund);
        payment.Ignore(p => p.IsTerminal);

        payment.HasIndex(p => p.OrderId).IsUnique().HasDatabaseName(OrderIndex);
        payment.HasIndex(p => new { p.ClientId, p.IdempotencyKey }).IsUnique().HasDatabaseName(IdempotencyIndex);
        payment.HasIndex(p => p.NextAttemptAt).HasFilter("[NextAttemptAt] IS NOT NULL").HasDatabaseName(DueIndex);
        payment.HasIndex(p => new { p.Status, p.OrderOutcome }).HasDatabaseName(StatusIndex);

        // No cascade into the append-only history: SQL Server refuses its INSTEAD OF DELETE trigger on a cascading
        // foreign key, and a payment is never deleted anyway.
        payment.HasMany(p => p.Operations).WithOne().HasForeignKey(operation => operation.PaymentId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        payment.Navigation(p => p.Operations).UsePropertyAccessMode(PropertyAccessMode.Field);
        payment.HasMany(p => p.History).WithOne().HasForeignKey(record => record.PaymentId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        payment.Navigation(p => p.History).UsePropertyAccessMode(PropertyAccessMode.Field);
    }

    private static void MapOperations(ModelBuilder modelBuilder)
    {
        var operation = modelBuilder.Entity<ProviderOperation>();
        operation.ToTable("ProviderOperations", table =>
        {
            table.HasCheckConstraint("CK_ProviderOperations_Kind", $"[Kind] IN ({InList<OperationKind>()})");
            table.HasCheckConstraint("CK_ProviderOperations_Status", $"[Status] IN ({InList<OperationStatus>()})");
            table.HasCheckConstraint("CK_ProviderOperations_Sequence", "[Sequence] >= 1 AND ([Kind] <> 'Charge' OR [Sequence] = 1)");
            table.HasCheckConstraint("CK_ProviderOperations_Amount", $"[Amount] > 0 AND [Amount] <= {PaymentMoney.MaxAmount}");
            table.HasCheckConstraint("CK_ProviderOperations_Currency", $"[Currency] IN ({Currencies()})");
            table.HasCheckConstraint("CK_ProviderOperations_Counts", "[SendCount] >= 0 AND [QueryCount] >= 0");
            table.HasCheckConstraint("CK_ProviderOperations_Succeeded", "[Status] <> 'Succeeded' OR ([ProviderReference] IS NOT NULL AND [CompletedAt] IS NOT NULL AND [SendCount] >= 1)");
        });
        operation.HasKey(o => o.Id);
        operation.Property(o => o.Id).ValueGeneratedNever();
        operation.Property(o => o.Kind).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
        operation.Property(o => o.Status).HasConversion<string>().HasMaxLength(16).IsUnicode(false);
        operation.Property(o => o.IdempotencyKey).HasMaxLength(120).IsUnicode(false).IsRequired();
        operation.Property(o => o.Amount).HasPrecision(19, 2);
        operation.Property(o => o.Currency).HasColumnType("char(3)").IsRequired();
        operation.Property(o => o.ProviderReference).HasMaxLength(ProviderAnswer.MaxReferenceLength).IsUnicode(false);
        operation.Property(o => o.FailureCode).HasMaxLength(ProviderAnswer.MaxCodeLength).IsUnicode(false);
        operation.Ignore(o => o.IsOpen);
        operation.HasIndex(o => o.IdempotencyKey).IsUnique().HasDatabaseName(OperationKeyIndex);
        operation.HasIndex(o => new { o.PaymentId, o.Kind, o.Sequence }).IsUnique().HasDatabaseName(OperationSequenceIndex);
    }

    private static void MapHistory(ModelBuilder modelBuilder)
    {
        var record = modelBuilder.Entity<PaymentTransitionRecord>();
        record.ToTable("PaymentTransitions", table =>
        {
            table.HasTrigger(HistoryAppendOnlyTrigger);
            table.HasCheckConstraint("CK_PaymentTransitions_ToStatus", $"[ToStatus] IN ({InList<PaymentStatus>()})");
            table.HasCheckConstraint("CK_PaymentTransitions_FromStatus", $"[FromStatus] IS NULL OR [FromStatus] IN ({InList<PaymentStatus>()})");
            table.HasCheckConstraint("CK_PaymentTransitions_Metadata", "LEN([CorrelationId]) > 0 AND LEN([CausationId]) > 0");
        });
        record.HasKey(r => new { r.PaymentId, r.Version });
        record.Property(r => r.FromStatus).HasConversion<string>().HasMaxLength(32).IsUnicode(false);
        record.Property(r => r.ToStatus).HasConversion<string>().HasMaxLength(32).IsUnicode(false);
        record.Property(r => r.Reason).HasMaxLength(PaymentTransitionRecord.MaxReasonLength).IsUnicode(false);
        record.Property(r => r.CorrelationId).HasMaxLength(PaymentReferences.MaxCorrelationIdLength).IsUnicode(false).IsRequired();
        record.Property(r => r.CausationId).HasMaxLength(PaymentReferences.MaxCorrelationIdLength).IsUnicode(false).IsRequired();
    }

    private static void MapClosures(ModelBuilder modelBuilder)
    {
        var closure = modelBuilder.Entity<OrderClosure>();
        closure.ToTable("OrderClosures");
        closure.HasKey(c => c.OrderId);
        closure.Property(c => c.OrderId).ValueGeneratedNever();
        closure.Property(c => c.EventType).HasMaxLength(32).IsUnicode(false).IsRequired();
        closure.Property(c => c.Reason).HasMaxLength(OrderClosure.MaxReasonLength).IsUnicode(false).IsRequired();
    }
}
