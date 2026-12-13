using System.Text.Json;
using DeckSyncVault.Plugin.HostStorage;
using MacroDeck.Plugin.Hosting;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class SyncAuditLoggerTests
{
	private sealed class CollectingSink : ILogEventSink
	{
		public List<LogEvent> Events { get; } = [];

		public void Emit(LogEvent logEvent) => Events.Add(logEvent);
	}

	private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
	{
		public override DateTimeOffset GetUtcNow() => utcNow;
	}

	[Test]
	public async Task Writes_apply_latency_and_snapshot_audit_records_to_jsonl_and_serilog()
	{
		using var fixture = new MacroDeckFixtureBuilder();
		var sink = new CollectingSink();
		using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
		var now = new DateTimeOffset(2026, 12, 12, 15, 30, 0, TimeSpan.Zero);
		var resolver = CreateResolver(fixture.HostRootDirectory, fixture.PluginDataDirectory);
		using var auditLogger = new SyncAuditLogger(resolver, new FixedTimeProvider(now), logger);

		var started = now.AddMilliseconds(-420);
		var applyResult = await auditLogger.RecordApplyAsync(
			applyId: "apply1234567",
			snapshotId: "snap12345678",
			outcome: "succeeded",
			applyStartedUtc: started,
			applyVerifiedUtc: now,
			durationMs: 420.5,
			reloadOutcome: ApplyReloadOutcome.RestartConfirmationRequired,
			verifiedZeroExclusions: true,
			detail: "Committed 1 file.");

		var rollbackResult = await auditLogger.RecordRollbackAsync(
			operation: "rollback",
			applyId: "apply1234567",
			snapshotId: "snap12345678",
			outcome: "rolled-back",
			verifiedZeroExclusions: true,
			detail: "Restored 7 files.");

		Assert.Multiple(() =>
		{
			Assert.That(applyResult.Persisted, Is.True);
			Assert.That(rollbackResult.Persisted, Is.True);
			Assert.That(File.Exists(applyResult.AuditFilePath), Is.True);
		});

		var lines = await File.ReadAllLinesAsync(applyResult.AuditFilePath!);
		Assert.That(lines, Has.Length.EqualTo(2));

		using var applyDoc = JsonDocument.Parse(lines[0]);
		var applyRoot = applyDoc.RootElement;
		Assert.Multiple(() =>
		{
			Assert.That(applyRoot.GetProperty("operation").GetString(), Is.EqualTo("apply"));
			Assert.That(applyRoot.GetProperty("outcome").GetString(), Is.EqualTo("succeeded"));
			Assert.That(applyRoot.GetProperty("snapshotId").GetString(), Is.EqualTo("snap12345678"));
			Assert.That(applyRoot.GetProperty("applyStartedUtc").GetDateTimeOffset(), Is.EqualTo(started));
			Assert.That(applyRoot.GetProperty("applyVerifiedUtc").GetDateTimeOffset(), Is.EqualTo(now));
			Assert.That(applyRoot.GetProperty("durationMs").GetDouble(), Is.EqualTo(420.5));
			Assert.That(applyRoot.GetProperty("reloadOutcome").GetString(), Is.EqualTo("restart-confirmation-required"));
			Assert.That(applyRoot.GetProperty("verifiedZeroExclusions").GetBoolean(), Is.True);
		});

		using var rollbackDoc = JsonDocument.Parse(lines[1]);
		var rollbackRoot = rollbackDoc.RootElement;
		Assert.Multiple(() =>
		{
			Assert.That(rollbackRoot.GetProperty("operation").GetString(), Is.EqualTo("rollback"));
			Assert.That(rollbackRoot.GetProperty("outcome").GetString(), Is.EqualTo("rolled-back"));
			Assert.That(rollbackRoot.GetProperty("snapshotId").GetString(), Is.EqualTo("snap12345678"));
			Assert.That(rollbackRoot.GetProperty("verifiedZeroExclusions").GetBoolean(), Is.True);
			Assert.That(rollbackRoot.GetProperty("recordedAtUtc").GetDateTimeOffset(), Is.EqualTo(now));
		});

		Assert.That(sink.Events, Has.Count.EqualTo(2));
		Assert.That(sink.Events[0].Properties.ContainsKey("ApplyStartedUtc"), Is.True);
		Assert.That(sink.Events[0].Properties.ContainsKey("ApplyVerifiedUtc"), Is.True);
		Assert.That(sink.Events[0].Properties.ContainsKey("DurationMs"), Is.True);
		Assert.That(sink.Events[0].Properties.ContainsKey("ReloadOutcome"), Is.True);
	}

	[Test]
	public void Refuses_to_write_or_log_audit_record_containing_secret_pattern()
	{
		using var fixture = new MacroDeckFixtureBuilder();
		var sink = new CollectingSink();
		using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
		var resolver = CreateResolver(fixture.HostRootDirectory, fixture.PluginDataDirectory);
		using var auditLogger = new SyncAuditLogger(resolver, TimeProvider.System, logger);

		var secretToken = string.Concat("ghp_", new string('A', 36));
		Assert.ThrowsAsync<SnapshotLeakDetectedException>(() =>
			auditLogger.RecordSnapshotAsync(
				snapshotId: "snap-leak",
				outcome: "succeeded",
				verifiedZeroExclusions: true,
				detail: $"leaked token {secretToken}"));

		Assert.That(sink.Events, Is.Empty);
		Assert.That(File.Exists(resolver.ResolveAuditLogFilePath()), Is.False);
	}

	[TestCase("password", "\"", "supersecret123")]
	[TestCase("api_key", "'", "mysecretkey99")]
	public void Refuses_to_write_or_log_audit_record_with_quoted_secret_assignment_before_json_escaping(
		string keyName,
		string quoteChar,
		string syntheticValue)
	{
		using var fixture = new MacroDeckFixtureBuilder();
		var sink = new CollectingSink();
		using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
		var resolver = CreateResolver(fixture.HostRootDirectory, fixture.PluginDataDirectory);
		using var auditLogger = new SyncAuditLogger(resolver, TimeProvider.System, logger);

		var detail = string.Concat("detail with ", keyName, "=", quoteChar, syntheticValue, quoteChar);
		Assert.ThrowsAsync<SnapshotLeakDetectedException>(() =>
			auditLogger.RecordSnapshotAsync(
				snapshotId: "snap-quoted-leak",
				outcome: "succeeded",
				verifiedZeroExclusions: true,
				detail: detail));

		Assert.That(sink.Events, Is.Empty);
		Assert.That(File.Exists(resolver.ResolveAuditLogFilePath()), Is.False);
	}

	[Test]
	public async Task Surfaces_explicit_failure_when_audit_log_path_is_unwritable()
	{
		using var fixture = new MacroDeckFixtureBuilder();
		// Create a file named 'audit' so creating the 'audit/' directory fails with IOException.
		var blockingFile = Path.Combine(fixture.PluginDataDirectory, "audit");
		await File.WriteAllTextAsync(blockingFile, "not-a-directory");

		var sink = new CollectingSink();
		using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
		var resolver = CreateResolver(fixture.HostRootDirectory, fixture.PluginDataDirectory);
		using var auditLogger = new SyncAuditLogger(resolver, TimeProvider.System, logger);

		var writeResult = await auditLogger.RecordSnapshotAsync(
			snapshotId: "snap-1",
			outcome: "succeeded",
			verifiedZeroExclusions: true);

		Assert.Multiple(() =>
		{
			Assert.That(writeResult.Persisted, Is.False);
			Assert.That(writeResult.ErrorMessage, Is.Not.Null.And.Not.Empty);
			Assert.That(sink.Events.Any(e => e.Level == LogEventLevel.Error), Is.True);
		});
	}

	private static HostPathResolver CreateResolver(string hostRoot, string? pluginDataDir) =>
		new(
			Options.Create(new HostStorageOptions
			{
				HostDataDirectoryOverride = hostRoot,
				PluginDataDirectoryOverride = pluginDataDir,
			}),
			Options.Create(new PluginHostOptions()));
}
