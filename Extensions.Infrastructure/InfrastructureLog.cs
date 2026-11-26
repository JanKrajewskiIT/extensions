using Microsoft.Extensions.Logging;

namespace Extensions.Infrastructure;

internal static partial class InfrastructureLog
{
	[LoggerMessage(1, LogLevel.Warning,
		"No 'Cors:AllowedOrigins' configured in Development - using AllowAnyOrigin(). Set Cors:AllowedOrigins to mirror production behavior.")]
	internal static partial void CorsDevelopmentFallback(ILogger logger);

	[LoggerMessage(2, LogLevel.Warning, "Command transaction cleanup failed with {Failure}")]
	internal static partial void CommandTransactionCleanupFailed(ILogger logger, string failure);

	[LoggerMessage(3, LogLevel.Warning, "Command scope cleanup failed with {Failure}")]
	internal static partial void CommandScopeCleanupFailed(ILogger logger, string failure);

	[LoggerMessage(1001, LogLevel.None,
		"API request failed: HTTP {StatusCode}, code {FailureCode}, failure {Failure}, correlation {CorrelationId}, request {RequestId}, route {Route}",
		EventName = "ApiRequestFailed")]
	internal static partial void ApiRequestFailed(ILogger logger, LogLevel level, int statusCode, string failureCode,
		string failure, Guid correlationId, string requestId, string route);

	[LoggerMessage(4, LogLevel.Warning, "Failed to parse realm_access roles from JWT claim ({Failure})")]
	internal static partial void RealmRolesParseFailed(ILogger logger, string failure);

	[LoggerMessage(5, LogLevel.Warning, "Failed to parse resource_access roles from JWT claim ({Failure})")]
	internal static partial void ResourceAccessRolesParseFailed(ILogger logger, string failure);

	[LoggerMessage(6, LogLevel.Error, "API result audit failed for {OperationId} ({Failure}); committed mutation evidence is retained")]
	internal static partial void ApiResultAuditFailed(ILogger logger, Guid operationId, string failure);

	[LoggerMessage(7, LogLevel.Information, "Applying {Count} pending migration(s)...")]
	internal static partial void ApplyingPendingMigrations(ILogger logger, int count);

	[LoggerMessage(8, LogLevel.Warning,
		"Database connection attempt {Attempt}/{MaximumAttempts} failed, retrying in {Delay}s...")]
	internal static partial void DatabaseConnectionRetrying(ILogger logger, int attempt, int maximumAttempts, double delay);

	[LoggerMessage(9, LogLevel.Error, "Database startup failed ({FailureCode}) after {Attempts} connection attempts")]
	internal static partial void DatabaseStartupFailed(ILogger logger, string failureCode, int attempts);

	[LoggerMessage(10, LogLevel.Warning,
		"Closing the migration connection after a failed type reload also failed ({Failure})")]
	internal static partial void MigrationConnectionCloseFailed(ILogger logger, string failure);
}
