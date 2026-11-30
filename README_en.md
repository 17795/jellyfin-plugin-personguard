English | [简体中文](README.md)

# Jellyfin.Plugin.PersonGuard

PersonGuard is a Jellyfin plugin that prevents metadata providers from overwriting each other's names for `Person` entries (cast and crew) and restores names that have already been overwritten. It also supports merging and remapping cast credits across multiple media items.

The plugin currently supports only Jellyfin `10.11.x` and `12.0.x`. For other versions, you will need to build it yourself. I update the plugin as I update my own Jellyfin server, so support for new releases may lag behind.

## What problems does it solve?

Jellyfin shares `Person` entries across all libraries and does not let you choose a separate person metadata provider for each library. When libraries use different metadata providers, two problems can arise:

1. **A person's display name no longer matches their metadata folder.** A provider may replace an alias, a localized name, or a stage name, while the metadata folder (`People/<initial>/<original name>`) still uses the original name.
2. **A cast member is missing from the details page for newly imported media.** The credits or `.nfo` file still use the original name, but the corresponding `Person` entry has been renamed. Jellyfin cannot find a matching entry, so the cast member does not appear on the media details page.

## Key features

1. **Real-time protection and scheduled checks**
   - Listens for additions and updates to metadata in Jellyfin.
   - Choose which people to protect by **metadata provider** or **library path prefix**. Prefixes match on directory boundaries, and both lists are empty by default.
   - If a protected person's name is overwritten, PersonGuard restores it using the original folder name or a configured name restoration rule. It can also lock the `Name` field to prevent further changes.
2. **Find and repair existing name mismatches**
   - Uses Jellyfin's `IFileSystem.GetValidFilename` to distinguish actual mismatches from expected filename changes, such as removing trailing periods or replacing quotation marks.
   - By default, bulk repair applies only to protected people. Before renaming a person, the plugin checks whether the target name is already in use and reports a conflict if it is.
3. **Merge or replace cast credits**
   - Reassigns credits from the source name to the target name across affected media items, removes duplicate credits, and writes the changes back to local `.nfo` files. You can also configure name mappings to update credits automatically when a movie is imported.
4. **Chinese and English settings page**
   - The page uses your browser language by default. Use the button in the upper-right corner to switch languages. The English translations, including this README, were generated with a language model and received only a brief human review. If the versions differ, refer to the Chinese original.
5. **Cleanup of people with no linked media**
   - Jellyfin's built-in scheduled task handles this cleanup. PersonGuard no longer performs it: the cleanup switches are hidden, and settings enabled before upgrading no longer take effect. The settings page also no longer shows the **Scan Unlinked Cast** action.

## Build and test

The plugin targets the Jellyfin `12.0.0` ABI. Building it requires the .NET 10 SDK:

```bash
dotnet restore Jellyfin.Plugin.PersonGuard.sln
dotnet build Jellyfin.Plugin.PersonGuard.sln -c Release --no-restore
dotnet test Jellyfin.Plugin.PersonGuard.sln -c Release --no-build
```

## Installation

1. Back up your Jellyfin database (`jellyfin.db`) before installing or using the plugin. The project accepts no responsibility for data corruption or loss.
2. Sign in to Jellyfin as an administrator and go to **Dashboard → Plugins → Repositories**. Add the following **Repository URL** and save:

   ```text
   https://raw.githubusercontent.com/17795/jellyfin-plugin-personguard/main/manifest.json
   ```

3. Open the plugin **Catalog**, select **PersonGuard**, and click **Install** on its details page.
4. Restart the **Jellyfin server**. Go to **Dashboard → Plugins → My Plugins**, open the **PersonGuard** settings, enter the metadata providers or library path prefixes you want to protect, and save.

## License

This project is licensed under the [GNU General Public License v3.0 (GPL-3.0)](LICENSE).
