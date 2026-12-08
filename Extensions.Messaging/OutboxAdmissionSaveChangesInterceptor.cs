using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Extensions.Messaging;

public sealed class OutboxAdmissionSaveChangesInterceptor(IOutboxAdmission admission) : SaveChangesInterceptor
{
	public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
	{
		Validate(eventData.Context);
		return base.SavingChanges(eventData, result);
	}

	public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
		InterceptionResult<int> result, CancellationToken cancellationToken = default)
	{
		Validate(eventData.Context);
		return base.SavingChangesAsync(eventData, result, cancellationToken);
	}

	private void Validate(DbContext? context)
	{
		if (context is null)
		{
			return;
		}

		foreach (var entry in context.ChangeTracker.Entries<OutboxRow>())
		{
			if (entry.State is EntityState.Added or EntityState.Modified)
			{
				admission.Validate(entry.Entity.Topic, entry.Entity.Payload);
			}
		}
	}
}