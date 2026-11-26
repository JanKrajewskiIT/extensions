using System.Data.Common;
using System.Globalization;
using System.Text;

namespace Extensions.Domain.Exceptions;

/// <summary>Produces bounded failure metadata without exception messages or stack traces.</summary>
public static class FailureDiagnostics
{
	private const int MaximumCodeLength = 64;
	private const int MaximumTypeNameLength = 48;
	private const int MaximumExceptionDepth = 4;

	/// <summary>Formats a safe failure code, HTTP status when available, and a bounded exception type chain.</summary>
	public static string Describe(Exception exception, string? codeOverride = null)
	{
		ArgumentNullException.ThrowIfNull(exception);

		var code = NormalizeCode(codeOverride ?? GetCode(exception));
		var status = GetHttpStatusCode(exception)?.ToString(CultureInfo.InvariantCulture) ?? "none";
		return string.Create(CultureInfo.InvariantCulture, $"code={code};status={status};chain={GetTypeChain(exception)}");
	}

	private static string GetCode(Exception exception)
	{
		var current = exception;
		var depth = 0;
		while (current is not null && depth < MaximumExceptionDepth)
		{
			var code = current switch
			{
				ICodedException coded => coded.Code,
				DbException { SqlState: { Length: > 0 } sqlState } => $"database.{sqlState}",
				DbException => "database.failure",
				HttpRequestException => "http.request_failed",
				TimeoutException => "dependency.timeout",
				OperationCanceledException => "operation.cancelled",
				InvalidDataException => "data.invalid",
				_ => null,
			};
			if (code is not null)
			{
				return code;
			}

			current = current.InnerException;
			depth++;
		}

		return "failure.unclassified";
	}

	private static int? GetHttpStatusCode(Exception exception)
	{
		var current = exception;
		var depth = 0;
		while (current is not null && depth < MaximumExceptionDepth)
		{
			if (current is HttpRequestException { StatusCode: { } status })
			{
				return (int)status;
			}

			current = current.InnerException;
			depth++;
		}

		return null;
	}

	private static string NormalizeCode(string code)
	{
		StringBuilder normalized = new(Math.Min(code.Length, MaximumCodeLength));
		foreach (var character in code)
		{
			if (normalized.Length == MaximumCodeLength)
			{
				break;
			}

			_ = normalized.Append(char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'
				? character
				: '_');
		}

		return normalized.Length == 0 ? "failure.unclassified" : normalized.ToString();
	}

	private static string GetTypeChain(Exception exception)
	{
		StringBuilder chain = new();
		var current = exception;
		var depth = 0;
		while (current is not null && depth < MaximumExceptionDepth)
		{
			if (depth > 0)
			{
				_ = chain.Append('>');
			}

			var name = current.GetType().Name;
			foreach (var character in name.AsSpan(0, Math.Min(name.Length, MaximumTypeNameLength)))
			{
				_ = chain.Append(char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '+'
					? character
					: '_');
			}

			current = current.InnerException;
			depth++;
		}

		if (current is not null)
		{
			_ = chain.Append(">more");
		}

		return chain.ToString();
	}
}
