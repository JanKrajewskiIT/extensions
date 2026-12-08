using Extensions.Domain.Exceptions;

namespace Extensions.Jobs;

public class RetryableJobException(string code, TimeSpan retryAfter, Exception? innerException = null)
	: Exception(code, innerException), IRetryableFailure
{
	public string Code { get; } = code;

	public TimeSpan RetryAfter { get; } = retryAfter;

	public bool Retryable => true;
}
