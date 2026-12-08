using Microsoft.Extensions.Logging;

namespace Extensions.Messaging;

internal static partial class MessagingLog
{
	[LoggerMessage(1, LogLevel.Error, "Outbox relay iteration failed for {Context} ({Failure})")]
	internal static partial void OutboxIterationFailed(ILogger logger, string context, string failure);

	[LoggerMessage(2, LogLevel.Warning, "Publication failed for outbox record {MessageId} ({Failure})")]
	internal static partial void OutboxPublicationFailed(ILogger logger, Guid messageId, string failure);

	[LoggerMessage(3, LogLevel.Warning, "Cancelled outbox lease cleanup failed for {MessageId} ({Failure})")]
	internal static partial void CancelledOutboxLeaseCleanupFailed(ILogger logger, Guid messageId, string failure);

	[LoggerMessage(4, LogLevel.Warning,
		"Kafka retry pause cleanup failed with {ErrorCode}; the original failure is retained")]
	internal static partial void RetryPauseCleanupFailed(ILogger logger, string errorCode);

	[LoggerMessage(5, LogLevel.Debug, "Kafka processing attempt {Attempt} started at {Topic}/{Partition}/{Offset}")]
	internal static partial void ProcessingAttemptStarted(ILogger logger, int attempt, string topic, int partition, long offset);

	[LoggerMessage(6, LogLevel.Warning,
		"Kafka processing attempt {Attempt} failed with {Failure} at {Topic}/{Partition}/{Offset}")]
	internal static partial void ProcessingAttemptFailed(ILogger logger, int attempt, string failure, string topic,
		int partition, long offset);

	[LoggerMessage(7, LogLevel.Information, "Kafka delivery released after rebalance at {Topic}/{Partition}/{Offset}")]
	internal static partial void DeliveryReleasedAfterRebalance(ILogger logger, string topic, int partition, long offset);

	[LoggerMessage(8, LogLevel.Warning, "Kafka delivery ended as {Outcome} at {Topic}/{Partition}/{Offset}")]
	internal static partial void DeliveryEnded(ILogger logger, KafkaDeliveryOutcome outcome, string topic, int partition,
		long offset);

	[LoggerMessage(9, LogLevel.Debug, "Kafka consumer stopped for group {Group}")]
	internal static partial void ConsumerStopped(ILogger logger, string group);

	[LoggerMessage(10, LogLevel.Warning, "Consumer telemetry stopped ({Failure})")]
	internal static partial void ConsumerTelemetryStopped(ILogger logger, string failure);

	[LoggerMessage(11, LogLevel.Warning,
		"Kafka consumer cleanup failed with {ErrorCode}; the original failure is retained")]
	internal static partial void ConsumerCleanupFailed(ILogger logger, string errorCode);

	[LoggerMessage(12, LogLevel.Warning, "Consumer SLI observation unavailable ({Failure})")]
	internal static partial void ConsumerSliObservationUnavailable(ILogger logger, string failure);

	[LoggerMessage(13, LogLevel.Information, "Kafka topic {Topic} was concurrently provisioned")]
	internal static partial void TopicConcurrentlyProvisioned(ILogger logger, string topic);

	[LoggerMessage(14, LogLevel.Information, "Kafka topology is ready for {TopicCount} registered topics")]
	internal static partial void TopologyReady(ILogger logger, int topicCount);

	[LoggerMessage(15, LogLevel.Warning,
		"Kafka consumer session for group {Group} failed ({Failure}); retrying in {DelayMilliseconds} ms")]
	internal static partial void ConsumerSessionRetryScheduled(ILogger logger, string group, string failure,
		double delayMilliseconds);
}
