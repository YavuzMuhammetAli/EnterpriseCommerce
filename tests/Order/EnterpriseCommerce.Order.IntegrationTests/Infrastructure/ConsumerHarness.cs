using System.Text.Json;
using System.Text.Json.Nodes;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Order.Infrastructure.Messaging;
using EnterpriseCommerce.Order.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using Serilog.Events;

namespace EnterpriseCommerce.Order.IntegrationTests.Infrastructure;

/// <summary>
/// One consumer test's broker state on the class's SQL Server database: its own source topic (standing in for
/// <c>inventory.events</c>), dead-letter topic, Order events topic and consumer group. Processed-event records are keyed
/// by the group, and the test projection by the fact, so tests sharing a database never see each other's state.
/// </summary>
internal sealed class ConsumerHarness : IAsyncDisposable
{
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    private ConsumerHarness(OrderApiFixture fixture, KafkaTestTopic source, KafkaTestTopic deadLetters, KafkaTestTopic events)
    {
        Fixture = fixture;
        Source = source;
        DeadLetters = deadLetters;
        Events = events;
    }

    public OrderApiFixture Fixture { get; }

    public KafkaTestTopic Source { get; }

    public KafkaTestTopic DeadLetters { get; }

    public KafkaTestTopic Events { get; }

    public string GroupId { get; } = $"test.order.group.{Guid.NewGuid():N}";

    public static async Task<ConsumerHarness> CreateAsync(OrderApiFixture fixture, string purpose)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await fixture.Database.ExecuteAsync(TestFactHandler.CreateTableSql);

        // The class's tests share one database, and the relay publishes strictly in order and halts at a row it cannot
        // publish. A row an earlier test left pending (its host stopped first, or its topic is already deleted) could
        // otherwise block this test's own events behind it. Tests of one class run one after another, so nothing live
        // is discarded, and this test's rows are written after this point.
        await fixture.Database.ExecuteAsync("DELETE FROM OutboxMessages WHERE PublishedAt IS NULL");
        return new ConsumerHarness(
            fixture,
            await KafkaTestEnvironment.CreateTopicAsync($"{purpose}.source"),
            await KafkaTestEnvironment.CreateTopicAsync($"{purpose}.dlt"),
            await KafkaTestEnvironment.CreateTopicAsync($"{purpose}.events"));
    }

    /// <summary>
    /// Starts an Order host whose consumer reads <see cref="Source"/> as <see cref="GroupId"/>, with the given extra
    /// handlers, declarations (<c>Order:Consumer:Events</c>) and settings, and whose relay publishes to <see cref="Events"/>.
    /// </summary>
    public ConsumerHost Start(
        IEnumerable<IIntegrationEventHandler<OrderDbContext>>? handlers = null,
        IReadOnlyDictionary<string, (int[] Supported, int Preferred)>? declarations = null,
        IReadOnlyDictionary<string, string>? settings = null,
        string? groupId = null)
    {
        var logs = new CapturedLogs();
        var factory = Fixture.CreateFactory(builder =>
        {
            builder.UseSetting("Order:Kafka:BootstrapServers", KafkaTestEnvironment.BootstrapServers);
            builder.UseSetting("Order:Kafka:MessageTimeout", "00:00:10");
            builder.UseSetting("Order:Outbox:Topic", Events.Name);
            builder.UseSetting("Order:Outbox:PollInterval", "00:00:00.100");
            builder.UseSetting("Order:Outbox:MaxBackoff", "00:00:02");
            builder.UseSetting("Order:Consumer:Topic", Source.Name);
            builder.UseSetting("Order:Consumer:GroupId", groupId ?? GroupId);
            builder.UseSetting("Order:Consumer:DeadLetterTopic", DeadLetters.Name);
            builder.UseSetting("Order:Consumer:MaxProcessingAttempts", "3");
            builder.UseSetting("Order:Consumer:RetryInitialBackoff", "00:00:00.050");
            builder.UseSetting("Order:Consumer:RetryMaxBackoff", "00:00:00.200");

            // The second consumer reads payment.events by default: off unless a test configures it.
            builder.UseSetting("Order:PaymentConsumer:Enabled", "false");
            builder.UseSetting("Serilog:MinimumLevel:Override:EnterpriseCommerce.BuildingBlocks.Messaging", "Debug");
            foreach (var (eventType, (supported, preferred)) in declarations ?? new Dictionary<string, (int[], int)>())
            {
                for (var i = 0; i < supported.Length; i++)
                {
                    builder.UseSetting($"Order:Consumer:Events:{eventType}:SupportedVersions:{i}", supported[i].ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                builder.UseSetting($"Order:Consumer:Events:{eventType}:PreferredVersion", preferred.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            foreach (var (key, value) in settings ?? new Dictionary<string, string>())
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ILogEventSink>(logs);
                foreach (var handler in handlers ?? [])
                {
                    services.AddKeyedSingleton(OrderConsumer.Profile.Key, handler);
                }
            });
        });

        // The hosted consumer and relay start with the host.
        _ = factory.Services;
        return new ConsumerHost(factory, logs);
    }

    /// <summary>Publishes an envelope keyed by its tenant, with the producer's routing headers.</summary>
    public Task PublishAsync(JsonObject envelope, IReadOnlyDictionary<string, string>? headers = null)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var key = envelope["tenantId"]?.GetValue<string>() ?? envelope["aggregateId"]!.GetValue<string>();
        return Source.PublishAsync(key, envelope.ToJsonString(), headers ?? TestEvents.Headers(envelope));
    }

    /// <summary>The group's processed-event records: (event ID, event type, event version).</summary>
    public async Task<List<(Guid EventId, string EventType, int EventVersion)>> RecordsAsync()
    {
        var rows = new List<(Guid, string, int)>();
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(Fixture.Database.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EventId, EventType, EventVersion FROM ProcessedEvents WHERE Consumer = @consumer ORDER BY ProcessedAt, EventId";
        command.Parameters.AddWithValue("@consumer", GroupId);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            rows.Add((reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2)));
        }

        return rows;
    }

    /// <summary>The test projection's row of a fact, or <c>null</c>: (applied version, value).</summary>
    public async Task<(int AppliedVersion, string Value)?> ProjectionAsync(Guid factId)
    {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(Fixture.Database.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT AppliedVersion, Value FROM {TestFactHandler.ProjectionTable} WHERE FactId = @fact";
        command.Parameters.AddWithValue("@fact", factId);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        return await reader.ReadAsync(TestContext.Current.CancellationToken) ? (reader.GetInt32(0), reader.GetString(1)) : null;
    }

    /// <summary>The Order events the relay published for one order, in topic order.</summary>
    public IReadOnlyList<JsonElement> OrderEvents(Guid orderId, int atLeast)
    {
        var id = orderId.ToString("D");
        bool Mine(Confluent.Kafka.ConsumeResult<string, byte[]> message) =>
            JsonDocument.Parse(message.Message.Value).RootElement.GetProperty("aggregateId").GetString() == id;
        return [.. Events.ReadUntil(messages => messages.Count(Mine) >= atLeast, Deadline)
            .Where(Mine)
            .Select(message => JsonDocument.Parse(message.Message.Value).RootElement.Clone())];
    }

    public async ValueTask DisposeAsync()
    {
        await Source.DisposeAsync();
        await DeadLetters.DisposeAsync();
        await Events.DisposeAsync();
    }
}

/// <summary>A running Order host with its consumer, and the consumer's log of how each message finished.</summary>
internal sealed class ConsumerHost(WebApplicationFactory<Program> factory, CapturedLogs logs) : IAsyncDisposable
{
    /// <summary>The log event IDs of KafkaInboxConsumer that finish a message (exactly one per message).</summary>
    public const int UnsupportedType = 3356;
    public const int UnsupportedVersion = 3357;
    public const int NotSelected = 3358;
    public const int Finished = 3359;
    public const int Transient = 3360;
    public const int ProcessingFailed = 3361;
    public const int DeadLettered = 3362;

    private static readonly int[] FinishingIds = [UnsupportedType, UnsupportedVersion, NotSelected, Finished, DeadLettered];

    public WebApplicationFactory<Program> Factory { get; } = factory;

    public CapturedLogs Logs { get; } = logs;

    /// <summary>How many messages this host's consumer finished.</summary>
    public int FinishedCount => Count(FinishingIds);

    /// <summary>The count of log events with one of the IDs.</summary>
    public int Count(params int[] eventIds) => Logs.Events.Count(logEvent => IdOf(logEvent) is { } id && eventIds.Contains(id));

    /// <summary>The applied and duplicate outcomes of selected facts: (applied, duplicate).</summary>
    public (int Applied, int Duplicate) Outcomes()
    {
        var finished = Logs.Events.Where(logEvent => IdOf(logEvent) == Finished).Select(logEvent => Scalar(logEvent, "Outcome")).ToList();
        return (finished.Count(outcome => outcome == "Applied"), finished.Count(outcome => outcome == "Duplicate"));
    }

    /// <summary>The effects the handlers reported for one event (from the applied log).</summary>
    public IReadOnlyList<string> EffectsOf(Guid eventId) =>
        [.. Logs.Events.Where(logEvent => IdOf(logEvent) == Finished && Scalar(logEvent, "IntegrationEventId") == eventId.ToString("D")).Select(logEvent => Scalar(logEvent, "Effect")!)];

    /// <summary>The counts that must not depend on arrival order: (applied, not selected, duplicate).</summary>
    public (int Applied, int NotSelected, int Duplicate) Counts()
    {
        var (applied, duplicate) = Outcomes();
        return (applied, Count(NotSelected), duplicate);
    }

    public Task WaitFinishedAsync(int count) =>
        Eventually.TrueAsync(() => Task.FromResult(FinishedCount >= count), ConsumerHarness.Deadline, $"the consumer finishes {count} messages (finished {FinishedCount})");

    public async ValueTask DisposeAsync() => await Factory.DisposeAsync();

    private static int? IdOf(LogEvent logEvent) =>
        logEvent.Properties.TryGetValue("EventId", out var value)
        && value is StructureValue structure
        && structure.Properties.FirstOrDefault(property => property.Name == "Id")?.Value is ScalarValue { Value: int id }
            ? id
            : null;

    private static string? Scalar(LogEvent logEvent, string name) =>
        logEvent.Properties.TryGetValue(name, out var value) && value is ScalarValue scalar ? scalar.Value?.ToString() : null;
}
