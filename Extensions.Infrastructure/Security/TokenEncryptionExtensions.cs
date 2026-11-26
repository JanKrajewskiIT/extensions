using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Extensions.Infrastructure.Security;

/// <summary>Registers and validates the host-owned encryption key ring.</summary>
public static class TokenEncryptionExtensions
{
	private const int Aes256KeyLength = 32;
	private const int MaximumKeyIdLength = byte.MaxValue;
	private const int MaximumContextLength = 512;

	/// <summary>Registers token-encryption options and rejects malformed keys when the host starts.</summary>
	public static IServiceCollection AddTokenEncryption(
		this IServiceCollection services,
		IConfigurationSection configurationSection)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentNullException.ThrowIfNull(configurationSection);

		_ = services
			.AddOptions<TokenEncryptionOptions>()
			.Bind(configurationSection)
			.Validate(IsValid, "Token encryption requires valid key identifiers and 256-bit Base64 keys.")
			.ValidateOnStart();

		return services;
	}

	internal static bool IsValid(TokenEncryptionOptions options)
	{
		try
		{
			_ = TokenEncryptionKeyRing.Create(options);
			return true;
		}
		catch (ArgumentException)
		{
			return false;
		}
		catch (FormatException)
		{
			return false;
		}
	}

	internal static string ValidateContextAndReturn(string authenticatedContext)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(authenticatedContext);
		return authenticatedContext.Length > MaximumContextLength
			? throw new ArgumentOutOfRangeException(nameof(authenticatedContext), "The authenticated context exceeds its maximum length.")
			: authenticatedContext;
	}

	internal static bool IsValidKeyId(string? keyId)
	{
		return !string.IsNullOrWhiteSpace(keyId)
			&& keyId.Length <= MaximumKeyIdLength
			&& keyId.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');
	}

	internal static byte[] DecodeKey(string encodedKey)
	{
		var key = Convert.FromBase64String(encodedKey);
		return key.Length != Aes256KeyLength
			? throw new ArgumentException("Every token-encryption key must contain exactly 256 bits.")
			: key;
	}
}

internal sealed class TokenEncryptionKeyRing
{
	private TokenEncryptionKeyRing(string activeKeyId, IReadOnlyDictionary<string, byte[]> keys, byte[]? legacyKey)
	{
		ActiveKeyId = activeKeyId;
		Keys = keys;
		LegacyKey = legacyKey;
	}

	internal string ActiveKeyId { get; }

	internal IReadOnlyDictionary<string, byte[]> Keys { get; }

	internal byte[]? LegacyKey { get; }

	internal static TokenEncryptionKeyRing Create(TokenEncryptionOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);
		if (!TokenEncryptionExtensions.IsValidKeyId(options.ActiveKeyId)
			|| options.Keys is null
			|| options.Keys.Count == 0)
		{
			throw new ArgumentException("Token encryption requires an active key identifier present in the key ring.", nameof(options));
		}

		Dictionary<string, byte[]> keys = [with(StringComparer.Ordinal)];
		foreach ((var keyId, var encodedKey) in options.Keys)
		{
			if (!TokenEncryptionExtensions.IsValidKeyId(keyId) || string.IsNullOrWhiteSpace(encodedKey))
			{
				throw new ArgumentException("Token encryption key identifiers and values must be valid.", nameof(options));
			}

			keys.Add(keyId, TokenEncryptionExtensions.DecodeKey(encodedKey));
		}

		if (!keys.ContainsKey(options.ActiveKeyId))
		{
			throw new ArgumentException("The active token-encryption key must exist in the key ring.", nameof(options));
		}

		var legacyKey = options.LegacyKey is null
			? null
			: TokenEncryptionExtensions.DecodeKey(options.LegacyKey);

		return new TokenEncryptionKeyRing(options.ActiveKeyId, keys, legacyKey);
	}
}
