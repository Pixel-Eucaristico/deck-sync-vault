# Deck Sync Vault

<a href="https://macro-deck.app/store/com.willianquintino.deck-sync-vault"><img alt="Open in the Macro Deck Store" src="https://assets.macro-deck.app/branding/Open%20in%20the%20Macro%20Deck%20Store%20Badge%20Dark.png" height="56"></a>

Safely snapshot, encrypt, back up (GitHub / Google Drive), and synchronize Macro Deck 3 deck state across Windows, macOS, and Linux machines while keeping machine-local pairing keys, credentials, and tokens private.

## Features

- **Cross-platform host path resolution & schema guard:** Locates Macro Deck 3 data directories on Windows (`%APPDATA%\MacroDeck`), macOS (`~/Library/Application Support/MacroDeck`), and Linux (`$XDG_DATA_HOME/MacroDeck` or `~/.local/share/MacroDeck`), verifies `database.db` read-only against tested EF Core migrations (`INV-5`), and aborts cleanly on unrecognized schemas.
- **Strict local secret isolation (`INV-4`):** Syncable state includes only `data/profiles/`, `data/automations/`, `data/fonts/`, `data/icons/packs/`, `data/integration-data/`, and `data/scripts/`. Excluded directories and files (`keys/`, `companion-app/`, `config/`, `logs/`, `backups/`, `secret-approvals/`, `icons/staging/`, `database.db`, `restore.lock`, and private key files) are never snapshotted, synced, or logged.
- **Dated pre-change snapshots, atomic apply & 1-click rollback (`INV-1`, `INV-3`):** Captures SHA-256-verified `.zip` snapshots before every write, uses staged transactional swap with automatic crash recovery and rollback, and provides a zero-parameter one-click rollback action (`rollback-latest-snapshot`).
- **Encrypted GitHub private-repo backup (AES-256-GCM + PBKDF2-SHA256):** Packages deterministic canonical snapshots encrypted client-side with your own recovery key (600,000 PBKDF2 iterations + length-prefixed AAD), pushes to a private GitHub repository using a fine-grained PAT stored in Macro Deck's encrypted config store, and restores with full authentication and pre-change safety snapshot.
- **Encrypted Google Drive backup (OAuth 2.0 + S256 PKCE):** Authenticates with `drive.file` scope using your own Desktop OAuth client (zero shipped OAuth client secrets), rotates refreshed tokens securely in host secret storage, and stores/restores the same AES-256-GCM encrypted snapshot envelopes.
- **Direct LAN multi-peer sync (mTLS ECDSA P-256 + SHA-256 pinning + DHCP auto-discovery):** Pair 2, 3, or more Windows, macOS, and Linux machines over mutual TLS with constant-time SHA-256 certificate pinning, automatic UDP LAN peer discovery (`47832`) for DHCP networks (no static IP required), 3-way diffing, loop suppression, cross-OS widget preservation, and two-sided conflict quarantine (`resolve-sync-conflict`).
- **Unified status variables (`IVariableProvider`):** Exposes 10 secret-free live status variables (`dsv_host_ready`, `dsv_github_configured`, `dsv_drive_configured`, `dsv_lan_peer_paired`, `dsv_open_conflicts`, `dsv_local_snapshots`, `dsv_suppressed_loops`, `dsv_last_sync_latency_ms`, `dsv_last_backup_utc`, `dsv_last_operation`).
- **Secret-scanned audit telemetry:** Writes structured UTC latency and snapshot/rollback/backup/sync audit records to Serilog and `MACRO_DECK_PLUGIN_DATA_DIRECTORY/audit/sync-audit.jsonl` with zero secret leaks.

## Actions

| Action ID | Purpose |
| --- | --- |
| `create-pre-change-snapshot` | Capture a dated, secret-free local backup of syncable deck state |
| `apply-test-button` | Atomically apply a test `ActionButton` widget and verify reload/restart behavior |
| `push-github-backup` | Encrypt and push the current deck snapshot to your private GitHub repository |
| `restore-github-backup` | Download, decrypt, verify, and atomically restore a snapshot from GitHub |
| `push-google-drive-backup` | Encrypt and upload the current deck snapshot to Google Drive |
| `restore-google-drive-backup` | Download, decrypt, verify, and atomically restore a snapshot from Google Drive |
| `sync-with-lan-peer` | Run an encrypted mTLS 3-way sync with your paired LAN peer |
| `resolve-sync-conflict` | Resolve quarantined two-sided sync conflicts (keep local or accept remote) |
| `rollback-latest-snapshot` | One-click restore of the newest local pre-change snapshot |

## Status Variables

- `dsv_host_ready` (Boolean): Macro Deck host data directory verified and schema-compatible
- `dsv_github_configured` (Boolean): GitHub encrypted backup target configured
- `dsv_drive_configured` (Boolean): Google Drive encrypted backup target configured
- `dsv_lan_peer_paired` (Boolean): Direct LAN mTLS peer configured
- `dsv_open_conflicts` (Number): Count of unresolved two-sided sync conflicts
- `dsv_local_snapshots` (Number): Count of stored local pre-change snapshots
- `dsv_suppressed_loops` (Number): Count of redundant sync echoes suppressed
- `dsv_last_sync_latency_ms` (Number): Last LAN sync duration in milliseconds
- `dsv_last_backup_utc` (Text): UTC timestamp of the last completed cloud backup
- `dsv_last_operation` (Text): Latest recorded vault operation and outcome

## Usage in Macro Deck

1. Install **Deck Sync Vault** in Macro Deck 3 and open its integration configuration wizard.
2. Choose one or more targets: **GitHub encrypted backup**, **Google Drive encrypted backup**, or **Direct LAN peer sync (mTLS)**.
3. Add actions (`push-github-backup`, `push-google-drive-backup`, `sync-with-lan-peer`, `rollback-latest-snapshot`, etc.) and bind `dsv_*` variables to deck buttons for live status feedback.
4. When a disk commit modifies Macro Deck profile files, the plugin checks for live reload and surfaces an owner-confirmed restart dialog (`AD-3`) without silently terminating Macro Deck.

## Data handling and privacy

- **Local files:** Reads `database.db` read-only for schema verification, reads/writes syncable subdirectories under Macro Deck's `data/` folder, and stores snapshots, staging journals, conflict files, LAN peer certificates, and `audit/sync-audit.jsonl` inside `MACRO_DECK_PLUGIN_DATA_DIRECTORY`.
- **Excluded secrets:** Never reads, copies, syncs, or logs `keys/`, `companion-app/`, `config/`, `database.db` credential tables, `secret-approvals/`, or `icons/staging/`.
- **Network requests:** Only connects to endpoints you explicitly configure:
  - `https://api.github.com` (when GitHub backup is configured)
  - `https://accounts.google.com`, `https://oauth2.googleapis.com`, and `https://www.googleapis.com` (when Google Drive backup is configured)
  - Your paired LAN peer's IP/port over mTLS ECDSA P-256 with SHA-256 certificate pinning (when Direct LAN sync is configured)
- **Credentials:** User tokens, PATs, OAuth tokens, and encryption recovery keys are stored via Macro Deck's encrypted host secret storage (`SetSecretAsync`). No OAuth client secrets are shipped in the plugin.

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
macrodeck-plugin build --source src/DeckSyncVault.Plugin --output ./artifacts
macrodeck-plugin inspect --artifact ./artifacts/com.willianquintino.deck-sync-vault-1.0.0.macroDeckPlugin
macrodeck-plugin validate --level publication --artifact ./artifacts/com.willianquintino.deck-sync-vault-1.0.0.macroDeckPlugin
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
