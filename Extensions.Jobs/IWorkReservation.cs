namespace Extensions.Jobs;

public interface IWorkReservation : IAsyncDisposable
{
	Guid Id { get; }
	WorkDeadlineKind DeadlineKind { get; }
	IExecutionBudget Budget { get; }
	Task Pending { get; }

	ValueTask StopAsync();

	ValueTask CompleteAsync(WorkOutcome outcome);
}
