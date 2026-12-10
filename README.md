# Theme Songs DL for Jellyfin

A Jellyfin 12.4 plugin that downloads theme songs for your TV shows and movies. You don't need to enter a URL template.

For each show or movie that doesn't already have a theme song, the plugin:

1. looks up its TMDb id (or IMDb id for movies) in [ThemerrDB](https://github.com/Themerr/ThemerrDB), a community database of theme songs;
2. downloads the audio of the YouTube video ThemerrDB lists, using the built-in [YoutubeExplode](https://github.com/Tyrrrz/YoutubeExplode) library, or [yt-dlp](https://github.com/yt-dlp/yt-dlp) if that fails;
3. saves the audio as `theme.m4a` in the show's or movie's folder and refreshes the item so Jellyfin picks it up.

It runs every night at 03:00. You can also start it from the plugin's settings page or from **Dashboard → Scheduled Tasks → Theme Songs DL**.

Based on [jellyfin-plugin-themesongs](https://github.com/danieladov/jellyfin-plugin-themesongs) (MIT).

## Requirements

- **Jellyfin version:** 12.4. The plugin is built against `Jellyfin.Controller` 12.4.0 / .NET 10.
- **TMDb metadata:** the **TMDb** metadata provider should be enabled for your libraries, because ThemerrDB only knows TV shows by their TMDb id. Titles without one are skipped and counted on the settings page.
- **Write access:** Jellyfin must be able to write to your media folders. In Docker, the media volumes must not be mounted read-only (`:ro`).
- **Movie folders:** each movie needs a folder of its own. Movies that share a folder are skipped, because a theme file applies to the whole folder.

## Install from Jellyfin (plugin repository)

This repository is also a Jellyfin plugin repository. Its [`manifest.json`](manifest.json) lists every release, and Jellyfin installs and updates the plugin from it.

1. **Add the repository.** In Jellyfin, open **Dashboard → Plugins → Repositories**, click **+** and add:
   - **Name:** `Theme Songs DL`
   - **URL:** `https://raw.githubusercontent.com/<github-user>/theme-songs-dl/main/manifest.json`
2. **Install the plugin.** Open **Catalog**, find **Theme Songs DL** (under *General*) and click **Install**.
3. **Restart Jellyfin:** `docker restart jellyfin`.
4. **Check the plugin loaded.** In **Dashboard → Plugins**, "Theme Songs DL" should show as *Active*. Open it to change settings or click **Download theme songs now**.
5. **Turn on playback.** In each Jellyfin client, go to **Settings → Display → Library** and enable **Theme songs**.

New versions show up in Jellyfin as updates. They install automatically if automatic plugin updates are on, which is the default.

The GitHub repository must be **public**, so that Jellyfin can download the manifest and the release zips without signing in.

## Release a new version

Releases are made by the **Release** GitHub Actions workflow ([`.github/workflows/release.yml`](.github/workflows/release.yml)):

1. On GitHub, open **Actions → Release → Run workflow**.
2. Enter a version (four numbers, higher than the last one, e.g. `1.0.1.0`) and, optionally, a changelog.
3. The workflow then:
   - builds the plugin;
   - publishes `theme-songs-dl_<version>.zip` as a GitHub release `v<version>`;
   - adds the version with its MD5 checksum to `manifest.json`;
   - commits `manifest.json` to `main`.

The workflow needs permission to push to `main`. That works unless you add branch protection.

## Build locally

You need the .NET 10 SDK. In PowerShell:

```powershell
.\build.ps1 -Version 1.0.0.0
```

This creates `dist\theme-songs-dl_1.0.0.0.zip` and prints its MD5 checksum. To add a build to `manifest.json` by hand (for example if you host the zip somewhere else), run:

```powershell
.\update-manifest.ps1 -Version 1.0.0.0 -ZipPath dist\theme-songs-dl_1.0.0.0.zip -SourceUrl https://<where-the-zip-is>/theme-songs-dl_1.0.0.0.zip
```

## Manual install (without the repository)

1. **Find your plugins folder.** It is inside the volume you mounted as `/config`:
   - official `jellyfin/jellyfin` image: `<config volume>/plugins`
   - `linuxserver/jellyfin` image: `<config volume>/data/plugins`
2. **Unpack the zip into a new `ThemeSongsDl_<version>` folder there.** For example, with the official image and `/srv/jellyfin/config` as the config volume:

   ```bash
   scp dist/theme-songs-dl_1.0.0.0.zip user@server:/tmp/
   ssh user@server
   sudo unzip /tmp/theme-songs-dl_1.0.0.0.zip -d /srv/jellyfin/config/plugins/ThemeSongsDl_1.0.0.0
   sudo chown -R 1000:1000 /srv/jellyfin/config/plugins/ThemeSongsDl_1.0.0.0   # the user/PUID Jellyfin runs as
   docker restart jellyfin
   ```

To update manually, delete the old `ThemeSongsDl_*` folder, unpack the new zip and restart Jellyfin.

## Settings

| Setting | Default | What it does |
| --- | --- | --- |
| TV shows / Movies | on / on | Which kinds of titles get theme songs. |
| Ask ThemerrDB again about missing titles after (days) | 7 | Titles ThemerrDB doesn't have are not looked up again until then. |
| Use yt-dlp when the built-in downloader fails | on | Fallback for when YouTube changes something that YoutubeExplode can't handle yet. |
| Download and update yt-dlp automatically | on | Downloads the official yt-dlp release from GitHub the first time it's needed, into the plugin's config folder, and updates it weekly. When off, yt-dlp must be on the server's `PATH`. |
| yt-dlp path | empty | Use a specific yt-dlp executable. |

## Troubleshooting

All log lines start with `Theme songs:`. Find them under **Dashboard → Logs**, or with `docker logs jellyfin`.

- **"cannot write to …":** the media folder is read-only for Jellyfin. Remove `:ro` from the volume, or fix the folder's owner or permissions.
- **"without a usable id" / "it has no TMDb id":** enable the TMDb metadata provider for that library, then refresh the show's metadata.
- **Many "not in ThemerrDB":** ThemerrDB doesn't have every title. You can [request themes there](https://github.com/Themerr/ThemerrDB).
- **Downloads fail with YouTube errors:** leave the yt-dlp fallback on. If yt-dlp fails too, check `yt-dlp` lines in the log. Newer YouTube changes may require a newer yt-dlp, which the plugin fetches weekly.

## Notes

- **Existing themes are kept:** a title is skipped if its folder already has a `theme.*` audio file or a non-empty `theme-music` folder, so your own themes are never overwritten.
- **Copyright:** theme songs come from YouTube and may be copyrighted. Use this for your personal library only.
