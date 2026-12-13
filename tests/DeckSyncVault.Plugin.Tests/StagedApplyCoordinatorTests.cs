using System.Text.Json;
using DeckSyncVault.Plugin.HostStorage;
using MacroDeck.Plugin.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Serilog;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class StagedApplyCoordinatorTests
{
	private sealed class AdjustableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
	{
		private DateTimeOffset _utcNow = initialUtc;

		public override DateTimeOffset GetUtcNow() => _utcNow;

		public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
	}

	[Test]
	public async Task Aborts_before_snapshot_or_host_mutation_when_schema_migration_is_unrecognized()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations()
			.WithDatabaseMigrations("20270501000000_UnsupportedFutureSchema");

		var profilePath = Path.Combine(fixture.DataDirectory, "profiles", "78431ebb-0ebd-4767-86ca-3ba89997f6b0.json");
		var originalBytes = await File.ReadAllBytesAsync(profilePath);

		using var env = CreateEnvironment(fixture);
		var mutation = await ProfileButtonMutator.PrepareTestButtonUpdateAsync(
			fixture.DataDirectory,
			new TestButtonUpdateRequest(Label: "Should Abort"));

		Assert.ThrowsAsync<HostVersionMismatchException>(() =>
			env.Adapter.ApplyDeckUpdateAsync(new StagedDeckUpdateRequest([mutation.FileChange])));

		var actualBytes = await File.ReadAllBytesAsync(profilePath);
		Assert.Multiple(() =>
		{
			Assert.That(actualBytes, Is.EqualTo(originalBytes));
			Assert.That(env.Store.ListSnapshotDirectories(), Is.Empty);
			Assert.That(Directory.Exists(Path.Combine(fixture.PluginDataDirectory, "apply-staging")), Is.False);
		});
	}

	[Test]
	public async Task Aborts_before_snapshot_or_host_mutation_when_staged_profile_json_is_invalid()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		var profilePath = Path.Combine(fixture.DataDirectory, "profiles", "78431ebb-0ebd-4767-86ca-3ba89997f6b0.json");
		var originalBytes = await File.ReadAllBytesAsync(profilePath);

		using var env = CreateEnvironment(fixture);
		var badChange = StagedFileChange.WriteUtf8(
			"profiles/78431ebb-0ebd-4767-86ca-3ba89997f6b0.json",
			"""{"id":"78431ebb-0ebd-4767-86ca-3ba89997f6b0","name":"Broken"}""");

		Assert.ThrowsAsync<HostVersionMismatchException>(() =>
			env.Adapter.ApplyDeckUpdateAsync(new StagedDeckUpdateRequest([badChange])));

		var actualBytes = await File.ReadAllBytesAsync(profilePath);
		Assert.Multiple(() =>
		{
			Assert.That(actualBytes, Is.EqualTo(originalBytes));
			Assert.That(env.Store.ListSnapshotDirectories(), Is.Empty);
		});
	}

	[TestCase("../keys/host-identity.pem")]
	[TestCase("../companion-app/pairings.json")]
	[TestCase("../database.db")]
	[TestCase("profiles/secret-approvals/approval.json")]
	[TestCase("icons/staging/pending.webp")]
	[TestCase("unrecognized/file.json")]
	public void Rejects_excluded_or_unsafe_target_paths_without_mutating_host(string unsafeRelativePath)
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		using var env = CreateEnvironment(fixture);
		var change = StagedFileChange.WriteUtf8(unsafeRelativePath, """{"tampered":true}""");

		Assert.ThrowsAsync<UnsafeHostPathException>(() =>
			env.Adapter.ApplyDeckUpdateAsync(new StagedDeckUpdateRequest([change])));

		Assert.That(env.Store.ListSnapshotDirectories(), Is.Empty);
	}

	[Test]
	public async Task Commits_staged_button_update_atomically_preserving_excluded_host_files_and_recording_telemetry()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		var excludedBefore = SnapshotExcludedHostBytes(fixture);
		var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
		using var env = CreateEnvironment(fixture, clock);

		var mutation = await ProfileButtonMutator.PrepareTestButtonUpdateAsync(
			fixture.DataDirectory,
			new TestButtonUpdateRequest(Label: "E01 Live Button", PositionX: 2, PositionY: 1));

		var result = await env.Adapter.ApplyDeckUpdateAsync(
			new StagedDeckUpdateRequest([mutation.FileChange], Reason: "e01-test"),
			reloadProbeAsync: _ =>
			{
				clock.Advance(TimeSpan.FromMilliseconds(35));
				return Task.FromResult(ApplyReloadOutcome.RestartConfirmationRequired);
			});

		Assert.Multiple(() =>
		{
			Assert.That(result.VerifiedZeroExclusions, Is.True);
			Assert.That(result.AuditPersisted, Is.True);
			Assert.That(result.ReloadOutcome, Is.EqualTo(ApplyReloadOutcome.RestartConfirmationRequired));
			Assert.That(result.DurationMs, Is.EqualTo(35).Within(0.01));
			Assert.That(result.ApplyVerifiedUtc, Is.GreaterThan(result.ApplyStartedUtc));
			Assert.That(env.Store.ListSnapshotDirectories(), Has.Count.EqualTo(1));
		});

		// Verify committed profile contains the button.
		var profilePath = Path.Combine(fixture.DataDirectory, "profiles", "78431ebb-0ebd-4767-86ca-3ba89997f6b0.json");
		using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(profilePath));
		var widgets = doc.RootElement.GetProperty("folders")[0].GetProperty("widgets");
		Assert.That(widgets.GetArrayLength(), Is.EqualTo(1));
		Assert.That(widgets[0].GetProperty("id").GetString(), Is.EqualTo(ProfileButtonMutator.DefaultTestButtonId));

		// Verify excluded files (keys/, companion-app/, config/, database.db, secret-approvals/, icons/staging/) untouched.
		AssertExcludedHostBytesUnchanged(fixture, excludedBefore);

		// Verify staging directory cleaned up after commit.
		var stagingRoot = Path.Combine(fixture.PluginDataDirectory, "apply-staging");
		Assert.That(Directory.Exists(stagingRoot) ? Directory.GetFileSystemEntries(stagingRoot) : [], Is.Empty);

		// Verify OKR-1 + OKR-2 audit records exist in audit/sync-audit.jsonl with zero secret leaks.
		var auditPath = Path.Combine(fixture.PluginDataDirectory, "audit", "sync-audit.jsonl");
		var auditLines = await File.ReadAllLinesAsync(auditPath);
		Assert.That(auditLines, Has.Length.EqualTo(2));
		Assert.That(auditLines.Any(l => l.Contains("\"operation\":\"snapshot\"", StringComparison.Ordinal)), Is.True);
		Assert.That(auditLines.Any(l => l.Contains("\"operation\":\"apply\"", StringComparison.Ordinal)
			&& l.Contains("\"reloadOutcome\":\"restart-confirmation-required\"", StringComparison.Ordinal)), Is.True);
	}

	[TestCase(nameof(ApplyFaultInjectionPoint.AfterJournalCreated))]
	[TestCase(nameof(ApplyFaultInjectionPoint.AfterStagingFilesWritten))]
	[TestCase(nameof(ApplyFaultInjectionPoint.BeforeCommitSwap))]
	[TestCase(nameof(ApplyFaultInjectionPoint.MidCommitAfterFirstFile))]
	[TestCase(nameof(ApplyFaultInjectionPoint.AfterCommitBeforeJournalComplete))]
	public async Task Rolls_back_syncable_files_and_deletes_orphans_on_mid_apply_fault(string faultPointName)
	{
		var faultPoint = Enum.Parse<ApplyFaultInjectionPoint>(faultPointName);
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		var syncableBefore = CaptureSyncableBytes(fixture.DataDirectory);
		var excludedBefore = SnapshotExcludedHostBytes(fixture);

		using var env = CreateEnvironment(fixture);

		var mutation = await ProfileButtonMutator.PrepareTestButtonUpdateAsync(
			fixture.DataDirectory,
			new TestButtonUpdateRequest(Label: "Should Roll Back"));

		// Batch creates a brand-new syncable automation file (sorted first alphabetically) AND mutates the profile,
		// so MidCommitAfterFirstFile leaves an orphaned new file on disk before rollback runs.
		var orphanRelativePath = "automations/aaa-orphan-created-mid-apply.json";
		var request = new StagedDeckUpdateRequest(
			[
				StagedFileChange.WriteUtf8(orphanRelativePath, """{"id":"orphan"}"""),
				mutation.FileChange,
			],
			Reason: $"fault-{faultPoint}");

		var ex = Assert.ThrowsAsync<DeckApplyFailedException>(() =>
			env.Coordinator.ApplyDeckUpdateInternalAsync(
				request,
				reloadProbeAsync: null,
				faultHook: point =>
				{
					if (point == faultPoint)
					{
						throw new IOException($"Simulated mid-apply interruption at {point}.");
					}
				},
				simulateProcessCrashOnFault: false,
				CancellationToken.None));

		Assert.Multiple(() =>
		{
			Assert.That(ex, Is.Not.Null);
			Assert.That(ex!.RollbackSucceeded, Is.True);
			Assert.That(File.Exists(Path.Combine(fixture.DataDirectory, orphanRelativePath.Replace('/', Path.DirectorySeparatorChar))), Is.False);
		});

		// Every syncable file must match pre-change bytes exactly, and excluded files must be untouched.
		AssertSyncableBytesEqual(fixture.DataDirectory, syncableBefore);
		AssertExcludedHostBytesUnchanged(fixture, excludedBefore);

		// Verify rollback audit record recorded with verifiedZeroExclusions = true.
		var auditPath = Path.Combine(fixture.PluginDataDirectory, "audit", "sync-audit.jsonl");
		var auditText = await File.ReadAllTextAsync(auditPath);
		Assert.That(auditText, Does.Contain("\"operation\":\"rollback\""));
		Assert.That(auditText, Does.Contain("\"outcome\":\"rolled-back\""));
		Assert.That(auditText, Does.Contain("\"verifiedZeroExclusions\":true"));
		Assert.That(auditText, Does.Not.Contain("TESTSYNTHETICKEYDATA"));
		Assert.That(auditText, Does.Not.Contain("synthetic-pairing-secret"));
	}

	[Test]
	public async Task Startup_recovery_restores_host_state_from_incomplete_committing_journal_after_simulated_crash()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		var syncableBefore = CaptureSyncableBytes(fixture.DataDirectory);
		var excludedBefore = SnapshotExcludedHostBytes(fixture);

		using var env = CreateEnvironment(fixture);
		var mutation = await ProfileButtonMutator.PrepareTestButtonUpdateAsync(
			fixture.DataDirectory,
			new TestButtonUpdateRequest(Label: "Crashed Mid-Commit"));

		var orphanRelativePath = "automations/aaa-crashed-orphan.json";
		var request = new StagedDeckUpdateRequest(
			[
				StagedFileChange.WriteUtf8(orphanRelativePath, """{"id":"crashed-orphan"}"""),
				mutation.FileChange,
			],
			Reason: "crash-test");

		// Simulate abrupt process kill after first file is written to data/ (bypassing inline catch rollback).
		Assert.ThrowsAsync<IOException>(() =>
			env.Coordinator.ApplyDeckUpdateInternalAsync(
				request,
				reloadProbeAsync: null,
				faultHook: point =>
				{
					if (point == ApplyFaultInjectionPoint.MidCommitAfterFirstFile)
					{
						throw new IOException("Simulated power loss mid-commit.");
					}
				},
				simulateProcessCrashOnFault: true,
				CancellationToken.None));

		// Confirm host data/ is currently dirty (orphan exists) and journal remains on disk.
		var orphanFullPath = Path.Combine(fixture.DataDirectory, orphanRelativePath.Replace('/', Path.DirectorySeparatorChar));
		Assert.That(File.Exists(orphanFullPath), Is.True);

		// Simulate next startup recovery pass.
		var recovery = await env.Adapter.RecoverInterruptedAppliesAsync();

		Assert.Multiple(() =>
		{
			Assert.That(recovery.RecoveredCount, Is.EqualTo(1));
			Assert.That(recovery.FailedCount, Is.EqualTo(0));
			Assert.That(File.Exists(orphanFullPath), Is.False);
		});

		AssertSyncableBytesEqual(fixture.DataDirectory, syncableBefore);
		AssertExcludedHostBytesUnchanged(fixture, excludedBefore);

		var auditPath = Path.Combine(fixture.PluginDataDirectory, "audit", "sync-audit.jsonl");
		var auditText = await File.ReadAllTextAsync(auditPath);
		Assert.That(auditText, Does.Contain("\"operation\":\"startup-recovery\""));
		Assert.That(auditText, Does.Contain("\"outcome\":\"recovered\""));
	}

	[Test]
	public async Task Startup_recovery_reports_explicit_failure_when_snapshot_archive_is_missing()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		using var env = CreateEnvironment(fixture);
		var mutation = await ProfileButtonMutator.PrepareTestButtonUpdateAsync(
			fixture.DataDirectory,
			new TestButtonUpdateRequest(Label: "Missing Snapshot Crash"));

		Assert.ThrowsAsync<IOException>(() =>
			env.Coordinator.ApplyDeckUpdateInternalAsync(
				new StagedDeckUpdateRequest([mutation.FileChange]),
				reloadProbeAsync: null,
				faultHook: point =>
				{
					if (point == ApplyFaultInjectionPoint.MidCommitAfterFirstFile)
					{
						throw new IOException("Simulated crash.");
					}
				},
				simulateProcessCrashOnFault: true,
				CancellationToken.None));

		// Delete the snapshot directory to simulate unrecoverable snapshot corruption.
		foreach (var snapDir in env.Store.ListSnapshotDirectories())
		{
			Directory.Delete(snapDir, recursive: true);
		}

		var recovery = await env.Adapter.RecoverInterruptedAppliesAsync();

		Assert.Multiple(() =>
		{
			Assert.That(recovery.RecoveredCount, Is.EqualTo(0));
			Assert.That(recovery.FailedCount, Is.EqualTo(1));
			Assert.That(recovery.FailureMessages, Has.Count.EqualTo(1));
		});

		var auditPath = Path.Combine(fixture.PluginDataDirectory, "audit", "sync-audit.jsonl");
		var auditText = await File.ReadAllTextAsync(auditPath);
		Assert.That(auditText, Does.Contain("\"operation\":\"startup-recovery\""));
		Assert.That(auditText, Does.Contain("\"outcome\":\"failed\""));
		Assert.That(auditText, Does.Contain("\"verifiedZeroExclusions\":false"));
	}

	[Test]
	public async Task Explicit_rollback_from_snapshot_restores_prior_state_and_preserves_excluded_files()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		var syncableBefore = CaptureSyncableBytes(fixture.DataDirectory);
		var excludedBefore = SnapshotExcludedHostBytes(fixture);

		using var env = CreateEnvironment(fixture);
		var mutation = await ProfileButtonMutator.PrepareTestButtonUpdateAsync(
			fixture.DataDirectory,
			new TestButtonUpdateRequest(Label: "Temporary Button"));

		var applyResult = await env.Adapter.ApplyDeckUpdateAsync(
			new StagedDeckUpdateRequest(
			[
				mutation.FileChange,
				StagedFileChange.WriteUtf8("scripts/temp-script.json", """{"id":"temp"}"""),
			]));

		var restoreResult = await env.Adapter.RollbackFromSnapshotAsync(applyResult.SnapshotDirectory);

		Assert.Multiple(() =>
		{
			Assert.That(restoreResult.SnapshotId, Is.EqualTo(applyResult.SnapshotId));
			Assert.That(restoreResult.DeletedOrphanedFileCount, Is.EqualTo(1));
			Assert.That(restoreResult.VerifiedZeroExclusions, Is.True);
		});

		AssertSyncableBytesEqual(fixture.DataDirectory, syncableBefore);
		AssertExcludedHostBytesUnchanged(fixture, excludedBefore);
	}

	[Test]
	public async Task Applies_cleanly_while_active_host_holds_sqlite_wal_connection_and_transient_file_lock()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		await using var activeHostDb = await OpenActiveHostWalConnectionAsync(fixture.DatabaseFilePath);

		// Hold a real read lock on the profile JSON before apply starts, then release it deterministically on first retry.
		var profilePath = Path.Combine(fixture.DataDirectory, "profiles", "78431ebb-0ebd-4767-86ca-3ba89997f6b0.json");
		using var env = CreateEnvironment(fixture);
		var mutation = await ProfileButtonMutator.PrepareTestButtonUpdateAsync(
			fixture.DataDirectory,
			new TestButtonUpdateRequest(Label: "Active Host Button"));

		FileStream? transientLock = new(profilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
		var retryObserved = 0;
		try
		{
			using var retryScope = AtomicFileOperations.SetRetryObserverForTesting((path, _) =>
			{
				if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(profilePath), StringComparison.OrdinalIgnoreCase))
				{
					Interlocked.Increment(ref retryObserved);
					Interlocked.Exchange(ref transientLock, null)?.Dispose();
				}
			});

			var applyResult = await env.Adapter.ApplyDeckUpdateAsync(new StagedDeckUpdateRequest([mutation.FileChange]));
			Assert.That(applyResult.VerifiedZeroExclusions, Is.True);
			if (OperatingSystem.IsWindows())
			{
				Assert.That(retryObserved, Is.GreaterThanOrEqualTo(1));
			}
		}
		finally
		{
			Interlocked.Exchange(ref transientLock, null)?.Dispose();
		}

		await AssertSqliteIntegrityOkAsync(activeHostDb);
	}

	[Test]
	public async Task Rolls_back_mid_commit_fault_cleanly_while_active_host_holds_sqlite_wal_connection()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		await using var activeHostDb = await OpenActiveHostWalConnectionAsync(fixture.DatabaseFilePath);

		using var env = CreateEnvironment(fixture);
		var syncableBefore = CaptureSyncableBytes(fixture.DataDirectory);
		var mutation = await ProfileButtonMutator.PrepareTestButtonUpdateAsync(
			fixture.DataDirectory,
			new TestButtonUpdateRequest(Label: "Interrupted Under WAL"));

		var rollbackEx = Assert.ThrowsAsync<DeckApplyFailedException>(() =>
			env.Coordinator.ApplyDeckUpdateInternalAsync(
				new StagedDeckUpdateRequest([mutation.FileChange]),
				reloadProbeAsync: null,
				faultHook: p =>
				{
					if (p == ApplyFaultInjectionPoint.MidCommitAfterFirstFile)
					{
						throw new IOException("Transient host interruption");
					}
				},
				simulateProcessCrashOnFault: false,
				CancellationToken.None));

		Assert.That(rollbackEx!.RollbackSucceeded, Is.True);
		AssertSyncableBytesEqual(fixture.DataDirectory, syncableBefore);
		await AssertSqliteIntegrityOkAsync(activeHostDb);
	}

	[Test]
	public async Task Explicit_snapshot_rollback_preserves_sqlite_wal_integrity()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		var syncableBefore = CaptureSyncableBytes(fixture.DataDirectory);
		await using var activeHostDb = await OpenActiveHostWalConnectionAsync(fixture.DatabaseFilePath);

		using var env = CreateEnvironment(fixture);
		var mutation = await ProfileButtonMutator.PrepareTestButtonUpdateAsync(
			fixture.DataDirectory,
			new TestButtonUpdateRequest(Label: "Before Explicit Rollback"));

		var applyResult = await env.Adapter.ApplyDeckUpdateAsync(new StagedDeckUpdateRequest([mutation.FileChange]));
		await env.Adapter.RollbackFromSnapshotAsync(applyResult.SnapshotDirectory);

		AssertSyncableBytesEqual(fixture.DataDirectory, syncableBefore);
		await AssertSqliteIntegrityOkAsync(activeHostDb);
	}

	[Test]
	public async Task Serializes_concurrent_applies_without_corrupting_profile_json()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		using var env = CreateEnvironment(fixture);
		var baseMutation = await ProfileButtonMutator.PrepareTestButtonUpdateAsync(
			fixture.DataDirectory,
			new TestButtonUpdateRequest(Label: "Concurrent A"));

		var tasks = Enumerable.Range(0, 4).Select(async i =>
		{
			var change = StagedFileChange.WriteUtf8($"automations/concurrent-{i}.json", $$"""{"id":"c-{{i}}"}""");
			return await env.Adapter.ApplyDeckUpdateAsync(new StagedDeckUpdateRequest([baseMutation.FileChange, change]));
		}).ToArray();

		var results = await Task.WhenAll(tasks);
		Assert.That(results, Has.Length.EqualTo(4));
		Assert.That(results.All(static r => r.VerifiedZeroExclusions && r.AuditPersisted), Is.True);

		var stagingRoot = Path.Combine(fixture.PluginDataDirectory, "apply-staging");
		Assert.That(Directory.Exists(stagingRoot) ? Directory.GetFileSystemEntries(stagingRoot) : [], Is.Empty);
	}

	[Test]
	public async Task Records_failed_snapshot_audit_entry_when_secret_leak_is_detected()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		fixture.WriteFileUnderData(
			"scripts/leaked.py",
			string.Concat("-----", "BEGIN PRIVATE KEY-----\nTESTSECRET\n-----", "END PRIVATE KEY-----"));

		using var env = CreateEnvironment(fixture);

		Assert.ThrowsAsync<SnapshotLeakDetectedException>(() => env.Adapter.CreatePreChangeSnapshotAsync("leak-audit"));

		var auditPath = Path.Combine(fixture.PluginDataDirectory, "audit", "sync-audit.jsonl");
		Assert.That(File.Exists(auditPath), Is.True);
		var auditText = await File.ReadAllTextAsync(auditPath);
		Assert.Multiple(() =>
		{
			Assert.That(auditText, Does.Contain("\"operation\":\"snapshot\""));
			Assert.That(auditText, Does.Contain("\"outcome\":\"failed\""));
			Assert.That(auditText, Does.Contain("\"verifiedZeroExclusions\":false"));
			Assert.That(auditText, Does.Not.Contain("TESTSECRET"));
		});
	}

	[Test]
	public async Task Does_not_roll_back_committed_apply_when_post_commit_reload_probe_throws()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		using var env = CreateEnvironment(fixture);
		var mutation = await ProfileButtonMutator.PrepareTestButtonUpdateAsync(
			fixture.DataDirectory,
			new TestButtonUpdateRequest(Label: "Committed Despite Probe Failure"));

		var result = await env.Adapter.ApplyDeckUpdateAsync(
			new StagedDeckUpdateRequest([mutation.FileChange], Reason: "probe-throws"),
			reloadProbeAsync: _ => throw new InvalidOperationException("Simulated reload probe fault."));

		Assert.Multiple(() =>
		{
			Assert.That(result.ReloadOutcome, Is.EqualTo(ApplyReloadOutcome.RestartConfirmationRequired));
			Assert.That(result.AuditPersisted, Is.True);
		});

		var profilePath = Path.Combine(fixture.DataDirectory, "profiles", "78431ebb-0ebd-4767-86ca-3ba89997f6b0.json");
		Assert.That(await File.ReadAllTextAsync(profilePath), Does.Contain("Committed Despite Probe Failure"));
	}

	[Test]
	public async Task Propagates_operation_canceled_exception_after_rolling_back_when_caller_cancels_mid_apply()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		var syncableBefore = CaptureSyncableBytes(fixture.DataDirectory);
		using var env = CreateEnvironment(fixture);
		using var cts = new CancellationTokenSource();

		var mutation = await ProfileButtonMutator.PrepareTestButtonUpdateAsync(
			fixture.DataDirectory,
			new TestButtonUpdateRequest(Label: "Cancelled Mid-Commit"));

		var orphanRelativePath = "automations/aaa-cancel-orphan.json";
		var request = new StagedDeckUpdateRequest(
		[
			StagedFileChange.WriteUtf8(orphanRelativePath, """{"id":"cancel-orphan"}"""),
			mutation.FileChange,
		]);

		Assert.ThrowsAsync<OperationCanceledException>(() =>
			env.Coordinator.ApplyDeckUpdateInternalAsync(
				request,
				reloadProbeAsync: null,
				faultHook: point =>
				{
					if (point == ApplyFaultInjectionPoint.MidCommitAfterFirstFile)
					{
						cts.Cancel();
						cts.Token.ThrowIfCancellationRequested();
					}
				},
				simulateProcessCrashOnFault: false,
				cts.Token));

		AssertSyncableBytesEqual(fixture.DataDirectory, syncableBefore);
		Assert.That(
			File.Exists(Path.Combine(fixture.DataDirectory, orphanRelativePath.Replace('/', Path.DirectorySeparatorChar))),
			Is.False);
	}

	[TestCase(StagedApplyCoordinator.StatusCommitting)]
	[TestCase(StagedApplyCoordinator.StatusRollbackFailed)]
	public async Task Blocks_new_apply_without_mutating_host_when_unresolved_journal_exists(string unresolvedStatus)
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		var profilePath = Path.Combine(fixture.DataDirectory, "profiles", "78431ebb-0ebd-4767-86ca-3ba89997f6b0.json");
		var originalBytes = await File.ReadAllBytesAsync(profilePath);

		using var env = CreateEnvironment(fixture);
		var stagingDir = Path.Combine(fixture.PluginDataDirectory, "apply-staging", "unresolved01");
		Directory.CreateDirectory(stagingDir);
		await File.WriteAllTextAsync(
			Path.Combine(stagingDir, StagedApplyCoordinator.JournalFileName),
			JsonSerializer.Serialize(new
			{
				formatVersion = 1,
				applyId = "unresolved01",
				snapshotId = "snap-old",
				snapshotDirectory = Path.Combine(fixture.PluginDataDirectory, "snapshots", "snap-old"),
				hostRootDirectory = fixture.HostRootDirectory,
				targetDataDirectory = fixture.DataDirectory,
				status = unresolvedStatus,
				startedAtUtc = DateTimeOffset.UtcNow,
				updatedAtUtc = DateTimeOffset.UtcNow,
				entries = Array.Empty<object>(),
			}));

		var mutation = await ProfileButtonMutator.PrepareTestButtonUpdateAsync(
			fixture.DataDirectory,
			new TestButtonUpdateRequest(Label: "Should Be Blocked"));

		var ex = Assert.ThrowsAsync<DeckApplyFailedException>(() =>
			env.Adapter.ApplyDeckUpdateAsync(new StagedDeckUpdateRequest([mutation.FileChange])));

		Assert.Multiple(() =>
		{
			Assert.That(ex, Is.Not.Null);
			Assert.That(ex!.RollbackSucceeded, Is.False);
			Assert.That(ex.ApplyId, Is.EqualTo("unresolved01"));
			Assert.That(env.Store.ListSnapshotDirectories(), Is.Empty);
		});
		Assert.That(await File.ReadAllBytesAsync(profilePath), Is.EqualTo(originalBytes));
	}

	[Test]
	public async Task Startup_recovery_processes_incomplete_journals_descending_by_started_at_so_oldest_clean_snapshot_wins()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero));
		using var env = CreateEnvironment(fixture, clock);

		var profilePath = Path.Combine(fixture.DataDirectory, "profiles", "78431ebb-0ebd-4767-86ca-3ba89997f6b0.json");
		var oldestCleanBytes = await File.ReadAllBytesAsync(profilePath);

		// Snapshot 1 (oldest clean state) captured at T+0.
		var oldestSnapshot = await env.Adapter.CreatePreChangeSnapshotAsync("oldest-clean");

		// Mutate profile and capture Snapshot 2 (intermediate dirty state) at T+5m.
		var intermediateMutation = await ProfileButtonMutator.PrepareTestButtonUpdateAsync(
			fixture.DataDirectory,
			new TestButtonUpdateRequest(Label: "Intermediate Dirty"));
		await File.WriteAllBytesAsync(profilePath, intermediateMutation.FileChange.Content!.Value.ToArray());

		clock.Advance(TimeSpan.FromMinutes(5));
		var newerSnapshot = await env.Adapter.CreatePreChangeSnapshotAsync("newer-dirty");

		// Plant two incomplete committing journals whose folder names sort in the OPPOSITE order of StartedAtUtc:
		// 'aaa-newer' has T+5m (newer), 'zzz-older' has T+0 (older).
		var stagingRoot = Path.Combine(fixture.PluginDataDirectory, "apply-staging");
		Directory.CreateDirectory(Path.Combine(stagingRoot, "aaa-newer"));
		Directory.CreateDirectory(Path.Combine(stagingRoot, "zzz-older"));

		await File.WriteAllTextAsync(
			Path.Combine(stagingRoot, "aaa-newer", StagedApplyCoordinator.JournalFileName),
			JsonSerializer.Serialize(new
			{
				formatVersion = 1,
				applyId = "aaa-newer",
				snapshotId = newerSnapshot.SnapshotId,
				snapshotDirectory = newerSnapshot.SnapshotDirectory,
				hostRootDirectory = fixture.HostRootDirectory,
				targetDataDirectory = fixture.DataDirectory,
				status = StagedApplyCoordinator.StatusCommitting,
				startedAtUtc = new DateTimeOffset(2026, 12, 12, 10, 5, 0, TimeSpan.Zero),
				updatedAtUtc = new DateTimeOffset(2026, 12, 12, 10, 5, 1, TimeSpan.Zero),
				entries = Array.Empty<object>(),
			}));

		await File.WriteAllTextAsync(
			Path.Combine(stagingRoot, "zzz-older", StagedApplyCoordinator.JournalFileName),
			JsonSerializer.Serialize(new
			{
				formatVersion = 1,
				applyId = "zzz-older",
				snapshotId = oldestSnapshot.SnapshotId,
				snapshotDirectory = oldestSnapshot.SnapshotDirectory,
				hostRootDirectory = fixture.HostRootDirectory,
				targetDataDirectory = fixture.DataDirectory,
				status = StagedApplyCoordinator.StatusCommitting,
				startedAtUtc = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero),
				updatedAtUtc = new DateTimeOffset(2026, 12, 12, 10, 0, 1, TimeSpan.Zero),
				entries = Array.Empty<object>(),
			}));

		var recovery = await env.Adapter.RecoverInterruptedAppliesAsync();

		Assert.Multiple(() =>
		{
			Assert.That(recovery.RecoveredCount, Is.EqualTo(2));
			Assert.That(recovery.FailedCount, Is.EqualTo(0));
			Assert.That(recovery.RecoveredApplyIds[0], Is.EqualTo("aaa-newer"));
			Assert.That(recovery.RecoveredApplyIds[1], Is.EqualTo("zzz-older"));
		});

		Assert.That(await File.ReadAllBytesAsync(profilePath), Is.EqualTo(oldestCleanBytes));
	}

	private static Dictionary<string, byte[]> CaptureSyncableBytes(string dataDirectory)
	{
		var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
		foreach (var entry in HostExclusionPolicy.EnumerateSyncableFiles(dataDirectory))
		{
			map[entry.RelativePathUnderData] = File.ReadAllBytes(entry.FullPath);
		}

		return map;
	}

	private static async Task<SqliteConnection> OpenActiveHostWalConnectionAsync(string databaseFilePath)
	{
		var hostConnString = new SqliteConnectionStringBuilder
		{
			DataSource = databaseFilePath,
			Mode = SqliteOpenMode.ReadWrite,
			Pooling = false,
		}.ToString();

		var connection = new SqliteConnection(hostConnString);
		await connection.OpenAsync();
		await using var walCmd = connection.CreateCommand();
		walCmd.CommandText = "PRAGMA journal_mode = WAL; SELECT COUNT(*) FROM __EFMigrationsHistory;";
		await walCmd.ExecuteScalarAsync();
		return connection;
	}

	private static async Task AssertSqliteIntegrityOkAsync(SqliteConnection connection)
	{
		await using var integrityCmd = connection.CreateCommand();
		integrityCmd.CommandText = "PRAGMA integrity_check;";
		var integrity = (string?)await integrityCmd.ExecuteScalarAsync();
		Assert.That(integrity, Is.EqualTo("ok"));
	}

	private static void AssertSyncableBytesEqual(string dataDirectory, Dictionary<string, byte[]> expected)
	{
		Assert.That(expected, Is.Not.Empty, "Expected syncable file snapshot must not be empty.");
		var actual = CaptureSyncableBytes(dataDirectory);
		Assert.That(actual.Keys.OrderBy(static k => k, StringComparer.Ordinal),
			Is.EqualTo(expected.Keys.OrderBy(static k => k, StringComparer.Ordinal)));

		foreach (var (relativePath, expectedBytes) in expected)
		{
			Assert.That(actual[relativePath], Is.EqualTo(expectedBytes), $"Mismatch in syncable file '{relativePath}'.");
		}
	}

	private static Dictionary<string, byte[]> SnapshotExcludedHostBytes(MacroDeckFixtureBuilder fixture)
	{
		string[] excludedRelativePaths =
		[
			"keys/host-identity.pem",
			"companion-app/pairings.json",
			"config/host-settings.json",
			"database.db",
			"data/profiles/secret-approvals/backfilled/approval.json",
			"data/icons/staging/pending.webp",
		];

		var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
		foreach (var rel in excludedRelativePaths)
		{
			var fullPath = Path.Combine(fixture.HostRootDirectory, rel.Replace('/', Path.DirectorySeparatorChar));
			map[rel] = File.ReadAllBytes(fullPath);
		}

		return map;
	}

	private static void AssertExcludedHostBytesUnchanged(
		MacroDeckFixtureBuilder fixture,
		Dictionary<string, byte[]> expected)
	{
		Assert.That(expected, Is.Not.Empty, "Expected excluded file snapshot must not be empty.");
		foreach (var (rel, expectedBytes) in expected)
		{
			var fullPath = Path.Combine(fixture.HostRootDirectory, rel.Replace('/', Path.DirectorySeparatorChar));
			Assert.That(File.Exists(fullPath), Is.True, $"Excluded file '{rel}' must still exist.");
			Assert.That(File.ReadAllBytes(fullPath), Is.EqualTo(expectedBytes), $"Excluded file '{rel}' was modified.");
		}
	}

	private static TestEnvironment CreateEnvironment(
		MacroDeckFixtureBuilder fixture,
		TimeProvider? timeProvider = null,
		int maxRetained = 20)
	{
		var clock = timeProvider ?? TimeProvider.System;
		var storageOptions = Options.Create(new HostStorageOptions
		{
			HostDataDirectoryOverride = fixture.HostRootDirectory,
			PluginDataDirectoryOverride = fixture.PluginDataDirectory,
			MaxRetainedSnapshots = maxRetained,
		});

		var resolver = new HostPathResolver(storageOptions, Options.Create(new PluginHostOptions()));
		var guard = new HostSchemaGuard(clock);
		var store = new PreChangeSnapshotStore(resolver, storageOptions, clock);
		var logger = new LoggerConfiguration().CreateLogger();
		var auditLogger = new SyncAuditLogger(resolver, clock, logger);
		var coordinator = new StagedApplyCoordinator(resolver, guard, store, auditLogger, clock, logger);
		var adapter = new HostStateAdapter(resolver, guard, store, coordinator, auditLogger, logger);

		return new TestEnvironment(adapter, coordinator, store, auditLogger, logger);
	}

	private sealed record TestEnvironment(
		HostStateAdapter Adapter,
		StagedApplyCoordinator Coordinator,
		PreChangeSnapshotStore Store,
		SyncAuditLogger AuditLogger,
		ILogger Logger) : IDisposable
	{
		public void Dispose()
		{
			Coordinator.Dispose();
			AuditLogger.Dispose();
			Store.Dispose();
			if (Logger is IDisposable disposableLogger)
			{
				disposableLogger.Dispose();
			}
		}
	}
}
