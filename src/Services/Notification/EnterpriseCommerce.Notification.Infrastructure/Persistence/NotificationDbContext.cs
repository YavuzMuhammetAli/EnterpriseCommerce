using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Notification.Domain.Notifications;
using Microsoft.EntityFrameworkCore;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.Infrastructure.Persistence;

/// <summary>
/// The Notification database (database per service, ADR-003 and ADR-011). It holds no foreign key or reference to any
/// other service's database: orders, tenants and subjects are opaque external identifiers.
/// </summary>
/// <remarks>
/// <para>
/// The invariants of ADR-040 are database constraints as well as domain rules: the allowed names, the counters, the lease
/// shape, the unique idempotency key, and the append-only history (triggers). The aggregate is persisted through row classes,
/// so the database holds the derived category and role too and can constrain them.
/// </para>
/// <para>
/// Notification publishes nothing (ADR-040 section 1), so the context has no outbox. It holds the processed-event records of
/// the inbox consumers (ADR-044).
/// </para>
/// </remarks>
internal sealed class NotificationDbContext(DbContextOptions<NotificationDbContext> options) : DbContext(options)
{
    public const string IdempotencyKeyIndex = "UX_Notifications_IdempotencyKey";
    public const string DueIndex = "IX_Notifications_NextAttemptAt";
    public const string LeaseIndex = "IX_Notifications_LeaseUntil";
    public const string InterventionIndex = "IX_Notifications_Intervention";
    public const string HistoryIndex = "IX_Notifications_RecipientSubject_CreatedAt";
    public const string ContentExpiryIndex = "IX_ProtectedContents_ExpiresAt";

    /// <summary>Refuses updates of a completed delivery attempt and every delete (error 50401).</summary>
    public const string AttemptsAppendOnlyTrigger = "TR_DeliveryAttempts_AppendOnly";

    /// <summary>Refuses updates and deletes of the preference audit (error 50402).</summary>
    public const string PreferenceChangesAppendOnlyTrigger = "TR_PreferenceChanges_AppendOnly";

    public const string RowVersion = "RowVersion";

    /// <summary>
    /// A binary collation for the columns that identify things (subjects and keys). The server default is case-insensitive, and
    /// <c>Alice</c> and <c>alice</c> are two subjects: a history or a preference must never cross them.
    /// </summary>
    public const string BinaryCollation = "Latin1_General_100_BIN2";

    public DbSet<NotificationRow> Notifications => Set<NotificationRow>();

    public DbSet<DeliveryAttemptRow> DeliveryAttempts => Set<DeliveryAttemptRow>();

    public DbSet<ProtectedContentRow> ProtectedContents => Set<ProtectedContentRow>();

    public DbSet<PreferenceRow> NotificationPreferences => Set<PreferenceRow>();

    public DbSet<PreferenceChangeRow> PreferenceChanges => Set<PreferenceChangeRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        MapNotifications(modelBuilder);
        MapAttempts(modelBuilder);
        MapProtectedContents(modelBuilder);
        MapPreferences(modelBuilder);
        MapPreferenceChanges(modelBuilder);
        modelBuilder.MapProcessedEvents();
    }

    private static string InList<TEnum>()
        where TEnum : struct, Enum => string.Join(", ", Enum.GetNames<TEnum>().Select(name => $"'{name}'"));

    private static string InList(IEnumerable<string> values) => string.Join(", ", values.Select(value => $"'{value}'"));

    private static void MapNotifications(ModelBuilder modelBuilder)
    {
        var notification = modelBuilder.Entity<NotificationRow>();
        notification.ToTable("Notifications", table =>
        {
            table.HasCheckConstraint("CK_Notifications_Status", $"[Status] IN ({InList<NotificationStatus>()})");
            table.HasCheckConstraint("CK_Notifications_Kind", $"[Kind] IN ({InList(NotificationKind.All.Select(kind => kind.Key))})");
            table.HasCheckConstraint("CK_Notifications_Category", $"[Category] IN ({InList<NotificationCategory>()})");
            table.HasCheckConstraint("CK_Notifications_RecipientRole", $"[RecipientRole] IN ({InList<RecipientRole>()})");
            table.HasCheckConstraint("CK_Notifications_Attempts", "[Attempts] >= 0");
            table.HasCheckConstraint("CK_Notifications_Deferrals", "[Deferrals] >= 0");
            table.HasCheckConstraint("CK_Notifications_SendBudgetStart", "[SendBudgetStart] >= 0 AND [SendBudgetStart] <= [Attempts]");
            table.HasCheckConstraint("CK_Notifications_TemplateVersion", "[TemplateVersion] >= 1");
            table.HasCheckConstraint("CK_Notifications_TemplateData", "ISJSON([TemplateData]) = 1");

            // A lease exists exactly while the notification is being processed.
            table.HasCheckConstraint(
                "CK_Notifications_Lease",
                "([Status] = 'Processing' AND [LeaseOwner] IS NOT NULL AND [LeaseUntil] IS NOT NULL)"
                + " OR ([Status] <> 'Processing' AND [LeaseOwner] IS NULL AND [LeaseUntil] IS NULL)");

            // A security email has no tenant, order or subject: it never shows in a customer's history.
            table.HasCheckConstraint(
                "CK_Notifications_SecurityShape",
                "[Category] <> 'Security' OR ([TenantId] IS NULL AND [OrderId] IS NULL AND [RecipientSubject] IS NULL)");

            // Codes are bounded, lower-case tokens, never a provider message.
            table.HasCheckConstraint("CK_Notifications_LastErrorCode", "[LastErrorCode] IS NULL OR [LastErrorCode] NOT LIKE '%[^a-z0-9-]%' COLLATE Latin1_General_100_BIN2");

            // Only a Sent notification carries its completion as an acceptance.
            table.HasCheckConstraint("CK_Notifications_SentAt", "([Status] = 'Sent' AND [SentAt] IS NOT NULL) OR ([Status] <> 'Sent' AND [SentAt] IS NULL)");
        });

        notification.HasKey(n => n.Id);
        notification.Property(n => n.Id).ValueGeneratedNever();
        notification.Property(n => n.Kind).HasMaxLength(32).IsUnicode(false).IsRequired();
        notification.Property(n => n.Category).HasMaxLength(32).IsUnicode(false).IsRequired();
        notification.Property(n => n.RecipientRole).HasMaxLength(16).IsUnicode(false).IsRequired();
        notification.Property(n => n.IdempotencyKey).HasMaxLength(IdempotencyKeys.MaxLength).IsUnicode(false).UseCollation(BinaryCollation).IsRequired();
        notification.Property(n => n.RequestFingerprint).HasColumnType("char(64)");
        notification.Property(n => n.CorrelationId).HasMaxLength(NotificationAggregate.MaxCorrelationLength).IsUnicode(false);
        notification.Property(n => n.CausationId).HasMaxLength(NotificationAggregate.MaxCorrelationLength).IsUnicode(false);
        notification.Property(n => n.RecipientSubject).HasMaxLength(NotificationAggregate.MaxSubjectLength).UseCollation(BinaryCollation);
        notification.Property(n => n.TemplateData).HasMaxLength(2000).IsRequired();
        notification.Property(n => n.Culture).HasMaxLength(NotificationAggregate.MaxCultureLength).IsUnicode(false).IsRequired();
        notification.Property(n => n.Status).HasConversion<string>().HasMaxLength(24).IsUnicode(false);
        notification.Property(n => n.LeaseOwner).HasMaxLength(NotificationAggregate.MaxLeaseOwnerLength).IsUnicode(false);
        notification.Property(n => n.LastErrorCode).HasMaxLength(NotificationAggregate.MaxCodeLength).IsUnicode(false);
        notification.Property(n => n.ProviderMessageId).HasMaxLength(NotificationAggregate.MaxProviderMessageIdLength).IsUnicode(false);
        notification.Property(n => n.RowVersion).HasColumnName(RowVersion).IsRowVersion();

        notification.HasIndex(n => n.IdempotencyKey).IsUnique().HasDatabaseName(IdempotencyKeyIndex);

        // The claim's two scans (ADR-040 section 4): due rows by due time, and crashed holders by lease end.
        notification.HasIndex(n => n.NextAttemptAt).HasDatabaseName(DueIndex).HasFilter("[Status] IN ('Pending', 'RetryScheduled')");
        notification.HasIndex(n => n.LeaseUntil).HasDatabaseName(LeaseIndex).HasFilter("[Status] = 'Processing'");

        // The operator's list and the gauge of notifications that need a person.
        notification.HasIndex(n => n.CreatedAt).HasDatabaseName(InterventionIndex).HasFilter("[Status] = 'RequiresIntervention'");

        // The customer's own history, newest first.
        notification
            .HasIndex(n => new { n.RecipientSubject, n.CreatedAt, n.Id })
            .IsDescending(false, true, true)
            .HasDatabaseName(HistoryIndex)
            .HasFilter("[RecipientSubject] IS NOT NULL");
    }

    private static void MapAttempts(ModelBuilder modelBuilder)
    {
        var attempt = modelBuilder.Entity<DeliveryAttemptRow>();
        attempt.ToTable("DeliveryAttempts", table =>
        {
            table.HasTrigger(AttemptsAppendOnlyTrigger);
            table.HasCheckConstraint("CK_DeliveryAttempts_Outcome", $"[Outcome] IN ({InList<AttemptOutcome>()})");
            table.HasCheckConstraint("CK_DeliveryAttempts_Number", "[Number] >= 1");
            table.HasCheckConstraint("CK_DeliveryAttempts_DurationMs", "[DurationMs] IS NULL OR [DurationMs] >= 0");
            table.HasCheckConstraint(
                "CK_DeliveryAttempts_Completion",
                "([Outcome] = 'InFlight' AND [CompletedAt] IS NULL) OR ([Outcome] <> 'InFlight' AND [CompletedAt] IS NOT NULL)");
        });

        attempt.HasKey(a => new { a.NotificationId, a.Number });
        attempt.Property(a => a.Number).ValueGeneratedNever();
        attempt.Property(a => a.Outcome).HasConversion<string>().HasMaxLength(24).IsUnicode(false);
        attempt.Property(a => a.ErrorCode).HasMaxLength(NotificationAggregate.MaxCodeLength).IsUnicode(false);
        attempt.Property(a => a.ProviderMessageId).HasMaxLength(NotificationAggregate.MaxProviderMessageIdLength).IsUnicode(false);

        // No cascade: a notification is never deleted, and the history is append-only.
        attempt.HasOne<NotificationRow>().WithMany().HasForeignKey(a => a.NotificationId).IsRequired().OnDelete(DeleteBehavior.Restrict);
    }

    private static void MapProtectedContents(ModelBuilder modelBuilder)
    {
        var content = modelBuilder.Entity<ProtectedContentRow>();
        content.ToTable("ProtectedContents", table =>
            table.HasCheckConstraint("CK_ProtectedContents_Ciphertext", $"DATALENGTH([Ciphertext]) BETWEEN 1 AND {ProtectedContentRow.MaxCiphertextBytes}"));
        content.HasKey(c => c.NotificationId);
        content.Property(c => c.NotificationId).ValueGeneratedNever();
        content.Property(c => c.Ciphertext).HasColumnType($"varbinary({ProtectedContentRow.MaxCiphertextBytes})").IsRequired();
        content.HasIndex(c => c.ExpiresAt).HasDatabaseName(ContentExpiryIndex);
        content.HasOne<NotificationRow>().WithOne().HasForeignKey<ProtectedContentRow>(c => c.NotificationId).IsRequired().OnDelete(DeleteBehavior.Restrict);
    }

    private static void MapPreferences(ModelBuilder modelBuilder)
    {
        var preference = modelBuilder.Entity<PreferenceRow>();
        preference.ToTable("NotificationPreferences", table =>
            table.HasCheckConstraint("CK_NotificationPreferences_Category", $"[Category] IN ({InList(OptionalCategories())})"));
        preference.HasKey(p => new { p.Subject, p.Category });
        preference.Property(p => p.Subject).HasMaxLength(NotificationAggregate.MaxSubjectLength).UseCollation(BinaryCollation);
        preference.Property(p => p.Category).HasMaxLength(32).IsUnicode(false);
        preference.Property(p => p.RowVersion).HasColumnName(RowVersion).IsRowVersion();
    }

    private static void MapPreferenceChanges(ModelBuilder modelBuilder)
    {
        var change = modelBuilder.Entity<PreferenceChangeRow>();
        change.ToTable("PreferenceChanges", table =>
        {
            table.HasTrigger(PreferenceChangesAppendOnlyTrigger);
            table.HasCheckConstraint("CK_PreferenceChanges_Category", $"[Category] IN ({InList(OptionalCategories())})");
            table.HasCheckConstraint("CK_PreferenceChanges_Changed", "[OldValue] <> [NewValue]");
        });

        // The key leads with the subject: a subject's version is the number of its rows, a range read of the clustered index.
        change.HasKey(c => new { c.Subject, c.Id });
        change.Property(c => c.Id).ValueGeneratedOnAdd();
        change.Property(c => c.Subject).HasMaxLength(NotificationAggregate.MaxSubjectLength).UseCollation(BinaryCollation);
        change.Property(c => c.Category).HasMaxLength(32).IsUnicode(false);
        change.Property(c => c.CorrelationId).HasMaxLength(NotificationAggregate.MaxCorrelationLength).IsUnicode(false);
    }

    /// <summary>Only an optional category can have a stored preference.</summary>
    private static IEnumerable<string> OptionalCategories() =>
        new[] { NotificationCategory.MerchantOrderActivity.ToString() };
}
