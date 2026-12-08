using Confluent.Kafka.Common.Serialization;
using Confluent.Kafka.Producer;
using Microsoft.Extensions.Options;

namespace Extensions.Messaging;

public sealed class KafkaPublisher<TMessage> : IIntegrationPublisher<TMessage>, IAsyncDisposable where TMessage : notnull
{
	private readonly AsyncKafkaProducer<string, string> producer;
	private readonly IMessageCodec<TMessage> codec;

	public KafkaPublisher(IOptions<KafkaOptions> options, IMessageCodec<TMessage> codec)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentNullException.ThrowIfNull(codec);
		this.codec = codec;
		var settings = options.Value;
		var configuration = KafkaClientConfiguration.Create(settings);
		configuration["enable.idempotence"] = true;
		configuration["acks"] = "all";
		configuration["max.in.flight.requests.per.connection"] = 1;
		configuration["retries"] = 3;
		configuration["delivery.timeout.ms"] = settings.DeliveryTimeoutMilliseconds;
		configuration["max.request.size"] = settings.MaximumMessageBytes;
		producer = AsyncKafkaProducer<string, string>.Create(configuration,
			new AsyncStringSerializer(), new AsyncStringSerializer()).GetAwaiter().GetResult();
	}

	public async ValueTask PublishAsync(string topic, TMessage message, CancellationToken cancellationToken = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(topic);
		ArgumentNullException.ThrowIfNull(message);
		var descriptor = codec.Describe(message);
		using var activity = MessageTrace.StartPublish(topic, descriptor);
		try
		{
			var record = new ProducerRecord<string, string>(topic, null, descriptor.PartitionKey,
				codec.Encode(message), MessageTrace.Headers(activity?.Id ?? descriptor.TraceParent));
			var delivery = await producer.Send(record, cancellationToken);
			_ = await delivery.Get(cancellationToken);
		}
		catch
		{
			_ = (activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error));
			throw;
		}
	}

	public ValueTask DisposeAsync()
	{
		return producer.DisposeAsync();
	}
}
