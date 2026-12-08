using Microsoft.EntityFrameworkCore;

namespace Extensions.Jobs;

public static class JobsModelBuilderExtensions
{
	public static ModelBuilder AddJobs(this ModelBuilder modelBuilder)
	{
		ArgumentNullException.ThrowIfNull(modelBuilder);
		var jobs = modelBuilder.Entity<JobRow>();
		_ = jobs.ToTable("jobs");
		_ = jobs.HasKey(row => row.Id);
		_ = jobs.Property(row => row.Payload).HasColumnType("jsonb");
		_ = jobs.Property(row => row.Version).IsConcurrencyToken();
		_ = jobs.HasIndex(row => new { row.OwnerSubject, row.OwnerModule, row.ScopeKey, row.IdempotencyKey }).IsUnique();
		_ = jobs.HasIndex(row => new { row.OwnerSubject, row.CommandId, row.ScopeKey }).IsUnique();
		_ = jobs.HasIndex(row => new { row.OwnerModule, row.Status, row.NextAttemptAt });
		_ = jobs.HasIndex(row => new { row.ScopeKey, row.ConcurrencyKey, row.Status, row.LeaseUntil })
			.HasDatabaseName("IX_jobs_scope_concurrency_status_lease");
		_ = jobs.HasIndex(row => new { row.OwnerSubject, row.Kind, row.CreatedAt, row.Id })
			.IsDescending(false, false, true, true).HasDatabaseName("IX_jobs_owner_kind_created_id");
		_ = jobs.HasIndex(row => new { row.OwnerSubject, row.Kind, row.ScopeKey, row.Status, row.CreatedAt })
			.HasDatabaseName("IX_jobs_dependency_created");
		var definitions = modelBuilder.Entity<RecurringScheduleDefinitionRow>();
		_ = definitions.ToTable("recurring_schedule_definitions");
		_ = definitions.HasKey(row => new { row.Owner, row.Id, row.Version });
		_ = definitions.Property(row => row.Payload).HasColumnType("jsonb");
		_ = definitions.HasIndex(row => new { row.Owner, row.Id, row.PublishedAt });
		var schedules = modelBuilder.Entity<RecurringScheduleStateRow>();
		_ = schedules.ToTable("recurring_schedule_state");
		_ = schedules.HasKey(row => new { row.Owner, row.ScheduleId });
		_ = schedules.Property(row => row.Version).IsConcurrencyToken();
		_ = schedules.HasIndex(row => new { row.NextRunAt, row.Owner, row.ScheduleId });
		return modelBuilder;
	}
}
