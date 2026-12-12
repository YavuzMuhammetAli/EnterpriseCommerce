using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;

namespace EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;

/// <summary>
/// The real Kafka broker of the integration tests. <c>EC_TEST_KAFKA</c> names its bootstrap servers (for example
/// <c>127.0.0.1:9094</c> with the Compose <c>kafka</c> profile). Every test creates its own topics with AdminClient and
/// deletes them afterwards; the broker never creates one by itself.
/// </summary>
public static class KafkaTestEnvironment
{
    public const string ServerVariable = "EC_TEST_KAFKA";
    public const string RestartContainerVariable = "EC_TEST_KAFKA_RESTART_CONTAINER";

    public static string? BootstrapServers => Environment.GetEnvironmentVariable(ServerVariable) is { Length: > 0 } value ? value : null;

    /// <summary>Skips the calling test without a broker, or fails it when infrastructure tests are required.</summary>
    public static void RequireAvailable()
    {
        if (BootstrapServers is null)
        {
            Infra.SkipOrFail($"Kafka integration test: set {ServerVariable} to the bootstrap servers of a Kafka broker (docker compose --profile kafka).");
        }
    }

    /// <summary>Runs <c>docker</c> against the broker's container (the outage test) and asserts success.</summary>
    public static async Task DockerAsync(string command, string container)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("docker", [command, container]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, $"docker {command} {container} failed: {await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken)}");
    }

    /// <summary>The broker's container name for the outage test; skips the test without one, or fails it when infrastructure tests are required.</summary>
    public static string RequireRestartableBroker()
    {
        RequireAvailable();
        if (Environment.GetEnvironmentVariable(RestartContainerVariable) is { Length: > 0 } container)
        {
            return container;
        }

        Infra.SkipOrFail($"Kafka outage test: set {RestartContainerVariable} to the broker's container name (enterprisecommerce-kafka-1 with Compose).");
        return string.Empty;
    }

    public static async Task<KafkaTestTopic> CreateTopicAsync(string purpose, int partitions = 3)
    {
        var name = $"test.notification.{purpose}.{Guid.NewGuid():N}";
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = BootstrapServers }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = name, NumPartitions = partitions, ReplicationFactor = 1 }]);
        return new KafkaTestTopic(name, partitions);
    }

    /// <summary>Moves a stopped group's committed offsets of the topic back to the beginning: the documented gap replay.</summary>
    public static async Task ResetToEarliestAsync(string groupId, KafkaTestTopic topic)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = BootstrapServers }).Build();
        await admin.AlterConsumerGroupOffsetsAsync(
        [
            new ConsumerGroupTopicPartitionOffsets(groupId, [.. Enumerable.Range(0, topic.Partitions).Select(partition => new TopicPartitionOffset(topic.Name, partition, 0))]),
        ]);
    }

    /// <summary>The group's committed offset sum on the topic: how far the consumer acknowledged.</summary>
    public static async Task<long> CommittedAsync(string groupId, KafkaTestTopic topic)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = BootstrapServers }).Build();
        var result = await admin.ListConsumerGroupOffsetsAsync(
        [
            new ConsumerGroupTopicPartitions(groupId, [.. Enumerable.Range(0, topic.Partitions).Select(partition => new TopicPartition(topic.Name, partition))]),
        ]);
        return result.Single().Partitions.Sum(partition => Math.Max(0, partition.Offset.Value));
    }
}

/// <summary>A test's own topic: it publishes envelopes and reads every partition from the beginning.</summary>
public sealed class KafkaTestTopic(string name, int partitions) : IAsyncDisposable
{
    private IProducer<string, byte[]>? _producer;

    public string Name { get; } = name;

    public int Partitions { get; } = partitions;

    /// <summary>Publishes an envelope as the producers do: the tenant key, the JSON bytes and the routing headers.</summary>
    public async Task PublishAsync(string key, string envelope, IReadOnlyDictionary<string, string>? headers = null)
    {
        _producer ??= new ProducerBuilder<string, byte[]>(new ProducerConfig { BootstrapServers = KafkaTestEnvironment.BootstrapServers, Acks = Acks.All }).Build();
        var kafkaHeaders = new Headers();
        foreach (var (header, value) in headers ?? new Dictionary<string, string>())
        {
            kafkaHeaders.Add(header, Encoding.UTF8.GetBytes(value));
        }

        await _producer.ProduceAsync(Name, new Message<string, byte[]> { Key = key, Value = Encoding.UTF8.GetBytes(envelope), Headers = kafkaHeaders }, TestContext.Current.CancellationToken);
    }

    /// <summary>Reads until <paramref name="done"/> holds for everything read so far, or fails at the deadline.</summary>
    public IReadOnlyList<ConsumeResult<string, byte[]>> ReadUntil(Func<IReadOnlyList<ConsumeResult<string, byte[]>>, bool> done, TimeSpan deadline)
    {
        using var consumer = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
        {
            BootstrapServers = KafkaTestEnvironment.BootstrapServers,
            GroupId = $"test-reader-{Guid.NewGuid():N}",
            EnableAutoCommit = false,
            EnablePartitionEof = false,
        }).Build();
        consumer.Assign(Enumerable.Range(0, Partitions).Select(partition => new TopicPartitionOffset(Name, partition, Offset.Beginning)));

        var messages = new List<ConsumeResult<string, byte[]>>();
        var expires = DateTimeOffset.UtcNow + deadline;
        while (!done(messages))
        {
            if (DateTimeOffset.UtcNow >= expires)
            {
                Assert.Fail($"Topic {Name}: the expected messages did not arrive within {deadline}; read {messages.Count}.");
            }

            if (consumer.Consume(TimeSpan.FromMilliseconds(250)) is { Message: not null } result)
            {
                messages.Add(result);
            }
        }

        consumer.Close();
        return messages;
    }

    public async ValueTask DisposeAsync()
    {
        _producer?.Dispose();
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = KafkaTestEnvironment.BootstrapServers }).Build();
        try
        {
            await admin.DeleteTopicsAsync([Name]);
        }
        catch (DeleteTopicsException)
        {
            // Best effort: a topic the test could not create, or one already gone.
        }
    }
}
