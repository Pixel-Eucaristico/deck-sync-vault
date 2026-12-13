using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Parameters describing an <c>ActionButton</c> widget insertion or update targeting a Macro Deck 3 profile folder.
/// </summary>
public sealed record TestButtonUpdateRequest(
	string? ProfileId = null,
	string? FolderId = null,
	string? ButtonId = null,
	string? Label = null,
	int? PositionX = null,
	int? PositionY = null,
	int Width = 1,
	int Height = 1,
	string? BackgroundColor = null,
	string? LabelColor = null);

/// <summary>
/// Result of preparing a profile JSON mutation ready for atomic staged apply.
/// </summary>
public sealed record ProfileMutationResult(
	string ProfileId,
	string ProfileFileRelativePath,
	string FolderId,
	string WidgetId,
	string Label,
	int PositionX,
	int PositionY,
	bool CreatedNew,
	StagedFileChange FileChange);

/// <summary>
/// Inserts or updates an <c>ActionButton</c> widget inside a Macro Deck 3 <c>data/profiles/*.json</c> file
/// while preserving all existing profile, folder, and widget fields.
/// </summary>
public static class ProfileButtonMutator
{
	public const string DefaultTestButtonId = "d57a0001-59c4-4e01-8001-000000000001";
	public const string DefaultButtonLabel = "Deck Sync Test";
	public const string DefaultBackgroundColor = "#2563eb";
	public const string DefaultLabelColor = "#ffffff";
	public const string ActionButtonWidgetType = "ActionButton";

	private static readonly JsonSerializerOptions ProfileJsonOptions = new()
	{
		WriteIndented = true,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	private static readonly JsonSerializerOptions CompactJsonOptions = new()
	{
		WriteIndented = false,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	/// <summary>
	/// Loads the target profile JSON under <paramref name="dataDirectory"/>, inserts or updates the requested
	/// <c>ActionButton</c> widget in memory, and returns a <see cref="StagedFileChange"/> without mutating disk.
	/// </summary>
	public static async Task<ProfileMutationResult> PrepareTestButtonUpdateAsync(
		string dataDirectory,
		TestButtonUpdateRequest request,
		CancellationToken cancellationToken = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
		ArgumentNullException.ThrowIfNull(request);
		cancellationToken.ThrowIfCancellationRequested();

		var buttonId = string.IsNullOrWhiteSpace(request.ButtonId) ? DefaultTestButtonId : request.ButtonId.Trim();
		var label = string.IsNullOrWhiteSpace(request.Label) ? DefaultButtonLabel : request.Label.Trim();
		var backgroundColor = string.IsNullOrWhiteSpace(request.BackgroundColor)
			? DefaultBackgroundColor
			: request.BackgroundColor.Trim();
		var labelColor = string.IsNullOrWhiteSpace(request.LabelColor)
			? DefaultLabelColor
			: request.LabelColor.Trim();

		ValidateButtonInput(
			request.ProfileId,
			request.FolderId,
			buttonId,
			label,
			backgroundColor,
			labelColor,
			request.Width,
			request.Height);

		var profilesDirectory = Path.Combine(dataDirectory, "profiles");
		if (!Directory.Exists(profilesDirectory))
		{
			throw new HostDataNotFoundException(
				$"Macro Deck profiles directory was not found at '{profilesDirectory}'.");
		}

		var profileFiles = Directory.GetFiles(profilesDirectory, "*.json", SearchOption.TopDirectoryOnly);
		Array.Sort(profileFiles, StringComparer.Ordinal);
		if (profileFiles.Length == 0)
		{
			throw new HostDataNotFoundException(
				$"No Macro Deck profile JSON files were found inside '{profilesDirectory}'.");
		}

		var selectedProfile = await SelectProfileAsync(profileFiles, request.ProfileId, cancellationToken)
			.ConfigureAwait(false);

		var root = selectedProfile.Root;
		var profileFileName = Path.GetFileName(selectedProfile.FilePath);
		var profileId = RequireNonEmptyString(root, "id", profileFileName);

		var defaultColumns = GetRequiredPositiveInt(root, "defaultColumns", selectedProfile.FilePath);
		var defaultRows = GetRequiredPositiveInt(root, "defaultRows", selectedProfile.FilePath);

		if (root["folders"] is not JsonArray folders || folders.Count == 0)
		{
			throw new HostDataNotFoundException(
				$"Profile '{profileId}' contains no folders to place a test button into.");
		}

		var targetFolder = SelectFolder(folders, request.FolderId, profileId, profileFileName);
		var folderId = RequireNonEmptyString(targetFolder, "id", profileFileName);

		if (targetFolder["widgets"] is not JsonArray widgets)
		{
			throw new HostVersionMismatchException(
				$"Folder '{folderId}' in profile '{profileId}' is missing required array 'widgets'.");
		}

		JsonObject? existingWidget = null;
		foreach (var node in widgets)
		{
			if (node is JsonObject widgetObj)
			{
				var existingWidgetId = TryGetStringOrThrow(widgetObj, "id", profileFileName);
				if (string.Equals(existingWidgetId, buttonId, StringComparison.OrdinalIgnoreCase))
				{
					existingWidget = widgetObj;
					break;
				}
			}
		}

		int targetX;
		int targetY;
		bool createdNew;

		if (existingWidget is not null)
		{
			createdNew = false;
			targetX = request.PositionX ?? TryGetInt(existingWidget, "positionX") ?? 0;
			targetY = request.PositionY ?? TryGetInt(existingWidget, "positionY") ?? 0;
			ValidateGridCoordinates(targetX, targetY, request.Width, request.Height, defaultColumns, defaultRows);

			existingWidget["type"] = ActionButtonWidgetType;
			existingWidget["positionX"] = targetX;
			existingWidget["positionY"] = targetY;
			existingWidget["width"] = request.Width;
			existingWidget["height"] = request.Height;
			existingWidget["data"] = BuildUpdatedActionButtonDataJson(
				existingWidget["data"],
				label,
				backgroundColor,
				labelColor);

			existingWidget["isPinned"] ??= false;
			existingWidget["pinScope"] ??= "Profile";
		}
		else
		{
			createdNew = true;
			if (request.PositionX.HasValue || request.PositionY.HasValue)
			{
				targetX = request.PositionX ?? 0;
				targetY = request.PositionY ?? 0;
			}
			else
			{
				(targetX, targetY) = FindFirstOpenCell(widgets, defaultColumns, defaultRows, request.Width, request.Height);
			}

			ValidateGridCoordinates(targetX, targetY, request.Width, request.Height, defaultColumns, defaultRows);

			var newWidget = new JsonObject
			{
				["id"] = buttonId,
				["type"] = ActionButtonWidgetType,
				["positionX"] = targetX,
				["positionY"] = targetY,
				["width"] = request.Width,
				["height"] = request.Height,
				["data"] = BuildUpdatedActionButtonDataJson(existingDataNode: null, label, backgroundColor, labelColor),
				["isPinned"] = false,
				["pinScope"] = "Profile",
			};

			widgets.Add(newWidget);
		}

		var updatedJson = root.ToJsonString(ProfileJsonOptions) + "\n";
		var relativePath = HostExclusionPolicy.NormalizeRelativePath(
			Path.GetRelativePath(dataDirectory, selectedProfile.FilePath));

		return new ProfileMutationResult(
			profileId,
			relativePath,
			folderId,
			buttonId,
			label,
			targetX,
			targetY,
			createdNew,
			StagedFileChange.WriteUtf8(relativePath, updatedJson));
	}

	private static void ValidateButtonInput(
		string? profileId,
		string? folderId,
		string buttonId,
		string label,
		string backgroundColor,
		string labelColor,
		int width,
		int height)
	{
		if (buttonId.Contains("::", StringComparison.Ordinal))
		{
			throw new ArgumentException("Button ID must not contain '::'.", nameof(buttonId));
		}

		if (width <= 0)
		{
			throw new ArgumentOutOfRangeException(nameof(width), width, "Widget width must be positive.");
		}

		if (height <= 0)
		{
			throw new ArgumentOutOfRangeException(nameof(height), height, "Widget height must be positive.");
		}

		if ((!string.IsNullOrEmpty(profileId) && HostExclusionPolicy.ContainsSensitiveContent(profileId))
			|| (!string.IsNullOrEmpty(folderId) && HostExclusionPolicy.ContainsSensitiveContent(folderId))
			|| HostExclusionPolicy.ContainsSensitiveContent(buttonId)
			|| HostExclusionPolicy.ContainsSensitiveContent(label)
			|| HostExclusionPolicy.ContainsSensitiveContent(backgroundColor)
			|| HostExclusionPolicy.ContainsSensitiveContent(labelColor))
		{
			throw new SnapshotLeakDetectedException(
				"Button parameters matched a forbidden secret pattern and cannot be written to a profile (INV-4).");
		}
	}

	private static void ValidateGridCoordinates(
		int x,
		int y,
		int width,
		int height,
		int defaultColumns,
		int defaultRows)
	{
		if (x < 0 || x + width > defaultColumns)
		{
			throw new ArgumentOutOfRangeException(
				nameof(x),
				x,
				$"Button X position ({x}) with width ({width}) is outside profile grid columns ({defaultColumns}).");
		}

		if (y < 0 || y + height > defaultRows)
		{
			throw new ArgumentOutOfRangeException(
				nameof(y),
				y,
				$"Button Y position ({y}) with height ({height}) is outside profile grid rows ({defaultRows}).");
		}
	}

	private static async Task<(string FilePath, JsonObject Root)> SelectProfileAsync(
		string[] profileFiles,
		string? requestedProfileId,
		CancellationToken cancellationToken)
	{
		(string FilePath, JsonObject Root, int Order)? bestDefault = null;

		foreach (var filePath in profileFiles)
		{
			cancellationToken.ThrowIfCancellationRequested();

			string json;
			await using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
			using (var reader = new StreamReader(stream))
			{
				json = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
			}

			JsonNode? parsed;
			try
			{
				parsed = JsonNode.Parse(json);
			}
			catch (JsonException ex)
			{
				throw new HostVersionMismatchException(
					$"Profile '{Path.GetFileName(filePath)}' contains invalid JSON: {ex.Message}",
					ex);
			}

			if (parsed is not JsonObject root)
			{
				throw new HostVersionMismatchException(
					$"Profile '{Path.GetFileName(filePath)}' must be a JSON object.");
			}

			var id = TryGetStringOrThrow(root, "id", Path.GetFileName(filePath));
			if (!string.IsNullOrWhiteSpace(requestedProfileId))
			{
				if (string.Equals(id, requestedProfileId.Trim(), StringComparison.OrdinalIgnoreCase))
				{
					return (filePath, root);
				}

				continue;
			}

			var order = TryGetInt(root, "order") ?? int.MaxValue;
			if (bestDefault is null || order < bestDefault.Value.Order)
			{
				bestDefault = (filePath, root, order);
			}
		}

		if (!string.IsNullOrWhiteSpace(requestedProfileId))
		{
			throw new HostDataNotFoundException(
				$"Macro Deck profile '{requestedProfileId}' was not found.");
		}

		if (bestDefault is null)
		{
			throw new HostDataNotFoundException("No readable Macro Deck profile was found.");
		}

		return (bestDefault.Value.FilePath, bestDefault.Value.Root);
	}

	private static JsonObject SelectFolder(
		JsonArray folders,
		string? requestedFolderId,
		string profileId,
		string profileFileName)
	{
		JsonObject? defaultFolder = null;
		JsonObject? lowestOrderFolder = null;
		var lowestOrder = int.MaxValue;

		foreach (var node in folders)
		{
			if (node is not JsonObject folder)
			{
				continue;
			}

			var id = TryGetStringOrThrow(folder, "id", profileFileName);
			if (!string.IsNullOrWhiteSpace(requestedFolderId))
			{
				if (string.Equals(id, requestedFolderId.Trim(), StringComparison.OrdinalIgnoreCase))
				{
					return folder;
				}

				continue;
			}

			if (folder["isDefault"]?.GetValueKind() == JsonValueKind.True && defaultFolder is null)
			{
				defaultFolder = folder;
			}

			var order = TryGetInt(folder, "order") ?? int.MaxValue;
			if (lowestOrderFolder is null || order < lowestOrder)
			{
				lowestOrder = order;
				lowestOrderFolder = folder;
			}
		}

		if (!string.IsNullOrWhiteSpace(requestedFolderId))
		{
			throw new HostDataNotFoundException(
				$"Macro Deck folder '{requestedFolderId}' was not found in profile '{profileId}'.");
		}

		return defaultFolder
			?? lowestOrderFolder
			?? throw new HostDataNotFoundException($"Profile '{profileId}' has no valid folder entries.");
	}

	private static (int X, int Y) FindFirstOpenCell(
		JsonArray existingWidgets,
		int columns,
		int rows,
		int width,
		int height)
	{
		var occupied = new bool[columns, rows];
		foreach (var node in existingWidgets)
		{
			if (node is not JsonObject widget)
			{
				continue;
			}

			var wx = TryGetInt(widget, "positionX") ?? 0;
			var wy = TryGetInt(widget, "positionY") ?? 0;
			var ww = Math.Max(1, TryGetInt(widget, "width") ?? 1);
			var wh = Math.Max(1, TryGetInt(widget, "height") ?? 1);

			for (var cx = Math.Max(0, wx); cx < Math.Min(columns, wx + ww); cx++)
			{
				for (var cy = Math.Max(0, wy); cy < Math.Min(rows, wy + wh); cy++)
				{
					occupied[cx, cy] = true;
				}
			}
		}

		for (var y = 0; y <= rows - height; y++)
		{
			for (var x = 0; x <= columns - width; x++)
			{
				var free = true;
				for (var dx = 0; dx < width && free; dx++)
				{
					for (var dy = 0; dy < height; dy++)
					{
						if (occupied[x + dx, y + dy])
						{
							free = false;
							break;
						}
					}
				}

				if (free)
				{
					return (x, y);
				}
			}
		}

		return (0, 0);
	}

	private static string BuildUpdatedActionButtonDataJson(
		JsonNode? existingDataNode,
		string label,
		string backgroundColor,
		string labelColor)
	{
		JsonObject dataObject = [];

		if (existingDataNode is JsonValue valueNode
			&& valueNode.TryGetValue<string>(out var rawJson)
			&& !string.IsNullOrWhiteSpace(rawJson))
		{
			try
			{
				if (JsonNode.Parse(rawJson) is JsonObject parsedExisting)
				{
					dataObject = parsedExisting;
				}
			}
			catch (JsonException)
			{
				dataObject = [];
			}
		}
		else if (existingDataNode is JsonObject existingObj)
		{
			dataObject = existingObj.DeepClone().AsObject();
		}

		dataObject["label"] = label;
		dataObject["backgroundColor"] = backgroundColor;
		dataObject["labelColor"] = labelColor;

		return dataObject.ToJsonString(CompactJsonOptions);
	}

	private static string RequireNonEmptyString(JsonObject obj, string propertyName, string profileFileName)
	{
		var value = TryGetStringOrThrow(obj, propertyName, profileFileName);
		if (string.IsNullOrWhiteSpace(value))
		{
			throw new HostVersionMismatchException(
				$"Profile '{profileFileName}' is missing required non-empty string '{propertyName}'.");
		}

		return value;
	}

	private static string? TryGetStringOrThrow(JsonObject obj, string propertyName, string profileFileName)
	{
		if (!obj.TryGetPropertyValue(propertyName, out var node) || node is null)
		{
			return null;
		}

		if (node is JsonValue value && value.TryGetValue<string>(out var stringValue))
		{
			return stringValue;
		}

		throw new HostVersionMismatchException(
			$"Profile '{profileFileName}' contains non-string '{propertyName}' value.");
	}

	private static int GetRequiredPositiveInt(JsonObject obj, string propertyName, string filePath)
	{
		var value = TryGetInt(obj, propertyName);
		if (!value.HasValue || value.Value <= 0)
		{
			throw new HostVersionMismatchException(
				$"Profile '{Path.GetFileName(filePath)}' is missing positive integer '{propertyName}'.");
		}

		return value.Value;
	}

	private static int? TryGetInt(JsonObject obj, string propertyName)
	{
		if (obj[propertyName] is JsonValue value && value.TryGetValue<int>(out var intValue))
		{
			return intValue;
		}

		return null;
	}
}
