using System.Globalization;
using Confluent.Kafka;
using Extensions.Domain.Exceptions;

namespace Extensions.Messaging;

internal static class KafkaFailureDiagnostics
{
	internal static string Describe(Exception exception)
	{
		ArgumentNullException.ThrowIfNull(exception);

		var current = exception;
		while (current is not null and not KafkaException)
		{
			current = current.InnerException;
		}

		var code = current is KafkaException kafka
			? string.Create(CultureInfo.InvariantCulture, $"kafka.{(int)kafka.Error.Code}")
			: null;
		return FailureDiagnostics.Describe(exception, code);
	}
}
