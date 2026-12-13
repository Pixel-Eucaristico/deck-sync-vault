using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeckSyncVault.Plugin.Snapshots;

/// <summary>
/// Wire representation of an encrypted off-machine snapshot envelope (INV-7, AD-4).
/// Unencrypted header fields contain operational metadata only (zero deck contents, file paths, or secrets)
/// and are cryptographically authenticated via AES-256-GCM associated data.
/// </summary>
public sealed record EncryptedSnapshotEnvelope(
	int EnvelopeVersion,
	string SnapshotId,
	DateTimeOffset CreatedUtc,
	string OriginHostId,
	string HostSchemaVersion,
	string HostPlatform,
	int ItemCount,
	long TotalUncompressedBytes,
	string PayloadSha256,
	string CipherAlgorithm,
	string KdfAlgorithm,
	int KdfIterations,
	string SaltBase64,
	string NonceBase64,
	string TagBase64,
	string CiphertextBase64)
{
	public const int CurrentEnvelopeVersion = 1;
	public const string Aes256GcmAlgorithm = "AES-256-GCM";
	public const string Pbkdf2Sha256Algorithm = "PBKDF2-SHA256";
}

/// <summary>
/// Seals and opens <see cref="CanonicalSnapshot"/> instances using .NET BCL AES-256-GCM and PBKDF2-SHA256 (INV-7, AD-4).
/// </summary>
public sealed class SnapshotEnvelopeCipher
{
	public const int DefaultKdfIterations = 600_000;
	public const int MinAllowedKdfIterations = 100_000;
	public const int MaxAllowedKdfIterations = 2_000_000;
	public const int MinRecoveryKeyLength = 8;
	public const int SaltSizeBytes = 16;
	public const int NonceSizeBytes = 12;
	public const int TagSizeBytes = 16;
	public const int KeySizeBytes = 32;

	private static readonly JsonSerializerOptions SerializerOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		WriteIndented = false,
	};

	private readonly int _kdfIterations;

	public SnapshotEnvelopeCipher(int kdfIterations = DefaultKdfIterations)
	{
		if (kdfIterations < MinAllowedKdfIterations || kdfIterations > MaxAllowedKdfIterations)
		{
			throw new ArgumentOutOfRangeException(
				nameof(kdfIterations),
				$"PBKDF2 iteration count must be between {MinAllowedKdfIterations} and {MaxAllowedKdfIterations}.");
		}

		_kdfIterations = kdfIterations;
	}

	/// <summary>
	/// Compresses and encrypts <paramref name="snapshot"/> into an authenticated <see cref="EncryptedSnapshotEnvelope"/>
	/// using a key derived from <paramref name="ownerRecoveryKey"/> (INV-7).
	/// </summary>
	public EncryptedSnapshotEnvelope Seal(CanonicalSnapshot snapshot, string ownerRecoveryKey)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		ValidateRecoveryKey(ownerRecoveryKey);

		var plaintext = CanonicalSnapshotPackager.SerializeCompressedPayload(snapshot);
		var salt = new byte[SaltSizeBytes];
		var nonce = new byte[NonceSizeBytes];
		RandomNumberGenerator.Fill(salt);
		RandomNumberGenerator.Fill(nonce);

		var saltBase64 = Convert.ToBase64String(salt);
		var nonceBase64 = Convert.ToBase64String(nonce);

		var header = new EnvelopeHeaderForAad(
			EncryptedSnapshotEnvelope.CurrentEnvelopeVersion,
			snapshot.Manifest.SnapshotId,
			snapshot.Manifest.CreatedUtc.ToUniversalTime(),
			snapshot.Manifest.OriginHostId,
			snapshot.Manifest.HostSchemaVersion,
			snapshot.Manifest.HostPlatform,
			snapshot.Items.Count,
			snapshot.TotalUncompressedBytes,
			snapshot.Manifest.PayloadSha256,
			EncryptedSnapshotEnvelope.Aes256GcmAlgorithm,
			EncryptedSnapshotEnvelope.Pbkdf2Sha256Algorithm,
			_kdfIterations,
			saltBase64,
			nonceBase64);

		var aad = BuildAssociatedData(header);
		var ciphertext = new byte[plaintext.Length];
		var tag = new byte[TagSizeBytes];

		var passwordBytes = Encoding.UTF8.GetBytes(ownerRecoveryKey);
		var key = new byte[KeySizeBytes];
		try
		{
			Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, key, _kdfIterations, HashAlgorithmName.SHA256);
			using var aesGcm = new AesGcm(key, TagSizeBytes);
			aesGcm.Encrypt(nonce, plaintext, ciphertext, tag, aad);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(key);
			CryptographicOperations.ZeroMemory(passwordBytes);
			CryptographicOperations.ZeroMemory(plaintext);
		}

		return new EncryptedSnapshotEnvelope(
			header.EnvelopeVersion,
			header.SnapshotId,
			header.CreatedUtc,
			header.OriginHostId,
			header.HostSchemaVersion,
			header.HostPlatform,
			header.ItemCount,
			header.TotalUncompressedBytes,
			header.PayloadSha256,
			header.CipherAlgorithm,
			header.KdfAlgorithm,
			header.KdfIterations,
			saltBase64,
			nonceBase64,
			Convert.ToBase64String(tag),
			Convert.ToBase64String(ciphertext));
	}

	/// <summary>
	/// Authenticates, decrypts, and verifies an <see cref="EncryptedSnapshotEnvelope"/> using
	/// <paramref name="ownerRecoveryKey"/>, failing cleanly on wrong keys, tampering, or schema corruption.
	/// </summary>
	public static async Task<CanonicalSnapshot> OpenAsync(
		EncryptedSnapshotEnvelope envelope,
		string ownerRecoveryKey,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(envelope);
		ValidateRecoveryKey(ownerRecoveryKey);
		ValidateEnvelopeStructure(envelope);

		var salt = DecodeRequiredBase64(envelope.SaltBase64, SaltSizeBytes, "salt");
		var nonce = DecodeRequiredBase64(envelope.NonceBase64, NonceSizeBytes, "nonce");
		var tag = DecodeRequiredBase64(envelope.TagBase64, TagSizeBytes, "tag");
		var ciphertext = DecodeVariableBase64(envelope.CiphertextBase64, "ciphertext");

		var header = new EnvelopeHeaderForAad(
			envelope.EnvelopeVersion,
			envelope.SnapshotId,
			envelope.CreatedUtc.ToUniversalTime(),
			envelope.OriginHostId,
			envelope.HostSchemaVersion,
			envelope.HostPlatform,
			envelope.ItemCount,
			envelope.TotalUncompressedBytes,
			envelope.PayloadSha256,
			envelope.CipherAlgorithm,
			envelope.KdfAlgorithm,
			envelope.KdfIterations,
			envelope.SaltBase64,
			envelope.NonceBase64);

		var aad = BuildAssociatedData(header);
		var plaintext = new byte[ciphertext.Length];
		var passwordBytes = Encoding.UTF8.GetBytes(ownerRecoveryKey);
		var key = new byte[KeySizeBytes];

		try
		{
			Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, key, envelope.KdfIterations, HashAlgorithmName.SHA256);
			using var aesGcm = new AesGcm(key, TagSizeBytes);
			aesGcm.Decrypt(nonce, ciphertext, tag, plaintext, aad);
		}
		catch (CryptographicException ex)
		{
			CryptographicOperations.ZeroMemory(plaintext);
			throw new SnapshotDecryptionException(
				"Failed to authenticate or decrypt snapshot envelope. Verify the owner recovery key and envelope integrity.",
				ex);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(key);
			CryptographicOperations.ZeroMemory(passwordBytes);
		}

		try
		{
			var snapshot = await CanonicalSnapshotPackager
				.DeserializeAndVerifyCompressedPayloadAsync(plaintext, envelope.PayloadSha256, cancellationToken)
				.ConfigureAwait(false);

			VerifyEnvelopeMatchesManifest(envelope, snapshot);
			return snapshot;
		}
		finally
		{
			CryptographicOperations.ZeroMemory(plaintext);
		}
	}

	/// <summary>
	/// Serializes an <see cref="EncryptedSnapshotEnvelope"/> to compact UTF-8 JSON bytes for off-machine transport.
	/// </summary>
	public static byte[] SerializeEnvelope(EncryptedSnapshotEnvelope envelope)
	{
		ArgumentNullException.ThrowIfNull(envelope);
		return JsonSerializer.SerializeToUtf8Bytes(envelope, SerializerOptions);
	}

	/// <summary>
	/// Parses UTF-8 JSON bytes into an <see cref="EncryptedSnapshotEnvelope"/> and validates header fields.
	/// </summary>
	public static EncryptedSnapshotEnvelope DeserializeEnvelope(ReadOnlySpan<byte> utf8Json)
	{
		if (utf8Json.IsEmpty)
		{
			throw new SnapshotFormatException("Encrypted snapshot envelope payload is empty.");
		}

		EncryptedSnapshotEnvelope? envelope;
		try
		{
			envelope = JsonSerializer.Deserialize<EncryptedSnapshotEnvelope>(utf8Json, SerializerOptions);
		}
		catch (JsonException ex)
		{
			throw new SnapshotFormatException("Encrypted snapshot envelope JSON is malformed.", ex);
		}

		if (envelope is null)
		{
			throw new SnapshotFormatException("Encrypted snapshot envelope JSON deserialized to null.");
		}

		ValidateEnvelopeStructure(envelope);
		return envelope;
	}

	private static void ValidateRecoveryKey(string ownerRecoveryKey)
	{
		if (string.IsNullOrWhiteSpace(ownerRecoveryKey) || ownerRecoveryKey.Length < MinRecoveryKeyLength)
		{
			throw new ArgumentException(
				$"Owner recovery key must be at least {MinRecoveryKeyLength} non-whitespace characters.",
				nameof(ownerRecoveryKey));
		}
	}

	private static void ValidateEnvelopeStructure(EncryptedSnapshotEnvelope envelope)
	{
		if (envelope.EnvelopeVersion != EncryptedSnapshotEnvelope.CurrentEnvelopeVersion)
		{
			throw new SnapshotFormatException(
				$"Unsupported encrypted snapshot envelope version {envelope.EnvelopeVersion}.");
		}

		if (!string.Equals(envelope.CipherAlgorithm, EncryptedSnapshotEnvelope.Aes256GcmAlgorithm, StringComparison.Ordinal))
		{
			throw new SnapshotFormatException($"Unsupported cipher algorithm '{envelope.CipherAlgorithm}'.");
		}

		if (!string.Equals(envelope.KdfAlgorithm, EncryptedSnapshotEnvelope.Pbkdf2Sha256Algorithm, StringComparison.Ordinal))
		{
			throw new SnapshotFormatException($"Unsupported KDF algorithm '{envelope.KdfAlgorithm}'.");
		}

		if (envelope.KdfIterations < MinAllowedKdfIterations || envelope.KdfIterations > MaxAllowedKdfIterations)
		{
			throw new SnapshotFormatException(
				$"Envelope PBKDF2 iteration count {envelope.KdfIterations} is outside the permitted range [{MinAllowedKdfIterations}, {MaxAllowedKdfIterations}].");
		}

		if (string.IsNullOrWhiteSpace(envelope.SnapshotId)
			|| string.IsNullOrWhiteSpace(envelope.OriginHostId)
			|| string.IsNullOrWhiteSpace(envelope.HostSchemaVersion)
			|| string.IsNullOrWhiteSpace(envelope.HostPlatform)
			|| string.IsNullOrWhiteSpace(envelope.PayloadSha256))
		{
			throw new SnapshotFormatException("Encrypted snapshot envelope is missing required metadata fields.");
		}

		if (envelope.ItemCount < 0 || envelope.TotalUncompressedBytes < 0)
		{
			throw new SnapshotFormatException("Encrypted snapshot envelope contains negative size or count metadata.");
		}
	}

	private static void VerifyEnvelopeMatchesManifest(EncryptedSnapshotEnvelope envelope, CanonicalSnapshot snapshot)
	{
		if (!string.Equals(envelope.SnapshotId, snapshot.Manifest.SnapshotId, StringComparison.Ordinal)
			|| !string.Equals(envelope.OriginHostId, snapshot.Manifest.OriginHostId, StringComparison.Ordinal)
			|| !string.Equals(envelope.HostSchemaVersion, snapshot.Manifest.HostSchemaVersion, StringComparison.Ordinal)
			|| !string.Equals(envelope.HostPlatform, snapshot.Manifest.HostPlatform, StringComparison.Ordinal)
			|| envelope.ItemCount != snapshot.Items.Count
			|| envelope.TotalUncompressedBytes != snapshot.TotalUncompressedBytes)
		{
			throw new SnapshotFormatException(
				"Encrypted envelope header metadata does not match the decrypted canonical snapshot manifest.");
		}
	}

	private static byte[] DecodeRequiredBase64(string value, int expectedLength, string fieldName)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			throw new SnapshotFormatException($"Encrypted snapshot envelope is missing '{fieldName}'.");
		}

		byte[] bytes;
		try
		{
			bytes = Convert.FromBase64String(value);
		}
		catch (FormatException ex)
		{
			throw new SnapshotFormatException($"Encrypted snapshot envelope '{fieldName}' is not valid base64.", ex);
		}

		if (bytes.Length != expectedLength)
		{
			throw new SnapshotFormatException(
				$"Encrypted snapshot envelope '{fieldName}' must be {expectedLength} bytes, got {bytes.Length}.");
		}

		return bytes;
	}

	private static byte[] DecodeVariableBase64(string value, string fieldName)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			throw new SnapshotFormatException($"Encrypted snapshot envelope is missing '{fieldName}'.");
		}

		try
		{
			var bytes = Convert.FromBase64String(value);
			if (bytes.Length == 0)
			{
				throw new SnapshotFormatException($"Encrypted snapshot envelope '{fieldName}' is empty.");
			}

			return bytes;
		}
		catch (FormatException ex)
		{
			throw new SnapshotFormatException($"Encrypted snapshot envelope '{fieldName}' is not valid base64.", ex);
		}
	}

	private static byte[] BuildAssociatedData(EnvelopeHeaderForAad header)
	{
		string[] fields =
		[
			header.EnvelopeVersion.ToString(CultureInfo.InvariantCulture),
			header.SnapshotId,
			header.CreatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
			header.OriginHostId,
			header.HostSchemaVersion,
			header.HostPlatform,
			header.ItemCount.ToString(CultureInfo.InvariantCulture),
			header.TotalUncompressedBytes.ToString(CultureInfo.InvariantCulture),
			header.PayloadSha256,
			header.CipherAlgorithm,
			header.KdfAlgorithm,
			header.KdfIterations.ToString(CultureInfo.InvariantCulture),
			header.SaltBase64,
			header.NonceBase64,
		];

		using var stream = new MemoryStream(512);
		Span<byte> lengthPrefix = stackalloc byte[sizeof(int)];
		foreach (var field in fields)
		{
			var utf8 = Encoding.UTF8.GetBytes(field);
			BinaryPrimitives.WriteInt32BigEndian(lengthPrefix, utf8.Length);
			stream.Write(lengthPrefix);
			stream.Write(utf8);
		}

		return stream.ToArray();
	}

	private sealed record EnvelopeHeaderForAad(
		int EnvelopeVersion,
		string SnapshotId,
		DateTimeOffset CreatedUtc,
		string OriginHostId,
		string HostSchemaVersion,
		string HostPlatform,
		int ItemCount,
		long TotalUncompressedBytes,
		string PayloadSha256,
		string CipherAlgorithm,
		string KdfAlgorithm,
		int KdfIterations,
		string SaltBase64,
		string NonceBase64);
}
