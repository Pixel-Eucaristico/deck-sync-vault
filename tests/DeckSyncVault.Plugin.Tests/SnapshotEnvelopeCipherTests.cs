using System.Text;
using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.Snapshots;
using NUnit.Framework;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class SnapshotEnvelopeCipherTests
{
	private const string RecoveryKey = "owner-vault-recovery-passphrase-2026";
	private const string WrongRecoveryKey = "wrong-vault-recovery-passphrase-2026";
	private const string SupportedLatestMigration = "20261127204435_AddDeviceStarterProfilePending";
	private const int FastValidKdfIterations = SnapshotEnvelopeCipher.MinAllowedKdfIterations;
	private static readonly DateTimeOffset FixedUtc = new(2026, 12, 12, 21, 20, 0, TimeSpan.Zero);

	[Test]
	public async Task Seals_and_opens_canonical_snapshot_round_trip_with_zero_plaintext_leak()
	{
		var secretProfileName = "UniqueDeckProfileLabel98765";
		var secretScriptMarker = "UniqueButtonActionPayload43210";

		var snapshot = await CanonicalSnapshotPackager.BuildFromItemsAsync(
			snapshotId: "20261212T212000Z-aaaa1111",
			createdUtc: FixedUtc,
			originHostId: "windows-kvm-host",
			hostSchemaVersion: SupportedLatestMigration,
			hostPlatform: "win-x64",
			rawItems:
			[
				("profiles/78431ebb-0ebd-4767-86ca-3ba89997f6b0.json",
					Encoding.UTF8.GetBytes(MacroDeckFixtureBuilder.CreateValidProfileJson("78431ebb-0ebd-4767-86ca-3ba89997f6b0", secretProfileName))),
				("scripts/toggle-mic.json",
					Encoding.UTF8.GetBytes($$"""{"id":"toggle-mic","label":"{{secretScriptMarker}}"}""")),
			]);

		var cipher = new SnapshotEnvelopeCipher(FastValidKdfIterations);
		var envelope = cipher.Seal(snapshot, RecoveryKey);
		var wireBytes = SnapshotEnvelopeCipher.SerializeEnvelope(envelope);
		var wireText = Encoding.UTF8.GetString(wireBytes);

		// CM-2 / INV-7: Serialized off-machine envelope must reveal zero deck labels, file paths, or recovery key text.
		Assert.Multiple(() =>
		{
			Assert.That(wireText, Does.Not.Contain(secretProfileName));
			Assert.That(wireText, Does.Not.Contain(secretScriptMarker));
			Assert.That(wireText, Does.Not.Contain("toggle-mic.json"));
			Assert.That(wireText, Does.Not.Contain("78431ebb-0ebd-4767-86ca-3ba89997f6b0"));
			Assert.That(wireText, Does.Not.Contain(RecoveryKey));
			Assert.That(envelope.EnvelopeVersion, Is.EqualTo(EncryptedSnapshotEnvelope.CurrentEnvelopeVersion));
			Assert.That(envelope.CipherAlgorithm, Is.EqualTo(EncryptedSnapshotEnvelope.Aes256GcmAlgorithm));
			Assert.That(envelope.KdfAlgorithm, Is.EqualTo(EncryptedSnapshotEnvelope.Pbkdf2Sha256Algorithm));
			Assert.That(envelope.KdfIterations, Is.EqualTo(FastValidKdfIterations));
		});

		var parsedEnvelope = SnapshotEnvelopeCipher.DeserializeEnvelope(wireBytes);
		var opened = await SnapshotEnvelopeCipher.OpenAsync(parsedEnvelope, RecoveryKey);

		Assert.That(opened.Manifest.SnapshotId, Is.EqualTo(snapshot.Manifest.SnapshotId));
		Assert.That(opened.Manifest.PayloadSha256, Is.EqualTo(snapshot.Manifest.PayloadSha256));
		Assert.That(opened.Items, Has.Count.EqualTo(snapshot.Items.Count));
		Assert.That(opened.Items, Is.Not.Empty);

		for (var i = 0; i < snapshot.Items.Count; i++)
		{
			Assert.That(opened.Items[i].RelativePathUnderData, Is.EqualTo(snapshot.Items[i].RelativePathUnderData));
			Assert.That(opened.Items[i].Content.ToArray(), Is.EqualTo(snapshot.Items[i].Content.ToArray()));
		}
	}

	[Test]
	public async Task Generates_unique_salt_nonce_and_ciphertext_across_repeated_seals()
	{
		var snapshot = await BuildSampleSnapshotAsync("20261212T212000Z-uniq1111", FixedUtc, "windows-kvm-host");
		var cipher = new SnapshotEnvelopeCipher(FastValidKdfIterations);

		var first = cipher.Seal(snapshot, RecoveryKey);
		var second = cipher.Seal(snapshot, RecoveryKey);

		Assert.Multiple(() =>
		{
			Assert.That(first.SaltBase64, Is.Not.EqualTo(second.SaltBase64));
			Assert.That(first.NonceBase64, Is.Not.EqualTo(second.NonceBase64));
			Assert.That(first.CiphertextBase64, Is.Not.EqualTo(second.CiphertextBase64));
			Assert.That(first.TagBase64, Is.Not.EqualTo(second.TagBase64));
		});
	}

	[Test]
	public async Task Rejects_wrong_recovery_key_with_SnapshotDecryptionException()
	{
		var snapshot = await BuildSampleSnapshotAsync("20261212T212000Z-key00001", FixedUtc, "windows-kvm-host");
		var cipher = new SnapshotEnvelopeCipher(FastValidKdfIterations);
		var envelope = cipher.Seal(snapshot, RecoveryKey);

		Assert.ThrowsAsync<SnapshotDecryptionException>(() =>
			SnapshotEnvelopeCipher.OpenAsync(envelope, WrongRecoveryKey));
	}

	[Test]
	public async Task Rejects_tampered_ciphertext_and_tampered_tag_with_SnapshotDecryptionException()
	{
		var snapshot = await BuildSampleSnapshotAsync("20261212T212000Z-tamper01", FixedUtc, "windows-kvm-host");
		var cipher = new SnapshotEnvelopeCipher(FastValidKdfIterations);
		var envelope = cipher.Seal(snapshot, RecoveryKey);

		var tamperedCipherBytes = Convert.FromBase64String(envelope.CiphertextBase64);
		tamperedCipherBytes[0] ^= 0x01;
		var tamperedCipherEnvelope = envelope with { CiphertextBase64 = Convert.ToBase64String(tamperedCipherBytes) };

		Assert.ThrowsAsync<SnapshotDecryptionException>(() =>
			SnapshotEnvelopeCipher.OpenAsync(tamperedCipherEnvelope, RecoveryKey));

		var tamperedTagBytes = Convert.FromBase64String(envelope.TagBase64);
		tamperedTagBytes[^1] ^= 0x80;
		var tamperedTagEnvelope = envelope with { TagBase64 = Convert.ToBase64String(tamperedTagBytes) };

		Assert.ThrowsAsync<SnapshotDecryptionException>(() =>
			SnapshotEnvelopeCipher.OpenAsync(tamperedTagEnvelope, RecoveryKey));
	}

	[Test]
	public async Task Rejects_tampered_authenticated_header_metadata_fields()
	{
		var snapshot = await BuildSampleSnapshotAsync("20261212T212000Z-aad00001", FixedUtc, "windows-kvm-host");
		var cipher = new SnapshotEnvelopeCipher(FastValidKdfIterations);
		var envelope = cipher.Seal(snapshot, RecoveryKey);

		EncryptedSnapshotEnvelope[] mutatedHeaders =
		[
			envelope with { OriginHostId = "spoofed-mac-host" },
			envelope with { HostSchemaVersion = "20261017111127_Initial" },
			envelope with { CreatedUtc = FixedUtc.AddSeconds(1) },
			envelope with { ItemCount = envelope.ItemCount + 1 },
			envelope with { TotalUncompressedBytes = envelope.TotalUncompressedBytes + 1 },
			envelope with { KdfIterations = FastValidKdfIterations + 1 },
			envelope with { PayloadSha256 = new string('0', 64) },
		];

		Assert.That(mutatedHeaders, Is.Not.Empty);
		foreach (var mutated in mutatedHeaders)
		{
			Assert.ThrowsAsync<SnapshotDecryptionException>(() =>
				SnapshotEnvelopeCipher.OpenAsync(mutated, RecoveryKey));
		}
	}

	[Test]
	public async Task Rejects_unsupported_envelope_version_weak_kdf_iterations_and_short_recovery_key()
	{
		var snapshot = await BuildSampleSnapshotAsync("20261212T212000Z-ver00001", FixedUtc, "windows-kvm-host");
		var cipher = new SnapshotEnvelopeCipher(FastValidKdfIterations);
		var envelope = cipher.Seal(snapshot, RecoveryKey);

		Assert.Throws<ArgumentException>(() => cipher.Seal(snapshot, "short"));
		Assert.Throws<ArgumentOutOfRangeException>(() => _ = new SnapshotEnvelopeCipher(1000));

		var unknownVersion = envelope with { EnvelopeVersion = 2 };
		Assert.ThrowsAsync<SnapshotFormatException>(() => SnapshotEnvelopeCipher.OpenAsync(unknownVersion, RecoveryKey));

		var weakIterations = envelope with { KdfIterations = 5_000 };
		Assert.ThrowsAsync<SnapshotFormatException>(() => SnapshotEnvelopeCipher.OpenAsync(weakIterations, RecoveryKey));
	}

	[Test]
	public async Task BackupStoreProvider_contract_round_trip_uploads_lists_newest_first_and_downloads_verified_snapshot()
	{
		var cipher = new SnapshotEnvelopeCipher(FastValidKdfIterations);
		IBackupStoreProvider store = new InMemoryBackupStoreProvider("in-memory-test");

		var status = await store.ValidateConnectionAsync();
		Assert.Multiple(() =>
		{
			Assert.That(status.IsReachable, Is.True);
			Assert.That(status.IsPrivate, Is.True);
			Assert.That(status.ProviderId, Is.EqualTo("in-memory-test"));
		});

		var olderSnapshot = await BuildSampleSnapshotAsync("20261212T200000Z-old00001", FixedUtc.AddHours(-1), "mac-kvm-host");
		var newerSnapshot = await BuildSampleSnapshotAsync("20261212T212000Z-new00002", FixedUtc, "windows-kvm-host");

		var olderEnvelope = cipher.Seal(olderSnapshot, RecoveryKey);
		var newerEnvelope = cipher.Seal(newerSnapshot, RecoveryKey);

		await store.UploadSnapshotAsync(olderEnvelope, SnapshotEnvelopeCipher.SerializeEnvelope(olderEnvelope));
		var uploadResult = await store.UploadSnapshotAsync(newerEnvelope, SnapshotEnvelopeCipher.SerializeEnvelope(newerEnvelope));

		Assert.That(uploadResult.Descriptor.SnapshotId, Is.EqualTo(newerSnapshot.Manifest.SnapshotId));

		var listed = await store.ListSnapshotsAsync();
		Assert.That(listed, Has.Count.EqualTo(2));
		Assert.That(listed[0].SnapshotId, Is.EqualTo(newerSnapshot.Manifest.SnapshotId));
		Assert.That(listed[0].OriginHostId, Is.EqualTo("windows-kvm-host"));
		Assert.That(listed[1].SnapshotId, Is.EqualTo(olderSnapshot.Manifest.SnapshotId));
		Assert.That(listed[1].OriginHostId, Is.EqualTo("mac-kvm-host"));

		var downloadedBytes = await store.DownloadSnapshotAsync(listed[0]);
		var downloadedEnvelope = SnapshotEnvelopeCipher.DeserializeEnvelope(downloadedBytes.Span);
		var restored = await SnapshotEnvelopeCipher.OpenAsync(downloadedEnvelope, RecoveryKey);

		Assert.That(restored.Manifest.PayloadSha256, Is.EqualTo(newerSnapshot.Manifest.PayloadSha256));
		Assert.That(restored.Items, Has.Count.EqualTo(newerSnapshot.Items.Count));
	}

	private static Task<CanonicalSnapshot> BuildSampleSnapshotAsync(
		string snapshotId,
		DateTimeOffset createdUtc,
		string originHostId) =>
		CanonicalSnapshotPackager.BuildFromItemsAsync(
			snapshotId,
			createdUtc,
			originHostId,
			SupportedLatestMigration,
			"win-x64",
			[
				("automations/morning-routine.json", Encoding.UTF8.GetBytes("""{"id":"morning-routine","enabled":true}""")),
				("scripts/toggle-mic.json", Encoding.UTF8.GetBytes("""{"id":"toggle-mic"}""")),
			]);

	private sealed class InMemoryBackupStoreProvider(string providerId) : IBackupStoreProvider
	{
		private readonly Dictionary<string, (BackupSnapshotDescriptor Descriptor, byte[] Bytes)> _entries = new(StringComparer.Ordinal);

		public string ProviderId { get; } = providerId;

		public Task<BackupConnectionStatus> ValidateConnectionAsync(CancellationToken cancellationToken = default) =>
			Task.FromResult(new BackupConnectionStatus(
				IsReachable: true,
				IsPrivate: true,
				ProviderId,
				Summary: "In-memory backup store reachable and private."));

		public Task<BackupUploadResult> UploadSnapshotAsync(
			EncryptedSnapshotEnvelope envelope,
			ReadOnlyMemory<byte> serializedEnvelopeBytes,
			CancellationToken cancellationToken = default)
		{
			var locator = $"snapshots/{envelope.CreatedUtc:yyyy-MM-dd}/{envelope.SnapshotId}.dsv.json";
			var descriptor = new BackupSnapshotDescriptor(
				envelope.SnapshotId,
				ProviderId,
				locator,
				envelope.CreatedUtc,
				envelope.OriginHostId,
				envelope.HostSchemaVersion,
				envelope.ItemCount,
				envelope.TotalUncompressedBytes,
				serializedEnvelopeBytes.Length,
				envelope.PayloadSha256);

			_entries[locator] = (descriptor, serializedEnvelopeBytes.ToArray());
			return Task.FromResult(new BackupUploadResult(descriptor, DateTimeOffset.UtcNow, RemoteRevision: "rev-1"));
		}

		public Task<IReadOnlyList<BackupSnapshotDescriptor>> ListSnapshotsAsync(CancellationToken cancellationToken = default)
		{
			IReadOnlyList<BackupSnapshotDescriptor> ordered = _entries.Values
				.Select(static pair => pair.Descriptor)
				.OrderByDescending(static d => d.CreatedUtc)
				.ToArray();
			return Task.FromResult(ordered);
		}

		public Task<ReadOnlyMemory<byte>> DownloadSnapshotAsync(
			BackupSnapshotDescriptor descriptor,
			CancellationToken cancellationToken = default)
		{
			if (!_entries.TryGetValue(descriptor.RemoteLocator, out var entry))
			{
				throw new BackupStoreException(ProviderId, "not-found", $"Snapshot '{descriptor.SnapshotId}' was not found.");
			}

			return Task.FromResult<ReadOnlyMemory<byte>>(entry.Bytes);
		}
	}
}
