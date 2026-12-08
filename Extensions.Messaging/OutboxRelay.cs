using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Extensions.Messaging;

public sealed class OutboxRelay<TContext, TMessage>(IServiceScopeFactory scopes, IIntegrationPublisher<TMessage> publisher,
	IMessageCodec<TMessage> codec,
	TimeProvider clock, IOptions<OutboxOptions> options, ILogger<OutboxRelay<TContext, TMessage>> logger) : BackgroundService
	where TContext : DbContext
	where TMessage : notnull
{
	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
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

				delay = await PublishNextAsync(stoppingToken) ? TimeSpan.Zero : options.Value.PollInterval;
			}
			catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
			{
				break;
			}
			catch (Exception exception)
			{
				MessagingLog.OutboxIterationFailed(logger, typeof(TContext).Name, KafkaFailureDiagnostics.Describe(exception));
				delay = options.Value.RetryDelay;
			}
		}
	}

	private async Task<bool> PublishNextAsync(CancellationToken cancellationToken)
	{
		await using var scope = scopes.CreateAsyncScope();
		var context = scope.ServiceProvider.GetRequiredService<TContext>();
		var now = clock.GetUtcNow();
		var candidate = await context.Set<OutboxRow>().AsNoTracking().Where(row => row.PublishedAt == null &&
			(row.QuarantinedAt == null || row.FailureCode == OutboxResolutionCodes.OperatorRetried) &&
			row.FailureCode != OutboxResolutionCodes.OperatorSkipped && row.NextAttemptAt <= now &&
			(row.LeaseUntil == null || row.LeaseUntil <= now) &&
			!context.Set<OutboxRow>().Any(previous => previous.StreamKey == row.StreamKey &&
				previous.StreamSequence < row.StreamSequence && previous.PublishedAt == null &&
				previous.FailureCode != OutboxResolutionCodes.OperatorSkipped))
			.OrderBy(row => row.CreatedAt)
			.ThenBy(row => row.Id)
			.Select(row => new { row.Id, row.Topic, row.Payload, row.Version, row.Attempts })
			.FirstOrDefaultAsync(cancellationToken);
		if (candidate is null)
		{
			return false;
		}

		var lease = Guid.NewGuid();
		var until = now + options.Value.LeaseDuration;
		var acquired = await context.Set<OutboxRow>().Where(row => row.Id == candidate.Id && row.Version == candidate.Version &&
			(row.LeaseUntil == null || row.LeaseUntil <= now)).ExecuteUpdateAsync(update => update
				.SetProperty(row => row.LeaseId, lease).SetProperty(row => row.LeaseUntil, until)
				.SetProperty(row => row.Version, row => row.Version + 1), cancellationToken);
		if (acquired == 0)
		{
			return true;
		}

		var startedAt = Stopwatch.GetTimestamp();
		var outcome = "failed";
		var messageType = (string?)null;
		Activity? activity = null;
		try
		{
			var message = codec.Decode(candidate.Payload);
			var descriptor = codec.Describe(message);
			messageType = descriptor.MessageType;
			activity = MessageTrace.StartOutbox(candidate.Topic, descriptor, candidate.Attempts + 1);
			await publisher.PublishAsync(candidate.Topic, message, cancellationToken);
			_ = await context.Set<OutboxRow>().Where(row => row.Id == candidate.Id && row.LeaseId == lease)
				.ExecuteUpdateAsync(update => update.SetProperty(row => row.PublishedAt, clock.GetUtcNow())
					.SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null)
					.SetProperty(row => row.LeaseId, (Guid?)null).SetProperty(row => row.FailureCode, (string?)null)
					.SetProperty(row => row.Version, row => row.Version + 1), cancellationToken);
			outcome = "published";
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			outcome = "cancelled";
			await ReleaseCancelledLeaseAsync(context, candidate.Id, lease);
			throw;
		}
		catch (Exception exception)
		{
			var transient = KafkaFailureDiagnostics.IsTransient(exception);
			var exhausted = !transient && candidate.Attempts + 1 >= options.Value.MaximumAttempts;
			outcome = exhausted ? "quarantined" : "retry";
			_ = (activity?.SetStatus(ActivityStatusCode.Error));
			MessagingLog.OutboxPublicationFailed(logger, candidate.Id, KafkaFailureDiagnostics.Describe(exception));
			_ = await context.Set<OutboxRow>().Where(row => row.Id == candidate.Id && row.LeaseId == lease)
				.ExecuteUpdateAsync(update => update
					.SetProperty(row => row.Attempts, candidate.Attempts + (transient ? 0 : 1))
					.SetProperty(row => row.NextAttemptAt, clock.GetUtcNow() + options.Value.RetryDelay)
					.SetProperty(row => row.QuarantinedAt, exhausted ? clock.GetUtcNow() : null)
					.SetProperty(row => row.FailureCode, KafkaFailureDiagnostics.IsKafkaFailure(exception)
						? "messaging.broker_unavailable"
						: "messaging.publication_failed")
					.SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null)
					.SetProperty(row => row.LeaseId, (Guid?)null)
					.SetProperty(row => row.Version, row => row.Version + 1), cancellationToken);
		}
		finally
		{
			_ = (activity?.SetTag("messaging.delivery.outcome", outcome));
			activity?.Dispose();
			MessageTrace.RecordOutbox(candidate.Topic, messageType, startedAt, outcome);
		}

		return true;
	}

	private async Task ReleaseCancelledLeaseAsync(TContext context, Guid messageId, Guid lease)
	{
		using CancellationTokenSource cleanupTimeout = new(TimeSpan.FromSeconds(10));
		try
		{
			_ = await context.Set<OutboxRow>().Where(row => row.Id == messageId && row.LeaseId == lease)
				.ExecuteUpdateAsync(update => update.SetProperty(row => row.LeaseUntil, (DateTimeOffset?)null)
					.SetProperty(row => row.LeaseId, (Guid?)null)
					.SetProperty(row => row.Version, row => row.Version + 1), cleanupTimeout.Token);
		}
		catch (Exception exception)
		{
			MessagingLog.CancelledOutboxLeaseCleanupFailed(logger, messageId, KafkaFailureDiagnostics.Describe(exception));
		}
	}
}
