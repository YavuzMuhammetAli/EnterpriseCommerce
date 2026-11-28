using Microsoft.EntityFrameworkCore;

namespace EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;

/// <summary>
/// The processed-event record of the inbox (ADR-023 section 7, ADR-033 section 4): the consumer group applied the logical
/// fact <see cref="EventId"/>. Written only when the selected version of a fact is applied, in the same transaction as
/// the effect; <see cref="EventVersion"/> is diagnostic and never part of the key.
/// </summary>
public sealed class ProcessedEvent
{
    public const int ConsumerMaxLength = 128;
    public const int EventTypeMaxLength = 128;

    /// <summary>The consumer group, for example <c>order.inventory-reservations</c>.</summary>
    public string Consumer { get; init; } = string.Empty;

    /// <summary>The fact's identity: the envelope's <c>eventId</c>.</summary>
    public Guid EventId { get; init; }

    public string EventType { get; init; } = string.Empty;

    /// <summary>The selected version that was applied: diagnostic only.</summary>
    public int EventVersion { get; init; }

    public DateTimeOffset ProcessedAt { get; init; }
}

/// <summary>The EF Core mapping of the inbox table, for the consuming service's own <c>DbContext</c>.</summary>
public static class InboxModel
{
    public const string TableName = "ProcessedEvents";
    public const string ProcessedAtIndex = "IX_ProcessedEvents_Consumer_ProcessedAt";

    /// <summary>Maps <c>ProcessedEvents</c>: primary key (<c>Consumer</c>, <c>EventId</c>), no foreign key.</summary>
    public static ModelBuilder MapProcessedEvents(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<ProcessedEvent>(record =>
        {
            record.ToTable(TableName, table => table.HasCheckConstraint("CK_ProcessedEvents_EventVersion", "[EventVersion] >= 1"));
            record.HasKey(r => new { r.Consumer, r.EventId });
            record.Property(r => r.Consumer).HasMaxLength(ProcessedEvent.ConsumerMaxLength).IsUnicode(false);
            record.Property(r => r.EventType).HasMaxLength(ProcessedEvent.EventTypeMaxLength).IsUnicode(false);
            record.HasIndex(r => new { r.Consumer, r.ProcessedAt }).HasDatabaseName(ProcessedAtIndex);
        });
        return modelBuilder;
    }
}
