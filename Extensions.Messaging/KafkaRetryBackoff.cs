using Confluent.Kafka.Common;
using Confluent.Kafka.Consumer;
using Microsoft.Extensions.Logging;

namespace Extensions.Messaging;

internal static class KafkaRetryBackoff
{
	public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

	public static TimeSpan Delay(KafkaSubscriptionOptions settings, int failedAttempt)
	{
		var upper = Math.Min(settings.RetryMaximumDelay.TotalMilliseconds,
			settings.RetryInitialDelay.TotalMilliseconds * Math.Pow(2, failedAttempt - 1));
		return TimeSpan.FromMilliseconds(upper * (0.5 + (Random.Shared.NextDouble() * 0.5)));
	}

	public static bool Wait(IConsumer<string, string> consumer, IReadOnlyDictionary<TopicPartition, long> blocked,
		Func<bool> ownsRecord, TimeSpan delay,
		TimeProvider clock, ILogger logger, CancellationToken token)
	{
		var started = clock.GetTimestamp();
		Exception? primaryFailure = null;
		try
		{
			while (clock.GetElapsedTime(started) < delay)
			{
				token.ThrowIfCancellationRequested();
				if (!ownsRecord())
				{
					return false;
				}

				var assigned = consumer.Assignment();
				if (assigned.Count > 0)
				{
					consumer.Pause(assigned);
				}

				var remaining = delay - clock.GetElapsedTime(started);
				var pollFor = remaining > PollInterval ? PollInterval :
					TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(remaining.TotalMilliseconds)));
				var polled = consumer.Poll(pollFor);
				foreach (var record in polled.GroupBy(value => new TopicPartition(value.Topic(), value.Partition())))
				{
					RewindIfAssigned(consumer, record.OrderBy(value => value.Offset()).First());
				}
			}

			token.ThrowIfCancellationRequested();
			return ownsRecord();
		}
		catch (Exception exception)
		{
			primaryFailure = exception;
			throw;
		}
		finally
		{
			try
			{
				ResumeUnblocked(consumer, blocked);
			}
			catch (Exception exception) when (primaryFailure is not null && KafkaFailureDiagnostics.IsKafkaFailure(exception))
			{
				MessagingLog.RetryPauseCleanupFailed(logger, exception.GetType().Name);
			}
		}
	}

	public static void ResumeUnblocked(IConsumer<string, string> consumer, IReadOnlyDictionary<TopicPartition, long> blocked)
	{
		TopicPartition[] resumable = [.. consumer.Assignment().Where(partition => !blocked.ContainsKey(partition))];
		if (resumable.Length > 0)
		{
			consumer.Resume(resumable);
		}
	}

	private static void RewindIfAssigned(IConsumer<string, string> consumer, ConsumerRecord<string, string> record)
	{
		var partition = new TopicPartition(record.Topic(), record.Partition());
		if (consumer.Assignment().Contains(partition))
		{
			consumer.Seek(partition, record.Offset());
		}
	}
}
