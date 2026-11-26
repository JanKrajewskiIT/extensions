using Microsoft.Extensions.Logging;

namespace Extensions.Jobs;

internal static partial class JobsLog
{
	[LoggerMessage(1, LogLevel.Error, "Durable job runner iteration failed ({Failure})")]
	internal static partial void JobRunnerIterationFailed(ILogger logger, string failure);

	[LoggerMessage(2, LogLevel.Debug, "Stopped heartbeat for job {JobId}")]
	internal static partial void HeartbeatStopped(ILogger logger, Guid jobId);

	[LoggerMessage(3, LogLevel.Warning,
		"Heartbeat cleanup failed for {JobId} ({Failure}); the job outcome is retained")]
	internal static partial void HeartbeatCleanupFailed(ILogger logger, Guid jobId, string failure);

	[LoggerMessage(4, LogLevel.Warning, "Job {JobId} stopped after loss of its renewable lease")]
	internal static partial void JobStoppedAfterLeaseLoss(ILogger logger, Guid jobId);

	[LoggerMessage(5, LogLevel.None, "Job {JobId} attempt failed with {FailureCode} ({Failure})")]
	internal static partial void JobAttemptFailed(ILogger logger, LogLevel level, Guid jobId, string failureCode, string failure);

	[LoggerMessage(6, LogLevel.Debug, "Job renewal loop stopped")]
	internal static partial void JobRenewalLoopStopped(ILogger logger);

	[LoggerMessage(7, LogLevel.Error, "Job {JobId} heartbeat failed ({Failure}); cancelling its handler")]
	internal static partial void JobHeartbeatFailed(ILogger logger, Guid jobId, string failure);

	[LoggerMessage(8, LogLevel.Error, "Recurring job scheduler pass failed ({Failure})")]
	internal static partial void RecurringSchedulerPassFailed(ILogger logger, string failure);

	[LoggerMessage(9, LogLevel.Warning,
		"Recurring schedule occurrence failed ({Failure}); other schedules will continue")]
	internal static partial void RecurringOccurrenceFailed(ILogger logger, string failure);

	[LoggerMessage(10, LogLevel.Warning,
		"Recurring preparation lease cleanup failed ({Failure}); expiry will release ownership")]
	internal static partial void RecurringPreparationCleanupFailed(ILogger logger, string failure);

	[LoggerMessage(11, LogLevel.Warning, "Recurring schedule definition rejected ({Failure})")]
	internal static partial void RecurringScheduleDefinitionRejected(ILogger logger, string failure);

	[LoggerMessage(12, LogLevel.Warning,
		"Work {ReservationId} completed after invalidation; its result has no execution authority")]
	internal static partial void WorkCompletedAfterInvalidation(ILogger logger, Guid reservationId);

	[LoggerMessage(13, LogLevel.Warning,
		"Late work {ReservationId} failed ({Failure}); its reservation remains charged until settlement")]
	internal static partial void LateWorkFailed(ILogger logger, Guid reservationId, string failure);

	[LoggerMessage(14, LogLevel.Error,
		"Work {ReservationId} exceeded its outstanding operation budget and requires resolution")]
	internal static partial void WorkBudgetRequiresResolution(ILogger logger, Guid reservationId);

	[LoggerMessage(15, LogLevel.Warning, "Work cancellation cleanup failed ({Failure}); settlement continues")]
	internal static partial void WorkCancellationCleanupFailed(ILogger logger, string failure);

	[LoggerMessage(16, LogLevel.Error, "Work {ReservationId} requires explicit resolution of untracked work")]
	internal static partial void WorkRequiresResolution(ILogger logger, Guid reservationId);

	[LoggerMessage(17, LogLevel.Error, "Work reservation {ReservationId} requires settlement ({Failure})")]
	internal static partial void WorkSettlementFailed(ILogger logger, Guid reservationId, string failure);

	[LoggerMessage(18, LogLevel.Warning, "Outstanding work {ReservationId} ended with {Failure}")]
	internal static partial void OutstandingWorkFailed(ILogger logger, Guid reservationId, string failure);
}
