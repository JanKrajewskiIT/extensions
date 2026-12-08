using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using Confluent.Kafka.Common.Header;

namespace Extensions.Messaging;

internal static class MessageTrace
{
	internal const string Header = "traceparent";
	private static readonly ActivitySource activitySource = new("Extensions.Messaging");
	private static readonly Meter meter = new("Extensions.Messaging");
	private static readonly Counter<long> outboxMessages = meter.CreateCounter<long>("extensions.messaging.outbox.messages");
	private static readonly Histogram<double> outboxDuration = meter.CreateHistogram<double>("extensions.messaging.outbox.duration", "ms");
	private static readonly Counter<long> deliveries = meter.CreateCounter<long>("extensions.messaging.consumer.messages");
	private static readonly Histogram<double> deliveryDuration = meter.CreateHistogram<double>("extensions.messaging.consumer.duration", "ms");

	public static IReadOnlyCollection<IHeader> Headers(string? traceParent)
	{
		if (traceParent is not null && ActivityContext.TryParse(traceParent, null, out _))
		{
			return [new TraceHeader(Encoding.UTF8.GetBytes(traceParent))];
		}

		return [];
	}

	public static Activity? Start(IHeaders? headers, string consumer, string topic, int partition, long offset)
	{
		ActivityContext? parent = null;
		var traceHeader = headers?.LastHeader(Header);
		if (traceHeader?.Value() is { Length: > 0 and <= 128 } bytes &&
			ActivityContext.TryParse(Encoding.UTF8.GetString(bytes), null, out var context))
		{
			parent = context;
		}

		var activity = parent is { } parentContext
			? activitySource.StartActivity("messaging.process", ActivityKind.Consumer, parentContext)
			: activitySource.StartActivity("messaging.process", ActivityKind.Consumer);
		_ = (activity?.SetTag("messaging.system", "kafka"));
		_ = (activity?.SetTag("messaging.destination.name", topic));
		_ = (activity?.SetTag("messaging.operation.type", "process"));
		_ = (activity?.SetTag("messaging.consumer.group", consumer));
		_ = (activity?.SetTag("messaging.kafka.destination.partition", partition));
		_ = (activity?.SetTag("messaging.kafka.message.offset", offset));
		return activity;
	}

	public static Activity? StartPublish(string topic, MessageDescriptor message)
	{
		var activity = StartParentedActivity("messaging.publish", ActivityKind.Producer, message.TraceParent);
		_ = (activity?.SetTag("messaging.system", "kafka"));
		_ = (activity?.SetTag("messaging.destination.name", topic));
		_ = (activity?.SetTag("messaging.operation.type", "publish"));
		_ = (activity?.SetTag("messaging.message.id", message.MessageId));
		_ = (activity?.SetTag("messaging.message.type", message.MessageType));
		return activity;
	}

	public static Activity? StartOutbox(string topic, MessageDescriptor message, int attempt)
	{
		var activity = StartParentedActivity("messaging.outbox.relay", ActivityKind.Internal, message.TraceParent);
		_ = (activity?.SetTag("messaging.system", "kafka"));
		_ = (activity?.SetTag("messaging.destination.name", topic));
		_ = (activity?.SetTag("messaging.operation.type", "publish"));
		_ = (activity?.SetTag("messaging.message.id", message.MessageId));
		_ = (activity?.SetTag("messaging.message.type", message.MessageType));
		_ = (activity?.SetTag("messaging.outbox.attempt", attempt));
		return activity;
	}

	public static void RecordOutbox(string topic, string? messageType, long startedAt, string outcome)
	{
		var tags = DeliveryTags(topic, messageType, outcome);
		outboxMessages.Add(1, tags);
		outboxDuration.Record(Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds, tags);
	}

	public static void RecordDelivery(string topic, string? messageType, double durationMilliseconds, string outcome)
	{
		var tags = DeliveryTags(topic, messageType, outcome);
		deliveries.Add(1, tags);
		deliveryDuration.Record(durationMilliseconds, tags);
	}

	private static Activity? StartParentedActivity(string name, ActivityKind kind, string? traceParent)
	{
		var parent = Activity.Current?.Context;
		if (parent is null && traceParent is not null && ActivityContext.TryParse(traceParent, null, out var context))
		{
			parent = context;
		}

		return parent is { } parentContext
			? activitySource.StartActivity(name, kind, parentContext)
			: activitySource.StartActivity(name, kind);
	}

	private static TagList DeliveryTags(string topic, string? messageType, string outcome)
	{
		return new()
	{
		{ "messaging.destination.name", topic },
		{ "messaging.message.type", messageType },
		{ "messaging.delivery.outcome", outcome },
	};
	}

	private sealed class TraceHeader(byte[] value) : IHeader
	{
		public string Key()
		{
			return Header;
		}

		public byte[] Value()
		{
			return value;
		}
	}
}
