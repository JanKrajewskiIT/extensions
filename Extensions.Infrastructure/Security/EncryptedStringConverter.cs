using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Extensions.Infrastructure.Security;

/// <summary>
/// EF Core value converter that encrypts strings with AES-GCM and binds ciphertext to a configured storage context.
/// </summary>
public sealed class EncryptedStringConverter : ValueConverter<string, string>
{
	private static readonly byte[] FormatMarker = [0x51, 0x43, 0x45, 0x53, 0x47, 0x43, 0x4D, 0x31];
	private const byte CurrentFormatVersion = 1;
	private const int NonceSize = 12;
	private const int TagSize = 16;

	/// <summary>Initializes the converter for a specific persisted column.</summary>
	/// <param name="options">The validated active key and decryption key ring.</param>
	/// <param name="authenticatedContext">A stable identifier for the entity and column protected by this converter.</param>
	public EncryptedStringConverter(TokenEncryptionOptions options, string authenticatedContext)
		: this(TokenEncryptionKeyRing.Create(options), TokenEncryptionExtensions.ValidateContextAndReturn(authenticatedContext))
	{
	}

	private EncryptedStringConverter(TokenEncryptionKeyRing keyRing, string authenticatedContext)
		: base(
			plaintext => Encrypt(plaintext, keyRing, authenticatedContext),
			encoded => Decrypt(encoded, keyRing, authenticatedContext))
	{
	}

	private static string Encrypt(string plaintext, TokenEncryptionKeyRing keyRing, string authenticatedContext)
	{
		var keyIdBytes = Encoding.ASCII.GetBytes(keyRing.ActiveKeyId);
		var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
		var nonce = RandomNumberGenerator.GetBytes(NonceSize);
		var ciphertext = new byte[plaintextBytes.Length];
		var tag = new byte[TagSize];
		var headerLength = FormatMarker.Length + 2 + keyIdBytes.Length;
		var associatedData = CreateAssociatedData(CurrentFormatVersion, keyIdBytes, authenticatedContext);

		using (AesGcm aes = new(keyRing.Keys[keyRing.ActiveKeyId], TagSize))
		{
			aes.Encrypt(nonce, plaintextBytes, ciphertext, tag, associatedData);
		}

		var envelope = new byte[headerLength + nonce.Length + ciphertext.Length + tag.Length];
		FormatMarker.CopyTo(envelope, 0);
		envelope[FormatMarker.Length] = CurrentFormatVersion;
		envelope[FormatMarker.Length + 1] = (byte)keyIdBytes.Length;
		keyIdBytes.CopyTo(envelope, FormatMarker.Length + 2);
		nonce.CopyTo(envelope, headerLength);
		ciphertext.CopyTo(envelope, headerLength + nonce.Length);
		tag.CopyTo(envelope, headerLength + nonce.Length + ciphertext.Length);

		return Convert.ToBase64String(envelope);
	}

	private static string Decrypt(string encoded, TokenEncryptionKeyRing keyRing, string authenticatedContext)
	{
		byte[] envelope;
		try
		{
			envelope = Convert.FromBase64String(encoded);
		}
		catch (FormatException exception)
		{
			throw new CryptographicException("The encrypted value is not valid Base64 data.", exception);
		}

		if (!HasFormatMarker(envelope))
		{
			return DecryptLegacy(envelope, keyRing);
		}

		var minimumLength = FormatMarker.Length + 2 + NonceSize + TagSize;
		if (envelope.Length < minimumLength)
		{
			throw new CryptographicException("The encrypted value is truncated.");
		}

		var version = envelope[FormatMarker.Length];
		if (version != CurrentFormatVersion)
		{
			throw new CryptographicException("The encrypted value uses an unsupported format version.");
		}

		var keyIdLength = envelope[FormatMarker.Length + 1];
		var headerLength = FormatMarker.Length + 2 + keyIdLength;
		if (keyIdLength == 0 || envelope.Length < headerLength + NonceSize + TagSize)
		{
			throw new CryptographicException("The encrypted value has an invalid key identifier or length.");
		}

		var keyId = Encoding.ASCII.GetString(envelope, FormatMarker.Length + 2, keyIdLength);
		if (!keyRing.Keys.TryGetValue(keyId, out var key))
		{
			throw new CryptographicException("The encrypted value references an unavailable key identifier.");
		}

		var ciphertextLength = envelope.Length - headerLength - NonceSize - TagSize;
		var nonce = envelope.AsSpan(headerLength, NonceSize);
		var ciphertext = envelope.AsSpan(headerLength + NonceSize, ciphertextLength);
		var tag = envelope.AsSpan(envelope.Length - TagSize, TagSize);
		var plaintext = new byte[ciphertextLength];
		var keyIdBytes = envelope.AsSpan(FormatMarker.Length + 2, keyIdLength);
		var associatedData = CreateAssociatedData(version, keyIdBytes, authenticatedContext);

		using (AesGcm aes = new(key, TagSize))
		{
			aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
		}

		return Encoding.UTF8.GetString(plaintext);
	}

	private static string DecryptLegacy(byte[] envelope, TokenEncryptionKeyRing keyRing)
	{
		if (keyRing.LegacyKey is null || envelope.Length < NonceSize + TagSize)
		{
			throw new CryptographicException("The encrypted value is not in a supported format.");
		}

		var ciphertextLength = envelope.Length - NonceSize - TagSize;
		var plaintext = new byte[ciphertextLength];

		using (AesGcm aes = new(keyRing.LegacyKey, TagSize))
		{
			aes.Decrypt(
				envelope.AsSpan(0, NonceSize),
				envelope.AsSpan(NonceSize, ciphertextLength),
				envelope.AsSpan(envelope.Length - TagSize, TagSize),
				plaintext);
		}

		return Encoding.UTF8.GetString(plaintext);
	}

	private static byte[] CreateAssociatedData(byte version, ReadOnlySpan<byte> keyId, string authenticatedContext)
	{
		var contextBytes = Encoding.UTF8.GetBytes(authenticatedContext);
		var associatedData = new byte[FormatMarker.Length + 2 + keyId.Length + contextBytes.Length];
		FormatMarker.CopyTo(associatedData, 0);
		associatedData[FormatMarker.Length] = version;
		associatedData[FormatMarker.Length + 1] = (byte)keyId.Length;
		keyId.CopyTo(associatedData.AsSpan(FormatMarker.Length + 2));
		contextBytes.CopyTo(associatedData, FormatMarker.Length + 2 + keyId.Length);
		return associatedData;
	}

	private static bool HasFormatMarker(ReadOnlySpan<byte> value)
	{
		return value.Length >= FormatMarker.Length && value[..FormatMarker.Length].SequenceEqual(FormatMarker);
	}
}
