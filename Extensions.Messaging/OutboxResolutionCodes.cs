namespace Extensions.Messaging;

internal static class OutboxResolutionCodes
{
	public const string OperatorSkipped = "messaging.operator_skipped";
	public const string OperatorRetried = "messaging.operator_retried";
}
