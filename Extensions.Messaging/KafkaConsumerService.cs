using System.Collections.Concurrent;
using Confluent.Kafka.Admin;
using Confluent.Kafka.Common;
using Confluent.Kafka.Consumer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Extensions.Messaging;

public sealed class KafkaConsumerService<TMessage> : BackgroundService where TMessage : notnull
{
	private const int MaximumTelemetryPartitionsPerPoll = 16;
	private static readonly TimeSpan telemetryInterval = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan telemetryRequestTimeout = TimeSpan.FromSeconds(2);
	private readonly IServiceScopeFactory scopes;
	private readonly IMessageCodec<TMessage> codec;
	private readonly IMessageDeliveryPolicy<TMessage> policy;
	private readonly IOptions<KafkaOptions> kafkaOptions;
	private readonly IOptions<KafkaSubscriptionOptions> subscriptionOptions;
	private readonly TimeProvider clock;
	private readonly ILogger<KafkaConsumerService<TMessage>> logger;

	public KafkaConsumerService(IServiceScopeFactory scopes, IMessageCodec<TMessage> codec,
		IMessageDeliveryPolicy<TMessage> policy, IOptions<KafkaOptions> kafkaOptions,
		IOptions<KafkaSubscriptionOptions> subscriptionOptions, TimeProvider clock,
		ILogger<KafkaConsumerService<TMessage>> logger)
	{
		this.scopes = scopes;
		this.codec = codec;
		this.policy = policy;
		this.kafkaOptions = kafkaOptions;
		this.subscriptionOptions = subscriptionOptions;
		this.clock = clock;
		this.logger = logger;
		if (!subscriptionOptions.Value.HasValidProcessingPolicy() || !subscriptionOptions.Value.HasValidGroup(string.Empty))
		{
			throw new InvalidOperationException("Kafka subscriptions require a valid topic, group and bounded processing policy.");
		}
	}

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		var settings = kafkaOptions.Value;
		var subscription = subscriptionOptions.Value;
		var failedSessions = 0;
		while (!stoppingToken.IsCancellationRequested)
		{
			var failureCode = "messaging.processing_deferred";
			try
			{
				if (!await RunConsumerSessionAsync(settings, subscription, () => failedSessions = 0, stoppingToken))
				{
					return;
				}
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				break;
			}
			catch (Exception failure) when (KafkaFailureDiagnostics.IsTransient(failure))
			{
				failureCode = KafkaFailureDiagnostics.Describe(failure);
			}

			if (failedSessions < int.MaxValue)
			{
				failedSessions++;
			}

			var delay = KafkaRetryBackoff.Delay(subscription, failedSessions);
			MessagingLog.ConsumerSessionRetryScheduled(logger, subscription.Group, failureCode, delay.TotalMilliseconds);
			try
			{
				await Task.Delay(delay, clock, stoppingToken);
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				break;
			}
		}
	}

	private async Task<bool> RunConsumerSessionAsync(KafkaOptions settings, KafkaSubscriptionOptions subscription,
		Action resetFailureBackoff, CancellationToken stoppingToken)
	{
		Dictionary<TopicPartition, long> blocked = [];
		ConcurrentDictionary<TopicPartition, DateTimeOffset?> observedPartitions = new();
		var assignmentVersion = 0L;
		TopicPartition? activePartition = null;
		KafkaDeliveryProcessor<TMessage> delivery = new(scopes, settings.MaximumMessageBytes, codec, policy, subscription, clock, logger);
		void ForgetAssignments(IEnumerable<TopicPartition> partitions)
		{
			foreach (var partition in partitions)
			{
				if (activePartition is not null && partition.Equals(activePartition))
				{
					assignmentVersion = checked(assignmentVersion + 1);
				}

				_ = blocked.Remove(partition);
				_ = observedPartitions.TryRemove(partition, out _);
			}
		}

		var configuration = KafkaClientConfiguration.Create(settings);
		configuration["group.id"] = subscription.Group;
		configuration["group.protocol"] = "consumer";
		configuration["enable.auto.commit"] = false;
		configuration["enable.auto.offset.store"] = false;
		configuration["allow.auto.create.topics"] = false;
		configuration["auto.offset.reset"] = "none";
		configuration["max.poll.interval.ms"] = checked((int)(subscription.ProcessingBudget.TotalMilliseconds + 60000));
		configuration["fetch.max.bytes"] = settings.MaximumMessageBytes;
		configuration["isolation.level"] = "read_committed";
		using var consumer = KafkaConsumer<string, string>.Create(configuration,
			new Confluent.Kafka.Common.Serialization.StringDeserializer(),
			new Confluent.Kafka.Common.Serialization.StringDeserializer());
		consumer.Subscribe([subscription.Topic], new ConsumerRebalanceHandler(partitions =>
		{
			foreach (var partition in partitions)
			{
				_ = observedPartitions.TryAdd(partition, null);
			}
		}, ForgetAssignments));
		Exception? primaryFailure = null;
		using var telemetryCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
		var telemetryTask = Task.Run(() => ObserveAsync(subscription, settings, observedPartitions, telemetryCancellation.Token),
			CancellationToken.None);
		try
		{
			while (!stoppingToken.IsCancellationRequested)
			{
				await ResumeResolvedPartitionsAsync(consumer, blocked, subscription, stoppingToken);
				KafkaRetryBackoff.ResumeUnblocked(consumer, blocked);
				var records = consumer.Poll(KafkaRetryBackoff.PollInterval);
				foreach (var record in records)
				{
					var topic = record.Topic();
					var partition = new TopicPartition(topic, record.Partition());
					var offset = record.Offset();
					activePartition = partition;
					DateTimeOffset? messageAt = record.Timestamp() >= 0
						? DateTimeOffset.FromUnixTimeMilliseconds(record.Timestamp()) : null;
					observedPartitions[partition] = messageAt;
					await using (var scope = scopes.CreateAsyncScope())
					{
						var quarantine = scope.ServiceProvider.GetRequiredService<IMessageQuarantine>();
						MessagePartition[] positions = [new MessagePartition(topic, partition.Partition())];
						if ((await quarantine.ReadBlockedAsync(subscription.Group, positions, stoppingToken)).Count > 0)
						{
							blocked[partition] = offset;
							consumer.Pause([partition]);
							consumer.Seek(partition, offset);
							continue;
						}
					}

					var recordAssignment = assignmentVersion;
					bool OwnsRecord()
					{
						return recordAssignment == assignmentVersion && consumer.Assignment().Contains(partition);
					}

					var outcome = await delivery.ProcessAsync(record, consumer, blocked, OwnsRecord, stoppingToken);
					if (outcome == KafkaDeliveryOutcome.OwnershipLost || !OwnsRecord())
					{
						MessagingLog.DeliveryReleasedAfterRebalance(logger, topic, partition.Partition(), offset);
						continue;
					}

					if (outcome is KafkaDeliveryOutcome.RetryLater or KafkaDeliveryOutcome.AttemptsExhausted or KafkaDeliveryOutcome.BudgetExhausted)
					{
						MessagingLog.DeliveryEnded(logger, outcome, topic, partition.Partition(), offset);
						return true;
					}

					if (outcome is not (KafkaDeliveryOutcome.Completed or KafkaDeliveryOutcome.Filtered))
					{
						await QuarantineAsync(record, KafkaDeliveryProcessor<TMessage>.Reason(outcome), stoppingToken);
						MessagingLog.DeliveryEnded(logger, outcome, topic, partition.Partition(), offset);
						if (subscription.RequiresContinuity)
						{
							blocked[partition] = offset;
							consumer.Pause([partition]);
							consumer.Seek(partition, offset);
							continue;
						}
					}

					stoppingToken.ThrowIfCancellationRequested();
					consumer.Commit(new Dictionary<TopicPartition, OffsetAndMetadata>
					{
						[partition] = new(offset + 1),
					});
					resetFailureBackoff();
					if (outcome is KafkaDeliveryOutcome.Completed or KafkaDeliveryOutcome.Filtered)
					{
						MessagingLog.DeliveryEnded(logger, outcome, topic, partition.Partition(), offset);
					}
				}
			}
		}
		catch (OperationCanceledException exception) when (stoppingToken.IsCancellationRequested)
		{
			primaryFailure = exception;
			MessagingLog.ConsumerStopped(logger, subscription.Group);
		}
		catch (Exception exception)
		{
			primaryFailure = exception;
			throw;
		}
		finally
		{
			telemetryCancellation.Cancel();
			try
			{
				await telemetryTask;
			}
			catch (OperationCanceledException) when (telemetryCancellation.IsCancellationRequested)
			{
			}
			catch (Exception failure)
			{
				MessagingLog.ConsumerTelemetryStopped(logger, KafkaFailureDiagnostics.Describe(failure));
			}

			try
			{
				consumer.Close();
			}
			catch (Exception exception) when (primaryFailure is not null)
			{
				MessagingLog.ConsumerCleanupFailed(logger, exception.GetType().Name);
			}
		}

		return false;
	}

	private async ValueTask ResumeResolvedPartitionsAsync(
		KafkaConsumer<string, string> consumer,
		Dictionary<TopicPartition, long> blocked,
		KafkaSubscriptionOptions subscription,
		CancellationToken token)
	{
		if (blocked.Count == 0)
		{
			return;
		}

		await using var scope = scopes.CreateAsyncScope();
		var quarantine = scope.ServiceProvider.GetRequiredService<IMessageQuarantine>();
		MessagePartition[] positions = [.. blocked.Select(value => new MessagePartition(value.Key.Topic(), value.Key.Partition()))];
		var unresolved = await quarantine.ReadBlockedAsync(subscription.Group, positions, token);
		HashSet<TopicPartition> assigned = [.. consumer.Assignment()];
		HashSet<TopicPartition> unresolvedPartitions = [.. unresolved.Select(row => new TopicPartition(row.Topic, row.Partition))];
		foreach (var partition in blocked.Keys.ToArray())
		{
			if (!unresolvedPartitions.Contains(partition) && assigned.Contains(partition))
			{
				consumer.Seek(partition, blocked[partition]);
				_ = blocked.Remove(partition);
			}
		}
	}

	private async Task ObserveAsync(KafkaSubscriptionOptions subscription, KafkaOptions settings,
		ConcurrentDictionary<TopicPartition, DateTimeOffset?> observedPartitions, CancellationToken token)
	{
		await using var operation = scopes.CreateAsyncScope();
		var telemetry = operation.ServiceProvider.GetService<IMessageConsumerTelemetry>();
		if (telemetry is null)
		{
			return;
		}

		using var admin = Admin.Create(KafkaClientConfiguration.Create(settings));
		var cursor = 0;
		while (!token.IsCancellationRequested)
		{
			try
			{
				TopicPartition[] assigned = [.. observedPartitions.Keys.OrderBy(value => value.Topic(), StringComparer.Ordinal).ThenBy(value => value.Partition())];
				if (assigned.Length > 0)
				{
					TopicPartition[] selected = [.. assigned.Skip(cursor).Take(MaximumTelemetryPartitionsPerPoll)];
					var requestOptions = new ListConsumerGroupOffsetsOptions().TimeoutMs(checked((int)telemetryRequestTimeout.TotalMilliseconds));
					var committedOffsets = admin.ListConsumerGroupOffsets(subscription.Group, requestOptions)
						.PartitionsToOffsetAndMetadata().Get(token)
						?? throw new InvalidOperationException("Kafka returned no committed consumer offsets.");
					var committed = committedOffsets.Where(value => value.Value is not null)
						.ToDictionary(value => value.Key, value => value.Value!.Offset());
					var earliest = admin.ListOffsets(selected.ToDictionary(value => value, _ => OffsetSpec.Earliest()),
						new ListOffsetsOptions().TimeoutMs(checked((int)telemetryRequestTimeout.TotalMilliseconds))).All().Get(token);
					var latest = admin.ListOffsets(selected.ToDictionary(value => value, _ => OffsetSpec.Latest()),
						new ListOffsetsOptions().TimeoutMs(checked((int)telemetryRequestTimeout.TotalMilliseconds))).All().Get(token);
					var earliestOffsets = earliest.ToDictionary(value => value.Key, value => value.Value.Offset());
					var latestOffsets = latest.ToDictionary(value => value.Key, value => value.Value.Offset());
					foreach (var partition in selected)
					{
						if (!committed.TryGetValue(partition, out var committedOffset) || committedOffset < 0 ||
							!earliestOffsets.TryGetValue(partition, out var earliestOffset) ||
							!latestOffsets.TryGetValue(partition, out var latestOffset))
						{
							continue;
						}

						_ = observedPartitions.TryGetValue(partition, out var messageAt);
						await telemetry.ObserveAsync(new ConsumerPartitionObservation(subscription.Name, partition.Topic(),
							subscription.Group, partition.Partition(), clock.GetUtcNow(), committedOffset,
							earliestOffset, latestOffset, messageAt), subscription, token);
					}

					cursor = cursor + selected.Length < assigned.Length ? cursor + selected.Length : 0;
				}
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception failure)
			{
				MessagingLog.ConsumerSliObservationUnavailable(logger, KafkaFailureDiagnostics.Describe(failure));
			}

			await Task.Delay(telemetryInterval, token);
		}
	}

	private async Task QuarantineAsync(ConsumerRecord<string, string> record, string reason, CancellationToken cancellationToken)
	{
		var settings = subscriptionOptions.Value;
		await using var scope = scopes.CreateAsyncScope();
		var quarantine = scope.ServiceProvider.GetRequiredService<IMessageQuarantine>();
		await quarantine.StoreAsync(new QuarantineRequest(settings.Name, settings.Group,
			new SourcePosition(record.Topic(), record.Partition(), record.Offset()),
			record.Value() ?? "null", reason, settings.RequiresContinuity), settings, cancellationToken);
	}

	private sealed class ConsumerRebalanceHandler(Action<IReadOnlyCollection<TopicPartition>> assigned,
		Action<IEnumerable<TopicPartition>> forgotten) : IConsumerRebalanceListenerWithPartitionsLost
	{
		public void OnPartitionsAssigned(IReadOnlyCollection<TopicPartition> partitions)
		{
			assigned(partitions);
		}

		public void OnPartitionsRevoked(IReadOnlyCollection<TopicPartition> partitions)
		{
			forgotten(partitions);
		}

		public void OnPartitionsLost(IReadOnlyCollection<TopicPartition> partitions)
		{
			forgotten(partitions);
		}
	}
}
