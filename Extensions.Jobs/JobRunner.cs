using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Extensions.Jobs;

public class JobRunner<TJob>(IServiceScopeFactory scopes, TimeProvider clock, IOptions<JobRunnerOptions> options,
	ILogger<JobRunner<TJob>> logger, IJobCodec<TJob> codec, ScopedJobOperation<IJobPersistence<TJob>> persistence) : BackgroundService
	where TJob : class
{
	private static readonly ActivitySource activitySource = new("Extensions.Jobs");
	private static readonly Meter meter = new("Extensions.Jobs");
	private static readonly Counter<long> executions = meter.CreateCounter<long>("extensions.jobs.executions");
	private static readonly Histogram<double> executionDuration = meter.CreateHistogram<double>("extensions.jobs.execution.duration", "ms");
	private static readonly TimeSpan MaximumDeadlineWait = TimeSpan.FromDays(30);

	protected override Task ExecuteAsync(CancellationToken stoppingToken)
	{
		return Task.WhenAll(Enumerable.Range(0, options.Value.Parallelism).Select(_ => RunLoopAsync(stoppingToken)));
	}

	private async Task RunLoopAsync(CancellationToken stoppingToken)
	{
		var delay = TimeSpan.Zero;
		while (!stoppingToken.IsCancellationRequested)
		{
			try
			{
				if (delay > TimeSpan.Zero)
				{
					await Task.Delay(delay, clock, stoppingToken);
				}

				delay = TimeSpan.Zero;
				TJob? job;
				await using (var scope = scopes.CreateAsyncScope())
				{
					job = await scope.ServiceProvider.GetRequiredService<IJobWorker<TJob>>().ClaimAsync(options.Value, stoppingToken);
				}

				if (job is null)
				{
					delay = options.Value.PollInterval;
					continue;
				}

				await ExecuteJobAsync(job, stoppingToken);
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				break;
			}
			catch (Exception failure)
			{
				JobsLog.JobRunnerIterationFailed(logger, Extensions.Domain.Exceptions.FailureDiagnostics.Describe(failure));
				delay = options.Value.PollInterval;
			}
		}
	}

	private async Task ExecuteJobAsync(TJob initial, CancellationToken stoppingToken)
	{
		await using var scope = scopes.CreateAsyncScope();
		var worker = scope.ServiceProvider.GetRequiredService<IJobWorker<TJob>>();
		using var executionCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
		using var deadlineMonitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
		var deadline = codec.Describe(initial).Definition.Deadline;
		var deadlineMonitor = CancelAtDeadlineAsync(deadline, deadlineMonitorCancellation.Token, executionCancellation);
		try
		{
			using var actor = worker.EnterScope(initial, options.Value.WorkerId);
			using JobExecution<TJob> execution = new(initial, persistence, codec, clock, options.Value.LeaseDuration, executionCancellation);
			await ExecuteAttemptAsync(worker, execution, executionCancellation, stoppingToken);
		}
		finally
		{
			await deadlineMonitorCancellation.CancelAsync();
			try
			{
				await deadlineMonitor;
			}
			catch (OperationCanceledException) when (deadlineMonitorCancellation.IsCancellationRequested)
			{
			}
		}
	}

	private async Task CancelAtDeadlineAsync(DateTimeOffset deadline, CancellationToken token, CancellationTokenSource executionCancellation)
	{
		while (true)
		{
			token.ThrowIfCancellationRequested();
			var remaining = deadline - clock.GetUtcNow();
			if (remaining <= TimeSpan.Zero)
			{
				await executionCancellation.CancelAsync();
				return;
			}

			await Task.Delay(remaining < MaximumDeadlineWait ? remaining : MaximumDeadlineWait, clock, token);
		}
	}

	private async Task ExecuteAttemptAsync(IJobWorker<TJob> worker, JobExecution<TJob> execution,
		CancellationTokenSource executionCancellation, CancellationToken stoppingToken)
	{
		var details = execution.Details;
		var startedAt = Stopwatch.GetTimestamp();
		var outcome = "failure";
		var parent = details.TraceParent is { } traceParent && ActivityContext.TryParse(traceParent, null, out var context)
			? context : default;
		using var activity = details.TraceParent is null
			? activitySource.StartActivity("job.execute", ActivityKind.Consumer)
			: activitySource.StartActivity("job.execute", ActivityKind.Consumer, parent);
		_ = (activity?.SetTag("job.owner.module", details.Definition.OwnerModule));
		_ = (activity?.SetTag("job.kind", details.Definition.Kind));
		_ = (activity?.SetTag("job.attempt", details.Attempts));
		using var heartbeatCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
		var heartbeat = RenewLoopAsync(execution, executionCancellation, heartbeatCancellation.Token);
		var id = execution.Details.Definition.Id;
		async Task StopHeartbeatAsync()
		{
			try
			{
				await heartbeatCancellation.CancelAsync();
				await heartbeat;
			}
			catch (OperationCanceledException) when (heartbeatCancellation.IsCancellationRequested)
			{
				JobsLog.HeartbeatStopped(logger, id);
			}
			catch (Exception secondary)
			{
				JobsLog.HeartbeatCleanupFailed(logger, id, Extensions.Domain.Exceptions.FailureDiagnostics.Describe(secondary));
			}
		}

		try
		{
			var result = await worker.ExecuteAsync(execution, executionCancellation.Token);
			await StopHeartbeatAsync();
			executionCancellation.Token.ThrowIfCancellationRequested();
			await execution.FinishAsync(job => job.Complete(result, clock.GetUtcNow()), stoppingToken);
			outcome = "completed";
			_ = (activity?.SetTag("job.outcome", "completed"));
		}
		catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
		{
			outcome = "host_stopped";
			_ = (activity?.SetTag("job.outcome", "host_stopped"));
			throw;
		}
		catch (OperationCanceledException) when (execution.Details.CancellationRequested)
		{
			await StopHeartbeatAsync();
			await execution.FinishAsync(job => job.AcknowledgeCancellation(clock.GetUtcNow()), stoppingToken);
			outcome = "cancelled";
			_ = (activity?.SetTag("job.outcome", "cancelled"));
		}
		catch (OperationCanceledException) when (clock.GetUtcNow() >= execution.Details.Definition.Deadline)
		{
			await StopHeartbeatAsync();
			await execution.FinishAsync(job => job.Expire(clock.GetUtcNow()), stoppingToken);
			outcome = "expired";
			_ = (activity?.SetTag("job.outcome", "expired"));
		}
		catch (OperationCanceledException) when (executionCancellation.IsCancellationRequested)
		{
			outcome = "lease_lost";
			_ = (activity?.SetTag("job.outcome", "lease_lost"));
			JobsLog.JobStoppedAfterLeaseLoss(logger, id);
		}
		catch (Exception failure)
		{
			await StopHeartbeatAsync();
			if (execution.Details.CancellationRequested)
			{
				await execution.FinishAsync(job => job.AcknowledgeCancellation(clock.GetUtcNow()), stoppingToken);
				outcome = "cancelled";
				return;
			}

			executionCancellation.Token.ThrowIfCancellationRequested();
			var classification = worker.Classify(failure, execution.Details.Attempts);
			if ((classification.Deferred && classification.Kind != JobFailureKind.Transient) ||
				(classification.RetryAfter is { } retryAfter && retryAfter <= TimeSpan.Zero))
			{
				throw new InvalidOperationException("Deferred failures must be transient and explicit retry delays must be positive.");
			}

			_ = (activity?.SetStatus(ActivityStatusCode.Error));
			_ = (activity?.SetTag("job.failure.code", classification.Code));
			outcome = classification.Kind == JobFailureKind.Permanent ? "failed" : "retry_scheduled";
			_ = (activity?.SetTag("job.outcome", outcome));

			JobsLog.JobAttemptFailed(logger, classification.Kind == JobFailureKind.Permanent ? LogLevel.Error : LogLevel.Warning,
				id, classification.Code, Extensions.Domain.Exceptions.FailureDiagnostics.Describe(failure));
			var delay = classification.RetryAfter ?? (classification.Kind == JobFailureKind.Transient
				? options.Value.DefaultRetryDelay : null);
			await execution.FinishAsync(job =>
			{
				var now = clock.GetUtcNow();
				DateTimeOffset? retry = delay is { } duration && duration < job.Details.Definition.Deadline - now
					? now + duration : null;
				if (classification.Deferred && retry is { } deferred && deferred < job.Details.Definition.Deadline)
				{
					job.DeferForCapacity(classification.Code, now, deferred);
				}
				else
				{
					job.Fail(classification.Code, classification.Deferred ? JobFailureKind.Permanent : classification.Kind,
						now, retry is { } next && next < job.Details.Definition.Deadline ? next : null);
				}
			}, stoppingToken);
		}
		finally
		{
			await StopHeartbeatAsync();
			var duration = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
			_ = (activity?.SetTag("job.status", execution.Details.Status.ToString()));
			_ = (activity?.SetTag("job.outcome", outcome));
			TagList tags = new()
			{
				{ "job.owner.module", details.Definition.OwnerModule },
				{ "job.kind", details.Definition.Kind },
				{ "job.outcome", outcome },
			};
			executions.Add(1, tags);
			executionDuration.Record(duration, tags);
		}
	}

	private async Task RenewLoopAsync(JobExecution<TJob> execution, CancellationTokenSource cancellation, CancellationToken token)
	{
		try
		{
			while (!token.IsCancellationRequested)
			{
				await Task.Delay(options.Value.RenewalInterval, clock, token);
				await execution.RenewAsync(token);
			}
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
			JobsLog.JobRenewalLoopStopped(logger);
		}
		catch (Exception failure)
		{
			JobsLog.JobHeartbeatFailed(logger, execution.Details.Definition.Id,
				Extensions.Domain.Exceptions.FailureDiagnostics.Describe(failure));
			await cancellation.CancelAsync();
		}
	}
}
