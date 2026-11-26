using System.Security.Claims;
using Extensions.Domain.Abstractions;
using Microsoft.AspNetCore.Http;

namespace Extensions.Infrastructure.Security;

/// <summary>
/// HTTP-context-backed implementation of <see cref="ICurrentUserService"/>.
/// Reads identity and claims from the current request's <see cref="ClaimsPrincipal"/>.
/// </summary>
public sealed class CurrentUserService(IHttpContextAccessor httpContextAccessor) : ICurrentUserService
{
	/// <inheritdoc />
	public Guid? UserId =>
		Guid.TryParse(
			httpContextAccessor.HttpContext?.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value,
			out var userId)
			? userId
			: null;

	/// <inheritdoc />
	public string? UserName => httpContextAccessor.HttpContext?.User?.Identity?.Name;

	/// <inheritdoc />
	public IReadOnlyList<string> Roles =>
		httpContextAccessor.HttpContext?.User?
			.FindAll(ClaimTypes.Role)
			.Select(c => c.Value)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList() ?? [];

	/// <inheritdoc />
	public bool IsInRole(string role)
	{
		return httpContextAccessor.HttpContext?.User?.IsInRole(role) ?? false;
	}

	/// <inheritdoc />
	public IReadOnlyDictionary<string, string> Claims =>
		httpContextAccessor.HttpContext?.User?.Claims
			.GroupBy(c => c.Type)
			.ToDictionary(g => g.Key, g => string.Join(", ", g.Select(c => c.Value)))
		?? [];
}
