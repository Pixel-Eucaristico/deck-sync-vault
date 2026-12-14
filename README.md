# Deck Sync Vault

<a href="https://macro-deck.app/store/com.willianquintino.deck-sync-vault">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://assets.macro-deck.app/branding/Open%20in%20the%20Macro%20Deck%20Store%20Badge%20Dark.png">
    <source media="(prefers-color-scheme: light)" srcset="https://assets.macro-deck.app/branding/Open%20in%20the%20Macro%20Deck%20Store%20Badge%20Light.png">
    <img alt="Open in the Macro Deck Store" src="https://assets.macro-deck.app/branding/Open%20in%20the%20Macro%20Deck%20Store%20Badge%20Dark.png" height="56">
  </picture>
</a>

Safely snapshot, encrypt, back up (GitHub / Google Drive), and live-synchronize Macro Deck 3 decks across Windows, macOS, and Linux machines exclusively through Macro Deck's official local loopback API (`macrodeck-mcp/1`) with zero direct disk access, zero restarts, and zero AI.

## Zero AI, Official Local API Only

**Deck Sync Vault does not use any AI models, LLMs, or external AI services.**

Macro Deck 3 exposes its official versioned deck read/write/undo API (`macrodeck-mcp/1` at `http://127.0.0.1:<port>/mcp`) under **Settings > AI clients**. Deck Sync Vault connects strictly to loopback (`127.0.0.1`, `localhost`, or `::1`) using that official API (`list`, `get`, `apply_changes`, `undo`) so that:

- It **never** reads, writes, deletes, or watches Macro Deck's internal `data/` directory.
- It **never** opens or touches `database.db`, `keys/`, `companion-app/`, `config/`, `secret-approvals/`, or other plugins' `integration-data/`.
- Every sync, backup restore, and rollback applies **live immediately with zero restart**.

## Security Model: Non-Destructive Auto-Sync vs. Destructive Confirmation

Incoming LAN sync batches are split into two strict safety buckets before anything is applied:

1. **Additive changes (applied automatically in real time, no prompt):**
   - Creating a new profile, new folder, new widget placed into a free grid cell (never overwriting or moving existing local buttons), or new global variable.
2. **Destructive or sensitive changes (always requires explicit confirmation):**
   - Updating any existing local profile, folder, widget, or global variable.
   - Deleting any entity.
   - Creating, updating, or deleting any **script** or **automation**.

When an incoming LAN sync contains destructive or sensitive changes, Deck Sync Vault displays a native Macro Deck warning dialog (**Apply changes** vs. **Keep local**, 45-second timeout):

- Clicking **Apply changes** applies the confirmed changes live after capturing a pre-change rollback snapshot.
- Clicking **Keep local**, dismissing, or letting the dialog time out keeps your local state untouched and **quarantines** those incoming items in plugin-private storage so you can explicitly apply (`take-remote`) or discard (`keep-local`) them later with `resolve-sync-conflict`.
- Additive changes in the same batch still apply cleanly without interrupting your workflow.

## Features

- **100% official `macrodeck-mcp/1` loopback gateway:** Captures and applies `profiles` (with `folders` and `widgets`), `scripts`, `automations`, and global `variables` live with zero restart and strict secret scanning (`INV-4`).
- **Real-time change detection without filesystem watchers:** Subscribes to Macro Deck's `IWidgetApi.WidgetsChanged` host event and runs a lightweight `macrodeck-mcp/1` fingerprint poll to trigger debounced, loop-suppressed bidirectional LAN sync automatically.
- **Dated pre-change snapshots & 1-click live rollback/undo (`INV-1`, `INV-3`):** Stores SHA-256-verified snapshots strictly inside `MACRO_DECK_PLUGIN_DATA_DIRECTORY/snapshots/`. One-click rollback (`rollback-latest-snapshot`) tries Macro Deck's official `macrodeck-mcp/1` `undo` tool first or restores a pre-change snapshot live with zero restart.
- **Encrypted GitHub private-repo backup (AES-256-GCM + PBKDF2-SHA256):** Client-side authenticated encryption with your own recovery key (600,000 PBKDF2 iterations + length-prefixed AAD), private-repository enforcement, and live zero-restart restore.
- **Encrypted Google Drive backup (OAuth 2.0 + S256 PKCE):** Least-privilege `drive.file` scope using your own OAuth client (zero shipped OAuth client secrets), automatic token rotation stored encrypted in Macro Deck host config, and live zero-restart restore.
- **Direct LAN multi-peer sync (mTLS ECDSA P-256 + SHA-256 pinning + DHCP auto-discovery):** Pair multiple Windows, macOS, and Linux machines over mutual TLS with constant-time SHA-256 certificate pinning, optional UDP `47832` DHCP auto-discovery, explicit peer blocking, 3-way diffing, loop suppression, cross-OS widget preservation, and conflict quarantine.
- **Unified status variables (`IVariableProvider`):** Exposes 10 secret-free live status variables (`dsv_host_ready`, `dsv_github_configured`, `dsv_drive_configured`, `dsv_lan_peer_paired`, `dsv_open_conflicts`, `dsv_local_snapshots`, `dsv_suppressed_loops`, `dsv_last_sync_latency_ms`, `dsv_last_backup_utc`, `dsv_last_operation`).
- **Secret-scanned audit telemetry:** Writes structured UTC latency and snapshot/rollback/backup/sync audit records to Serilog and `MACRO_DECK_PLUGIN_DATA_DIRECTORY/audit/sync-audit.jsonl` with zero secret leaks.

## Setup in Macro Deck

### 1. Connect the Local Macro Deck API (Required, 127.0.0.1 only)

1. In Macro Deck 3, open **Settings > AI clients**.
2. Keep **Allow AI clients on other devices** turned **OFF**.
3. Click **Create token**, name it `Deck Sync Vault`, and copy the `mdmcp_...` token.
4. Open **Deck Sync Vault** configuration in Macro Deck, select **Live screen updates without restart (Local Macro Deck API)**, verify the loopback URL (`http://127.0.0.1:8193/mcp`), and paste your token.

Your token is stored encrypted by Macro Deck's host config store, never logged, never backed up, and only ever sent to `127.0.0.1` / `localhost` / `::1`.

### 2. Add Backup or LAN Sync Targets

Open **Deck Sync Vault > Add configuration** to configure any combination of:

- **Direct LAN Peer (Windows / Mac / Linux mTLS)** for real-time bidirectional local network sync.
- **Private GitHub repository** for encrypted off-machine backups.
- **Google Drive (OAuth PKCE)** for encrypted off-machine backups.

## Actions

| Action ID | Purpose |
| --- | --- |
| `create-pre-change-snapshot` | Capture a dated, secret-free snapshot of live deck entities in plugin-private storage |
| `push-github-backup` | Encrypt and push the live deck snapshot to your private GitHub repository |
| `restore-github-backup` | Download, decrypt, verify, and restore a GitHub snapshot live without restarting |
| `push-google-drive-backup` | Encrypt and upload the live deck snapshot to Google Drive |
| `restore-google-drive-backup` | Download, decrypt, verify, and restore a Google Drive snapshot live without restarting |
| `sync-lan-peer` | Run an encrypted mTLS 3-way bidirectional sync with paired LAN peers |
| `resolve-sync-conflict` | Resolve quarantined two-sided or declined destructive sync items (`keep-local` or `take-remote`) |
| `rollback-latest-snapshot` | One-click official `undo` or live restore from the newest local pre-change snapshot |
| `rename-local-machine` | Rename this computer's friendly LAN Peer ID without changing its mTLS certificate fingerprint |
| `manage-lan-network-access` | Block/unblock discovered LAN computers and toggle UDP discovery or real-time auto-sync |

## Status Variables

- `dsv_host_ready` (Boolean): Official local Macro Deck API (`127.0.0.1`) is configured and reachable
- `dsv_github_configured` (Boolean): GitHub encrypted backup target configured
- `dsv_drive_configured` (Boolean): Google Drive encrypted backup target configured
- `dsv_lan_peer_paired` (Boolean): Direct LAN mTLS peer configured
- `dsv_open_conflicts` (Number): Count of quarantined conflicts or pending destructive changes awaiting decision
- `dsv_local_snapshots` (Number): Count of stored local pre-change snapshots in plugin-private storage
- `dsv_suppressed_loops` (Number): Count of redundant sync echoes suppressed
- `dsv_last_sync_latency_ms` (Number): Last LAN sync duration in milliseconds
- `dsv_last_backup_utc` (Text): UTC timestamp of the last completed cloud backup
- `dsv_last_operation` (Text): Latest recorded vault operation and outcome

## Data Handling, Storage, and Network Endpoints

- **Plugin-private storage only:** Stores dated snapshots (`snapshots/`), audit telemetry (`audit/sync-audit.jsonl`), LAN baselines/conflicts/policy (`lan-sync/`), and local mTLS peer certificates (`lan-identity/`) strictly inside `MACRO_DECK_PLUGIN_DATA_DIRECTORY`. Never accesses Macro Deck's `data/` folder, `database.db`, `integration-data/`, `keys/`, `companion-app/`, or `secret-approvals/`.
- **Network endpoints:** Only connects to endpoints you explicitly configure:
  - `http://127.0.0.1:<port>/mcp` (loopback-only official `macrodeck-mcp/1` local API)
  - `https://api.github.com` (when private GitHub backup is configured)
  - `https://accounts.google.com`, `https://oauth2.googleapis.com`, and `https://www.googleapis.com` (when Google Drive backup is configured)
  - Paired LAN peers over mTLS ECDSA P-256 on TCP `47831` (configurable) with SHA-256 certificate pinning, plus optional non-secret UDP `47832` local network discovery (can be disabled anytime)
- **Credentials:** User tokens, GitHub PATs, Google OAuth tokens, local API tokens, and recovery keys are stored via Macro Deck's encrypted host secret storage (`SetSecretAsync`). Zero OAuth client secrets are shipped in the plugin.

## Development

### Requirements

- .NET 10 SDK (`net10.0`)
- `MacroDeck.Plugin.Cli` (`3.1.2`)

### Build, test, and conformance

```bash
dotnet build DeckSyncVault.Plugin.slnx -c Release -warnaserror
dotnet test DeckSyncVault.Plugin.slnx -c Release --no-build
macrodeck-plugin test --project src/DeckSyncVault.Plugin
```

### Packaging

```bash
macrodeck-plugin build --source src/DeckSyncVault.Plugin --output ./dist --force
macrodeck-plugin inspect --artifact ./dist/com.willianquintino.deck-sync-vault-1.0.1.macroDeckPlugin
macrodeck-plugin validate --level publication --artifact ./dist/com.willianquintino.deck-sync-vault-1.0.1.macroDeckPlugin
```

### Regenerating third-party notices

Whenever dependencies change, re-run the dependency inventory against a published target:

```bash
python3 ../../.agents/skills/macro-deck-plugin-creator/scripts/inventory-dependencies.py src/DeckSyncVault.Plugin/bin/publish/win-x64 --notices THIRD-PARTY-NOTICES --header-name "Deck Sync Vault"
```

## Support

If this plugin helps your workflow, you can support ongoing development:

- [Sponsor on GitHub](https://github.com/sponsors/WillianQuintino)
- [Support on Ko-fi](https://ko-fi.com/willianquintino33618)

## License

MIT. See [LICENSE](LICENSE) and [THIRD-PARTY-NOTICES](THIRD-PARTY-NOTICES).
