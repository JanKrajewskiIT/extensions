namespace Extensions.Domain.Exceptions;

public interface IRetryableFailure
{
	bool Retryable { get; }
}
