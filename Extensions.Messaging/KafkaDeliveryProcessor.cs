using System.Diagnostics;
using System.Text;
using Confluent.Kafka.Common;
using Confluent.Kafka.Consumer;
using Extensions.Infrastructure.Database;
using Extensions.Infrastructure.Failures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Extensions.Messaging;

internal sealed class KafkaDeliveryProcessor<TMessage>(IServiceScopeFactory scopes, int maximumMessageBytes,
	IMessageCodec<TMessage> codec, IMessageDeliveryPolicy<TMessage> policy,
	KafkaSubscriptionOptions settings, TimeProvider clock, ILogger logger) where TMessage : notnull
{
	public static string Reason(KafkaDeliveryOutcome outcome)
	{
		return outcome switch
		{
			KafkaDeliveryOutcome.Malformed => "messaging.malformed",
			KafkaDeliveryOutcome.Rejected => "messaging.processing_rejected",
			KafkaDeliveryOutcome.AttemptsExhausted => "messaging.processing_exhausted",
			KafkaDeliveryOutcome.BudgetExhausted => "messaging.processing_budget_exhausted",
			_ => throw new ArgumentOutOfRangeException(nameof(outcome)),
		};
	}

	public async ValueTask<KafkaDeliveryOutcome> ProcessAsync(ConsumerRecord<string, string> record, IConsumer<string, string> consumer,
		IReadOnlyDictionary<TopicPartition, long> blocked, Func<bool> ownsRecord, CancellationToken stoppingToken)
	{
		var started = clock.GetTimestamp();
		var processingBudget = settings.ProcessingBudget;
		using CancellationTokenSource budget = new(processingBudget, clock);
		using var operation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, budget.Token);
		using var executionBudget = policy.BeginBudget(settings, operation.Token);
		var topic = record.Topic();
		var partition = record.Partition();
		var offset = record.Offset();
		var value = record.Value();
		var key = record.Key();
		using var activity = MessageTrace.Start(record.Headers(), settings.Group, topic, partition, offset);
		string? messageType = null;
		KafkaDeliveryOutcome Complete(KafkaDeliveryOutcome outcome)
		{
			_ = (activity?.SetTag("messaging.delivery.outcome", outcome.ToString()));
			MessageTrace.RecordDelivery(topic, messageType, clock.GetElapsedTime(started).TotalMilliseconds, outcome.ToString());
			if (outcome is not (KafkaDeliveryOutcome.Completed or KafkaDeliveryOutcome.Filtered or KafkaDeliveryOutcome.OwnershipLost))
			{
				_ = (activity?.SetStatus(ActivityStatusCode.Error));
			}

			return outcome;
		}

		TMessage message;
		MessageDescriptor descriptor;
		try
		{
			if (value is null || Encoding.UTF8.GetByteCount(value) > maximumMessageBytes)
			{
				return Complete(KafkaDeliveryOutcome.Malformed);
			}

			message = codec.Decode(value);
			descriptor = codec.Describe(message);
			messageType = descriptor.MessageType;
			_ = (activity?.SetTag("messaging.message.id", descriptor.MessageId));
			_ = (activity?.SetTag("messaging.message.type", descriptor.MessageType));
			if (descriptor.PartitionKey != key)
			{
				return Complete(KafkaDeliveryOutcome.Malformed);
			}
		}
		catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidDataException or ArgumentException or InvalidOperationException)
		{
			return Complete(KafkaDeliveryOutcome.Malformed);
		}

		if (!policy.Accepts(message, settings) || (settings.MessageTypes.Length > 0 &&
			!settings.MessageTypes.Contains(descriptor.MessageType, StringComparer.Ordinal)))
		{
			return Complete(KafkaDeliveryOutcome.Filtered);
		}

		for (var attempt = 1; ; attempt++)
		{
			stoppingToken.ThrowIfCancellationRequested();
			if (!ownsRecord())
			{
				return Complete(KafkaDeliveryOutcome.OwnershipLost);
			}

			var remaining = processingBudget - clock.GetElapsedTime(started);
			if (remaining <= TimeSpan.Zero || budget.IsCancellationRequested)
			{
				return Complete(KafkaDeliveryOutcome.RetryLater);
			}

			try
			{
				MessagingLog.ProcessingAttemptStarted(logger, attempt, topic, partition, offset);
				using CancellationTokenSource timeout = new(remaining < settings.ProcessingTimeout ? remaining : settings.ProcessingTimeout, clock);
				using var processing = CancellationTokenSource.CreateLinkedTokenSource(operation.Token, timeout.Token);
				using OperationWriteScope fence = new(new CancellationWriteFence("message-processing", processing.Token));
				try
				{
					processing.Token.ThrowIfCancellationRequested();
					await executionBudget.TakeAttemptAsync(processing.Token);
					await using var scope = scopes.CreateAsyncScope();
					var processor = scope.ServiceProvider.GetServices<IMessageProcessor<TMessage>>()
						.SingleOrDefault(handler => handler.MessageType == descriptor.MessageType)
						?? throw new InvalidDataException("Unsupported message type.");
					await processor.ProcessAsync(message, processing.Token);
					processing.Token.ThrowIfCancellationRequested();
					return Complete(KafkaDeliveryOutcome.Completed);
				}
				catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
				{
					throw;
				}
				catch (OperationCanceledException) when (budget.IsCancellationRequested || timeout.IsCancellationRequested)
				{
					return Complete(KafkaDeliveryOutcome.RetryLater);
				}
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				throw;
			}
			catch (OperationCanceledException) when (budget.IsCancellationRequested)
			{
				return Complete(KafkaDeliveryOutcome.RetryLater);
			}
			catch (Exception exception)
			{
				MessagingLog.ProcessingAttemptFailed(logger, attempt, KafkaFailureDiagnostics.Describe(exception), topic,
					partition, offset);
				if (policy.Classify(exception) is { } terminal)
				{
					return Complete(terminal);
				}

				if (FailureClassifier.Classify(exception) != FailureDisposition.Transient)
				{
					return Complete(KafkaDeliveryOutcome.Rejected);
				}
			}

			remaining = processingBudget - clock.GetElapsedTime(started);
			if (remaining <= TimeSpan.Zero || budget.IsCancellationRequested)
			{
				return Complete(KafkaDeliveryOutcome.RetryLater);
			}

			if (attempt >= settings.MaximumAttempts)
			{
				return Complete(KafkaDeliveryOutcome.RetryLater);
			}

			var delay = KafkaRetryBackoff.Delay(settings, attempt);
			if (delay >= remaining)
			{
				return Complete(KafkaDeliveryOutcome.RetryLater);
			}

			try
			{
				if (!KafkaRetryBackoff.Wait(consumer, blocked, ownsRecord, delay, clock, logger, operation.Token))
				{
					return Complete(KafkaDeliveryOutcome.OwnershipLost);
				}
			}
			catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested && budget.IsCancellationRequested)
			{
				return Complete(KafkaDeliveryOutcome.RetryLater);
			}

		}
	}
}
