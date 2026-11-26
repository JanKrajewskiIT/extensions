namespace Extensions.Infrastructure.Security;

/// <summary>Configuration for versioned encryption of strings at rest.</summary>
public sealed record TokenEncryptionOptions
{
	/// <summary>Configuration section name.</summary>
	public const string SectionName = "TokenEncryption";

	/// <summary>Identifier of the key used for new encrypted values.</summary>
	public required string ActiveKeyId { get; init; }

	/// <summary>Base64-encoded 256-bit AES keys indexed by their stable identifiers.</summary>
	public required Dictionary<string, string> Keys { get; init; }

	/// <summary>Base64-encoded key used only to decrypt values written by the unversioned converter.</summary>
	public string? LegacyKey { get; init; }
}
