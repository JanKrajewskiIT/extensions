using System.Diagnostics;
using System.Globalization;
using Confluent.Kafka.Admin;
using Confluent.Kafka.Common.Config;
using Confluent.Kafka.Common.Errors;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Extensions.Messaging;

public sealed class KafkaTopologyService(KafkaTopicCatalog catalog, IOptions<KafkaOptions> kafkaOptions,
	IOptions<KafkaTopologyOptions> topologyOptions, ILogger<KafkaTopologyService> logger) : IHostedService
{
	public async Task StartAsync(CancellationToken cancellationToken)
	{
		var options = topologyOptions.Value;
		if (!options.Enabled)
		{
			return;
		}

		using var admin = Admin.Create(KafkaClientConfiguration.Create(kafkaOptions.Value));
		Dictionary<string, string> configuration = new()
		{
			["cleanup.policy"] = "delete",
			["unclean.leader.election.enable"] = "false",
			["min.insync.replicas"] = options.MinimumInSyncReplicas.ToString(CultureInfo.InvariantCulture),
			["retention.ms"] = checked((long)options.Retention.TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
			["retention.bytes"] = options.RetentionBytesPerPartition.ToString(CultureInfo.InvariantCulture),
		};
		var topics = catalog.Snapshot();
		var existing = admin.ListTopics(new ListTopicsOptions().TimeoutMs(checked((int)options.RequestTimeout.TotalMilliseconds)))
			.Names().Get(cancellationToken);
		foreach (var topic in topics)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (!existing.Contains(topic, StringComparer.Ordinal))
			{
				if (!options.CreateMissing)
				{
					throw new InvalidOperationException($"Kafka topic '{topic}' is missing and Kafka:Topology:CreateMissing is disabled.");
				}

				try
				{
					var newTopic = new NewTopic(topic, options.Partitions, checked(options.ReplicationFactor));
					_ = newTopic.Configs(configuration);
					admin.CreateTopics([newTopic], new CreateTopicsOptions()
						.TimeoutMs(checked((int)options.RequestTimeout.TotalMilliseconds))).All().Get(cancellationToken);
				}
				catch (Confluent.Kafka.Common.Errors.TopicExistsException)
				{
					MessagingLog.TopicConcurrentlyProvisioned(logger, topic);
				}
			}

			var description = await WaitForTopicAsync(admin, topic, options.RequestTimeout, cancellationToken);
			var partitions = description.Partitions();
			if (partitions.Count != options.Partitions || partitions.Any(partition => partition.Replicas().Count != options.ReplicationFactor))
			{
				var replicas = string.Join(", ", partitions.Select(partition => $"{partition.Partition()}:{partition.Replicas().Count}"));
				throw new InvalidOperationException($"Kafka topic '{topic}' differs from Kafka:Topology: " +
					$"expected {options.Partitions} partitions and replication factor {options.ReplicationFactor}; " +
					$"actual {partitions.Count} partitions, replicas by partition [{replicas}]. " +
					"Align the configured contract or explicitly migrate the existing topic; startup does not repartition stored messages.");
			}

			var resource = new ConfigResource(ConfigResourceType.TOPIC, topic);
			var descriptions = admin.DescribeConfigs([resource], new DescribeConfigsOptions()
				.TimeoutMs(checked((int)options.RequestTimeout.TotalMilliseconds)));
			var actual = descriptions.Values()[resource].Get(cancellationToken);
			var actualEntries = actual.Entries().ToDictionary(value => value.Name(), StringComparer.Ordinal);
			var differences = configuration.Select(setting => new
			{
				setting.Key,
				Expected = setting.Value,
				Actual = actualEntries.TryGetValue(setting.Key, out var entry) ? entry.Value() : null,
			}).Where(setting => setting.Expected != setting.Actual).ToArray();
			if (differences.Length > 0)
			{
				var details = string.Join("; ", differences.Select(setting =>
					$"{setting.Key}: expected '{setting.Expected}', actual '{setting.Actual ?? "<missing>"}'"));
				throw new InvalidOperationException($"Kafka topic '{topic}' durability or retention differs from Kafka:Topology. {details}.");
			}
		}

		MessagingLog.TopologyReady(logger, topics.Length);
	}

	public Task StopAsync(CancellationToken cancellationToken)
	{
		return Task.CompletedTask;
	}

	private static async Task<TopicDescription> WaitForTopicAsync(IAdmin admin, string topic,
		TimeSpan timeout, CancellationToken cancellationToken)
	{
		var elapsed = Stopwatch.StartNew();
		while (elapsed.Elapsed < timeout)
		{
			cancellationToken.ThrowIfCancellationRequested();
			try
			{
				var result = admin.DescribeTopics([topic], new DescribeTopicsOptions()
					.TimeoutMs(Math.Max(1, checked((int)(timeout - elapsed.Elapsed).TotalMilliseconds))));
				var topicFutures = result.TopicNameValues()
					?? throw new InvalidOperationException("Kafka returned no topic descriptions.");
				var description = topicFutures.GetValueOrDefault(topic)
					?? throw new InvalidOperationException($"Kafka returned no description future for topic '{topic}'.");
				var topicDescription = description.Get(cancellationToken)
					?? throw new InvalidOperationException($"Kafka returned no description for topic '{topic}'.");
				var partitions = topicDescription.Partitions();
				if (partitions.Count > 0 && partitions.All(partition => partition.Leader() is { } leader &&
					leader.Id() >= 0 && partition.Replicas().Count > 0))
				{
					return topicDescription;
				}
			}
			catch (Exception exception) when (exception is UnknownTopicOrPartitionException or LeaderNotAvailableException)
			{
			}

			var remaining = timeout - elapsed.Elapsed;
			if (remaining > TimeSpan.Zero)
			{
				await Task.Delay(remaining < TimeSpan.FromMilliseconds(250) ? remaining : TimeSpan.FromMilliseconds(250), cancellationToken);
			}
		}

		cancellationToken.ThrowIfCancellationRequested();
		throw new System.TimeoutException($"Kafka topic '{topic}' metadata did not become ready within {timeout}.");
	}
}
