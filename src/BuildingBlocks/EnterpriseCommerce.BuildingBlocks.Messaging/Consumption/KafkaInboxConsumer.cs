using System.Globalization;
using System.Text;
using Confluent.Kafka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;

/// <summary>
/// The inbox consumer of one topic and consumer group (ADR-023 section 7, ADR-033 sections 4 and 5), with
/// Confluent.Kafka. One loop processes every assigned partition sequentially; an offset is stored only after its message
/// is finished, and the client commits stored offsets in the background and on close.
/// </summary>
/// <remarks>
/// <para>How each message finishes:</para>
/// <list type="bullet">
/// <item>An envelope or payload that the schema refuses, a header that disagrees with the body, or an
/// <c>eventVersion</c> missing from <c>publishedVersions</c>: dead-lettered at once (a producer defect).</item>
/// <item>An event type the consumer does not handle, or a fact with no version in common with the supported set:
/// acknowledged without a record and logged; never a failure, and replayable after an upgrade.</item>
/// <item>A supported version that is not the fact's selected version: acknowledged without a record.</item>
/// <item>The selected version: applied with its record in one transaction; a duplicate rolls back and is acknowledged.</item>
/// <item>A transient SQL Server failure: retried with capped backoff while the partition waits, never dead-lettered.</item>
/// <item>A deterministic processing failure: retried, then dead-lettered after <see cref="InboxConsumerOptions.MaxProcessingAttempts"/>
/// with the reason <c>processing-failed</c>.</item>
/// </list>
/// <para>
/// A message whose dead letter cannot be written is not acknowledged: it is retried. On shutdown the message in progress
/// finishes, then the consumer closes and commits its stored offsets.
/// </para>
/// </remarks>
public sealed partial class KafkaInboxConsumer<TContext>(
    InboxConsumerOptions options,
    IOptions<KafkaOptions> kafka,
    InboxConsumerProfile profile,
    IEnumerable<IIntegrationEventHandler<TContext>> handlers,
    SqlInboxStore<TContext> store,
    InboxConsumerState state,
    TimeProvider time,
    ILogger<KafkaInboxConsumer<TContext>> logger) : BackgroundService
    where TContext : DbContext
{
    public const string ReasonHeader = "dlt-reason";

    private readonly InboxConsumerMetrics _metrics = InboxConsumerMetrics.For(profile.MeterName);
    private readonly Dictionary<(string Producer, string EventType), IIntegrationEventHandler<TContext>> _handlers =
        handlers.ToDictionary(handler => (handler.Producer, handler.EventType));

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _metrics.Observe(state);
        var settings = options;
        if (!settings.Enabled || !kafka.Value.IsConfigured)
        {
            state.Disabled();
            LogDisabled(logger, settings.Topic, settings.GroupId);
            return Task.CompletedTask;
        }

        // Consume blocks: the loop runs on a thread of its own, never on a request thread.
        return Task.Factory.StartNew(() => RunAsync(settings, stoppingToken), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
    }

    private async Task RunAsync(InboxConsumerOptions settings, CancellationToken stoppingToken)
    {
        // A service may run several consumers (ADR-036 section 4): every log event names its group.
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["ConsumerGroup"] = settings.GroupId });
        var declarations = Declarations(settings);
        using var consumer = new ConsumerBuilder<byte[]?, byte[]>(ConsumerConfig(settings))
            .SetErrorHandler((_, error) => LogBrokerError(logger, error.Code.ToString(), error.IsFatal))
            .SetPartitionsAssignedHandler((_, partitions) => LogAssigned(logger, partitions.Count))
            .SetPartitionsRevokedHandler((_, partitions) => LogRevoked(logger, partitions.Count))
            .Build();
        using var deadLetters = new ProducerBuilder<byte[]?, byte[]>(KafkaOutboxPublisher.ProducerConfig(kafka.Value, profile.KafkaClientId + "-dlt")).Build();
        consumer.Subscribe(settings.Topic);
        state.Started();
        LogStarted(logger, settings.Topic, settings.GroupId);

        var failures = new Dictionary<TopicPartitionOffset, int>();
        var nextCleanupAt = time.GetUtcNow();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                ConsumeResult<byte[]?, byte[]>? result;
                try
                {
                    result = consumer.Consume(TimeSpan.FromMilliseconds(500));
                }
                catch (ConsumeException exception)
                {
                    LogConsumeFailed(logger, exception.Error.Code.ToString());
                    await DelayAsync(settings.RetryInitialBackoff, stoppingToken);
                    continue;
                }

                state.Polled(Lag(consumer));
                if (time.GetUtcNow() >= nextCleanupAt)
                {
                    await CleanupAsync(settings, stoppingToken);
                    nextCleanupAt = time.GetUtcNow() + settings.CleanupInterval;
                }

                if (result?.Message is null)
                {
                    continue;
                }

                // The message in progress finishes even when the host stops: its outcome is never cut in half.
                var finished = await HandleAsync(result, settings, declarations, deadLetters, failures, CancellationToken.None);
                if (finished is null)
                {
                    consumer.StoreOffset(result);
                    failures.Remove(result.TopicPartitionOffset);
                    state.Recovered();
                    continue;
                }

                // Not finished: the same message is delivered again by the next poll, after the backoff.
                consumer.Seek(result.TopicPartitionOffset);
                state.Retrying(time.GetUtcNow() + finished.Value, "retrying");
                await DelayAsync(finished.Value, stoppingToken);
            }
        }
        finally
        {
            state.Stopped();
            try
            {
                consumer.Close();
            }
            catch (KafkaException exception)
            {
                LogConsumeFailed(logger, exception.Error.Code.ToString());
            }
        }
    }

    /// <summary>Finishes one message; <c>null</c> when it is finished, otherwise the delay before it is retried.</summary>
    private async Task<TimeSpan?> HandleAsync(
        ConsumeResult<byte[]?, byte[]> result,
        InboxConsumerOptions settings,
        IReadOnlyDictionary<IIntegrationEventHandler<TContext>, (IReadOnlySet<int> Supported, int Preferred)> declarations,
        IProducer<byte[]?, byte[]> deadLetters,
        Dictionary<TopicPartitionOffset, int> failures,
        CancellationToken cancellationToken)
    {
        var headers = EnvelopeReader.Headers(result.Message.Headers?.Select(header => (header.Key, header.GetValueBytes())) ?? []);
        if (!EnvelopeReader.TryRead(result.Message.Value, headers, out var envelope, out var malformed))
        {
            return await DeadLetterAsync(result, malformed!, deadLetters, settings, cancellationToken);
        }

        if (!_handlers.TryGetValue((envelope!.Producer, envelope.EventType), out var handler))
        {
            Count("unsupported_type", "other");
            LogUnsupportedType(logger, envelope.EventId, envelope.Producer, envelope.EventType);
            return null;
        }

        var (supported, preferred) = declarations[handler];
        var selected = VersionSelector.Select(supported, preferred, envelope.PublishedVersions);
        if (selected is null)
        {
            Count("unsupported_version", envelope.EventType);
            LogUnsupportedVersion(logger, envelope.EventId, envelope.EventType, envelope.EventVersion);
            return null;
        }

        if (selected != envelope.EventVersion)
        {
            Count("not_selected", envelope.EventType);
            LogNotSelected(logger, envelope.EventId, envelope.EventType, envelope.EventVersion, selected.Value);
            return null;
        }

        if (handler.Validate(envelope, envelope.EventVersion) is { } invalid)
        {
            return await DeadLetterAsync(result, invalid, deadLetters, settings, cancellationToken);
        }

        try
        {
            var (outcome, effect) = await store.ApplyAsync(new ConsumedFact(envelope, settings.GroupId), handler, cancellationToken);
            Count(outcome == InboxResult.Applied ? "applied" : "duplicate", envelope.EventType);
            LogApplied(logger, envelope.EventId, envelope.EventType, envelope.EventVersion, outcome.ToString(), effect, envelope.CorrelationId);
            return null;
        }
        catch (TransientInboxException exception)
        {
            var attempt = failures[result.TopicPartitionOffset] = failures.GetValueOrDefault(result.TopicPartitionOffset) + 1;
            _metrics.Retries.Add(1, new KeyValuePair<string, object?>("kind", "transient"));
            LogTransient(logger, exception.InnerException?.GetType().Name ?? "unknown", envelope.EventId, attempt);
            return Backoff(settings, attempt);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var attempt = failures[result.TopicPartitionOffset] = failures.GetValueOrDefault(result.TopicPartitionOffset) + 1;
            LogProcessingFailed(logger, exception, envelope.EventId, attempt, settings.MaxProcessingAttempts);
            if (attempt < settings.MaxProcessingAttempts)
            {
                _metrics.Retries.Add(1, new KeyValuePair<string, object?>("kind", "processing"));
                return Backoff(settings, attempt);
            }

            return await DeadLetterAsync(result, "processing-failed", deadLetters, settings, cancellationToken);
        }
    }

    /// <summary>
    /// Writes the message to the dead-letter topic with its original key, bytes and headers, plus the reason and source;
    /// <c>null</c> (finished) once the broker acknowledged it, otherwise the delay before the message is retried.
    /// </summary>
    private async Task<TimeSpan?> DeadLetterAsync(ConsumeResult<byte[]?, byte[]> result, string reason, IProducer<byte[]?, byte[]> deadLetters, InboxConsumerOptions settings, CancellationToken cancellationToken)
    {
        var headers = new Headers();
        foreach (var header in result.Message.Headers ?? [])
        {
            headers.Add(header.Key, header.GetValueBytes());
        }

        headers.Add(ReasonHeader, Encoding.UTF8.GetBytes(reason));
        headers.Add("dlt-consumer", Encoding.UTF8.GetBytes(settings.GroupId));
        headers.Add("dlt-source-topic", Encoding.UTF8.GetBytes(result.Topic));
        headers.Add("dlt-source-partition", Encoding.UTF8.GetBytes(result.Partition.Value.ToString(CultureInfo.InvariantCulture)));
        headers.Add("dlt-source-offset", Encoding.UTF8.GetBytes(result.Offset.Value.ToString(CultureInfo.InvariantCulture)));
        try
        {
            await deadLetters.ProduceAsync(settings.EffectiveDeadLetterTopic, new Message<byte[]?, byte[]> { Key = result.Message.Key, Value = result.Message.Value, Headers = headers }, cancellationToken);
        }
        catch (KafkaException exception)
        {
            _metrics.Retries.Add(1, new KeyValuePair<string, object?>("kind", "dead_letter"));
            LogDeadLetterFailed(logger, exception.Error.Code.ToString(), result.Topic, result.Partition.Value, result.Offset.Value);
            return settings.RetryMaxBackoff;
        }

        var kind = reason.Split(':')[0];
        _metrics.DeadLettered.Add(1, new KeyValuePair<string, object?>("reason", kind));
        Count("dead_lettered", "other");
        LogDeadLettered(logger, reason, result.Topic, result.Partition.Value, result.Offset.Value);
        return null;
    }

    private async Task CleanupAsync(InboxConsumerOptions settings, CancellationToken cancellationToken)
    {
        try
        {
            var deleted = await store.CleanupAsync(settings.GroupId, settings.ProcessedEventRetention, settings.CleanupBatchSize, cancellationToken);
            if (deleted > 0)
            {
                LogCleanedUp(logger, deleted);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogCleanupFailed(logger, exception.GetType().Name);
        }
    }

    private IReadOnlyDictionary<IIntegrationEventHandler<TContext>, (IReadOnlySet<int> Supported, int Preferred)> Declarations(InboxConsumerOptions settings) =>
        _handlers.Values.ToDictionary(
            handler => handler,
            handler =>
            {
                var declared = settings.Events.GetValueOrDefault(handler.EventType);
                IReadOnlySet<int> supported = declared is { SupportedVersions.Length: > 0 } ? declared.SupportedVersions.ToHashSet() : handler.ImplementedVersions;
                return (supported, declared?.PreferredVersion ?? handler.DefaultPreferredVersion);
            });

    private ConsumerConfig ConsumerConfig(InboxConsumerOptions settings) => new(KafkaOutboxPublisher.ClientConfig(kafka.Value, profile.KafkaClientId))
    {
        GroupId = settings.GroupId,

        // Offsets are stored only after a message is finished (ADR-023 section 7); the client commits stored offsets.
        EnableAutoCommit = true,
        EnableAutoOffsetStore = false,
        AutoOffsetReset = AutoOffsetReset.Earliest,
        IsolationLevel = IsolationLevel.ReadCommitted,
        AllowAutoCreateTopics = false,
        EnablePartitionEof = false,
    };

    private long Lag(IConsumer<byte[]?, byte[]> consumer)
    {
        long lag = 0;
        foreach (var partition in consumer.Assignment)
        {
            var watermarks = consumer.GetWatermarkOffsets(partition);
            var position = consumer.Position(partition);
            if (watermarks.High.Value >= 0 && position.Value >= 0)
            {
                lag += Math.Max(0, watermarks.High.Value - position.Value);
            }
        }

        return lag;
    }

    private static TimeSpan Backoff(InboxConsumerOptions settings, int attempt)
    {
        var delay = Math.Min(settings.RetryInitialBackoff.TotalMilliseconds * Math.Pow(2, Math.Clamp(attempt - 1, 0, 20)), settings.RetryMaxBackoff.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(delay * (0.8 + (0.4 * Random.Shared.NextDouble())));
    }

    private async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, time, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Stopping: the loop ends at its next check.
        }
    }

    private void Count(string outcome, string eventType) =>
        _metrics.Messages.Add(1, new KeyValuePair<string, object?>("outcome", outcome), new KeyValuePair<string, object?>("event_type", _handlers.Keys.Any(key => key.EventType == eventType) ? eventType : "other"));

    [LoggerMessage(EventId = 3350, Level = LogLevel.Warning, Message = "The inbox consumer of {Topic} ({GroupId}) is disabled: no Kafka BootstrapServers is configured (Development only), or it is turned off")]
    private static partial void LogDisabled(ILogger logger, string topic, string groupId);

    [LoggerMessage(EventId = 3351, Level = LogLevel.Information, Message = "The inbox consumer subscribed to {Topic} as {GroupId}")]
    private static partial void LogStarted(ILogger logger, string topic, string groupId);

    [LoggerMessage(EventId = 3352, Level = LogLevel.Information, Message = "The inbox consumer was assigned {Count} partitions")]
    private static partial void LogAssigned(ILogger logger, int count);

    [LoggerMessage(EventId = 3353, Level = LogLevel.Information, Message = "The inbox consumer's {Count} partitions were revoked")]
    private static partial void LogRevoked(ILogger logger, int count);

    [LoggerMessage(EventId = 3354, Level = LogLevel.Debug, Message = "Kafka consumer reported {ErrorCode} (fatal: {IsFatal}); the client retries the connection")]
    private static partial void LogBrokerError(ILogger logger, string errorCode, bool isFatal);

    [LoggerMessage(EventId = 3355, Level = LogLevel.Warning, Message = "Consuming failed ({ErrorCode}); retrying after the backoff")]
    private static partial void LogConsumeFailed(ILogger logger, string errorCode);

    [LoggerMessage(EventId = 3356, Level = LogLevel.Debug, Message = "Event {IntegrationEventId} of {Producer} {EventType} is not handled by this consumer: acknowledged without a record")]
    private static partial void LogUnsupportedType(ILogger logger, Guid integrationEventId, string producer, string eventType);

    [LoggerMessage(EventId = 3357, Level = LogLevel.Information, Message = "Event {IntegrationEventId} ({EventType} v{EventVersion}) has no supported version: acknowledged without a record, replayable after an upgrade")]
    private static partial void LogUnsupportedVersion(ILogger logger, Guid integrationEventId, string eventType, int eventVersion);

    [LoggerMessage(EventId = 3358, Level = LogLevel.Information, Message = "Event {IntegrationEventId} ({EventType} v{EventVersion}) is not the selected version v{SelectedVersion}: acknowledged without a record")]
    private static partial void LogNotSelected(ILogger logger, Guid integrationEventId, string eventType, int eventVersion, int selectedVersion);

    [LoggerMessage(EventId = 3359, Level = LogLevel.Debug, Message = "Event {IntegrationEventId} ({EventType} v{EventVersion}): {Outcome}, effect {Effect} (correlation {CorrelationId})")]
    private static partial void LogApplied(ILogger logger, Guid integrationEventId, string eventType, int eventVersion, string outcome, string effect, string correlationId);

    [LoggerMessage(EventId = 3360, Level = LogLevel.Warning, Message = "Event {IntegrationEventId} could not be applied ({ExceptionType}), attempt {Attempt}: the partition waits and retries")]
    private static partial void LogTransient(ILogger logger, string exceptionType, Guid integrationEventId, int attempt);

    [LoggerMessage(EventId = 3361, Level = LogLevel.Error, Message = "Event {IntegrationEventId} failed to process, attempt {Attempt} of {MaxAttempts}")]
    private static partial void LogProcessingFailed(ILogger logger, Exception exception, Guid integrationEventId, int attempt, int maxAttempts);

    [LoggerMessage(EventId = 3362, Level = LogLevel.Warning, Message = "A message was dead-lettered ({Reason}) from {Topic} partition {Partition} offset {Offset}")]
    private static partial void LogDeadLettered(ILogger logger, string reason, string topic, int partition, long offset);

    [LoggerMessage(EventId = 3363, Level = LogLevel.Error, Message = "The dead letter could not be written ({ErrorCode}) for {Topic} partition {Partition} offset {Offset}: the message is retried")]
    private static partial void LogDeadLetterFailed(ILogger logger, string errorCode, string topic, int partition, long offset);

    [LoggerMessage(EventId = 3364, Level = LogLevel.Information, Message = "Deleted {Count} processed-event records past their retention")]
    private static partial void LogCleanedUp(ILogger logger, int count);

    [LoggerMessage(EventId = 3365, Level = LogLevel.Warning, Message = "The processed-event cleanup failed ({ExceptionType}); it runs again later")]
    private static partial void LogCleanupFailed(ILogger logger, string exceptionType);
}
