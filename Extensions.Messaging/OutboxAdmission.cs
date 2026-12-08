using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Extensions.Messaging;

public interface IOutboxAdmission
{
	void Validate(string topic, string payload);
}

public sealed class OutboxAdmission(KafkaTopicCatalog topics, IOptions<KafkaOptions> options) : IOutboxAdmission
{
	public void Validate(string topic, string payload)
	{
		if (!KafkaTopicCatalog.IsValidName(topic) || !topics.Snapshot().Contains(topic, StringComparer.Ordinal))
		{
			throw new InvalidOperationException("The outbox topic is not registered in the host topic catalog.");
		}

		if (Encoding.UTF8.GetByteCount(payload) > options.Value.MaximumMessageBytes)
		{
			throw new InvalidOperationException("The outbox payload exceeds the configured Kafka message size limit.");
		}
	}
}

public static class OutboxAdmissionRegistrationExtensions
{
	public static IServiceCollection AddOutboxAdmission(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);
		services.TryAddSingleton<IOutboxAdmission, OutboxAdmission>();
		services.TryAddSingleton<OutboxAdmissionSaveChangesInterceptor>();
		return services;
	}
}
