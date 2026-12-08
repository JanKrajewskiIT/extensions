using Confluent.Kafka.Admin;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Extensions.Messaging;

public sealed class KafkaDependencyHealthCheck : IHealthCheck, IDisposable
{
	private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(5);
	private readonly IAdmin admin;
	private readonly Func<Exception?, HealthCheckResult>? failureResult;

	public KafkaDependencyHealthCheck(IOptions<KafkaOptions> options) : this(options, null)
	{
	}

	public KafkaDependencyHealthCheck(IOptions<KafkaOptions> options,
		Func<Exception?, HealthCheckResult>? failureResult)
	{
		ArgumentNullException.ThrowIfNull(options);
		this.failureResult = failureResult;
		var settings = options.Value;
		admin = Admin.Create(KafkaClientConfiguration.Create(settings));
	}

	public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
	{
		try
		{
			var nodes = await Task.Run(() => admin.DescribeCluster(new DescribeClusterOptions()
				.TimeoutMs(checked((int)MetadataTimeout.TotalMilliseconds))).Nodes().Get(), cancellationToken);
			if (nodes.Count > 0)
			{
				return HealthCheckResult.Healthy();
			}
		}
		catch (Exception exception) when (exception is not OperationCanceledException ||
			(failureResult is not null && !cancellationToken.IsCancellationRequested))
		{
			return failureResult?.Invoke(exception)
				?? HealthCheckResult.Unhealthy("Kafka authentication or metadata request failed.");
		}

		return failureResult?.Invoke(null) ?? HealthCheckResult.Unhealthy("No Kafka brokers available.");
	}

	public void Dispose()
	{
		admin.Dispose();
	}
}
