using System.Data.Common;
using System.Net;
using Extensions.Domain.Exceptions;

namespace Extensions.Infrastructure.Failures;

public enum FailureDisposition
{
	Transient,
	Permanent,
	Domain,
}

public static class FailureClassifier
{
	private const int MaximumExceptionDepth = 8;

	public static FailureDisposition Classify(Exception failure)
	{
		ArgumentNullException.ThrowIfNull(failure);

		var current = failure;
		for (var depth = 0; current is not null && depth < MaximumExceptionDepth; depth++)
		{
			var disposition = current switch
			{
				IRetryableFailure retryable => retryable.Retryable
					? FailureDisposition.Transient
					: FailureDisposition.Permanent,
				HttpRequestException request => ClassifyHttpStatus(request.StatusCode),
				DbException { IsTransient: true } or TimeoutException or TaskCanceledException or IOException =>
					FailureDisposition.Transient,
				ICodedException coded when coded.Kind == FailureKind.Dependency => FailureDisposition.Permanent,
				ICodedException => FailureDisposition.Domain,
				_ => (FailureDisposition?)null,
			};

			if (disposition is { } classified)
			{
				return classified;
			}

			current = current.InnerException;
		}

		return FailureDisposition.Permanent;
	}

	public static FailureDisposition ClassifyHttpStatus(HttpStatusCode? status)
	{
		return status is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
			(status is { } value && (int)value >= 500)
			? FailureDisposition.Transient
			: FailureDisposition.Permanent;
	}
}
