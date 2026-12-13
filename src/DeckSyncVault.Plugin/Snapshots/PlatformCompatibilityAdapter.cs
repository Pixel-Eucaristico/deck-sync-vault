using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeckSyncVault.Plugin.Snapshots;

/// <summary>
/// Adapts incoming cross-OS Macro Deck profile JSON files so platform-exclusive widgets stay visible
/// as disabled with an explicit reason rather than being deleted on the counterpart OS (E04-REQ-03).
/// </summary>
public static class PlatformCompatibilityAdapter
{
	public const string DisabledOnPlatformProperty = "deckSyncVaultDisabledOnPlatform";
	public const string DisabledReasonProperty = "deckSyncVaultDisabledReason";
	public const string SupportedPlatformsProperty = "supportedPlatforms";
	public const string RequiredPlatformProperty = "requiredPlatform";

	private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

	/// <summary>
	/// Adapts <paramref name="item"/> for <paramref name="localPlatform"/> when <paramref name="item"/> is a
	/// Macro Deck profile JSON coming from <paramref name="remotePlatform"/>. Non-profile items pass through unchanged.
	/// </summary>
	public static ReadOnlyMemory<byte> AdaptItemForPlatform(
		CanonicalSnapshotItem item,
		string remotePlatform,
		string localPlatform)
	{
		ArgumentNullException.ThrowIfNull(item);

		if (!item.RelativePathUnderData.StartsWith("profiles/", StringComparison.OrdinalIgnoreCase)
			|| !item.RelativePathUnderData.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
		{
			return item.Content;
		}

		JsonNode? rootNode;
		try
		{
			rootNode = JsonNode.Parse(item.Content.Span);
		}
		catch (JsonException)
		{
			return item.Content;
		}

		if (rootNode is not JsonObject profileObj
			|| profileObj["folders"] is not JsonArray folders)
		{
			return item.Content;
		}

		var localOsFamily = NormalizeOsFamily(localPlatform);
		var modified = false;

		foreach (var folderNode in folders)
		{
			if (folderNode is not JsonObject folderObj
				|| folderObj["widgets"] is not JsonArray widgets)
			{
				continue;
			}

			foreach (var widgetNode in widgets)
			{
				if (widgetNode is not JsonObject widgetObj)
				{
					continue;
				}

				var requiredOsFamilies = DetectRequiredOsFamilies(widgetObj);
				if (requiredOsFamilies.Count == 0)
				{
					continue;
				}

				var isCompatible = requiredOsFamilies.Contains(localOsFamily, StringComparer.OrdinalIgnoreCase);
				if (!isCompatible)
				{
					var requiredDisplay = string.Join(", ", requiredOsFamilies);
					widgetObj["enabled"] = false;
					widgetObj[DisabledOnPlatformProperty] = true;
					widgetObj[DisabledReasonProperty] =
						$"Platform-exclusive widget requires {requiredDisplay} (current host: {localPlatform}; synced from {remotePlatform}).";
					modified = true;
				}
				else if (widgetObj[DisabledOnPlatformProperty]?.GetValue<bool>() == true)
				{
					// Returning to a compatible OS restores the widget cleanly.
					widgetObj["enabled"] = true;
					widgetObj.Remove(DisabledOnPlatformProperty);
					widgetObj.Remove(DisabledReasonProperty);
					modified = true;
				}
			}
		}

		if (!modified)
		{
			return item.Content;
		}

		var updatedJson = profileObj.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
		return Utf8NoBom.GetBytes(updatedJson);
	}

	private static List<string> DetectRequiredOsFamilies(JsonObject widgetObj)
	{
		var families = new List<string>();

		// Check top-level widget metadata (`supportedPlatforms` or `requiredPlatform`).
		CollectPlatformConstraints(widgetObj, families);

		// Also inspect widget `data` JSON (stringified or object) for OS-exclusive platform markers.
		if (widgetObj["data"] is JsonObject dataObj)
		{
			CollectPlatformConstraints(dataObj, families);
		}
		else if (widgetObj["data"] is JsonValue dataVal && dataVal.TryGetValue<string>(out var rawDataJson)
			&& rawDataJson.TrimStart().StartsWith('{'))
		{
			try
			{
				if (JsonNode.Parse(rawDataJson) is JsonObject parsedData)
				{
					CollectPlatformConstraints(parsedData, families);
				}
			}
			catch (JsonException)
			{
			}
		}

		return families.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
	}

	private static void CollectPlatformConstraints(JsonObject obj, List<string> target)
	{
		if (obj[SupportedPlatformsProperty] is JsonArray arr)
		{
			foreach (var node in arr)
			{
				if (node is JsonValue val && val.TryGetValue<string>(out var p) && !string.IsNullOrWhiteSpace(p))
				{
					target.Add(NormalizeOsFamily(p));
				}
			}
		}

		if (obj[RequiredPlatformProperty] is JsonValue reqVal
			&& reqVal.TryGetValue<string>(out var req)
			&& !string.IsNullOrWhiteSpace(req))
		{
			target.Add(NormalizeOsFamily(req));
		}
	}

	internal static string NormalizeOsFamily(string platformOrRid)
	{
		var lower = platformOrRid.Trim().ToLowerInvariant();
		if (lower.StartsWith("win", StringComparison.Ordinal))
		{
			return "windows";
		}

		if (lower.StartsWith("osx", StringComparison.Ordinal) || lower.StartsWith("mac", StringComparison.Ordinal))
		{
			return "macos";
		}

		if (lower.StartsWith("linux", StringComparison.Ordinal))
		{
			return "linux";
		}

		return lower;
	}
}
