using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeckSyncVault.Plugin.Snapshots;
using Serilog;

namespace DeckSyncVault.Plugin.HostStorage;

public sealed record LiveMcpCapturedState(
	string ContractVersion,
	int ProfileCount,
	IReadOnlyList<CanonicalSnapshotItem> Items);

public sealed record DestructiveChangeSummary(
	int UpdatedProfiles,
	int UpdatedFolders,
	int UpdatedWidgets,
	int UpdatedVariables,
	int DeletedItems,
	int ScriptChanges,
	int AutomationChanges,
	IReadOnlyList<string> SampleNames)
{
	public int TotalCount =>
		UpdatedProfiles + UpdatedFolders + UpdatedWidgets + UpdatedVariables
		+ DeletedItems + ScriptChanges + AutomationChanges;
}

public sealed record LiveMcpMergePlan(
	IReadOnlyList<JsonObject> AdditiveChanges,
	IReadOnlyList<JsonObject> DestructiveOrSensitiveChanges,
	IReadOnlyList<CanonicalSnapshotItem> DestructiveItemsForQuarantine,
	IReadOnlyList<string> DestructiveDeletesForQuarantine,
	DestructiveChangeSummary Summary)
{
	public bool HasAdditiveChanges => AdditiveChanges.Count > 0;

	public bool HasDestructiveChanges => DestructiveOrSensitiveChanges.Count > 0;
}

public sealed record LiveMcpBatchApplyResult(
	int AppliedCount,
	IReadOnlyList<string> BatchIds);

public sealed record LiveMcpUndoResult(
	bool Undone,
	string? BatchId,
	IReadOnlyList<string> Problems);

public sealed record LiveMcpRestoreSummary(
	int RestoredItemCount,
	int DeletedStaleCount,
	int ChangesApplied,
	IReadOnlyList<string> BatchIds);

/// <summary>
/// Exclusive gateway to Macro Deck 3's official versioned loopback API (<c>macrodeck-mcp/1</c> at
/// <c>http://127.0.0.1:&lt;port&gt;/mcp</c>: <c>list</c>, <c>get</c>, <c>apply_changes</c>, <c>undo</c>).
/// Reads and writes profiles, folders, widgets, scripts, automations, and global variables live
/// with zero restart, zero direct disk access to Macro Deck's <c>data/</c> folder or <c>database.db</c>,
/// and strict loopback-only enforcement (INV-4, INV-5).
/// </summary>
public sealed class LiveMcpDeckApplier
{
	public const string SupportedContractVersion = "macrodeck-mcp/1";

	private const string ProtocolVersion = "2025-11-25";
	private const int MaxChangesPerBatch = 90;
	private const int MaxTrackedBatchIds = 20;
	private const int MaxSampleNames = 5;

	private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

	private static readonly string[] DefaultProfileAliases =
	[
		"Default Profile",
		"Perfil padrão",
		"Perfil padrao",
		"Standardprofil",
		"Profil par défaut",
	];

	private readonly IHttpClientFactory _httpClientFactory;
	private readonly LocalMcpCredentials _credentials;
	private readonly ILogger _logger;
	private readonly Lock _batchLock = new();
	private readonly List<string> _recentBatchIds = [];

	public LiveMcpDeckApplier(
		IHttpClientFactory httpClientFactory,
		LocalMcpCredentials credentials,
		ILogger logger)
	{
		_httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
		_credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<LiveMcpDeckApplier>();
	}

	public bool IsConfigured => _credentials.IsConfigured;

	public string? LatestBatchId
	{
		get
		{
			lock (_batchLock)
			{
				return _recentBatchIds.Count > 0 ? _recentBatchIds[^1] : null;
			}
		}
	}

	public IReadOnlyList<string> GetRecentBatchIds()
	{
		lock (_batchLock)
		{
			return _recentBatchIds.ToArray();
		}
	}

	/// <summary>
	/// Probes the supplied loopback API endpoint and token using a read-only <c>list(profiles)</c> call
	/// and verifies <c>macrodeck-mcp/1</c> contract compatibility.
	/// </summary>
	public async Task<(bool Ok, string? ErrorMessage)> TestConnectionAsync(
		Uri endpointUri,
		string accessToken,
		CancellationToken cancellationToken = default)
	{
		if (!endpointUri.IsLoopback)
		{
			return (false, "Macro Deck local API endpoint must target loopback (127.0.0.1, localhost, or ::1).");
		}

		try
		{
			var sessionId = await InitializeSessionAsync(endpointUri, accessToken, cancellationToken).ConfigureAwait(false);
			var (result, _) = await CallToolAsync(
				endpointUri,
				accessToken,
				sessionId,
				"list",
				new JsonObject { ["entity"] = "profiles" },
				cancellationToken).ConfigureAwait(false);

			return result is not null
				? (true, null)
				: (false, "Macro Deck local API returned an empty response.");
		}
		catch (HostVersionMismatchException ex)
		{
			return (false, ex.Message);
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
		{
			return (false, ex.Message);
		}
	}

	/// <summary>
	/// Captures all syncable Macro Deck entities (<c>profiles</c> with nested <c>folders</c> and <c>widgets</c>,
	/// <c>scripts</c>, <c>automations</c>, and global <c>variables</c>) exclusively via <c>macrodeck-mcp/1</c>
	/// (<c>list</c> + <c>get</c>), enforcing INV-4 secret scanning and deterministic SHA-256 hashing.
	/// </summary>
	public async Task<LiveMcpCapturedState> CaptureLiveEntitiesAsync(CancellationToken cancellationToken = default)
	{
		var creds = RequireCredentials();
		try
		{
			var sessionId = await InitializeSessionAsync(creds.EndpointUri, creds.AccessToken, cancellationToken).ConfigureAwait(false);
			var contractVersion = SupportedContractVersion;
			var items = new List<CanonicalSnapshotItem>();

			// 1. Profiles -> Folders -> Widgets
			var (profiles, profilesContract) = await ListEntitiesWithContractAsync(creds, sessionId, "profiles", null, null, cancellationToken).ConfigureAwait(false);
			contractVersion = profilesContract ?? contractVersion;

			foreach (var profile in profiles.OrderBy(static p => ReadString(p, "id") ?? string.Empty, StringComparer.OrdinalIgnoreCase))
			{
				var profileId = ReadString(profile, "id");
				if (string.IsNullOrWhiteSpace(profileId))
				{
					continue;
				}

				var (folders, _) = await ListEntitiesWithContractAsync(creds, sessionId, "folders", profileId, null, cancellationToken).ConfigureAwait(false);
				var orderedFolders = OrderFoldersTopDown(folders);
				var folderArray = new JsonArray();

				foreach (var folder in orderedFolders)
				{
					var folderId = ReadString(folder, "id");
					if (string.IsNullOrWhiteSpace(folderId))
					{
						continue;
					}

					var (widgetStubs, _) = await ListEntitiesWithContractAsync(creds, sessionId, "widgets", null, folderId, cancellationToken).ConfigureAwait(false);
					var widgetObjects = new List<JsonObject>(widgetStubs.Count);
					foreach (var stub in widgetStubs)
					{
						var widgetId = ReadString(stub, "id");
						if (string.IsNullOrWhiteSpace(widgetId))
						{
							continue;
						}

						var fullWidget = await GetEntityAsync(creds, sessionId, "widgets", widgetId, cancellationToken).ConfigureAwait(false) ?? stub;
						widgetObjects.Add(NormalizeWidgetObject(fullWidget));
					}

					widgetObjects.Sort(static (a, b) =>
					{
						var yCmp = (ReadInt(a, "positionY") ?? 0).CompareTo(ReadInt(b, "positionY") ?? 0);
						if (yCmp != 0)
						{
							return yCmp;
						}

						var xCmp = (ReadInt(a, "positionX") ?? 0).CompareTo(ReadInt(b, "positionX") ?? 0);
						if (xCmp != 0)
						{
							return xCmp;
						}

						return string.CompareOrdinal(ReadString(a, "id") ?? string.Empty, ReadString(b, "id") ?? string.Empty);
					});

					var widgetsArray = new JsonArray();
					foreach (var w in widgetObjects)
					{
						widgetsArray.Add(w);
					}

					var folderObj = new JsonObject
					{
						["id"] = folderId,
						["name"] = ReadString(folder, "name") ?? "Home",
						["parentId"] = ReadString(folder, "parentId"),
						["isDefault"] = ReadBool(folder, "isDefault") || string.IsNullOrWhiteSpace(ReadString(folder, "parentId")),
					};

					if (ReadInt(folder, "rows") is int fRows)
					{
						folderObj["rows"] = fRows;
					}

					if (ReadInt(folder, "columns") is int fCols)
					{
						folderObj["columns"] = fCols;
					}

					folderObj["widgets"] = widgetsArray;
					folderArray.Add(folderObj);
				}

				var profileObj = new JsonObject
				{
					["id"] = profileId,
					["name"] = ReadString(profile, "name") ?? "Default Profile",
					["defaultRows"] = ReadInt(profile, "defaultRows") ?? 3,
					["defaultColumns"] = ReadInt(profile, "defaultColumns") ?? 5,
					["folders"] = folderArray,
				};

				items.Add(BuildVerifiedSnapshotItem($"profiles/{SanitizeEntityFileName(profileId)}.json", profileObj));
			}

			// 2. Scripts
			var (scriptStubs, _) = await ListEntitiesWithContractAsync(creds, sessionId, "scripts", null, null, cancellationToken).ConfigureAwait(false);
			foreach (var stub in scriptStubs.OrderBy(static s => ReadString(s, "id") ?? string.Empty, StringComparer.OrdinalIgnoreCase))
			{
				var scriptId = ReadString(stub, "id");
				if (string.IsNullOrWhiteSpace(scriptId))
				{
					continue;
				}

				var full = await GetEntityAsync(creds, sessionId, "scripts", scriptId, cancellationToken).ConfigureAwait(false) ?? stub;
				items.Add(BuildVerifiedSnapshotItem($"scripts/{SanitizeEntityFileName(scriptId)}.json", NormalizeScriptObject(full)));
			}

			// 3. Automations
			var (automationStubs, _) = await ListEntitiesWithContractAsync(creds, sessionId, "automations", null, null, cancellationToken).ConfigureAwait(false);
			foreach (var stub in automationStubs.OrderBy(static a => ReadString(a, "id") ?? string.Empty, StringComparer.OrdinalIgnoreCase))
			{
				var automationId = ReadString(stub, "id");
				if (string.IsNullOrWhiteSpace(automationId))
				{
					continue;
				}

				var full = await GetEntityAsync(creds, sessionId, "automations", automationId, cancellationToken).ConfigureAwait(false) ?? stub;
				items.Add(BuildVerifiedSnapshotItem($"automations/{SanitizeEntityFileName(automationId)}.json", NormalizeAutomationObject(full)));
			}

			// 4. Global Variables (exclude script/automation scoped variables; key by canonical global name so server-generated IDs converge across peers)
			var (variableStubs, _) = await ListEntitiesWithContractAsync(creds, sessionId, "variables", null, null, cancellationToken).ConfigureAwait(false);
			foreach (var stub in variableStubs
				.Where(IsGlobalVariable)
				.OrderBy(static v => ReadString(v, "name") ?? ReadString(v, "id") ?? string.Empty, StringComparer.OrdinalIgnoreCase))
			{
				var varId = ReadString(stub, "id");
				var varName = ReadString(stub, "name");
				var key = !string.IsNullOrWhiteSpace(varName) ? varName : varId;
				if (string.IsNullOrWhiteSpace(key))
				{
					continue;
				}

				JsonObject fullVar = stub;
				if (!string.IsNullOrWhiteSpace(varId))
				{
					fullVar = await TryGetEntityAsync(creds, sessionId, "variables", varId, cancellationToken).ConfigureAwait(false) ?? stub;
				}

				items.Add(BuildVerifiedSnapshotItem($"variables/{SanitizeEntityFileName(key)}.json", NormalizeVariableObject(fullVar)));
			}

			items.Sort(static (left, right) => string.CompareOrdinal(left.RelativePathUnderData, right.RelativePathUnderData));
			return new LiveMcpCapturedState(contractVersion, profiles.Count, items);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (HostVersionMismatchException)
		{
			throw;
		}
		catch (SnapshotLeakDetectedException)
		{
			throw;
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
		{
			throw new HostApiUnavailableException($"Failed to read live Macro Deck state via local API: {ex.Message}", ex);
		}
	}

	/// <summary>
	/// Computes a lightweight SHA-256 fingerprint of live Macro Deck state using fast <c>list</c> calls
	/// so <see cref="LanSync.LanRealtimeSyncWatcher"/> can detect edits (including scripts, automations,
	/// and variables) without touching the filesystem. Returns <see langword="null"/> if unconfigured or unavailable.
	/// </summary>
	public async Task<string?> ComputeLiveStateFingerprintAsync(CancellationToken cancellationToken = default)
	{
		var creds = _credentials.Current;
		if (creds is null)
		{
			return null;
		}

		try
		{
			var sessionId = await InitializeSessionAsync(creds.EndpointUri, creds.AccessToken, cancellationToken).ConfigureAwait(false);
			var summary = new JsonObject();

			var profiles = await ListEntitiesAsync(creds, sessionId, "profiles", null, null, cancellationToken).ConfigureAwait(false);
			var profileArr = new JsonArray();
			foreach (var p in profiles.OrderBy(static x => ReadString(x, "id") ?? string.Empty, StringComparer.OrdinalIgnoreCase))
			{
				var pid = ReadString(p, "id") ?? string.Empty;
				var folders = await ListEntitiesAsync(creds, sessionId, "folders", pid, null, cancellationToken).ConfigureAwait(false);
				var widgets = await ListEntitiesAsync(creds, sessionId, "widgets", pid, null, cancellationToken).ConfigureAwait(false);
				profileArr.Add(new JsonObject
				{
					["p"] = p.DeepClone(),
					["f"] = ToSortedArray(folders),
					["w"] = ToSortedArray(widgets),
				});
			}

			summary["profiles"] = profileArr;
			summary["scripts"] = ToSortedArray(await ListEntitiesAsync(creds, sessionId, "scripts", null, null, cancellationToken).ConfigureAwait(false));
			summary["automations"] = ToSortedArray(await ListEntitiesAsync(creds, sessionId, "automations", null, null, cancellationToken).ConfigureAwait(false));
			summary["variables"] = ToSortedArray(
				(await ListEntitiesAsync(creds, sessionId, "variables", null, null, cancellationToken).ConfigureAwait(false))
				.Where(IsGlobalVariable)
				.ToList());

			var bytes = Utf8NoBom.GetBytes(summary.ToJsonString());
			return Convert.ToHexStringLower(SHA256.HashData(bytes));
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException or HostVersionMismatchException)
		{
			_logger.Debug("Skipped live state fingerprint poll ({ErrorType}).", ex.GetType().Name);
			return null;
		}
	}

	/// <summary>
	/// Plans an incoming LAN merge against the current live Macro Deck state, strictly partitioning changes into:
	/// Bucket A (<see cref="LiveMcpMergePlan.AdditiveChanges"/>): pure <c>create</c> of new profiles, folders,
	/// widgets (placed in free grid cells so no existing local button is overwritten), and global variables;
	/// Bucket B (<see cref="LiveMcpMergePlan.DestructiveOrSensitiveChanges"/>): any <c>update</c> to existing
	/// profiles/folders/widgets/variables, any <c>delete</c>, and any <c>create</c>/<c>update</c>/<c>delete</c>
	/// on scripts or automations.
	/// </summary>
	public async Task<LiveMcpMergePlan> PlanMergeAsync(
		IReadOnlyList<CanonicalSnapshotItem> incomingItems,
		bool includeDeletes = false,
		IReadOnlySet<string>? deletedPaths = null,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(incomingItems);
		var creds = RequireCredentials();

		try
		{
			var sessionId = await InitializeSessionAsync(creds.EndpointUri, creds.AccessToken, cancellationToken).ConfigureAwait(false);

			var additive = new List<JsonObject>();
			var destructive = new List<JsonObject>();
			var quarantineItems = new List<CanonicalSnapshotItem>();
			var quarantineItemPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var quarantineDeletes = new List<string>();
			var sampleNames = new List<string>();

			var updatedProfiles = 0;
			var updatedFolders = 0;
			var updatedWidgets = 0;
			var updatedVariables = 0;
			var deletedItems = 0;
			var scriptChanges = 0;
			var automationChanges = 0;

			var refCounter = 0;
			string NextRef(string prefix) => $"{prefix}{refCounter++}";

			void AddSample(string? label)
			{
				if (!string.IsNullOrWhiteSpace(label) && sampleNames.Count < MaxSampleNames && !sampleNames.Contains(label, StringComparer.OrdinalIgnoreCase))
				{
					sampleNames.Add(label.Trim());
				}
			}

			void MarkItemForQuarantine(CanonicalSnapshotItem item)
			{
				if (quarantineItemPaths.Add(item.RelativePathUnderData))
				{
					quarantineItems.Add(item);
				}
			}

			// 1. Profiles, Folders, Widgets
			var profileItems = incomingItems.Where(static i => IsSyncableJsonEntity(i.RelativePathUnderData, "profiles/")).ToList();
			if (profileItems.Count > 0)
			{
				var existingProfiles = await ListEntitiesAsync(creds, sessionId, "profiles", null, null, cancellationToken).ConfigureAwait(false);

				foreach (var item in profileItems)
				{
					if (!TryParseJsonObject(item.Content.Span, out var remoteProfile))
					{
						continue;
					}

					var remoteProfileId = ReadString(remoteProfile, "id");
					var remoteProfileName = ReadString(remoteProfile, "name") ?? "Synced Profile";
					var defaultRows = ReadInt(remoteProfile, "defaultRows") ?? 3;
					var defaultCols = ReadInt(remoteProfile, "defaultColumns") ?? 5;

					var matchedLocalProfile = FindMatchingProfile(existingProfiles, remoteProfileId, remoteProfileName);
					string targetProfileIdOrRef;
					List<JsonObject> localFolders;

					if (matchedLocalProfile is null)
					{
						var profileRef = NextRef("p");
						additive.Add(new JsonObject
						{
							["op"] = "create",
							["entity"] = "profile",
							["ref"] = profileRef,
							["data"] = new JsonObject
							{
								["name"] = remoteProfileName,
								["defaultRows"] = defaultRows,
								["defaultColumns"] = defaultCols,
							},
						});

						targetProfileIdOrRef = $"@{profileRef}";
						localFolders = [];
					}
					else
					{
						targetProfileIdOrRef = ReadString(matchedLocalProfile, "id")!;
						var localRows = ReadInt(matchedLocalProfile, "defaultRows") ?? defaultRows;
						var localCols = ReadInt(matchedLocalProfile, "defaultColumns") ?? defaultCols;
						var localName = ReadString(matchedLocalProfile, "name") ?? remoteProfileName;

						if (defaultRows != localRows || defaultCols != localCols)
						{
							destructive.Add(new JsonObject
							{
								["op"] = "update",
								["entity"] = "profile",
								["id"] = targetProfileIdOrRef,
								["data"] = new JsonObject
								{
									["name"] = localName,
									["defaultRows"] = defaultRows,
									["defaultColumns"] = defaultCols,
								},
							});
							updatedProfiles++;
							AddSample(localName);
							MarkItemForQuarantine(item);
						}

						localFolders = await ListEntitiesAsync(creds, sessionId, "folders", targetProfileIdOrRef, null, cancellationToken).ConfigureAwait(false);
					}

					if (remoteProfile["folders"] is not JsonArray remoteFolders || remoteFolders.Count == 0)
					{
						continue;
					}

					var folderIdMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
					var orderedFolders = OrderFoldersTopDown(remoteFolders);

					foreach (var remoteFolder in orderedFolders)
					{
						var remoteFolderId = ReadString(remoteFolder, "id") ?? Guid.NewGuid().ToString("D");
						var remoteFolderName = ReadString(remoteFolder, "name") ?? "Home";
						var remoteParentId = ReadString(remoteFolder, "parentId");
						var mappedParentId = remoteParentId is not null && folderIdMap.TryGetValue(remoteParentId, out var resolvedParent)
							? resolvedParent
							: null;

						var matchedFolder = matchedLocalProfile is null
							? null
							: FindMatchingFolder(localFolders, remoteFolderId, remoteFolderName, mappedParentId, ReadBool(remoteFolder, "isDefault"));

						string targetFolderIdOrRef;
						List<JsonObject> localWidgets;

						if (matchedFolder is null)
						{
							var folderRef = NextRef("f");
							var folderData = new JsonObject
							{
								["profileId"] = targetProfileIdOrRef,
								["name"] = remoteFolderName,
							};
							if (mappedParentId is not null)
							{
								folderData["parentId"] = mappedParentId;
							}

							additive.Add(new JsonObject
							{
								["op"] = "create",
								["entity"] = "folder",
								["ref"] = folderRef,
								["data"] = folderData,
							});

							targetFolderIdOrRef = $"@{folderRef}";
							localWidgets = [];
						}
						else
						{
							targetFolderIdOrRef = ReadString(matchedFolder, "id")!;
							var localFolderRows = ReadInt(matchedFolder, "rows");
							var localFolderCols = ReadInt(matchedFolder, "columns");
							var remoteFolderRows = ReadInt(remoteFolder, "rows");
							var remoteFolderCols = ReadInt(remoteFolder, "columns");
							if ((remoteFolderRows.HasValue && localFolderRows.HasValue && remoteFolderRows.Value != localFolderRows.Value)
								|| (remoteFolderCols.HasValue && localFolderCols.HasValue && remoteFolderCols.Value != localFolderCols.Value))
							{
								var updateFolderData = new JsonObject
								{
									["name"] = ReadString(matchedFolder, "name") ?? remoteFolderName,
								};
								if (remoteFolderRows.HasValue)
								{
									updateFolderData["rows"] = remoteFolderRows.Value;
								}

								if (remoteFolderCols.HasValue)
								{
									updateFolderData["columns"] = remoteFolderCols.Value;
								}

								destructive.Add(new JsonObject
								{
									["op"] = "update",
									["entity"] = "folder",
									["id"] = targetFolderIdOrRef,
									["data"] = updateFolderData,
								});
								updatedFolders++;
								AddSample(remoteFolderName);
								MarkItemForQuarantine(item);
							}

							localWidgets = await FetchFullWidgetsAsync(creds, sessionId, targetFolderIdOrRef, cancellationToken).ConfigureAwait(false);
						}

						folderIdMap[remoteFolderId] = targetFolderIdOrRef;

						if (remoteFolder["widgets"] is not JsonArray remoteWidgets || remoteWidgets.Count == 0)
						{
							continue;
						}

						var occupied = new HashSet<(int X, int Y)>();
						foreach (var lw in localWidgets)
						{
							MarkOccupiedCells(occupied, lw);
						}

						var gridRows = Math.Max(defaultRows, ReadInt(remoteFolder, "rows") ?? defaultRows);
						var gridCols = Math.Max(defaultCols, ReadInt(remoteFolder, "columns") ?? defaultCols);

						foreach (var node in remoteWidgets)
						{
							if (node is not JsonObject rw)
							{
								continue;
							}

							var remoteWidgetId = ReadString(rw, "id");
							var widgetType = ReadString(rw, "type");
							if (string.IsNullOrWhiteSpace(widgetType))
							{
								continue;
							}

							var posX = ReadInt(rw, "positionX") ?? 0;
							var posY = ReadInt(rw, "positionY") ?? 0;
							var width = Math.Max(1, ReadInt(rw, "width") ?? 1);
							var height = Math.Max(1, ReadInt(rw, "height") ?? 1);
							var dataObj = ParseWidgetDataObject(rw["data"]);
							var canonicalRemoteData = dataObj.ToJsonString();

							var byId = remoteWidgetId is not null
								? localWidgets.FirstOrDefault(w => string.Equals(ReadString(w, "id"), remoteWidgetId, StringComparison.OrdinalIgnoreCase))
								: null;

							if (byId is not null)
							{
								if (!WidgetMatches(byId, widgetType, posX, posY, width, height, canonicalRemoteData))
								{
									destructive.Add(new JsonObject
									{
										["op"] = "update",
										["entity"] = "widget",
										["id"] = ReadString(byId, "id")!,
										["data"] = BuildWidgetPayload(folderId: null, widgetType, posX, posY, width, height, dataObj),
									});
									updatedWidgets++;
									AddSample(ReadString(dataObj, "label") ?? widgetType);
									MarkItemForQuarantine(item);
								}

								continue;
							}

							var identicalExists = localWidgets.Any(w =>
								string.Equals(ReadString(w, "type"), widgetType, StringComparison.OrdinalIgnoreCase)
								&& string.Equals(ParseWidgetDataObject(w["data"]).ToJsonString(), canonicalRemoteData, StringComparison.Ordinal));

							if (identicalExists)
							{
								continue;
							}

							// Additive new widget: place in original slot if free, otherwise next free grid cell so existing local buttons are NEVER overwritten!
							var (targetX, targetY) = FindPlacement(occupied, posX, posY, width, height, Math.Max(gridCols, posX + width), Math.Max(gridRows, posY + height));
							for (var dx = 0; dx < width; dx++)
							{
								for (var dy = 0; dy < height; dy++)
								{
									occupied.Add((targetX + dx, targetY + dy));
								}
							}

							additive.Add(new JsonObject
							{
								["op"] = "create",
								["entity"] = "widget",
								["data"] = BuildWidgetPayload(targetFolderIdOrRef, widgetType, targetX, targetY, width, height, dataObj),
							});
						}
					}
				}
			}

			// 2. Global Variables (create = Bucket A additive, update = Bucket B destructive)
			var variableItems = incomingItems.Where(static i => IsSyncableJsonEntity(i.RelativePathUnderData, "variables/")).ToList();
			if (variableItems.Count > 0)
			{
				var existingVars = (await ListEntitiesAsync(creds, sessionId, "variables", null, null, cancellationToken).ConfigureAwait(false))
					.Where(IsGlobalVariable)
					.ToList();

				foreach (var item in variableItems)
				{
					if (!TryParseJsonObject(item.Content.Span, out var remoteVar))
					{
						continue;
					}

					var remoteId = ReadString(remoteVar, "id");
					var remoteName = ReadString(remoteVar, "name");
					if (string.IsNullOrWhiteSpace(remoteName))
					{
						continue;
					}

					var remoteType = ReadString(remoteVar, "type") ?? InferVariableType(remoteVar["value"]);
					var remoteValue = remoteVar["value"]?.DeepClone() ?? JsonValue.Create(string.Empty);

					var matched = existingVars.FirstOrDefault(v =>
						(!string.IsNullOrWhiteSpace(remoteId) && string.Equals(ReadString(v, "id"), remoteId, StringComparison.OrdinalIgnoreCase))
						|| string.Equals(ReadString(v, "name"), remoteName, StringComparison.OrdinalIgnoreCase));

					if (matched is null)
					{
						additive.Add(new JsonObject
						{
							["op"] = "create",
							["entity"] = "variable",
							["data"] = new JsonObject
							{
								["name"] = remoteName,
								["scope"] = "global",
								["type"] = remoteType,
								["value"] = remoteValue,
							},
						});
					}
					else
					{
						var localId = ReadString(matched, "id") ?? remoteName;
						var localValStr = matched["value"]?.ToJsonString();
						var remoteValStr = remoteValue?.ToJsonString();
						if (!string.Equals(localValStr, remoteValStr, StringComparison.Ordinal))
						{
							destructive.Add(new JsonObject
							{
								["op"] = "update",
								["entity"] = "variable",
								["id"] = localId,
								["data"] = new JsonObject
								{
									["value"] = remoteValue,
								},
							});
							updatedVariables++;
							AddSample(remoteName);
							MarkItemForQuarantine(item);
						}
					}
				}
			}

			// 3. Scripts (ANY create/update is Bucket B sensitive/destructive)
			var scriptItems = incomingItems.Where(static i => IsSyncableJsonEntity(i.RelativePathUnderData, "scripts/")).ToList();
			if (scriptItems.Count > 0)
			{
				var existingScripts = await ListEntitiesAsync(creds, sessionId, "scripts", null, null, cancellationToken).ConfigureAwait(false);
				foreach (var item in scriptItems)
				{
					var change = await PlanNamedFlowChangeAsync(creds, sessionId, "scripts", "script", existingScripts, item, cancellationToken).ConfigureAwait(false);
					if (change is not null)
					{
						destructive.Add(change.Change);
						scriptChanges++;
						AddSample(change.DisplayName);
						MarkItemForQuarantine(item);
					}
				}
			}

			// 4. Automations (ANY create/update is Bucket B sensitive/destructive)
			var automationItems = incomingItems.Where(static i => IsSyncableJsonEntity(i.RelativePathUnderData, "automations/")).ToList();
			if (automationItems.Count > 0)
			{
				var existingAutomations = await ListEntitiesAsync(creds, sessionId, "automations", null, null, cancellationToken).ConfigureAwait(false);
				foreach (var item in automationItems)
				{
					var change = await PlanNamedFlowChangeAsync(creds, sessionId, "automations", "automation", existingAutomations, item, cancellationToken).ConfigureAwait(false);
					if (change is not null)
					{
						destructive.Add(change.Change);
						automationChanges++;
						AddSample(change.DisplayName);
						MarkItemForQuarantine(item);
					}
				}
			}

			// 5. Deletes (ANY delete is Bucket B destructive)
			if (includeDeletes && deletedPaths is { Count: > 0 })
			{
				var scriptsCache = deletedPaths.Any(static p => IsSyncableJsonEntity(p, "scripts/"))
					? await ListEntitiesAsync(creds, sessionId, "scripts", null, null, cancellationToken).ConfigureAwait(false)
					: null;
				var automationsCache = deletedPaths.Any(static p => IsSyncableJsonEntity(p, "automations/"))
					? await ListEntitiesAsync(creds, sessionId, "automations", null, null, cancellationToken).ConfigureAwait(false)
					: null;
				var variablesCache = deletedPaths.Any(static p => IsSyncableJsonEntity(p, "variables/"))
					? (await ListEntitiesAsync(creds, sessionId, "variables", null, null, cancellationToken).ConfigureAwait(false)).Where(IsGlobalVariable).ToList()
					: null;

				foreach (var delPath in deletedPaths.OrderBy(static p => p, StringComparer.Ordinal))
				{
					var normalized = HostExclusionPolicy.NormalizeRelativePath(delPath);
					var entityKey = Path.GetFileNameWithoutExtension(normalized);
					if (string.IsNullOrWhiteSpace(entityKey))
					{
						continue;
					}

					if (IsSyncableJsonEntity(normalized, "scripts/") && scriptsCache is not null)
					{
						var match = FindByEntityIdOrFileName(scriptsCache, entityKey);
						if (match is not null)
						{
							var localId = ReadString(match, "id")!;
							destructive.Add(new JsonObject { ["op"] = "delete", ["entity"] = "script", ["id"] = localId });
							deletedItems++;
							AddSample(ReadString(match, "name") ?? localId);
							quarantineDeletes.Add(normalized);
						}
					}
					else if (IsSyncableJsonEntity(normalized, "automations/") && automationsCache is not null)
					{
						var match = FindByEntityIdOrFileName(automationsCache, entityKey);
						if (match is not null)
						{
							var localId = ReadString(match, "id")!;
							destructive.Add(new JsonObject { ["op"] = "delete", ["entity"] = "automation", ["id"] = localId });
							deletedItems++;
							AddSample(ReadString(match, "name") ?? localId);
							quarantineDeletes.Add(normalized);
						}
					}
					else if (IsSyncableJsonEntity(normalized, "variables/") && variablesCache is not null)
					{
						var match = FindByEntityIdOrFileName(variablesCache, entityKey);
						if (match is not null)
						{
							var localId = ReadString(match, "id") ?? ReadString(match, "name")!;
							destructive.Add(new JsonObject { ["op"] = "delete", ["entity"] = "variable", ["id"] = localId });
							deletedItems++;
							AddSample(ReadString(match, "name") ?? localId);
							quarantineDeletes.Add(normalized);
						}
					}
				}
			}

			var summary = new DestructiveChangeSummary(
				UpdatedProfiles: updatedProfiles,
				UpdatedFolders: updatedFolders,
				UpdatedWidgets: updatedWidgets,
				UpdatedVariables: updatedVariables,
				DeletedItems: deletedItems,
				ScriptChanges: scriptChanges,
				AutomationChanges: automationChanges,
				SampleNames: sampleNames);

			return new LiveMcpMergePlan(
				AdditiveChanges: additive,
				DestructiveOrSensitiveChanges: destructive,
				DestructiveItemsForQuarantine: quarantineItems,
				DestructiveDeletesForQuarantine: quarantineDeletes,
				Summary: summary);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (HostVersionMismatchException)
		{
			throw;
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
		{
			throw new HostApiUnavailableException($"Failed to plan live Macro Deck merge via local API: {ex.Message}", ex);
		}
	}

	/// <summary>
	/// Executes a planned list of <c>macrodeck-mcp/1</c> <c>apply_changes</c> operations in bounded batches,
	/// propagating <c>@ref</c> created IDs across batches and tracking returned <c>batchId</c> values for 1-click <c>undo</c>.
	/// </summary>
	public async Task<LiveMcpBatchApplyResult> ApplyChangeListAsync(
		IReadOnlyList<JsonObject> changes,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(changes);
		if (changes.Count == 0)
		{
			return new LiveMcpBatchApplyResult(0, []);
		}

		var creds = RequireCredentials();
		try
		{
			var sessionId = await InitializeSessionAsync(creds.EndpointUri, creds.AccessToken, cancellationToken).ConfigureAwait(false);
			var totalApplied = 0;
			var batchIds = new List<string>();
			var resolvedRefs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

			for (var offset = 0; offset < changes.Count; offset += MaxChangesPerBatch)
			{
				var slice = changes.Skip(offset).Take(MaxChangesPerBatch)
					.Select(c => SubstituteResolvedRefs((JsonObject)c.DeepClone(), resolvedRefs))
					.ToList();

				var (appliedCount, batchId, createdIds) = await ApplyBatchAsync(creds, sessionId, slice, cancellationToken).ConfigureAwait(false);
				totalApplied += appliedCount;
				if (!string.IsNullOrWhiteSpace(batchId))
				{
					batchIds.Add(batchId);
					TrackBatchId(batchId);
				}

				foreach (var (refKey, createdId) in createdIds)
				{
					resolvedRefs[refKey] = createdId;
				}
			}

			return new LiveMcpBatchApplyResult(totalApplied, batchIds);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (HostVersionMismatchException)
		{
			throw;
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
		{
			throw new HostApiUnavailableException($"Failed to apply live changes via Macro Deck local API: {ex.Message}", ex);
		}
	}

	/// <summary>
	/// Invokes the official <c>macrodeck-mcp/1</c> <c>undo</c> tool to revert the most recent (or specified) batch.
	/// </summary>
	public async Task<LiveMcpUndoResult> UndoLatestBatchAsync(
		string? batchId = null,
		CancellationToken cancellationToken = default)
	{
		var creds = RequireCredentials();
		try
		{
			var sessionId = await InitializeSessionAsync(creds.EndpointUri, creds.AccessToken, cancellationToken).ConfigureAwait(false);
			var targetBatchId = string.IsNullOrWhiteSpace(batchId) ? LatestBatchId : batchId.Trim();
			var args = new JsonObject();
			if (!string.IsNullOrWhiteSpace(targetBatchId))
			{
				args["batchId"] = targetBatchId;
			}

			var (payload, _) = await CallToolAsync(creds.EndpointUri, creds.AccessToken, sessionId, "undo", args, cancellationToken).ConfigureAwait(false);
			if (payload is null)
			{
				return new LiveMcpUndoResult(false, targetBatchId, ["Empty undo response from local API."]);
			}

			var undone = ReadBool(payload, "undone");
			var returnedBatchId = ReadString(payload, "batchId") ?? targetBatchId;
			var problems = new List<string>();
			if (payload["problems"] is JsonArray probArr)
			{
				foreach (var p in probArr)
				{
					problems.Add(p?.ToJsonString() ?? string.Empty);
				}
			}

			if (undone && !string.IsNullOrWhiteSpace(returnedBatchId))
			{
				UntrackBatchId(returnedBatchId);
			}

			return new LiveMcpUndoResult(undone, returnedBatchId, problems);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (HostVersionMismatchException)
		{
			throw;
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
		{
			throw new HostApiUnavailableException($"Failed to undo batch via Macro Deck local API: {ex.Message}", ex);
		}
	}

	/// <summary>
	/// Explicitly restores the live Macro Deck state to match <paramref name="snapshotItems"/> via
	/// <c>macrodeck-mcp/1</c> <c>apply_changes</c> (used for user-initiated GitHub/Google Drive restores
	/// and pre-change snapshot rollbacks) with zero disk writes and zero restart.
	/// </summary>
	public async Task<LiveMcpRestoreSummary> ApplyRestoreSnapshotAsync(
		IReadOnlyList<CanonicalSnapshotItem> snapshotItems,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(snapshotItems);
		var creds = RequireCredentials();

		try
		{
			var sessionId = await InitializeSessionAsync(creds.EndpointUri, creds.AccessToken, cancellationToken).ConfigureAwait(false);
			var changes = new List<JsonObject>();
			var deletedStaleCount = 0;
			var refCounter = 0;
			string NextRef(string prefix) => $"{prefix}{refCounter++}";

			// 1. Reconcile Profiles, Folders, Widgets
			var profileItems = snapshotItems.Where(static i => IsSyncableJsonEntity(i.RelativePathUnderData, "profiles/")).ToList();
			var existingProfiles = await ListEntitiesAsync(creds, sessionId, "profiles", null, null, cancellationToken).ConfigureAwait(false);

			foreach (var item in profileItems)
			{
				if (!TryParseJsonObject(item.Content.Span, out var targetProfile))
				{
					continue;
				}

				var targetProfileId = ReadString(targetProfile, "id");
				var targetProfileName = ReadString(targetProfile, "name") ?? "Default Profile";
				var targetRows = ReadInt(targetProfile, "defaultRows") ?? 3;
				var targetCols = ReadInt(targetProfile, "defaultColumns") ?? 5;

				var matchedProfile = FindMatchingProfile(existingProfiles, targetProfileId, targetProfileName);
				string localProfileIdOrRef;
				List<JsonObject> localFolders;

				if (matchedProfile is null)
				{
					var pRef = NextRef("rp");
					changes.Add(new JsonObject
					{
						["op"] = "create",
						["entity"] = "profile",
						["ref"] = pRef,
						["data"] = new JsonObject
						{
							["name"] = targetProfileName,
							["defaultRows"] = targetRows,
							["defaultColumns"] = targetCols,
						},
					});
					localProfileIdOrRef = $"@{pRef}";
					localFolders = [];
				}
				else
				{
					localProfileIdOrRef = ReadString(matchedProfile, "id")!;
					if (!string.Equals(ReadString(matchedProfile, "name"), targetProfileName, StringComparison.Ordinal)
						|| (ReadInt(matchedProfile, "defaultRows") ?? 3) != targetRows
						|| (ReadInt(matchedProfile, "defaultColumns") ?? 5) != targetCols)
					{
						changes.Add(new JsonObject
						{
							["op"] = "update",
							["entity"] = "profile",
							["id"] = localProfileIdOrRef,
							["data"] = new JsonObject
							{
								["name"] = targetProfileName,
								["defaultRows"] = targetRows,
								["defaultColumns"] = targetCols,
							},
						});
					}

					localFolders = await ListEntitiesAsync(creds, sessionId, "folders", localProfileIdOrRef, null, cancellationToken).ConfigureAwait(false);
				}

				var matchedLocalFolderIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				var folderIdMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

				if (targetProfile["folders"] is JsonArray targetFolders)
				{
					foreach (var tf in OrderFoldersTopDown(targetFolders))
					{
						var tfId = ReadString(tf, "id") ?? Guid.NewGuid().ToString("D");
						var tfName = ReadString(tf, "name") ?? "Home";
						var tfParentId = ReadString(tf, "parentId");
						var mappedParent = tfParentId is not null && folderIdMap.TryGetValue(tfParentId, out var rp) ? rp : null;

						var matchedFolder = matchedProfile is null
							? null
							: FindMatchingFolder(localFolders, tfId, tfName, mappedParent, ReadBool(tf, "isDefault"));

						string localFolderIdOrRef;
						List<JsonObject> localWidgets;

						if (matchedFolder is null)
						{
							var fRef = NextRef("rf");
							var fData = new JsonObject
							{
								["profileId"] = localProfileIdOrRef,
								["name"] = tfName,
							};
							if (mappedParent is not null)
							{
								fData["parentId"] = mappedParent;
							}

							changes.Add(new JsonObject
							{
								["op"] = "create",
								["entity"] = "folder",
								["ref"] = fRef,
								["data"] = fData,
							});
							localFolderIdOrRef = $"@{fRef}";
							localWidgets = [];
						}
						else
						{
							localFolderIdOrRef = ReadString(matchedFolder, "id")!;
							matchedLocalFolderIds.Add(localFolderIdOrRef);
							localWidgets = await FetchFullWidgetsAsync(creds, sessionId, localFolderIdOrRef, cancellationToken).ConfigureAwait(false);
						}

						folderIdMap[tfId] = localFolderIdOrRef;

						var targetWidgets = (tf["widgets"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
						var keptLocalWidgetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

						// First match widgets by ID or exact content so we know which stale local widgets to delete first.
						var pendingWidgetOps = new List<JsonObject>();
						foreach (var tw in targetWidgets)
						{
							var twId = ReadString(tw, "id");
							var twType = ReadString(tw, "type");
							if (string.IsNullOrWhiteSpace(twType))
							{
								continue;
							}

							var posX = ReadInt(tw, "positionX") ?? 0;
							var posY = ReadInt(tw, "positionY") ?? 0;
							var width = Math.Max(1, ReadInt(tw, "width") ?? 1);
							var height = Math.Max(1, ReadInt(tw, "height") ?? 1);
							var dataObj = ParseWidgetDataObject(tw["data"]);
							var canonicalData = dataObj.ToJsonString();

							var byId = twId is not null
								? localWidgets.FirstOrDefault(w => string.Equals(ReadString(w, "id"), twId, StringComparison.OrdinalIgnoreCase))
								: null;

							if (byId is not null)
							{
								var localWid = ReadString(byId, "id")!;
								keptLocalWidgetIds.Add(localWid);
								if (!WidgetMatches(byId, twType, posX, posY, width, height, canonicalData))
								{
									pendingWidgetOps.Add(new JsonObject
									{
										["op"] = "update",
										["entity"] = "widget",
										["id"] = localWid,
										["data"] = BuildWidgetPayload(folderId: null, twType, posX, posY, width, height, dataObj),
									});
								}

								continue;
							}

							var exactMatch = localWidgets.FirstOrDefault(w =>
								!keptLocalWidgetIds.Contains(ReadString(w, "id") ?? string.Empty)
								&& WidgetMatches(w, twType, posX, posY, width, height, canonicalData));

							if (exactMatch is not null)
							{
								keptLocalWidgetIds.Add(ReadString(exactMatch, "id")!);
								continue;
							}

							pendingWidgetOps.Add(new JsonObject
							{
								["op"] = "create",
								["entity"] = "widget",
								["data"] = BuildWidgetPayload(localFolderIdOrRef, twType, posX, posY, width, height, dataObj),
							});
						}

						// Delete stale widgets in this folder BEFORE creating/updating target widgets to free grid slots.
						foreach (var lw in localWidgets)
						{
							var localWid = ReadString(lw, "id");
							if (!string.IsNullOrWhiteSpace(localWid) && !keptLocalWidgetIds.Contains(localWid))
							{
								changes.Add(new JsonObject { ["op"] = "delete", ["entity"] = "widget", ["id"] = localWid });
								deletedStaleCount++;
							}
						}

						changes.AddRange(pendingWidgetOps);
					}
				}

				// Delete stale non-default folders in this profile that are absent from the snapshot.
				foreach (var lf in localFolders)
				{
					var lfId = ReadString(lf, "id");
					var isRootDefault = string.IsNullOrWhiteSpace(ReadString(lf, "parentId")) && ReadBool(lf, "isDefault");
					if (!string.IsNullOrWhiteSpace(lfId) && !matchedLocalFolderIds.Contains(lfId) && !isRootDefault)
					{
						changes.Add(new JsonObject { ["op"] = "delete", ["entity"] = "folder", ["id"] = lfId });
						deletedStaleCount++;
					}
				}
			}

			// 2. Reconcile Scripts
			deletedStaleCount += await ReconcileNamedFlowCollectionForRestoreAsync(
				creds, sessionId, "scripts", "script",
				snapshotItems.Where(static i => IsSyncableJsonEntity(i.RelativePathUnderData, "scripts/")).ToList(),
				changes, cancellationToken).ConfigureAwait(false);

			// 3. Reconcile Automations
			deletedStaleCount += await ReconcileNamedFlowCollectionForRestoreAsync(
				creds, sessionId, "automations", "automation",
				snapshotItems.Where(static i => IsSyncableJsonEntity(i.RelativePathUnderData, "automations/")).ToList(),
				changes, cancellationToken).ConfigureAwait(false);

			// 4. Reconcile Global Variables
			deletedStaleCount += await ReconcileVariablesForRestoreAsync(
				creds, sessionId,
				snapshotItems.Where(static i => IsSyncableJsonEntity(i.RelativePathUnderData, "variables/")).ToList(),
				changes, cancellationToken).ConfigureAwait(false);

			var applyResult = await ApplyChangeListAsync(changes, cancellationToken).ConfigureAwait(false);

			_logger.Information(
				"Restored live Macro Deck snapshot via local API (items={Items}, staleDeleted={StaleDeleted}, changesApplied={Changes}).",
				snapshotItems.Count,
				deletedStaleCount,
				applyResult.AppliedCount);

			return new LiveMcpRestoreSummary(
				RestoredItemCount: snapshotItems.Count,
				DeletedStaleCount: deletedStaleCount,
				ChangesApplied: applyResult.AppliedCount,
				BatchIds: applyResult.BatchIds);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (HostVersionMismatchException)
		{
			throw;
		}
		catch (HostApiUnavailableException)
		{
			throw;
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
		{
			throw new HostApiUnavailableException($"Failed to restore live snapshot via Macro Deck local API: {ex.Message}", ex);
		}
	}

	/// <summary>
	/// Applies explicitly user-approved items and/or deletes (e.g., from <c>ResolveSyncConflictAction</c> TakeRemote)
	/// live via <c>macrodeck-mcp/1</c> without prompting again.
	/// </summary>
	public async Task<LiveMcpBatchApplyResult> ApplyApprovedItemsAsync(
		IReadOnlyList<CanonicalSnapshotItem> items,
		IReadOnlySet<string>? deletePaths = null,
		CancellationToken cancellationToken = default)
	{
		var plan = await PlanMergeAsync(
			items,
			includeDeletes: deletePaths is { Count: > 0 },
			deletedPaths: deletePaths,
			cancellationToken: cancellationToken).ConfigureAwait(false);

		var combined = new List<JsonObject>(plan.AdditiveChanges.Count + plan.DestructiveOrSensitiveChanges.Count);
		combined.AddRange(plan.AdditiveChanges);
		combined.AddRange(plan.DestructiveOrSensitiveChanges);
		return await ApplyChangeListAsync(combined, cancellationToken).ConfigureAwait(false);
	}

	public static bool IsLiveMcpManagedPath(string relativePathUnderData) =>
		IsSyncableJsonEntity(relativePathUnderData, "profiles/")
		|| IsSyncableJsonEntity(relativePathUnderData, "scripts/")
		|| IsSyncableJsonEntity(relativePathUnderData, "automations/")
		|| IsSyncableJsonEntity(relativePathUnderData, "variables/");

	private LocalMcpConfigSnapshot RequireCredentials() =>
		_credentials.Current
		?? throw new HostApiNotConfiguredException("Macro Deck local API (127.0.0.1) is not configured.");

	private void TrackBatchId(string batchId)
	{
		lock (_batchLock)
		{
			_recentBatchIds.Add(batchId);
			while (_recentBatchIds.Count > MaxTrackedBatchIds)
			{
				_recentBatchIds.RemoveAt(0);
			}
		}
	}

	private void UntrackBatchId(string batchId)
	{
		lock (_batchLock)
		{
			var idx = _recentBatchIds.FindLastIndex(id => string.Equals(id, batchId, StringComparison.OrdinalIgnoreCase));
			if (idx >= 0)
			{
				_recentBatchIds.RemoveAt(idx);
			}
		}
	}

	private async Task<int> ReconcileNamedFlowCollectionForRestoreAsync(
		LocalMcpConfigSnapshot creds,
		string? sessionId,
		string listEntity,
		string singularEntity,
		List<CanonicalSnapshotItem> snapshotItems,
		List<JsonObject> changes,
		CancellationToken cancellationToken)
	{
		var existing = await ListEntitiesAsync(creds, sessionId, listEntity, null, null, cancellationToken).ConfigureAwait(false);
		var matchedLocalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var deletedCount = 0;

		foreach (var item in snapshotItems)
		{
			var planned = await PlanNamedFlowChangeAsync(creds, sessionId, listEntity, singularEntity, existing, item, cancellationToken).ConfigureAwait(false);
			if (planned is not null)
			{
				if (!string.IsNullOrWhiteSpace(planned.MatchedLocalId))
				{
					matchedLocalIds.Add(planned.MatchedLocalId);
				}

				changes.Add(planned.Change);
			}
			else if (TryParseJsonObject(item.Content.Span, out var obj))
			{
				var remoteId = ReadString(obj, "id");
				var remoteName = ReadString(obj, "name");
				var match = existing.FirstOrDefault(e =>
					(!string.IsNullOrWhiteSpace(remoteId) && string.Equals(ReadString(e, "id"), remoteId, StringComparison.OrdinalIgnoreCase))
					|| (!string.IsNullOrWhiteSpace(remoteName) && string.Equals(ReadString(e, "name"), remoteName, StringComparison.OrdinalIgnoreCase)));
				if (match is not null && ReadString(match, "id") is string lid)
				{
					matchedLocalIds.Add(lid);
				}
			}
		}

		foreach (var local in existing)
		{
			var localId = ReadString(local, "id");
			if (!string.IsNullOrWhiteSpace(localId) && !matchedLocalIds.Contains(localId))
			{
				changes.Add(new JsonObject { ["op"] = "delete", ["entity"] = singularEntity, ["id"] = localId });
				deletedCount++;
			}
		}

		return deletedCount;
	}

	private async Task<int> ReconcileVariablesForRestoreAsync(
		LocalMcpConfigSnapshot creds,
		string? sessionId,
		List<CanonicalSnapshotItem> snapshotItems,
		List<JsonObject> changes,
		CancellationToken cancellationToken)
	{
		var existing = (await ListEntitiesAsync(creds, sessionId, "variables", null, null, cancellationToken).ConfigureAwait(false))
			.Where(IsGlobalVariable)
			.ToList();
		var matchedLocalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var deletedCount = 0;

		foreach (var item in snapshotItems)
		{
			if (!TryParseJsonObject(item.Content.Span, out var remoteVar))
			{
				continue;
			}

			var remoteId = ReadString(remoteVar, "id");
			var remoteName = ReadString(remoteVar, "name");
			if (string.IsNullOrWhiteSpace(remoteName))
			{
				continue;
			}

			var remoteType = ReadString(remoteVar, "type") ?? InferVariableType(remoteVar["value"]);
			var remoteValue = remoteVar["value"]?.DeepClone() ?? JsonValue.Create(string.Empty);

			var match = existing.FirstOrDefault(v =>
				(!string.IsNullOrWhiteSpace(remoteId) && string.Equals(ReadString(v, "id"), remoteId, StringComparison.OrdinalIgnoreCase))
				|| string.Equals(ReadString(v, "name"), remoteName, StringComparison.OrdinalIgnoreCase));

			if (match is null)
			{
				changes.Add(new JsonObject
				{
					["op"] = "create",
					["entity"] = "variable",
					["data"] = new JsonObject
					{
						["name"] = remoteName,
						["scope"] = "global",
						["type"] = remoteType,
						["value"] = remoteValue,
					},
				});
			}
			else
			{
				var localId = ReadString(match, "id") ?? remoteName;
				matchedLocalIds.Add(localId);
				if (!string.Equals(match["value"]?.ToJsonString(), remoteValue?.ToJsonString(), StringComparison.Ordinal))
				{
					changes.Add(new JsonObject
					{
						["op"] = "update",
						["entity"] = "variable",
						["id"] = localId,
						["data"] = new JsonObject { ["value"] = remoteValue },
					});
				}
			}
		}

		foreach (var local in existing)
		{
			var localId = ReadString(local, "id") ?? ReadString(local, "name");
			if (!string.IsNullOrWhiteSpace(localId) && !matchedLocalIds.Contains(localId))
			{
				changes.Add(new JsonObject { ["op"] = "delete", ["entity"] = "variable", ["id"] = localId });
				deletedCount++;
			}
		}

		return deletedCount;
	}

	private sealed record PlannedNamedFlow(JsonObject Change, string DisplayName, string? MatchedLocalId);

	private async Task<PlannedNamedFlow?> PlanNamedFlowChangeAsync(
		LocalMcpConfigSnapshot creds,
		string? sessionId,
		string listEntity,
		string singularEntity,
		List<JsonObject> existing,
		CanonicalSnapshotItem item,
		CancellationToken cancellationToken)
	{
		if (!TryParseJsonObject(item.Content.Span, out var remoteObj))
		{
			return null;
		}

		var remoteId = ReadString(remoteObj, "id");
		var remoteName = ReadString(remoteObj, "name");
		if (string.IsNullOrWhiteSpace(remoteName))
		{
			return null;
		}

		var matched = existing.FirstOrDefault(e =>
			(!string.IsNullOrWhiteSpace(remoteId) && string.Equals(ReadString(e, "id"), remoteId, StringComparison.OrdinalIgnoreCase))
			|| string.Equals(ReadString(e, "name"), remoteName, StringComparison.OrdinalIgnoreCase));

		var data = new JsonObject { ["name"] = remoteName };
		if (remoteObj["description"] is JsonNode desc)
		{
			data["description"] = desc.DeepClone();
		}

		if (remoteObj["flows"] is JsonNode flows)
		{
			data["flows"] = flows.DeepClone();
		}
		else
		{
			data["flows"] = new JsonArray();
		}

		if (singularEntity == "automation" && remoteObj["enabled"] is JsonNode enabled)
		{
			data["enabled"] = enabled.DeepClone();
		}

		if (singularEntity == "script")
		{
			if (remoteObj["inputs"] is JsonNode inputs)
			{
				data["inputs"] = inputs.DeepClone();
			}

			if (remoteObj["runsOnWidget"] is JsonNode runsOnWidget)
			{
				data["runsOnWidget"] = runsOnWidget.DeepClone();
			}
		}

		if (matched is null)
		{
			return new PlannedNamedFlow(
				new JsonObject
				{
					["op"] = "create",
					["entity"] = singularEntity,
					["data"] = data,
				},
				remoteName,
				MatchedLocalId: null);
		}

		var localId = ReadString(matched, "id")!;
		var localFull = await GetEntityAsync(creds, sessionId, listEntity, localId, cancellationToken).ConfigureAwait(false) ?? matched;
		var localNormalized = singularEntity == "script"
			? NormalizeScriptComparableData(localFull)
			: NormalizeAutomationComparableData(localFull);
		var remoteNormalized = singularEntity == "script"
			? NormalizeScriptComparableData(data)
			: NormalizeAutomationComparableData(data);

		if (string.Equals(localNormalized, remoteNormalized, StringComparison.Ordinal))
		{
			return null;
		}

		return new PlannedNamedFlow(
			new JsonObject
			{
				["op"] = "update",
				["entity"] = singularEntity,
				["id"] = localId,
				["data"] = data,
			},
			remoteName,
			MatchedLocalId: localId);
	}

	private async Task<List<JsonObject>> FetchFullWidgetsAsync(
		LocalMcpConfigSnapshot creds,
		string? sessionId,
		string folderId,
		CancellationToken cancellationToken)
	{
		var stubs = await ListEntitiesAsync(creds, sessionId, "widgets", null, folderId, cancellationToken).ConfigureAwait(false);
		var fullList = new List<JsonObject>(stubs.Count);
		foreach (var stub in stubs)
		{
			var wid = ReadString(stub, "id");
			if (string.IsNullOrWhiteSpace(wid))
			{
				continue;
			}

			var full = await GetEntityAsync(creds, sessionId, "widgets", wid, cancellationToken).ConfigureAwait(false);
			fullList.Add(full ?? stub);
		}

		return fullList;
	}

	private async Task<string?> InitializeSessionAsync(
		Uri endpointUri,
		string accessToken,
		CancellationToken cancellationToken)
	{
		var requestBody = new JsonObject
		{
			["jsonrpc"] = "2.0",
			["id"] = 1,
			["method"] = "initialize",
			["params"] = new JsonObject
			{
				["protocolVersion"] = ProtocolVersion,
				["capabilities"] = new JsonObject(),
				["clientInfo"] = new JsonObject
				{
					["name"] = "deck-sync-vault",
					["version"] = "1.0.1",
				},
			},
		};

		var (_, sessionId) = await SendJsonRpcAsync(endpointUri, accessToken, sessionId: null, requestBody, cancellationToken)
			.ConfigureAwait(false);
		return sessionId;
	}

	private async Task<List<JsonObject>> ListEntitiesAsync(
		LocalMcpConfigSnapshot creds,
		string? sessionId,
		string entity,
		string? profileId,
		string? folderId,
		CancellationToken cancellationToken)
	{
		var (items, _) = await ListEntitiesWithContractAsync(creds, sessionId, entity, profileId, folderId, cancellationToken).ConfigureAwait(false);
		return items;
	}

	private async Task<(List<JsonObject> Items, string? ContractVersion)> ListEntitiesWithContractAsync(
		LocalMcpConfigSnapshot creds,
		string? sessionId,
		string entity,
		string? profileId,
		string? folderId,
		CancellationToken cancellationToken)
	{
		var args = new JsonObject { ["entity"] = entity };
		if (!string.IsNullOrWhiteSpace(profileId))
		{
			args["profileId"] = profileId;
		}

		if (!string.IsNullOrWhiteSpace(folderId))
		{
			args["folderId"] = folderId;
		}

		var (payload, contractVersion) = await CallToolAsync(creds.EndpointUri, creds.AccessToken, sessionId, "list", args, cancellationToken)
			.ConfigureAwait(false);

		var items = payload?["items"] as JsonArray;
		return (items is null ? [] : items.OfType<JsonObject>().ToList(), contractVersion);
	}

	private async Task<JsonObject?> GetEntityAsync(
		LocalMcpConfigSnapshot creds,
		string? sessionId,
		string entity,
		string id,
		CancellationToken cancellationToken)
	{
		var args = new JsonObject
		{
			["entity"] = entity,
			["id"] = id,
		};

		var (payload, _) = await CallToolAsync(creds.EndpointUri, creds.AccessToken, sessionId, "get", args, cancellationToken)
			.ConfigureAwait(false);
		return payload?["item"] as JsonObject;
	}

	private async Task<JsonObject?> TryGetEntityAsync(
		LocalMcpConfigSnapshot creds,
		string? sessionId,
		string entity,
		string id,
		CancellationToken cancellationToken)
	{
		try
		{
			return await GetEntityAsync(creds, sessionId, entity, id, cancellationToken).ConfigureAwait(false);
		}
		catch (InvalidOperationException)
		{
			return null;
		}
	}

	private async Task<(int AppliedCount, string? BatchId, Dictionary<string, string> CreatedIds)> ApplyBatchAsync(
		LocalMcpConfigSnapshot creds,
		string? sessionId,
		List<JsonObject> changes,
		CancellationToken cancellationToken)
	{
		var array = new JsonArray();
		foreach (var change in changes)
		{
			array.Add(change.DeepClone());
		}

		var args = new JsonObject
		{
			["changes"] = array,
			["dryRun"] = false,
		};

		var (payload, _) = await CallToolAsync(creds.EndpointUri, creds.AccessToken, sessionId, "apply_changes", args, cancellationToken)
			.ConfigureAwait(false);

		if (payload is null)
		{
			throw new InvalidOperationException("Macro Deck local API apply_changes returned an empty payload.");
		}

		var applied = ReadBool(payload, "applied");
		if (!applied)
		{
			var problems = payload["problems"]?.ToJsonString() ?? "unknown";
			throw new InvalidOperationException($"Macro Deck local API apply_changes did not apply batch (problems={problems}).");
		}

		var batchId = ReadString(payload, "batchId");
		var createdIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		if (payload["createdIds"] is JsonObject createdObj)
		{
			foreach (var kvp in createdObj)
			{
				var val = kvp.Value?.GetValue<string>();
				if (!string.IsNullOrWhiteSpace(val))
				{
					createdIds[kvp.Key] = val;
				}
			}
		}

		return (changes.Count, batchId, createdIds);
	}

	private async Task<(JsonObject? Payload, string? ContractVersion)> CallToolAsync(
		Uri endpointUri,
		string accessToken,
		string? sessionId,
		string toolName,
		JsonObject arguments,
		CancellationToken cancellationToken)
	{
		var requestBody = new JsonObject
		{
			["jsonrpc"] = "2.0",
			["id"] = Random.Shared.Next(2, int.MaxValue),
			["method"] = "tools/call",
			["params"] = new JsonObject
			{
				["name"] = toolName,
				["arguments"] = arguments,
			},
		};

		var (rpcResponse, _) = await SendJsonRpcAsync(endpointUri, accessToken, sessionId, requestBody, cancellationToken)
			.ConfigureAwait(false);

		if (rpcResponse["error"] is JsonObject rpcError)
		{
			var msg = ReadString(rpcError, "message") ?? "Local API JSON-RPC error";
			throw new InvalidOperationException(msg);
		}

		var result = rpcResponse["result"] as JsonObject;
		if (result is null)
		{
			return (null, null);
		}

		var contractVersion = ReadContractVersion(result);
		if (ReadBool(result, "isError"))
		{
			var errText = ExtractFirstContentText(result) ?? "Local API tool returned an error.";
			throw new InvalidOperationException(errText);
		}

		JsonObject? payload;
		if (result["structuredContent"] is JsonObject structured)
		{
			payload = structured;
		}
		else
		{
			var text = ExtractFirstContentText(result);
			payload = string.IsNullOrWhiteSpace(text) ? result : JsonNode.Parse(text) as JsonObject;
		}

		contractVersion ??= payload is not null ? ReadContractVersion(payload) : null;
		ValidateContractVersion(contractVersion);
		return (payload, contractVersion);
	}

	private async Task<(JsonObject Response, string? SessionId)> SendJsonRpcAsync(
		Uri endpointUri,
		string accessToken,
		string? sessionId,
		JsonObject payload,
		CancellationToken cancellationToken)
	{
		if (!endpointUri.IsLoopback)
		{
			throw new InvalidOperationException("Macro Deck local API endpoint must target loopback (127.0.0.1, localhost, or ::1).");
		}

		var client = _httpClientFactory.CreateClient(LocalMcpCredentials.HttpClientName);
		using var request = new HttpRequestMessage(HttpMethod.Post, endpointUri)
		{
			Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
		};

		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Trim());
		request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
		request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
		request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", ProtocolVersion);

		if (!string.IsNullOrWhiteSpace(sessionId))
		{
			request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
		}

		using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
			.ConfigureAwait(false);

		var rawBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
		if (!response.IsSuccessStatusCode)
		{
			throw new HttpRequestException(
				$"Macro Deck local API endpoint returned HTTP {(int)response.StatusCode}.",
				inner: null,
				statusCode: response.StatusCode);
		}

		string? returnedSessionId = sessionId;
		if (response.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues))
		{
			returnedSessionId = sessionValues.FirstOrDefault() ?? returnedSessionId;
		}

		var mediaType = response.Content.Headers.ContentType?.MediaType;
		var jsonText = string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)
			? ExtractJsonFromSse(rawBody)
			: rawBody;

		var parsed = JsonNode.Parse(jsonText) as JsonObject
			?? throw new InvalidOperationException("Macro Deck local API returned a non-object JSON payload.");

		return (parsed, returnedSessionId);
	}

	private static CanonicalSnapshotItem BuildVerifiedSnapshotItem(string relativePath, JsonObject payload)
	{
		var normalizedPath = HostExclusionPolicy.NormalizeRelativePath(relativePath);
		if (!HostExclusionPolicy.IsSyncableDataRelativePath(normalizedPath))
		{
			throw new SnapshotLeakDetectedException($"Entity path '{normalizedPath}' violates INV-4 exclusion policy.");
		}

		var json = payload.ToJsonString();
		if (HostExclusionPolicy.ContainsPotentialSecret(json))
		{
			throw new SnapshotLeakDetectedException(
				$"Captured entity '{normalizedPath}' matched a forbidden secret pattern (INV-4).");
		}

		var bytes = Utf8NoBom.GetBytes(json);
		var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
		return new CanonicalSnapshotItem(normalizedPath, bytes, sha256, bytes.LongLength);
	}

	private static void ValidateContractVersion(string? contractVersion)
	{
		if (string.IsNullOrWhiteSpace(contractVersion))
		{
			return;
		}

		if (!string.Equals(contractVersion.Trim(), SupportedContractVersion, StringComparison.OrdinalIgnoreCase))
		{
			throw new HostVersionMismatchException(
				$"Macro Deck local API reported unsupported contract version '{contractVersion}'. Expected '{SupportedContractVersion}'.");
		}
	}

	private static string? ReadContractVersion(JsonObject obj)
	{
		if (obj["_meta"] is JsonObject meta)
		{
			var metaVer = ReadString(meta, "contractVersion");
			if (!string.IsNullOrWhiteSpace(metaVer))
			{
				return metaVer;
			}
		}

		return ReadString(obj, "contractVersion");
	}

	private static JsonObject SubstituteResolvedRefs(JsonObject node, Dictionary<string, string> resolvedRefs)
	{
		if (resolvedRefs.Count == 0)
		{
			return node;
		}

		SubstituteRefsInNode(node, resolvedRefs);
		return node;
	}

	private static void SubstituteRefsInNode(JsonNode? node, Dictionary<string, string> resolvedRefs)
	{
		if (node is JsonObject obj)
		{
			foreach (var key in obj.Select(static kv => kv.Key).ToArray())
			{
				var child = obj[key];
				if (child is JsonValue val && val.TryGetValue<string>(out var s)
					&& s.StartsWith('@')
					&& resolvedRefs.TryGetValue(s[1..], out var realId))
				{
					obj[key] = realId;
				}
				else
				{
					SubstituteRefsInNode(child, resolvedRefs);
				}
			}
		}
		else if (node is JsonArray arr)
		{
			for (var i = 0; i < arr.Count; i++)
			{
				if (arr[i] is JsonValue val && val.TryGetValue<string>(out var s)
					&& s.StartsWith('@')
					&& resolvedRefs.TryGetValue(s[1..], out var realId))
				{
					arr[i] = realId;
				}
				else
				{
					SubstituteRefsInNode(arr[i], resolvedRefs);
				}
			}
		}
	}

	private static JsonObject NormalizeWidgetObject(JsonObject w)
	{
		var normalized = new JsonObject
		{
			["id"] = ReadString(w, "id") ?? string.Empty,
			["type"] = ReadString(w, "type") ?? string.Empty,
			["positionX"] = ReadInt(w, "positionX") ?? 0,
			["positionY"] = ReadInt(w, "positionY") ?? 0,
			["width"] = Math.Max(1, ReadInt(w, "width") ?? 1),
			["height"] = Math.Max(1, ReadInt(w, "height") ?? 1),
			["data"] = ParseWidgetDataObject(w["data"]),
		};

		if (w["enabled"] is JsonNode enabledNode)
		{
			normalized["enabled"] = enabledNode.DeepClone();
		}

		if (w[PlatformCompatibilityAdapter.RequiredPlatformProperty] is JsonNode reqPlat)
		{
			normalized[PlatformCompatibilityAdapter.RequiredPlatformProperty] = reqPlat.DeepClone();
		}

		if (w[PlatformCompatibilityAdapter.SupportedPlatformsProperty] is JsonNode supPlat)
		{
			normalized[PlatformCompatibilityAdapter.SupportedPlatformsProperty] = supPlat.DeepClone();
		}

		return normalized;
	}

	private static JsonObject NormalizeScriptObject(JsonObject s)
	{
		var obj = new JsonObject
		{
			["id"] = ReadString(s, "id") ?? string.Empty,
			["name"] = ReadString(s, "name") ?? string.Empty,
		};
		if (s["description"] is JsonNode desc)
		{
			obj["description"] = desc.DeepClone();
		}

		obj["flows"] = s["flows"]?.DeepClone() ?? new JsonArray();
		if (s["inputs"] is JsonNode inputs)
		{
			obj["inputs"] = inputs.DeepClone();
		}

		if (s["runsOnWidget"] is JsonNode runsOnWidget)
		{
			obj["runsOnWidget"] = runsOnWidget.DeepClone();
		}

		return obj;
	}

	private static JsonObject NormalizeAutomationObject(JsonObject a)
	{
		var obj = new JsonObject
		{
			["id"] = ReadString(a, "id") ?? string.Empty,
			["name"] = ReadString(a, "name") ?? string.Empty,
		};
		if (a["description"] is JsonNode desc)
		{
			obj["description"] = desc.DeepClone();
		}

		obj["enabled"] = a["enabled"]?.DeepClone() ?? JsonValue.Create(true);
		obj["flows"] = a["flows"]?.DeepClone() ?? new JsonArray();
		return obj;
	}

	private static JsonObject NormalizeVariableObject(JsonObject v)
	{
		var name = ReadString(v, "name") ?? string.Empty;
		var obj = new JsonObject
		{
			["name"] = name,
			["scope"] = "global",
			["type"] = ReadString(v, "type") ?? InferVariableType(v["value"]),
			["value"] = v["value"]?.DeepClone() ?? JsonValue.Create(string.Empty),
		};
		return obj;
	}

	private static string NormalizeScriptComparableData(JsonObject obj) => new JsonObject
	{
		["name"] = ReadString(obj, "name") ?? string.Empty,
		["description"] = ReadString(obj, "description") ?? string.Empty,
		["flows"] = obj["flows"]?.DeepClone() ?? new JsonArray(),
		["inputs"] = obj["inputs"]?.DeepClone() ?? new JsonArray(),
		["runsOnWidget"] = ReadBool(obj, "runsOnWidget"),
	}.ToJsonString();

	private static string NormalizeAutomationComparableData(JsonObject obj) => new JsonObject
	{
		["name"] = ReadString(obj, "name") ?? string.Empty,
		["description"] = ReadString(obj, "description") ?? string.Empty,
		["enabled"] = obj["enabled"] is null || ReadBool(obj, "enabled"),
		["flows"] = obj["flows"]?.DeepClone() ?? new JsonArray(),
	}.ToJsonString();

	private static bool IsGlobalVariable(JsonObject variable)
	{
		// Only sync writable user-created global variables. Macro Deck's list(variables) also returns
		// read-only integration/system variables (classification="integration"/"system", ownerIntegrationId,
		// canWrite=false, or missing user-variable id) whose live values change continuously (clock, CPU,
		// plugin status) and cannot be written via apply_changes.
		if (string.IsNullOrWhiteSpace(ReadString(variable, "id")))
		{
			return false;
		}

		if (ReadBool(variable, "readOnly") || ReadBool(variable, "isReadOnly"))
		{
			return false;
		}

		if (variable["canWrite"] is JsonValue canWriteVal
			&& canWriteVal.TryGetValue<bool>(out var canWrite)
			&& !canWrite)
		{
			return false;
		}

		if (!string.IsNullOrWhiteSpace(ReadString(variable, "ownerIntegrationId"))
			|| !string.IsNullOrWhiteSpace(ReadString(variable, "integrationId"))
			|| !string.IsNullOrWhiteSpace(ReadString(variable, "providerId")))
		{
			return false;
		}

		var classification = ReadString(variable, "classification");
		if (!string.IsNullOrWhiteSpace(classification)
			&& !string.Equals(classification, "user", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}

		var source = ReadString(variable, "source") ?? ReadString(variable, "origin");
		if (!string.IsNullOrWhiteSpace(source)
			&& !string.Equals(source, "user", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}

		var scope = ReadString(variable, "scope");
		return string.IsNullOrWhiteSpace(scope)
			|| string.Equals(scope, "global", StringComparison.OrdinalIgnoreCase);
	}

	private static string InferVariableType(JsonNode? valueNode)
	{
		if (valueNode is JsonValue val)
		{
			if (val.TryGetValue<bool>(out _))
			{
				return "boolean";
			}

			if (val.TryGetValue<double>(out _))
			{
				return "number";
			}
		}

		return "string";
	}

	private static string SanitizeEntityFileName(string raw)
	{
		var sb = new StringBuilder(raw.Length);
		foreach (var c in raw.Trim())
		{
			if (char.IsLetterOrDigit(c) || c is '-' or '_' or '.')
			{
				sb.Append(c);
			}
			else
			{
				sb.Append('_');
			}
		}

		var result = sb.ToString().Trim('.');
		return string.IsNullOrWhiteSpace(result) ? "entity" : result;
	}

	private static JsonObject? FindByEntityIdOrFileName(List<JsonObject> entities, string fileNameWithoutExt) =>
		entities.FirstOrDefault(e =>
		{
			var id = ReadString(e, "id");
			var name = ReadString(e, "name");
			return (!string.IsNullOrWhiteSpace(id) && string.Equals(SanitizeEntityFileName(id), fileNameWithoutExt, StringComparison.OrdinalIgnoreCase))
				|| (!string.IsNullOrWhiteSpace(name) && string.Equals(SanitizeEntityFileName(name), fileNameWithoutExt, StringComparison.OrdinalIgnoreCase));
		});

	private static JsonArray ToSortedArray(List<JsonObject> items)
	{
		var arr = new JsonArray();
		foreach (var item in items.OrderBy(static x => ReadString(x, "id") ?? ReadString(x, "name") ?? string.Empty, StringComparer.OrdinalIgnoreCase))
		{
			arr.Add(item.DeepClone());
		}

		return arr;
	}

	private static bool TryParseJsonObject(ReadOnlySpan<byte> utf8Bytes, out JsonObject result)
	{
		try
		{
			if (JsonNode.Parse(utf8Bytes) is JsonObject obj)
			{
				result = obj;
				return true;
			}
		}
		catch (JsonException)
		{
		}

		result = null!;
		return false;
	}

	private static bool IsSyncableJsonEntity(string relativePath, string folderPrefix)
	{
		var normalized = relativePath.Replace('\\', '/');
		return normalized.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase)
			&& normalized.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
			&& !normalized.Contains("/secret-approvals/", StringComparison.OrdinalIgnoreCase);
	}

	private static string ExtractJsonFromSse(string sseBody)
	{
		string? lastData = null;
		using var reader = new StringReader(sseBody);
		while (reader.ReadLine() is { } line)
		{
			if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
			{
				var candidate = line["data:".Length..].Trim();
				if (candidate.StartsWith('{'))
				{
					lastData = candidate;
				}
			}
		}

		return lastData ?? sseBody;
	}

	private static string? ExtractFirstContentText(JsonObject result)
	{
		if (result["content"] is not JsonArray arr)
		{
			return null;
		}

		foreach (var item in arr.OfType<JsonObject>())
		{
			var text = ReadString(item, "text");
			if (!string.IsNullOrWhiteSpace(text))
			{
				return text;
			}
		}

		return null;
	}

	private static JsonObject? FindMatchingProfile(List<JsonObject> localProfiles, string? remoteId, string remoteName)
	{
		if (!string.IsNullOrWhiteSpace(remoteId))
		{
			var byId = localProfiles.FirstOrDefault(p =>
				string.Equals(ReadString(p, "id"), remoteId, StringComparison.OrdinalIgnoreCase));
			if (byId is not null)
			{
				return byId;
			}
		}

		var byName = localProfiles.FirstOrDefault(p =>
			string.Equals(ReadString(p, "name"), remoteName, StringComparison.OrdinalIgnoreCase));
		if (byName is not null)
		{
			return byName;
		}

		if (IsDefaultProfileName(remoteName))
		{
			var byDefaultAlias = localProfiles.FirstOrDefault(p => IsDefaultProfileName(ReadString(p, "name")));
			if (byDefaultAlias is not null)
			{
				return byDefaultAlias;
			}
		}

		return null;
	}

	private static bool IsDefaultProfileName(string? name) =>
		!string.IsNullOrWhiteSpace(name)
		&& DefaultProfileAliases.Any(alias => string.Equals(alias, name.Trim(), StringComparison.OrdinalIgnoreCase));

	private static List<JsonObject> OrderFoldersTopDown(JsonArray remoteFolders) =>
		OrderFoldersTopDown(remoteFolders.OfType<JsonObject>().ToList());

	private static List<JsonObject> OrderFoldersTopDown(List<JsonObject> all)
	{
		var result = new List<JsonObject>(all.Count);
		var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var remaining = all
			.OrderBy(static f => ReadString(f, "id") ?? string.Empty, StringComparer.OrdinalIgnoreCase)
			.ToList();

		while (remaining.Count > 0)
		{
			var progressed = false;
			for (var i = 0; i < remaining.Count; i++)
			{
				var folder = remaining[i];
				var parentId = ReadString(folder, "parentId");
				if (string.IsNullOrWhiteSpace(parentId) || visited.Contains(parentId))
				{
					result.Add(folder);
					var id = ReadString(folder, "id");
					if (!string.IsNullOrWhiteSpace(id))
					{
						visited.Add(id);
					}

					remaining.RemoveAt(i);
					i--;
					progressed = true;
				}
			}

			if (!progressed)
			{
				result.AddRange(remaining);
				break;
			}
		}

		return result;
	}

	private static JsonObject? FindMatchingFolder(
		List<JsonObject> localFolders,
		string remoteFolderId,
		string remoteFolderName,
		string? mappedParentId,
		bool remoteIsDefault)
	{
		var byId = localFolders.FirstOrDefault(f =>
			string.Equals(ReadString(f, "id"), remoteFolderId, StringComparison.OrdinalIgnoreCase));
		if (byId is not null)
		{
			return byId;
		}

		var byNameAndParent = localFolders.FirstOrDefault(f =>
			string.Equals(ReadString(f, "name"), remoteFolderName, StringComparison.OrdinalIgnoreCase)
			&& string.Equals(ReadString(f, "parentId") ?? string.Empty, mappedParentId ?? string.Empty, StringComparison.OrdinalIgnoreCase));
		if (byNameAndParent is not null)
		{
			return byNameAndParent;
		}

		if (remoteIsDefault && mappedParentId is null)
		{
			return localFolders.FirstOrDefault(f => string.IsNullOrWhiteSpace(ReadString(f, "parentId")));
		}

		return null;
	}

	private static JsonObject BuildWidgetPayload(
		string? folderId,
		string type,
		int posX,
		int posY,
		int width,
		int height,
		JsonObject data)
	{
		var obj = new JsonObject
		{
			["type"] = type,
			["positionX"] = posX,
			["positionY"] = posY,
			["width"] = width,
			["height"] = height,
			["data"] = data.DeepClone(),
		};

		if (!string.IsNullOrWhiteSpace(folderId))
		{
			obj["folderId"] = folderId;
		}

		return obj;
	}

	private static JsonObject ParseWidgetDataObject(JsonNode? rawData)
	{
		if (rawData is JsonObject obj)
		{
			return (JsonObject)obj.DeepClone();
		}

		if (rawData is JsonValue val && val.TryGetValue<string>(out var jsonString) && !string.IsNullOrWhiteSpace(jsonString))
		{
			try
			{
				if (JsonNode.Parse(jsonString) is JsonObject parsed)
				{
					return parsed;
				}
			}
			catch (JsonException)
			{
			}
		}

		return new JsonObject();
	}

	private static bool WidgetMatches(
		JsonObject localWidget,
		string remoteType,
		int posX,
		int posY,
		int width,
		int height,
		string canonicalRemoteData)
	{
		return string.Equals(ReadString(localWidget, "type"), remoteType, StringComparison.OrdinalIgnoreCase)
			&& (ReadInt(localWidget, "positionX") ?? 0) == posX
			&& (ReadInt(localWidget, "positionY") ?? 0) == posY
			&& Math.Max(1, ReadInt(localWidget, "width") ?? 1) == width
			&& Math.Max(1, ReadInt(localWidget, "height") ?? 1) == height
			&& string.Equals(ParseWidgetDataObject(localWidget["data"]).ToJsonString(), canonicalRemoteData, StringComparison.Ordinal);
	}

	private static void MarkOccupiedCells(HashSet<(int X, int Y)> occupied, JsonObject widget)
	{
		var x = ReadInt(widget, "positionX") ?? 0;
		var y = ReadInt(widget, "positionY") ?? 0;
		var w = Math.Max(1, ReadInt(widget, "width") ?? 1);
		var h = Math.Max(1, ReadInt(widget, "height") ?? 1);
		for (var dx = 0; dx < w; dx++)
		{
			for (var dy = 0; dy < h; dy++)
			{
				occupied.Add((x + dx, y + dy));
			}
		}
	}

	private static (int X, int Y) FindPlacement(
		HashSet<(int X, int Y)> occupied,
		int preferredX,
		int preferredY,
		int width,
		int height,
		int gridCols,
		int gridRows)
	{
		if (IsAreaFree(occupied, preferredX, preferredY, width, height))
		{
			return (preferredX, preferredY);
		}

		var maxCols = Math.Max(gridCols, 5);
		var maxRows = Math.Max(gridRows + 4, 10);
		for (var y = 0; y < maxRows; y++)
		{
			for (var x = 0; x <= maxCols - width; x++)
			{
				if (IsAreaFree(occupied, x, y, width, height))
				{
					return (x, y);
				}
			}
		}

		return (preferredX, maxRows);
	}

	private static bool IsAreaFree(HashSet<(int X, int Y)> occupied, int x, int y, int width, int height)
	{
		for (var dx = 0; dx < width; dx++)
		{
			for (var dy = 0; dy < height; dy++)
			{
				if (occupied.Contains((x + dx, y + dy)))
				{
					return false;
				}
			}
		}

		return true;
	}

	private static string? ReadString(JsonObject obj, string property)
	{
		if (!obj.TryGetPropertyValue(property, out var node) || node is null)
		{
			return null;
		}

		return node is JsonValue val && val.TryGetValue<string>(out var s) ? s : null;
	}

	private static int? ReadInt(JsonObject obj, string property)
	{
		if (!obj.TryGetPropertyValue(property, out var node) || node is null)
		{
			return null;
		}

		if (node is JsonValue val)
		{
			if (val.TryGetValue<int>(out var i))
			{
				return i;
			}

			if (val.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
			{
				return parsed;
			}
		}

		return null;
	}

	private static bool ReadBool(JsonObject obj, string property)
	{
		if (!obj.TryGetPropertyValue(property, out var node) || node is null)
		{
			return false;
		}

		return node is JsonValue val && val.TryGetValue<bool>(out var b) && b;
	}
}
