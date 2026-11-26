using System.Collections.Concurrent;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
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

		Dictionary<TopicPartition, long> blocked = [];
		ConcurrentDictionary<TopicPartition, DateTimeOffset?> observedPartitions = new();
		var assignmentVersion = 0L;
		TopicPartition? activePartition = null;
		KafkaDeliveryProcessor<TMessage> delivery = new(scopes, settings.MaximumMessageBytes, codec, policy, subscription, clock, logger);
		void ForgetAssignments(IEnumerable<TopicPartitionOffset> partitions)
		{
			foreach (var partition in partitions)
			{
				if (activePartition is not null && partition.TopicPartition.Equals(activePartition))
				{
					assignmentVersion = checked(assignmentVersion + 1);
				}

				_ = blocked.Remove(partition.TopicPartition);
				_ = observedPartitions.TryRemove(partition.TopicPartition, out _);
			}
		}

		var builder = new ConsumerBuilder<string, string>(new ConsumerConfig
		{
			BootstrapServers = settings.BootstrapServers,
			SecurityProtocol = settings.SecurityProtocol,
			SaslMechanism = settings.SaslMechanism,
			SaslUsername = settings.Username,
			SaslPassword = settings.Password,
			SslCaLocation = settings.SslCaLocation,
			GroupId = subscription.Group,
			EnableAutoCommit = true,
			AutoCommitIntervalMs = 5000,
			EnableAutoOffsetStore = false,
			AllowAutoCreateTopics = false,
			AutoOffsetReset = AutoOffsetReset.Error,
			MaxPollIntervalMs = checked((int)(subscription.ProcessingBudget.TotalMilliseconds + 60000)),
			FetchMaxBytes = settings.MaximumMessageBytes,
			IsolationLevel = IsolationLevel.ReadCommitted,
		}).SetPartitionsAssignedHandler((_, partitions) =>
		{
			foreach (var partition in partitions)
			{
				observedPartitions.TryAdd(partition, null);
			}
		}).SetPartitionsRevokedHandler((_, partitions) => ForgetAssignments(partitions))
			.SetPartitionsLostHandler((_, partitions) => ForgetAssignments(partitions));
		using var consumer = builder.Build();
		consumer.Subscribe(subscription.Topic);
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
				var record = consumer.Consume(KafkaRetryBackoff.PollInterval);
				if (record is null)
				{
					await Task.Yield();
					continue;
				}

				activePartition = record.TopicPartition;
				DateTimeOffset? messageAt = record.Message.Timestamp.Type != TimestampType.NotAvailable
					? new DateTimeOffset(record.Message.Timestamp.UtcDateTime, TimeSpan.Zero)
					: null;
				observedPartitions[record.TopicPartition] = messageAt;
				await using (var scope = scopes.CreateAsyncScope())
				{
					var quarantine = scope.ServiceProvider.GetRequiredService<IMessageQuarantine>();
					MessagePartition[] positions = [new MessagePartition(record.Topic, record.Partition.Value)];
					if ((await quarantine.ReadBlockedAsync(subscription.Group, positions, stoppingToken)).Count > 0)
					{
						blocked[record.TopicPartition] = record.Offset.Value;
						consumer.Pause([record.TopicPartition]);
						continue;
					}
				}

				var recordAssignment = assignmentVersion;
				bool OwnsRecord()
				{
					return recordAssignment == assignmentVersion && consumer.Assignment.Contains(record.TopicPartition);
				}

				var outcome = await delivery.ProcessAsync(record, consumer, blocked, OwnsRecord, stoppingToken);
				if (outcome == KafkaDeliveryOutcome.OwnershipLost || !OwnsRecord())
				{
					MessagingLog.DeliveryReleasedAfterRebalance(logger, record.Topic, record.Partition.Value, record.Offset.Value);
					continue;
				}

				if (outcome is not (KafkaDeliveryOutcome.Completed or KafkaDeliveryOutcome.Filtered))
				{
					await QuarantineAsync(record, KafkaDeliveryProcessor<TMessage>.Reason(outcome), stoppingToken);
					MessagingLog.DeliveryEnded(logger, outcome, record.Topic, record.Partition.Value, record.Offset.Value);
					if (subscription.RequiresContinuity)
					{
						blocked[record.TopicPartition] = record.Offset.Value;
						consumer.Pause([record.TopicPartition]);
						continue;
					}
				}

				stoppingToken.ThrowIfCancellationRequested();
				consumer.StoreOffset(record);
				if (outcome is KafkaDeliveryOutcome.Completed or KafkaDeliveryOutcome.Filtered)
				{
					MessagingLog.DeliveryEnded(logger, outcome, record.Topic, record.Partition.Value, record.Offset.Value);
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
			catch (KafkaException exception) when (primaryFailure is not null)
			{
				MessagingLog.ConsumerCleanupFailed(logger, exception.Error.Code);
			}
		}
	}

	private async ValueTask ResumeResolvedPartitionsAsync(
		IConsumer<string, string> consumer,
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
		MessagePartition[] positions = [.. blocked.Select(value => new MessagePartition(value.Key.Topic, value.Key.Partition.Value))];
		var unresolved = await quarantine.ReadBlockedAsync(subscription.Group, positions, token);
		HashSet<TopicPartition> assigned = [.. consumer.Assignment];
		HashSet<TopicPartition> unresolvedPartitions = [.. unresolved.Select(row => new TopicPartition(row.Topic, new Partition(row.Partition)))];
		foreach (var partition in blocked.Keys.ToArray())
		{
			if (!unresolvedPartitions.Contains(partition) && assigned.Contains(partition))
			{
				consumer.Seek(new TopicPartitionOffset(partition, new Offset(blocked[partition])));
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

		using var admin = new AdminClientBuilder(new AdminClientConfig
		{
			BootstrapServers = settings.BootstrapServers,
			SecurityProtocol = settings.SecurityProtocol,
			SaslMechanism = settings.SaslMechanism,
			SaslUsername = settings.Username,
			SaslPassword = settings.Password,
			SslCaLocation = settings.SslCaLocation,
		}).Build();
		var cursor = 0;
		while (!token.IsCancellationRequested)
		{
			try
			{
				TopicPartition[] assigned = [.. observedPartitions.Keys.OrderBy(value => value.Topic, StringComparer.Ordinal).ThenBy(value => value.Partition.Value)];
				if (assigned.Length > 0)
				{
					TopicPartition[] selected = [.. assigned.Skip(cursor).Take(MaximumTelemetryPartitionsPerPoll)];
					var groupOffsets = await admin.ListConsumerGroupOffsetsAsync(
						[new ConsumerGroupTopicPartitions(subscription.Group, [.. selected])],
						new ListConsumerGroupOffsetsOptions { RequestTimeout = telemetryRequestTimeout }).WaitAsync(token);
					var committed = groupOffsets.Single().Partitions.Where(value => !value.Error.IsError)
						.ToDictionary(value => value.TopicPartition, value => value.Offset.Value);
					var earliestTask = admin.ListOffsetsAsync(selected.Select(partition =>
						new TopicPartitionOffsetSpec { TopicPartition = partition, OffsetSpec = OffsetSpec.Earliest() }),
						new ListOffsetsOptions { RequestTimeout = telemetryRequestTimeout }).WaitAsync(token);
					var latestTask = admin.ListOffsetsAsync(selected.Select(partition =>
						new TopicPartitionOffsetSpec { TopicPartition = partition, OffsetSpec = OffsetSpec.Latest() }),
						new ListOffsetsOptions { RequestTimeout = telemetryRequestTimeout }).WaitAsync(token);
					_ = await Task.WhenAll(earliestTask, latestTask);
					var earliestOffsets = earliestTask.Result.ResultInfos.Where(value => !value.TopicPartitionOffsetError.Error.IsError)
						.ToDictionary(value => value.TopicPartitionOffsetError.TopicPartition,
							value => value.TopicPartitionOffsetError.Offset.Value);
					var latestOffsets = latestTask.Result.ResultInfos.Where(value => !value.TopicPartitionOffsetError.Error.IsError)
						.ToDictionary(value => value.TopicPartitionOffsetError.TopicPartition,
							value => value.TopicPartitionOffsetError.Offset.Value);
					foreach (var partition in selected)
					{
						if (!committed.TryGetValue(partition, out var committedOffset) || committedOffset < 0 ||
							!earliestOffsets.TryGetValue(partition, out var earliestOffset) ||
							!latestOffsets.TryGetValue(partition, out var latestOffset))
						{
							continue;
						}

						_ = observedPartitions.TryGetValue(partition, out var messageAt);
						await telemetry.ObserveAsync(new ConsumerPartitionObservation(subscription.Name, partition.Topic,
							subscription.Group, partition.Partition.Value, clock.GetUtcNow(), committedOffset,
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

	private async Task QuarantineAsync(ConsumeResult<string, string> record, string reason, CancellationToken cancellationToken)
	{
		var settings = subscriptionOptions.Value;
		await using var scope = scopes.CreateAsyncScope();
		var quarantine = scope.ServiceProvider.GetRequiredService<IMessageQuarantine>();
		await quarantine.StoreAsync(new QuarantineRequest(settings.Name, settings.Group,
			new SourcePosition(record.Topic, record.Partition.Value, record.Offset.Value),
			record.Message.Value ?? "null", reason, settings.RequiresContinuity), settings, cancellationToken);
	}
}
