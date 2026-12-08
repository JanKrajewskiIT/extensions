using Confluent.Kafka.Common;
using Confluent.Kafka.Common.Errors;
using Extensions.Domain.Exceptions;
using Extensions.Infrastructure.Failures;

namespace Extensions.Messaging;

internal static class KafkaFailureDiagnostics
{
	internal static string Describe(Exception exception)
	{
		ArgumentNullException.ThrowIfNull(exception);

		var current = exception;
		while (current is not null and not (KafkaException or ApiException))
		{
			current = current.InnerException;
		}

		var code = current is not null ? $"kafka.{current.GetType().Name}" : null;
		return FailureDiagnostics.Describe(exception, code);
	}

	internal static bool IsKafkaFailure(Exception exception)
	{
		ArgumentNullException.ThrowIfNull(exception);
		for (var current = exception; current is not null; current = current.InnerException)
		{
			if (current is KafkaException or ApiException)
			{
				return true;
			}
		}

		return false;
	}

	internal static bool IsTransient(Exception exception)
	{
		ArgumentNullException.ThrowIfNull(exception);
		for (var current = exception; current is not null; current = current.InnerException)
		{
			if (current is RetriableException)
			{
				return true;
			}

			if (current is KafkaException or ApiException)
			{
				return false;
			}
		}

		return FailureClassifier.Classify(exception) == FailureDisposition.Transient;
	}
}
