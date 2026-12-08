namespace Extensions.Jobs;

public sealed class WorkAdmissionDeferredException(string code, TimeSpan retryAfter, Exception? innerException = null)
	: RetryableJobException(code, retryAfter, innerException)
{
}
