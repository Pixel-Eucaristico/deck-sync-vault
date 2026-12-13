using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DeckSyncVault.Plugin.HostStorage;

namespace DeckSyncVault.Plugin.LanSync;

/// <summary>
/// Manages this machine's local-only ECDSA P-256 mutual-TLS identity certificate and SHA-256 fingerprint
/// under <c>MACRO_DECK_PLUGIN_DATA_DIRECTORY/lan-identity/</c>, strictly excluded from sync/backup (E04-REQ-04, INV-4, INV-6).
/// </summary>
public sealed class PeerIdentityStore : IDisposable
{
	private const string IdentityFileName = "peer-identity.pfx";
	private const string PeerNameFileName = "peer-name.txt";

	private readonly HostPathResolver? _pathResolver;
	private readonly Lock _lock = new();
	private X509Certificate2? _certificate;
	private string? _peerId;

	public PeerIdentityStore(HostPathResolver pathResolver)
	{
		_pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
	}

	private PeerIdentityStore(string peerId, X509Certificate2 certificate)
	{
		_peerId = peerId;
		_certificate = certificate;
	}

	/// <summary>
	/// Creates an isolated in-memory ECDSA P-256 identity (ideal for unit/integration mTLS tests).
	/// </summary>
	public static PeerIdentityStore CreateEphemeral(string peerId)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(peerId);
		return new PeerIdentityStore(peerId.Trim(), CreateSelfSignedEcdsaCertificate(peerId.Trim()));
	}

	public string PeerId
	{
		get
		{
			EnsureLoaded();
			return _peerId!;
		}
	}

	public X509Certificate2 Certificate
	{
		get
		{
			EnsureLoaded();
			return _certificate!;
		}
	}

	public string CertificateSha256Fingerprint => ComputeSha256Fingerprint(Certificate);

	/// <summary>
	/// Renames this machine's friendly LAN Peer ID without changing its mTLS certificate or SHA-256 fingerprint,
	/// persisting the custom name locally inside <c>lan-identity/peer-name.txt</c>.
	/// </summary>
	public string SetPeerId(string newPeerId)
	{
		if (string.IsNullOrWhiteSpace(newPeerId))
		{
			throw new ArgumentException("Machine name cannot be empty.", nameof(newPeerId));
		}

		var trimmed = newPeerId.Trim();
		if (trimmed.Length > 64 || trimmed.Any(char.IsControl))
		{
			throw new ArgumentException("Machine name must be 1 to 64 printable characters.", nameof(newPeerId));
		}

		EnsureLoaded();

		lock (_lock)
		{
			if (_pathResolver is not null)
			{
				var identityDir = _pathResolver.ResolveLanIdentityDirectory();
				Directory.CreateDirectory(identityDir);
				var namePath = Path.Combine(identityDir, PeerNameFileName);
				File.WriteAllText(namePath, trimmed);
			}

			_peerId = trimmed;
			return _peerId;
		}
	}

	/// <summary>
	/// Computes the uppercase 64-character SHA-256 certificate fingerprint used for mTLS pinning.
	/// </summary>
	public static string ComputeSha256Fingerprint(X509Certificate2 certificate)
	{
		ArgumentNullException.ThrowIfNull(certificate);
		return Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256));
	}

	/// <summary>
	/// Constant-time SHA-256 fingerprint comparison preventing timing side-channels during mTLS authentication (INV-6).
	/// </summary>
	public static bool FingerprintsMatch(string expectedNormalizedHex, X509Certificate2? presentedCertificate)
	{
		if (presentedCertificate is null || string.IsNullOrWhiteSpace(expectedNormalizedHex))
		{
			return false;
		}

		byte[] expectedBytes;
		try
		{
			expectedBytes = Convert.FromHexString(expectedNormalizedHex);
		}
		catch (FormatException)
		{
			return false;
		}

		var actualBytes = presentedCertificate.GetCertHash(HashAlgorithmName.SHA256);
		return expectedBytes.Length == actualBytes.Length
			&& CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
	}

	private void EnsureLoaded()
	{
		lock (_lock)
		{
			if (_certificate is not null)
			{
				return;
			}

			var machine = string.IsNullOrWhiteSpace(Environment.MachineName) ? "macrodeck-peer" : Environment.MachineName.Trim();
			var identityDir = _pathResolver!.ResolveLanIdentityDirectory();
			var pfxPath = Path.Combine(identityDir, IdentityFileName);
			var namePath = Path.Combine(identityDir, PeerNameFileName);
			Directory.CreateDirectory(identityDir);

			if (File.Exists(namePath))
			{
				var savedName = File.ReadAllText(namePath).Trim();
				if (!string.IsNullOrWhiteSpace(savedName) && savedName.Length <= 64 && !savedName.Any(char.IsControl))
				{
					machine = savedName;
				}
			}

			_peerId = machine;

			if (File.Exists(pfxPath))
			{
				var raw = File.ReadAllBytes(pfxPath);
				var loaded = X509CertificateLoader.LoadPkcs12(
					raw,
					password: null,
					ResolvePlatformKeyStorageFlags());

				if (loaded.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(30))
				{
					_certificate = loaded;
					return;
				}

				loaded.Dispose();
			}

			var created = CreateSelfSignedEcdsaCertificate(_peerId);
			var exportedPfx = created.Export(X509ContentType.Pfx);
			File.WriteAllBytes(pfxPath, exportedPfx);
			_certificate = created;
		}
	}

	private static X509Certificate2 CreateSelfSignedEcdsaCertificate(string peerId)
	{
		using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		var subject = new X500DistinguishedName($"CN=deck-sync-vault-{SanitizeCn(peerId)}");
		var request = new CertificateRequest(subject, ecdsa, HashAlgorithmName.SHA256);

		request.CertificateExtensions.Add(
			new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
		request.CertificateExtensions.Add(
			new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
		request.CertificateExtensions.Add(
			new X509EnhancedKeyUsageExtension(
				[
					new Oid("1.3.6.1.5.5.7.3.1"), // Server Authentication
					new Oid("1.3.6.1.5.5.7.3.2"), // Client Authentication
				],
				critical: true));

		var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
		var notAfter = notBefore.AddYears(5);

		using var certWithKey = request.CreateSelfSigned(notBefore, notAfter);

		// Re-import via PKCS#12 using OS-compatible key storage flags so Windows SChannel,
		// macOS Security.framework (which forbids EphemeralKeySet), and Linux OpenSSL can all
		// access the private key during mutual-TLS SslStream handshakes.
		var pfxBytes = certWithKey.Export(X509ContentType.Pfx);
		return X509CertificateLoader.LoadPkcs12(
			pfxBytes,
			password: null,
			ResolvePlatformKeyStorageFlags());
	}

	private static X509KeyStorageFlags ResolvePlatformKeyStorageFlags() =>
		OperatingSystem.IsLinux()
			? X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet
			: X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet;

	private static string SanitizeCn(string value)
	{
		var chars = value.Where(static c => char.IsLetterOrDigit(c) || c is '-' or '_').Take(48).ToArray();
		return chars.Length == 0 ? "peer" : new string(chars);
	}

	public void Dispose()
	{
		lock (_lock)
		{
			_certificate?.Dispose();
			_certificate = null;
		}
	}
}
