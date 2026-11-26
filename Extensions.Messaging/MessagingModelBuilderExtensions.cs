using Microsoft.EntityFrameworkCore;

namespace Extensions.Messaging;

public static class MessagingModelBuilderExtensions
{
	public static ModelBuilder AddOutboxInbox(this ModelBuilder modelBuilder)
	{
		ArgumentNullException.ThrowIfNull(modelBuilder);
		var outbox = modelBuilder.Entity<OutboxRow>();
		_ = outbox.ToTable("outbox");
		_ = outbox.HasKey(row => row.Id);
		_ = outbox.Property(row => row.Payload).HasColumnType("jsonb");
		_ = outbox.Property(row => row.Version).IsConcurrencyToken();
		_ = outbox.Property(row => row.StreamKey).HasMaxLength(512);
		_ = outbox.Property(row => row.Topic).HasMaxLength(249);
		_ = outbox.HasIndex(row => new { row.StreamKey, row.StreamSequence }).IsUnique();
		_ = outbox.HasIndex(row => new { row.PublishedAt, row.QuarantinedAt, row.NextAttemptAt });
		var inbox = modelBuilder.Entity<InboxRow>();
		_ = inbox.ToTable("inbox");
		_ = inbox.HasKey(row => new { row.Consumer, row.ScopeKey, row.MessageId });
		_ = inbox.Property(row => row.Consumer).HasMaxLength(200);
		_ = inbox.Property(row => row.ScopeKey).HasMaxLength(200);
		_ = inbox.Property(row => row.PayloadHash).HasMaxLength(64);
		var streams = modelBuilder.Entity<OutboxStreamRow>();
		_ = streams.ToTable("outbox_streams");
		_ = streams.HasKey(row => row.StreamKey);
		_ = streams.Property(row => row.StreamKey).HasMaxLength(512);
		_ = streams.Property(row => row.Sequence).IsConcurrencyToken();
		return modelBuilder;
	}

	public static ModelBuilder AddMessageQuarantine(this ModelBuilder modelBuilder)
	{
		ArgumentNullException.ThrowIfNull(modelBuilder);
		var quarantine = modelBuilder.Entity<QuarantineRow>();
		_ = quarantine.ToTable("quarantine");
		_ = quarantine.HasKey(row => row.Id);
		_ = quarantine.HasIndex(row => new { row.Consumer, row.Topic, row.Partition, row.Offset }).IsUnique();
		_ = quarantine.Property(row => row.Version).IsConcurrencyToken();
		return modelBuilder;
	}
}
