using System.Security.Claims;
using System.Threading.RateLimiting;
using Extensions.Infrastructure.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Extensions.Infrastructure.RateLimiting;

/// <summary>Named rate limiting policy identifiers for use with <c>.RequireRateLimiting()</c>.</summary>
public static class RateLimitPolicies
{
	/// <summary>Stricter rate limit for AI/LLM endpoints (default: 10 requests per 60 seconds).</summary>
	public const string Ai = "ai";
}

internal static class RateLimitingExtensions
{
	private const string SectionName = "RateLimiting";

	internal static IServiceCollection AddAppRateLimiting(this IServiceCollection services, IConfiguration configuration)
	{
		var section = configuration.GetSection(SectionName);
		var globalOptions = ReadOptions(section, new RateLimitOptions(), SectionName);
		var aiOptions = ReadOptions(section.GetSection("Ai"), new RateLimitOptions(PermitLimit: 10), $"{SectionName}:Ai");

		_ = services.AddRateLimiter(limiterOptions =>
		{
			limiterOptions.RejectionStatusCode = 429;

			limiterOptions.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
				IsHealthCheck(context)
					? RateLimitPartition.GetNoLimiter<string>("health-check")
					: CreateFixedWindowPartition(context, globalOptions));

			_ = limiterOptions.AddPolicy(RateLimitPolicies.Ai, context =>
				CreateFixedWindowPartition(context, aiOptions, includeOperation: true));

			limiterOptions.OnRejected = async (context, _) =>
			{
				var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var delay) ? delay : (TimeSpan?)null;
				var result = HttpProblemResponses.Problem(context.HttpContext,
					new HttpFailure(StatusCodes.Status429TooManyRequests, "request.rate_limited", RetryAfter: retryAfter));
				await result.ExecuteAsync(context.HttpContext);
			};
		});

		return services;
	}

	private static RateLimitOptions ReadOptions(IConfigurationSection section, RateLimitOptions defaults, string path)
	{
		var options = section.Get<RateLimitOptions>() ?? defaults;
		List<string> errors = [];
		if (options.PermitLimit <= 0)
		{
			errors.Add($"{path}:PermitLimit must be greater than zero.");
		}

		if (options.WindowSeconds <= 0)
		{
			errors.Add($"{path}:WindowSeconds must be greater than zero.");
		}

		if (errors.Count != 0)
		{
			throw new OptionsValidationException(path, typeof(RateLimitOptions), errors);
		}

		return options;
	}

	internal static IApplicationBuilder UseAppRateLimiter(this IApplicationBuilder app)
	{
		_ = app.UseRateLimiter();
		return app;
	}

	private static RateLimitPartition<string> CreateFixedWindowPartition(HttpContext context, RateLimitOptions options,
		bool includeOperation = false)
	{
		return RateLimitPartition.GetFixedWindowLimiter(
			partitionKey: GetPartitionKey(context, includeOperation),
			factory: _ => new FixedWindowRateLimiterOptions
			{
				PermitLimit = options.PermitLimit,
				Window = TimeSpan.FromSeconds(options.WindowSeconds),
				QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
				QueueLimit = 0
			});
	}

	private static bool IsHealthCheck(HttpContext context)
	{
		return context.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase) ||
		context.Request.Path.StartsWithSegments("/alive", StringComparison.OrdinalIgnoreCase);
	}

	private static string GetPartitionKey(HttpContext context, bool includeOperation)
	{
		string identity;
		if (context.User.Identity?.IsAuthenticated == true)
		{
			var subject = context.User.FindFirst("sub")?.Value ?? context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
			if (!string.IsNullOrWhiteSpace(subject))
			{
				identity = $"subject:{subject}";
			}
			else if (!string.IsNullOrWhiteSpace(context.User.Identity.Name))
			{
				identity = $"name:{context.User.Identity.Name}";
			}
			else
			{
				identity = $"ip:{context.Connection.RemoteIpAddress?.ToString() ?? "anonymous"}";
			}
		}
		else
		{
			identity = $"ip:{context.Connection.RemoteIpAddress?.ToString() ?? "anonymous"}";
		}

		if (includeOperation && context.GetEndpoint() is RouteEndpoint endpoint &&
			!string.IsNullOrWhiteSpace(endpoint.RoutePattern.RawText))
		{
			return $"{identity}:operation:{endpoint.RoutePattern.RawText}";
		}

		return identity;
	}
}

internal sealed record RateLimitOptions(int PermitLimit = 100, int WindowSeconds = 60);
