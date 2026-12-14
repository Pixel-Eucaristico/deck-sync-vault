using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Integration;
using MacroDeck.Plugin.Testing;

namespace DeckSyncVault.Plugin.Tests;

/// <summary>
/// Full stateful in-memory implementation of Macro Deck 3's official <c>macrodeck-mcp/1</c>
/// loopback JSON-RPC endpoint (<c>initialize</c>, <c>list</c>, <c>get</c>, <c>apply_changes</c>, <c>undo</c>)
/// for deterministic tests with zero host disk or SQLite access.
/// </summary>
internal sealed class FakeMacroDeckMcpServer : HttpMessageHandler
{
	public const string DefaultEndpointUrl = "http://127.0.0.1:8193/mcp";
	public static readonly string DefaultToken = string.Concat("mdmcp_", new string('a', 64));

	private readonly Lock _lock = new();
	private readonly Dictionary<string, JsonObject> _profiles = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<string, JsonObject> _folders = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<string, JsonObject> _widgets = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<string, JsonObject> _scripts = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<string, JsonObject> _automations = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<string, JsonObject> _variables = new(StringComparer.OrdinalIgnoreCase);
	private readonly List<(string BatchId, StateSnapshot Before)> _undoStack = [];
	private int _idSeq;
	private int _batchSeq;

	public string ContractVersion { get; set; } = LiveMcpDeckApplier.SupportedContractVersion;

	public bool SimulateUnavailable { get; set; }

	public bool FailNextApplyChanges { get; set; }

	public List<JsonObject> AppliedBatchRequests { get; } = [];

	public List<string?> UndoCallBatchIds { get; } = [];

	public static LocalMcpConfigSnapshot CreateDefaultCredentials() => new(
		EntryId: Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
		EndpointUri: new Uri(DefaultEndpointUrl),
		AccessToken: DefaultToken);

	public static void SeedLocalApiConfig(PluginTestHarness harness, string? endpointUrl = null, string? token = null)
	{
		var entry = harness.Context.Config.AddEntry("Local Macro Deck API");
		harness.Context.Config.SeedString(entry, DeckSyncVaultConfigFlow.TargetTypeField, LocalMcpConfigFlow.TargetTypeValue);
		harness.Context.Config.SeedString(entry, LocalMcpConfigFlow.EndpointUrlField, endpointUrl ?? DefaultEndpointUrl);
		harness.Context.Config.SeedSecret(entry, LocalMcpConfigFlow.AccessTokenField, token ?? DefaultToken);
	}

	public FakeMacroDeckMcpServer WithStandardDeck()
	{
		lock (_lock)
		{
			_profiles.Clear();
			_folders.Clear();
			_widgets.Clear();
			_scripts.Clear();
			_automations.Clear();
			_variables.Clear();
			_undoStack.Clear();

			_profiles["78431ebb-0ebd-4767-86ca-3ba89997f6b0"] = new JsonObject
			{
				["id"] = "78431ebb-0ebd-4767-86ca-3ba89997f6b0",
				["name"] = "Default Profile",
				["defaultRows"] = 3,
				["defaultColumns"] = 5,
			};

			_folders["folder-root"] = new JsonObject
			{
				["id"] = "folder-root",
				["profileId"] = "78431ebb-0ebd-4767-86ca-3ba89997f6b0",
				["name"] = "Home",
				["parentId"] = null,
				["isDefault"] = true,
				["rows"] = 3,
				["columns"] = 5,
			};

			_widgets["widget-home-1"] = new JsonObject
			{
				["id"] = "widget-home-1",
				["folderId"] = "folder-root",
				["type"] = "ActionButton",
				["positionX"] = 0,
				["positionY"] = 0,
				["width"] = 1,
				["height"] = 1,
				["data"] = new JsonObject { ["label"] = "Home Button" },
			};

			_scripts["toggle-mic"] = new JsonObject
			{
				["id"] = "toggle-mic",
				["name"] = "Toggle Mic",
				["description"] = "Mutes or unmutes microphone",
				["flows"] = new JsonArray(),
				["inputs"] = new JsonArray(),
				["runsOnWidget"] = true,
			};

			_automations["morning-routine"] = new JsonObject
			{
				["id"] = "morning-routine",
				["name"] = "Morning Routine",
				["description"] = "Starts daily workspace",
				["enabled"] = true,
				["flows"] = new JsonArray(),
			};

			_variables["var-stream-mode"] = new JsonObject
			{
				["id"] = "var-stream-mode",
				["name"] = "stream_mode",
				["scope"] = "global",
				["type"] = "string",
				["value"] = "idle",
			};

			// Non-global variable that MUST NOT be captured in snapshots.
			_variables["var-script-local"] = new JsonObject
			{
				["id"] = "var-script-local",
				["name"] = "internal_counter",
				["scope"] = "script",
				["scopeRefId"] = "toggle-mic",
				["type"] = "number",
				["value"] = 42,
			};

			// Read-only integration/system variables that MUST NOT be captured or trigger sync loops.
			_variables["__integration_clock"] = new JsonObject
			{
				["id"] = "var-system-clock",
				["name"] = "system_clock_seconds",
				["scope"] = "global",
				["classification"] = "integration",
				["ownerIntegrationId"] = "app.macro-deck.system",
				["canWrite"] = false,
				["type"] = "numeric",
				["value"] = "42",
			};
		}

		return this;
	}

	public void UpsertProfile(string id, string name, int rows = 3, int cols = 5)
	{
		lock (_lock)
		{
			_profiles[id] = new JsonObject
			{
				["id"] = id,
				["name"] = name,
				["defaultRows"] = rows,
				["defaultColumns"] = cols,
			};
		}
	}

	public void UpsertFolder(string id, string profileId, string name, string? parentId = null, bool isDefault = false)
	{
		lock (_lock)
		{
			_folders[id] = new JsonObject
			{
				["id"] = id,
				["profileId"] = profileId,
				["name"] = name,
				["parentId"] = parentId,
				["isDefault"] = isDefault,
			};
		}
	}

	public void UpsertWidget(string id, string folderId, string type, int x, int y, JsonObject data, int width = 1, int height = 1)
	{
		lock (_lock)
		{
			_widgets[id] = new JsonObject
			{
				["id"] = id,
				["folderId"] = folderId,
				["type"] = type,
				["positionX"] = x,
				["positionY"] = y,
				["width"] = width,
				["height"] = height,
				["data"] = (JsonObject)data.DeepClone(),
			};
		}
	}

	public void UpsertScript(string id, string name, string? description = null, JsonArray? flows = null)
	{
		lock (_lock)
		{
			_scripts[id] = new JsonObject
			{
				["id"] = id,
				["name"] = name,
				["description"] = description ?? string.Empty,
				["flows"] = flows?.DeepClone() ?? new JsonArray(),
				["inputs"] = new JsonArray(),
				["runsOnWidget"] = false,
			};
		}
	}

	public void RemoveScript(string id)
	{
		lock (_lock)
		{
			_scripts.Remove(id);
		}
	}

	public void UpsertAutomation(string id, string name, bool enabled = true, string? description = null)
	{
		lock (_lock)
		{
			_automations[id] = new JsonObject
			{
				["id"] = id,
				["name"] = name,
				["description"] = description ?? string.Empty,
				["enabled"] = enabled,
				["flows"] = new JsonArray(),
			};
		}
	}

	public void UpsertVariable(string id, string name, JsonNode value, string type = "string", string scope = "global")
	{
		lock (_lock)
		{
			_variables[id] = new JsonObject
			{
				["id"] = id,
				["name"] = name,
				["scope"] = scope,
				["type"] = type,
				["value"] = value.DeepClone(),
			};
		}
	}

	public IReadOnlyList<JsonObject> GetProfiles() { lock (_lock) { return _profiles.Values.Select(Clone).ToList(); } }
	public IReadOnlyList<JsonObject> GetFolders() { lock (_lock) { return _folders.Values.Select(Clone).ToList(); } }
	public IReadOnlyList<JsonObject> GetWidgets() { lock (_lock) { return _widgets.Values.Select(Clone).ToList(); } }
	public IReadOnlyList<JsonObject> GetScripts() { lock (_lock) { return _scripts.Values.Select(Clone).ToList(); } }
	public IReadOnlyList<JsonObject> GetAutomations() { lock (_lock) { return _automations.Values.Select(Clone).ToList(); } }
	public IReadOnlyList<JsonObject> GetGlobalVariables()
	{
		lock (_lock)
		{
			return _variables.Values
				.Where(static v => string.Equals(v["scope"]?.GetValue<string>(), "global", StringComparison.OrdinalIgnoreCase))
				.Select(Clone)
				.ToList();
		}
	}

	protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
	{
		if (SimulateUnavailable)
		{
			return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
			{
				Content = new StringContent("""{"error":"unavailable"}""", Encoding.UTF8, "application/json"),
			};
		}

		var raw = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
		var rpc = JsonNode.Parse(raw)!.AsObject();
		var id = rpc["id"]!.DeepClone();
		var method = rpc["method"]!.GetValue<string>();

		JsonObject resultNode;
		if (method == "initialize")
		{
			resultNode = new JsonObject
			{
				["protocolVersion"] = "2025-11-25",
				["capabilities"] = new JsonObject(),
			};
		}
		else if (method == "tools/call")
		{
			var toolName = rpc["params"]!["name"]!.GetValue<string>();
			var args = rpc["params"]!["arguments"]!.AsObject();

			resultNode = toolName switch
			{
				"list" => HandleList(args),
				"get" => HandleGet(args),
				"apply_changes" => HandleApplyChanges(args),
				"undo" => HandleUndo(args),
				_ => WrapStructured(new JsonObject { ["error"] = $"Unknown tool {toolName}" }, isError: true),
			};
		}
		else
		{
			resultNode = WrapStructured(new JsonObject());
		}

		var responseObj = new JsonObject
		{
			["jsonrpc"] = "2.0",
			["id"] = id,
			["result"] = resultNode,
		};

		var resp = new HttpResponseMessage(HttpStatusCode.OK)
		{
			Content = new StringContent(responseObj.ToJsonString(), Encoding.UTF8, "application/json"),
		};
		resp.Headers.TryAddWithoutValidation("Mcp-Session-Id", "fake-mcp-session-1");
		return resp;
	}

	private JsonObject HandleList(JsonObject args)
	{
		var entity = args["entity"]!.GetValue<string>();
		var profileId = args["profileId"]?.GetValue<string>();
		var folderId = args["folderId"]?.GetValue<string>();

		var items = new JsonArray();
		lock (_lock)
		{
			switch (entity)
			{
				case "profiles":
					foreach (var p in _profiles.Values)
					{
						items.Add(Clone(p));
					}
					break;
				case "folders":
					foreach (var f in _folders.Values)
					{
						if (profileId is null || string.Equals(f["profileId"]?.GetValue<string>(), profileId, StringComparison.OrdinalIgnoreCase))
						{
							items.Add(Clone(f));
						}
					}
					break;
				case "widgets":
					foreach (var w in _widgets.Values)
					{
						var wfId = w["folderId"]?.GetValue<string>();
						if (folderId is not null)
						{
							if (string.Equals(wfId, folderId, StringComparison.OrdinalIgnoreCase))
							{
								items.Add(Clone(w));
							}
						}
						else if (profileId is not null)
						{
							if (wfId is not null && _folders.TryGetValue(wfId, out var f)
								&& string.Equals(f["profileId"]?.GetValue<string>(), profileId, StringComparison.OrdinalIgnoreCase))
							{
								items.Add(Clone(w));
							}
						}
						else
						{
							items.Add(Clone(w));
						}
					}
					break;
				case "scripts":
					foreach (var s in _scripts.Values)
					{
						items.Add(new JsonObject
						{
							["id"] = s["id"]?.DeepClone(),
							["name"] = s["name"]?.DeepClone(),
							["description"] = s["description"]?.DeepClone(),
						});
					}
					break;
				case "automations":
					foreach (var a in _automations.Values)
					{
						items.Add(new JsonObject
						{
							["id"] = a["id"]?.DeepClone(),
							["name"] = a["name"]?.DeepClone(),
							["enabled"] = a["enabled"]?.DeepClone(),
						});
					}
					break;
				case "variables":
					foreach (var v in _variables.Values)
					{
						items.Add(Clone(v));
					}
					break;
			}
		}

		return WrapStructured(new JsonObject { ["entity"] = entity, ["items"] = items });
	}

	private JsonObject HandleGet(JsonObject args)
	{
		var entity = args["entity"]!.GetValue<string>();
		var id = args["id"]!.GetValue<string>();
		JsonObject? found = null;

		lock (_lock)
		{
			found = entity switch
			{
				"profiles" => _profiles.GetValueOrDefault(id),
				"folders" => _folders.GetValueOrDefault(id),
				"widgets" => _widgets.GetValueOrDefault(id),
				"scripts" => _scripts.GetValueOrDefault(id),
				"automations" => _automations.GetValueOrDefault(id),
				"variables" => _variables.GetValueOrDefault(id),
				_ => null,
			};
			if (found is not null)
			{
				found = Clone(found);
			}
		}

		if (found is null)
		{
			return WrapStructured(new JsonObject { ["error"] = $"NOT_FOUND: {entity}/{id}" }, isError: true);
		}

		return WrapStructured(new JsonObject
		{
			["entity"] = entity,
			["item"] = found,
			["secretBlocks"] = new JsonArray(),
		});
	}

	private JsonObject HandleApplyChanges(JsonObject args)
	{
		lock (_lock)
		{
			AppliedBatchRequests.Add(Clone(args));

			if (FailNextApplyChanges)
			{
				FailNextApplyChanges = false;
				return WrapStructured(new JsonObject
				{
					["valid"] = false,
					["applied"] = false,
					["problems"] = new JsonArray { new JsonObject { ["code"] = "APPLY_FAILED", ["message"] = "Simulated apply failure" } },
					["confirmations"] = new JsonArray(),
					["createdIds"] = new JsonObject(),
				});
			}

			var before = CaptureSnapshot();
			var createdIds = new JsonObject();
			var refMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

			string ResolveRef(string? raw)
			{
				if (string.IsNullOrWhiteSpace(raw))
				{
					return string.Empty;
				}

				if (raw.StartsWith('@') && refMap.TryGetValue(raw[1..], out var real))
				{
					return real;
				}

				return raw;
			}

			var changes = args["changes"] as JsonArray ?? [];
			foreach (var node in changes.OfType<JsonObject>())
			{
				var op = node["op"]!.GetValue<string>();
				var entity = node["entity"]!.GetValue<string>();
				var id = ResolveRef(node["id"]?.GetValue<string>());
				var refName = node["ref"]?.GetValue<string>();
				var data = node["data"] as JsonObject;

				if (op == "create" && data is not null)
				{
					var newId = $"{entity}-{++_idSeq}";
					if (!string.IsNullOrWhiteSpace(refName))
					{
						refMap[refName] = newId;
						createdIds[refName] = newId;
					}

					var stored = Clone(data);
					stored["id"] = newId;
					if (stored["profileId"] is JsonValue pv && pv.TryGetValue<string>(out var pStr))
					{
						stored["profileId"] = ResolveRef(pStr);
					}

					if (stored["parentId"] is JsonValue parV && parV.TryGetValue<string>(out var parStr))
					{
						stored["parentId"] = ResolveRef(parStr);
					}

					if (stored["folderId"] is JsonValue fv && fv.TryGetValue<string>(out var fStr))
					{
						stored["folderId"] = ResolveRef(fStr);
					}

					switch (entity)
					{
						case "profile": _profiles[newId] = stored; break;
						case "folder": _folders[newId] = stored; break;
						case "widget": _widgets[newId] = stored; break;
						case "script": _scripts[newId] = stored; break;
						case "automation": _automations[newId] = stored; break;
						case "variable": _variables[newId] = stored; break;
					}
				}
				else if (op == "update" && data is not null && !string.IsNullOrWhiteSpace(id))
				{
					var dict = GetDictionary(entity);
					if (dict is not null && dict.TryGetValue(id, out var existing))
					{
						foreach (var kv in data)
						{
							existing[kv.Key] = kv.Value?.DeepClone();
						}
					}
				}
				else if (op == "delete" && !string.IsNullOrWhiteSpace(id))
				{
					if (entity == "folder")
					{
						_folders.Remove(id);
						foreach (var wId in _widgets.Where(kv => string.Equals(kv.Value["folderId"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList())
						{
							_widgets.Remove(wId);
						}
					}
					else
					{
						GetDictionary(entity)?.Remove(id);
					}
				}
			}

			var batchId = $"mcp-batch-{++_batchSeq}";
			_undoStack.Add((batchId, before));

			return WrapStructured(new JsonObject
			{
				["valid"] = true,
				["applied"] = true,
				["batchId"] = batchId,
				["problems"] = new JsonArray(),
				["confirmations"] = new JsonArray(),
				["createdIds"] = createdIds,
			});
		}
	}

	private JsonObject HandleUndo(JsonObject args)
	{
		lock (_lock)
		{
			var requestedBatchId = args["batchId"]?.GetValue<string>();
			UndoCallBatchIds.Add(requestedBatchId);

			if (_undoStack.Count == 0)
			{
				return WrapStructured(new JsonObject
				{
					["undone"] = false,
					["batchId"] = requestedBatchId,
					["problems"] = new JsonArray { "NO_BATCH_TO_UNDO" },
				});
			}

			var idx = string.IsNullOrWhiteSpace(requestedBatchId)
				? _undoStack.Count - 1
				: _undoStack.FindLastIndex(x => string.Equals(x.BatchId, requestedBatchId, StringComparison.OrdinalIgnoreCase));

			if (idx < 0)
			{
				return WrapStructured(new JsonObject
				{
					["undone"] = false,
					["batchId"] = requestedBatchId,
					["problems"] = new JsonArray { "NOT_FOUND" },
				});
			}

			var (batchId, before) = _undoStack[idx];
			_undoStack.RemoveAt(idx);
			RestoreSnapshot(before);

			return WrapStructured(new JsonObject
			{
				["undone"] = true,
				["batchId"] = batchId,
				["problems"] = new JsonArray(),
			});
		}
	}

	private Dictionary<string, JsonObject>? GetDictionary(string singularEntity) => singularEntity switch
	{
		"profile" => _profiles,
		"folder" => _folders,
		"widget" => _widgets,
		"script" => _scripts,
		"automation" => _automations,
		"variable" => _variables,
		_ => null,
	};

	private StateSnapshot CaptureSnapshot() => new(
		_profiles.ToDictionary(kv => kv.Key, kv => Clone(kv.Value), StringComparer.OrdinalIgnoreCase),
		_folders.ToDictionary(kv => kv.Key, kv => Clone(kv.Value), StringComparer.OrdinalIgnoreCase),
		_widgets.ToDictionary(kv => kv.Key, kv => Clone(kv.Value), StringComparer.OrdinalIgnoreCase),
		_scripts.ToDictionary(kv => kv.Key, kv => Clone(kv.Value), StringComparer.OrdinalIgnoreCase),
		_automations.ToDictionary(kv => kv.Key, kv => Clone(kv.Value), StringComparer.OrdinalIgnoreCase),
		_variables.ToDictionary(kv => kv.Key, kv => Clone(kv.Value), StringComparer.OrdinalIgnoreCase));

	private void RestoreSnapshot(StateSnapshot snap)
	{
		_profiles.Clear();
		foreach (var kv in snap.Profiles) { _profiles[kv.Key] = Clone(kv.Value); }
		_folders.Clear();
		foreach (var kv in snap.Folders) { _folders[kv.Key] = Clone(kv.Value); }
		_widgets.Clear();
		foreach (var kv in snap.Widgets) { _widgets[kv.Key] = Clone(kv.Value); }
		_scripts.Clear();
		foreach (var kv in snap.Scripts) { _scripts[kv.Key] = Clone(kv.Value); }
		_automations.Clear();
		foreach (var kv in snap.Automations) { _automations[kv.Key] = Clone(kv.Value); }
		_variables.Clear();
		foreach (var kv in snap.Variables) { _variables[kv.Key] = Clone(kv.Value); }
	}

	private JsonObject WrapStructured(JsonObject structured, bool isError = false)
	{
		var res = new JsonObject
		{
			["_meta"] = new JsonObject { ["contractVersion"] = ContractVersion },
			["structuredContent"] = structured,
			["content"] = new JsonArray
			{
				new JsonObject { ["type"] = "text", ["text"] = structured.ToJsonString() },
			},
		};
		if (isError)
		{
			res["isError"] = true;
		}

		return res;
	}

	private static JsonObject Clone(JsonObject obj) => (JsonObject)obj.DeepClone();

	private sealed record StateSnapshot(
		Dictionary<string, JsonObject> Profiles,
		Dictionary<string, JsonObject> Folders,
		Dictionary<string, JsonObject> Widgets,
		Dictionary<string, JsonObject> Scripts,
		Dictionary<string, JsonObject> Automations,
		Dictionary<string, JsonObject> Variables);
}

internal sealed class RoutingHttpClientFactory : IHttpClientFactory
{
	private readonly Dictionary<string, HttpMessageHandler> _handlers = new(StringComparer.OrdinalIgnoreCase);
	private readonly HttpMessageHandler? _fallback;

	public RoutingHttpClientFactory(HttpMessageHandler mcpHandler, HttpMessageHandler? fallbackHandler = null)
	{
		_handlers[LocalMcpCredentials.HttpClientName] = mcpHandler;
		_fallback = fallbackHandler;
	}

	public HttpClient CreateClient(string name)
	{
		if (_handlers.TryGetValue(name, out var handler))
		{
			return new HttpClient(handler, disposeHandler: false);
		}

		return _fallback is not null
			? new HttpClient(_fallback, disposeHandler: false)
			: new HttpClient();
	}
}
