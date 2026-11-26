using Extensions.Domain.Primitives;

namespace Extensions.Jobs;

public record JobDefinition<TScope, TTrace, TArtifact>(
	Guid Id,
	Guid CommandId,
	string OwnerModule,
	string Kind,
	string IdempotencyKey,
	TScope Scope,
	TTrace Trace,
	TArtifact Input,
	DateTimeOffset CreatedAt,
	DateTimeOffset ScheduledAt,
	DateTimeOffset Deadline,
	int MaximumAttempts,
	string ConcurrencyKey,
	string RequestedBy) : IJobDefinition
{
	public void Validate()
	{
		_ = DomainGuard.Identity(Id, nameof(Id));
		_ = DomainGuard.Identity(CommandId, nameof(CommandId));
		_ = DomainGuard.Required(OwnerModule, nameof(OwnerModule));
		_ = DomainGuard.Required(Kind, nameof(Kind));
		_ = DomainGuard.Required(IdempotencyKey, nameof(IdempotencyKey));
		_ = DomainGuard.Required(ConcurrencyKey, nameof(ConcurrencyKey));
		_ = DomainGuard.Required(RequestedBy, nameof(RequestedBy));
		_ = DomainGuard.Positive(MaximumAttempts, nameof(MaximumAttempts));
		ArgumentNullException.ThrowIfNull(Scope);
		ArgumentNullException.ThrowIfNull(Trace);
		ArgumentNullException.ThrowIfNull(Input);
		if (ScheduledAt < CreatedAt || Deadline <= ScheduledAt)
		{
			throw new ArgumentException("Invalid job schedule or deadline.", "definition");
		}
	}
}
