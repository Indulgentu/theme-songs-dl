# Theme Songs DL for Jellyfin

A Jellyfin 12.4 plugin that downloads **theme songs** and **theme videos** for your TV shows and movies. There's nothing to configure beyond a few switches. You can turn songs and videos on or off separately.

- **Theme songs:** the plugin looks up the title's TMDb id (or IMDb id for movies) in [ThemerrDB](https://github.com/Themerr/ThemerrDB), a community database of theme songs. It downloads the audio of the YouTube video listed there and saves it as `theme.m4a` in the show's or movie's folder.
- **Theme videos** (off by default): the plugin takes the title's trailer, which Jellyfin's TMDb metadata already lists as a YouTube link. It downloads it as H.264/AAC (up to 720p by default), keeps only the first minute by default, and saves it as `backdrops/theme.mp4`, the folder Jellyfin reads theme videos from.

Downloads use the built-in [YoutubeExplode](https://github.com/Tyrrrz/YoutubeExplode) library, or [yt-dlp](https://github.com/yt-dlp/yt-dlp) if that fails. Jellyfin's own ffmpeg then turns YouTube's streaming format into regular `.m4a`/`.mp4` files. That step doesn't re-encode anything, and it's what makes the files play on TV apps, not just in browsers.

When it runs:

- **New titles:** about a minute after Jellyfin adds a title and fetches its metadata.
- **Whole library:** every night at 03:00, for titles that still have no theme.
- **On demand:** from the plugin's settings page (**Download now**) or from **Dashboard → Scheduled Tasks → Theme Songs DL**.

Based on [jellyfin-plugin-themesongs](https://github.com/danieladov/jellyfin-plugin-themesongs) (MIT).

## Requirements

- **Jellyfin version:** 12.4. The plugin is built against `Jellyfin.Controller` 12.4.0 / .NET 10.
- **TMDb metadata:** the **TMDb** metadata provider should be enabled for your libraries. ThemerrDB only knows TV shows by their TMDb id, and the trailers for theme videos also come from TMDb. Titles without them are skipped and counted on the settings page.
- **ffmpeg:** Jellyfin's ffmpeg must be configured. It is by default in Docker (Dashboard → Playback → Transcoding).
- **Write access:** Jellyfin must be able to write to your media folders. In Docker, the media volumes must not be mounted read-only (`:ro`).
- **Movie folders:** each movie needs a folder of its own. Movies that share a folder are skipped, because a theme file applies to the whole folder.

## Install from Jellyfin (plugin repository)

This repository is also a Jellyfin plugin repository. Its [`manifest.json`](manifest.json) lists every release, and Jellyfin installs and updates the plugin from it.

1. **Add the repository.** In Jellyfin, open **Dashboard → Plugins → Repositories**, click **+** and add:
   - **Name:** `Theme Songs DL`
   - **URL:** `https://raw.githubusercontent.com/<github-user>/theme-songs-dl/main/manifest.json`
2. **Install the plugin.** Open **Catalog**, find **Theme Songs DL** (under *General*) and click **Install**.
3. **Restart Jellyfin:** `docker restart jellyfin`.
4. **Check the plugin loaded.** In **Dashboard → Plugins**, "Theme Songs DL" should show as *Active*. Open it to choose theme songs and/or theme videos, or to click **Download now**.
5. **Turn on playback.** In each Jellyfin client, go to **Settings → Display → Library** and enable **Theme songs** and/or **Theme videos**. Not every client supports theme videos.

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
| Theme songs | on | Download theme songs from ThemerrDB. |
| Theme videos | off | Download the title's trailer as its theme video. |
| Theme video quality | up to 720p | 480p, 720p or 1080p. Higher means bigger files. |
| Maximum theme video length (seconds) | 60 | Longer trailers are cut to their first N seconds, and only about that much is downloaded. Use 0 to keep whole trailers (roughly 30–80 MB each at 720p). |
| TV shows / Movies | on / on | Which kinds of titles are handled. |
| Handle new titles right away | on | Downloads themes shortly after a title is added, not only in the nightly task. |
| Ask ThemerrDB again about missing titles after (days) | 7 | Titles ThemerrDB doesn't have are not looked up again until then. |
| Use yt-dlp when the built-in downloader fails | on | Fallback for when YouTube changes something that YoutubeExplode can't handle yet. |
| Download and update yt-dlp automatically | on | Downloads the official yt-dlp release from GitHub the first time it's needed, into the plugin's config folder, and updates it weekly. When off, yt-dlp must be on the server's `PATH`. |
| yt-dlp path | empty | Use a specific yt-dlp executable. |

## Troubleshooting

All log lines start with `Theme Songs DL:`. Find them under **Dashboard → Logs**, or with `docker logs jellyfin`.

- **"cannot write to …":** the media folder is read-only for Jellyfin. Remove `:ro` from the volume, or fix the folder's owner or permissions.
- **"it has no TMDb id":** enable the TMDb metadata provider for that library, then refresh the show's metadata.
- **Many "not in ThemerrDB":** ThemerrDB doesn't have every title. You can [request themes there](https://github.com/Themerr/ThemerrDB).
- **Many "without a trailer":** TMDb has no YouTube trailer for those titles, or their metadata predates it. Refreshing the title's metadata fetches the current trailer list.
- **Themes play in the browser but not on a TV app:** theme songs saved by version 1.0.0.0 are in YouTube's streaming format, which many TV players can't play. Newer versions convert these files automatically during the next run (they're counted as "converted").
- **"Jellyfin has no ffmpeg configured":** set the ffmpeg path under Dashboard → Playback → Transcoding.
- **Downloads fail with YouTube errors:** leave the yt-dlp fallback on. If yt-dlp fails too, check `yt-dlp` lines in the log. Newer YouTube changes may require a newer yt-dlp, which the plugin fetches weekly.

## Notes

- **Existing themes are kept:** a title is skipped if its folder already has a `theme.*` audio file or a non-empty `theme-music` folder (for songs), or a video in `backdrops` (for videos), so your own themes are never overwritten. The only file the plugin ever changes is a `theme.m4a` in YouTube's streaming format. It repackages that file without re-encoding it.
- **Trailers aren't made for looping:** trailers have studio logos, dialogue and sometimes spoilers. To replace one, drop your own video into the title's `backdrops` folder and delete `theme.mp4`.
- **Copyright:** theme songs and trailers come from YouTube and may be copyrighted. Use this for your personal library only.
