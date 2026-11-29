English | [简体中文](README_zh.md)

# Jellyfin.Plugin.PersonGuard

A Jellyfin `10.11.x` plugin that protects `Person` metadata from cross-scraper overwrites, diagnoses and repairs existing name mismatches, and supports merging or remapping cast credits.

## Why PersonGuard?

In Jellyfin, `Person` entities are shared globally across all libraries, and person metadata scrapers cannot be configured per library. When different libraries rely on different metadata sources, two issues commonly occur:

1. **Name / folder drift**: One metadata scraper can overwrite a person's display `Name` (for example, replacing an alias, localized name, or stage name with another name), while the metadata folder (`People/<Letter>/<OriginalName>`) still retains the original name.
2. **Cast members disappearing from the UI**: Newly imported media items still reference the original name in their cast credits, but because the existing `Person` entity has been renamed, Jellyfin can no longer link those credits to a matching `Person` entity — causing the person to vanish from media detail pages even though their name is present in the metadata or `.nfo` file.

PersonGuard solves both **prevention** (real-time guard + scheduled lock checks) and **recovery** (mismatch diagnostics, safe repair, and alias merging/remapping) purely through Jellyfin's official `ILibraryManager` API without directly modifying `jellyfin.db`.

## Key Features

1. **Real-Time Guard & Scheduled Audit**
   - Subscribes to library add/update events through a bounded queue with striped per-item locks and pre-write reload.
   - Protects people matching configured **Metadata Providers** or **Library Path Prefixes** (matched cleanly on folder boundaries; both lists are empty by default).
   - Automatically restores overwritten display names to the original metadata folder name (or a custom restoration rule) and locks the `Name` field.
2. **Mismatch Diagnostics & Safe Repair**
   - Uses Jellyfin's `IFileSystem.GetValidFilename` to ignore harmless filesystem sanitization differences (e.g., trailing dots, quotes, trailing spaces).
   - Batch repair only targets protected people by default, checks for duplicate name conflicts (`409 Conflict`), and also scans for unlinked cast names missing a `Person` entry.
3. **Merge / Replace Person Credits**
   - Reassigns media items from a source name to a target name, deduplicates existing entries, syncs local `.nfo` files, optionally deletes empty source entries, and saves persistent cast remap rules separately from entity restoration rules.
4. **Bilingual Web UI**
   - Auto-detects Chinese / English from browser settings with a manual toggle button in the plugin configuration page.

## Build & Test

Built against the `10.11.0` ABI for compatibility across Jellyfin `10.11.x`:

```bash
dotnet restore Jellyfin.Plugin.PersonGuard.sln
dotnet build Jellyfin.Plugin.PersonGuard.sln -c Release --no-restore
dotnet test Jellyfin.Plugin.PersonGuard.sln -c Release --no-build
```

## Installation

1. Back up your Jellyfin database (`jellyfin.db`) before running bulk repairs.
2. Copy the Release build artifacts into your Jellyfin plugins directory:
   - `Jellyfin.Plugin.PersonGuard/bin/Release/net9.0/Jellyfin.Plugin.PersonGuard.dll`
   - `Jellyfin.Plugin.PersonGuard/bin/Release/net9.0/meta.json`

   Target path examples:
   - **Docker / Linux**: `<jellyfin-config>/data/plugins/Jellyfin.Plugin.PersonGuard/`
   - **Unraid**: `/mnt/user/appdata/jellyfin/data/plugins/Jellyfin.Plugin.PersonGuard/`
   - **Windows**: `%LOCALAPPDATA%\jellyfin\plugins\Jellyfin.Plugin.PersonGuard\`
3. Restart Jellyfin, then open **Dashboard → Plugins → PersonGuard** (`⋮ → Settings`).
   - **Path prefixes**: Enter paths as seen **inside Jellyfin** (e.g., container paths like `/media/library-a/` rather than host paths).
   - **Repository banner**: Manually installed plugins may show *"Error retrieving plugin details from repository"* on the plugin info card; this is expected because no remote plugin repository is configured and does not affect settings or functionality.

## REST API (Requires Admin `X-Emby-Token`)

- `GET /PersonGuard/Scan`: Scan for mismatched `Person` entries
- `GET /PersonGuard/ScanUnlinked`: Scan media items for unlinked cast names
- `POST /PersonGuard/Repair`: Repair a single `Person` (`200` repaired/no-change, `404` not found, `409` name conflict)
- `POST /PersonGuard/RepairAll`: Batch repair (`includeUnprotected = false` by default, or pass `items` / `personIds`)
- `GET /PersonGuard/MergePreview?sourceName=...&targetName=...`: Preview affected media items
- `POST /PersonGuard/Merge`: Execute cast merge/replace and sync `.nfo`

## License

Licensed under the [GNU General Public License v3.0](LICENSE).
