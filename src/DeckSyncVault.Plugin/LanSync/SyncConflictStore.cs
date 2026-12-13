using System.Text.Json;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Snapshots;

namespace DeckSyncVault.Plugin.LanSync;

/// <summary>
/// Persists the common sync baseline and quarantined two-sided conflict records under
/// <c>MACRO_DECK_PLUGIN_DATA_DIRECTORY/lan-sync/</c> using atomic writes (E04-REQ-02, INV-2, INV-4).
/// </summary>
public sealed class SyncConflictStore
{
	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		WriteIndented = true,
	};

	private readonly HostPathResolver _pathResolver;

	public SyncConflictStore(HostPathResolver pathResolver)
	{
		_pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
	}

	public async Task<SyncBaselineState> LoadBaselineAsync(CancellationToken cancellationToken = default)
	{
		var baselinePath = GetBaselineFilePath();
		if (!File.Exists(baselinePath))
		{
			return SyncBaselineState.Empty;
		}

		var bytes = await File.ReadAllBytesAsync(baselinePath, cancellationToken).ConfigureAwait(false);
		var dto = JsonSerializer.Deserialize<BaselineDto>(bytes, JsonOptions);
		if (dto?.ItemHashes is null)
		{
			return SyncBaselineState.Empty;
		}

		return new SyncBaselineState(
			dto.FormatVersion,
			dto.UpdatedAtUtc.ToUniversalTime(),
			dto.LastOriginPeerId,
			new Dictionary<string, string>(dto.ItemHashes, StringComparer.OrdinalIgnoreCase));
	}

	public async Task SaveBaselineAsync(SyncBaselineState baseline, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(baseline);
		var dto = new BaselineDto(
			baseline.FormatVersion,
			baseline.UpdatedAtUtc.ToUniversalTime(),
			baseline.LastOriginPeerId,
			new Dictionary<string, string>(baseline.ItemHashes, StringComparer.OrdinalIgnoreCase));

		var bytes = JsonSerializer.SerializeToUtf8Bytes(dto, JsonOptions);
		await AtomicFileOperations
			.WriteBytesAtomicallyAsync(GetBaselineFilePath(), bytes, "lan-baseline", cancellationToken)
			.ConfigureAwait(false);
	}

	public async Task SaveConflictAsync(SyncConflictItem conflict, CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(conflict);
		var dto = new ConflictDto(
			conflict.ConflictId,
			conflict.RelativePathUnderData,
			conflict.DetectedAtUtc.ToUniversalTime(),
			conflict.LocalPeerId,
			conflict.RemotePeerId,
			conflict.BaselineSha256,
			conflict.LocalSha256,
			conflict.LocalContent is null ? null : Convert.ToBase64String(conflict.LocalContent),
			conflict.RemoteSha256,
			conflict.RemoteContent is null ? null : Convert.ToBase64String(conflict.RemoteContent));

		var bytes = JsonSerializer.SerializeToUtf8Bytes(dto, JsonOptions);
		await AtomicFileOperations
			.WriteBytesAtomicallyAsync(GetConflictFilePath(conflict.ConflictId), bytes, "lan-conflict", cancellationToken)
			.ConfigureAwait(false);
	}

	public async Task<IReadOnlyList<SyncConflictItem>> ListOpenConflictsAsync(CancellationToken cancellationToken = default)
	{
		var dir = GetConflictsDirectory();
		if (!Directory.Exists(dir))
		{
			return [];
		}

		var files = Directory.GetFiles(dir, "*.json");
		var results = new List<SyncConflictItem>(files.Length);
		foreach (var file in files)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var bytes = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
			var dto = JsonSerializer.Deserialize<ConflictDto>(bytes, JsonOptions);
			if (dto is not null)
			{
				results.Add(ToConflictItem(dto));
			}
		}

		results.Sort(static (left, right) => right.DetectedAtUtc.CompareTo(left.DetectedAtUtc));
		return results;
	}

	public async Task<SyncConflictItem?> GetConflictAsync(string conflictId, CancellationToken cancellationToken = default)
	{
		if (string.IsNullOrWhiteSpace(conflictId) || conflictId.Contains('/') || conflictId.Contains('\\') || conflictId.Contains("..", StringComparison.Ordinal))
		{
			return null;
		}

		var path = GetConflictFilePath(conflictId.Trim());
		if (!File.Exists(path))
		{
			return null;
		}

		var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
		var dto = JsonSerializer.Deserialize<ConflictDto>(bytes, JsonOptions);
		return dto is null ? null : ToConflictItem(dto);
	}

	public Task MarkResolvedAsync(string conflictId, CancellationToken cancellationToken = default)
	{
		if (string.IsNullOrWhiteSpace(conflictId) || conflictId.Contains('/') || conflictId.Contains('\\') || conflictId.Contains("..", StringComparison.Ordinal))
		{
			return Task.CompletedTask;
		}

		var path = GetConflictFilePath(conflictId.Trim());
		return AtomicFileOperations.DeleteFileWithRetryAsync(path, cancellationToken);
	}

	private string GetLanSyncDirectory() =>
		_pathResolver.ResolveLanSyncDirectory();

	private string GetBaselineFilePath() =>
		Path.Combine(GetLanSyncDirectory(), "baseline.json");

	private string GetConflictsDirectory() =>
		Path.Combine(GetLanSyncDirectory(), "conflicts");

	private string GetConflictFilePath(string conflictId) =>
		Path.Combine(GetConflictsDirectory(), $"{conflictId}.json");

	private static SyncConflictItem ToConflictItem(ConflictDto dto) => new(
		dto.ConflictId,
		dto.RelativePathUnderData,
		dto.DetectedAtUtc.ToUniversalTime(),
		dto.LocalPeerId,
		dto.RemotePeerId,
		dto.BaselineSha256,
		dto.LocalSha256,
		dto.LocalContentBase64 is null ? null : Convert.FromBase64String(dto.LocalContentBase64),
		dto.RemoteSha256,
		dto.RemoteContentBase64 is null ? null : Convert.FromBase64String(dto.RemoteContentBase64));

	private sealed record BaselineDto(
		int FormatVersion,
		DateTimeOffset UpdatedAtUtc,
		string? LastOriginPeerId,
		Dictionary<string, string> ItemHashes);

	private sealed record ConflictDto(
		string ConflictId,
		string RelativePathUnderData,
		DateTimeOffset DetectedAtUtc,
		string LocalPeerId,
		string RemotePeerId,
		string? BaselineSha256,
		string? LocalSha256,
		string? LocalContentBase64,
		string? RemoteSha256,
		string? RemoteContentBase64);
}
