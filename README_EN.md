# StrmTool for Jellyfin

[中文文档 (README.md)](./README.md)

**StrmTool** is a `.strm` media enhancement plugin built for Jellyfin. By pre-extracting technical media information (video codec, resolution, HDR, audio tracks, subtitles, etc.), persisting local caches, protecting metadata from being reset, and enabling direct playback for `.strm` audio files, it dramatically improves library presentation and playback startup speed for cloud and remote media streams.

> **Current Version**: `v2.7.6` (Targets **Jellyfin 12.1.0** / .NET 10; for Emby servers, see [StrmTool for Emby](https://github.com/jinlin-teck/StrmTool))
>
> **Recommended Companion**: Need to batch-generate `.strm` files from OpenList / Alist cloud drives? Check out my companion project [openlist-strm](https://github.com/jinlin-teck/openlist-strm) — a lightweight `.strm` generator service with WebUI that pairs seamlessly with this plugin.

---

## ✨ Key Features

### 1. 🚀 Pre-Extraction & Instant Playback Startup
- **Prefer local media for probing.** For `Film.strm115.strm`, the plugin reads `source_name` from `strmmeta/Film.strm115.strm-nyameta` and looks only in the STRM folder. If the metadata or source is unavailable, it probes the original target. Playback URLs and domain rules stay unchanged. Search logs for `nyameta` to see source selection and fallback reasons. Missing metadata is logged at Debug level.
- **Avoid repeated video probes.** When `Film.mkv` and `Film.strm115.strm` share a folder, the plugin excludes `.strm` from external audio candidates for videos. Unchanged videos keep their original filenames and versions. Jellyfin continues to detect real audio tracks. No configuration is needed.
- **Automatic Background Extraction**: Automatically extracts video/audio codecs, resolution, frame rate, bitrate, audio channels, and embedded/external subtitles when new `.strm` files are added to the library. Media badges (`4K`, `HEVC`, `Dolby Vision`, `Atmos`, etc.) show up immediately on item detail pages.
- **Faster playback startup** inspired by [Jellyfin-FastSTRM](https://github.com/mmyysnd/Jellyfin-FastSTRM). For video and audio, StrmTool skips the remote probe when the first nonblank, non-comment target in the `.strm` file exactly matches the saved `ShortcutPath`, the duration is positive, and the library has a matching embedded video or audio stream. If the target changes, data is incomplete, or the stream lookup fails, Jellyfin can probe as usual. Domain restrictions still apply.
- **Full Media Type Coverage**: Supports Movies, Episodes, Music Videos, and Audio `.strm` items.
- **Non-Intrusive to Metadata**: Only probes technical media streams and specs — **never overwrites** scraped metadata such as titles, overviews, cast, or artwork.

### 2. 💾 Smart Local Caching & Content Fingerprinting
- **External subtitles in strmmeta**: For `Movies/Film.strm`, place `Film.zh.srt` or `Film.en.forced.ass` in `Movies/strmmeta/`. Restart Jellyfin to load the plugin and refresh metadata for existing items. The embedded Harmony patch extends native subtitle discovery, preserving adjacent subtitles and Jellyfin naming rules. It skips symlinks and nested folders. This works with caching disabled. Supply your own subtitle files.
- **Media info cache**: The cache for `Movies/Film.strm` is written to `Movies/strmmeta/Film.strmtool-json`. The plugin creates `strmmeta` with an empty `.ignore` file on first write. On filesystems supporting Unix permissions, a new directory copies the parent’s owner, group and other read/write/execute bits (for example, `0775`). Existing directories retain their permissions. Reads prefer this location, then check for `.strmtool-json` and `.strmtool.json` beside the media file, in that order. Existing caches can stay in place.
- **STRM Content Fingerprint Validation**: Computes and verifies a SHA256 fingerprint of the `.strm` content by default. When the URL inside a `.strm` file changes to a new media source, stale caches are automatically invalidated and re-probed.
- **Automatic Corrupt Cache Isolation**: Corrupt or invalid `.strmtool-json` files are automatically renamed to `.bak` so they never block future extraction or export runs.

### 3. 🛡️ Metadata Reset Protection & Auto-Recovery
- **Fixes the "Tiny File Size" Issue**: When Jellyfin refreshes or plays a `.strm` item, it often resets the item's `Size` to the tiny size of the local `.strm` text file (under 1 KB) or drops resolution and bitrate fields.
- **Seamless Background Recovery**: Listens for item update events and automatically restores file size, runtime, container, resolution, and bitrate from the local `.strmtool-json` cache whenever a reset is detected.

### 4. 🎵 Direct STRM Music Playback, Tag Extraction & External Lyrics
- **Fixes Native `.strm` Audio Playback**: Resolves Jellyfin's native limitation where `.strm` audio items fail to substitute `ShortcutPath`, allowing web browsers and clients to stream remote `.strm` music tracks directly.
- **Audio Tag Extraction & Folder Hierarchy Fallback**: Automatically extracts track title, album, artists, album artists, track/disc numbers, year, and genres from remote audio tags, falls back to standard `AlbumArtist/Album/Track` folder and filename conventions when tags are absent or during offline cache restore, and syncs parent album and artist relationships.
- **Automatic External Lyrics**: Automatically discovers and attaches same-name `.lrc`, `.elrc`, and `.txt` lyric files located in the same folder as the `.strm` audio file, and cleans up stale lyric entries when local files are removed.

### 5. 📦 Batch Cache Export & Offline Restore Tasks
- Provides dedicated **Export Cache** and **Restore from Cache** scheduled tasks (100% local disk operations with zero remote network requests), ideal for initializing caches on existing libraries or restoring all media specs after a server migration or library rebuild.

### 6. STRM timeline previews (Trickplay)

Starting with v2.7.0, StrmTool integrates preview reading and preservation from [STRM Trickplay](https://github.com/SaltedDCat/jellyfin-plugin-strm-trickplay/tree/5a4f57c21f84e92d60163442f3277a0879455308). If you have the standalone plugin installed, disable it before upgrading StrmTool and restart Jellyfin to avoid handling the same folders twice.

```text
Movies/
├── Film.strm
└── Film.trickplay/
    └── 320 - 10x10/
        ├── 0.jpg
        └── 1.jpg
```

- **Use existing images.** Use a client with Trickplay support and match the server's sample interval to the original extraction interval. Library extraction and saving images alongside media can stay disabled. Preview requests read existing sheets without fetching the remote video to generate new ones.
- **Sheet layout.** Each frame in `320 - 10x10` is 320 pixels wide. Each JPEG has 10 columns and 10 rows, including the last sheet. Use regular directories and files numbered consecutively from `0.jpg`. Missing numbers, empty files or inconsistent first-sheet dimensions invalidate that layout. Multiple widths are supported. For each width, the folder beside the STRM takes precedence over server storage. Unknown durations use the full grid. After changing images, allow about 30 seconds and reopen playback.
- **Replace a local video.** With the plugin active, create a matching `.strm` beside the video, keeping the year and version suffix. Then move the video away and scan the library. During cleanup, StrmTool preserves the matching `.trickplay` folder and moves internal sheets to the new item's server directory without overwriting existing files. Ordinary deletions still use Jellyfin cleanup. Previously deleted images cannot be recovered.

---

## 📦 Installation

> ⚠️ **Compatibility**: Version `v2.7.6` is built specifically for **Jellyfin 12.1.0** (.NET 10). Compatibility with Jellyfin 10.11.x or earlier versions is not supported. Please choose the plugin build matching your Jellyfin server version.

> **Restart the Jellyfin process when upgrading from v2.7.3 to v2.7.4.** For Docker installations, restart the container. A dashboard restart can leave the old patch in memory even when the plugin shows as `Active`. Before scanning your library, look for `Enabled STRM exclusion from video external audio discovery` in the latest startup log to confirm that filtering is active.

### Method 1: Install via Jellyfin Plugin Repository (Recommended, Supports Updates)

1. Go to **Jellyfin Dashboard → Plugins** and click **Manage Repositories** in the top-right corner.
2. Click **+ New Repository** in the top-left corner, fill in the following details, and click **Save**:
   - **Repository Name**: `StrmTool`
   - **Repository URL**:
     ```text
     https://raw.githubusercontent.com/SaltedDCat/StrmTool-Jellyfin/main/manifest.json
     ```
3. Open the plugin **Catalog**, find **StrmTool** ([catalog icon](https://raw.githubusercontent.com/SaltedDCat/StrmTool-Jellyfin/main/thumb.png)) under the `General` category, and click **Install**.
4. **Restart the Jellyfin server** to activate the plugin.

### Method 2: Manual Installation

1. Download `StrmTool.dll` (or extract `StrmTool_x.x.x.x.zip`) from the [Releases](https://github.com/SaltedDCat/StrmTool-Jellyfin/releases) page.
2. Create a `StrmTool` folder inside your Jellyfin `plugins` directory (e.g., `/config/plugins/StrmTool` in Docker).
3. Copy the files into the `StrmTool` folder and restart the Jellyfin server.
4. Go to **Dashboard → Plugins** and verify that `StrmTool` shows as `Active`.

---

## ⚙️ Plugin Configuration

Open **Jellyfin Dashboard → Plugins → StrmTool** to configure the plugin.

> 💡 **Hot Reload**: All settings take effect immediately upon saving, **except "Maximum concurrent extractions"**, which requires a Jellyfin restart.

### STRM source domains

Domain restrictions are enabled on installation and upgrade. Before accessing remote media, enter one exact DNS name per line under **STRM media sources → Allowed domains** and save. List each subdomain separately and use Punycode for international names. An empty list blocks remote targets. Ordinary local media paths are allowed.

The plugin checks the initial target and stored shortcut before extraction or playback source resolution. Restricted mode rejects IP literals, UNC paths and URLs containing user information. Jellyfin, the media engine or the client handles redirects, playlist subrequests and DNS resolution. Use an egress policy on the relevant device to constrain these subsequent connections.

### Automation & Caching

| Setting | Default | Description |
| :--- | :---: | :--- |
| **Automatically extract media info for new strm files** | Enabled | Automatically queues newly added `.strm` files for background media info extraction without running scheduled tasks manually. |
| **Enable media info caching** | Enabled | Saves extracted media streams and technical metadata to `strmmeta/{filename}.strmtool-json` in the media folder for instant reuse. |
| **Verify STRM content fingerprint** | Enabled | Invalidates the cache and re-probes when the URL inside a `.strm` file changes. Disable temporarily only when migrating NAS/cloud mount paths where the underlying media file is unchanged. |

### Performance & Concurrency

| Setting | Default | Range | Description |
| :--- | :---: | :---: | :--- |
| **Extraction delay interval** | `1000` ms | `0 - 20000` ms | Milliseconds to wait after each remote probe to smooth request traffic and prevent cloud/WebDAV rate-limiting (cache hits are not delayed). |
| **Metadata restore timeout** | `5` min | `1 - 30` min | Maximum time to wait for background metadata restoration when a `.strm` item's file size or metadata is reset. |
| **Maximum concurrent extractions** | `5` | `1 - 50` | Maximum number of concurrent extraction workers (**requires Jellyfin restart to take effect**). |

### Force Refresh Options (Maintenance & Troubleshooting)

> ⚠️ **Use with Caution**: Force refresh significantly increases remote network probing requests and may trigger rate limits on cloud drives or WebDAV services. Keep these disabled during normal operation.

| Setting | Default | Description |
| :--- | :---: | :--- |
| **Ignore existing media streams** | Disabled | Refreshes all `.strm` items even if media stream info already exists in Jellyfin (valid local caches will still be used unless cache is also ignored). |
| **Ignore cache and force remote probe** | Disabled | Bypasses local `.strmtool-json` cache files and probes remote servers directly (by default only applies to items missing media streams; enable both options to force re-probe the entire library). |

---

## 🕒 Scheduled Tasks

Navigate to **Jellyfin Dashboard → Scheduled Tasks** under the **`StrmTool`** category. None of the tasks have automatic triggers by default; you can run them manually or add custom schedule triggers as needed:

| Task Name | Remote Network Requests | Purpose & Behavior |
| :--- | :---: | :--- |
| **Extract Strm Media Info** | On-demand (Cache first) | **Primary Task**. Scans the library for `.strm` items missing media streams or with mismatched cache fingerprints. Imports from valid local cache in milliseconds, or probes the remote server and writes a new cache file. Recommended for a daily off-peak schedule. |
| **Export Strm Media Info Cache** | **No** (100% Local) | **Initialize Caches**. Exports existing media streams and technical metadata from the Jellyfin database into `.strmtool-json` files for items that do not yet have a cache file. Never overwrites existing caches. |
| **Restore Strm Media Info from Cache** | **No** (100% Local) | **Fast Recovery**. Batch-restores missing media streams, file size, resolution, runtime, bitrate, and local external lyrics from valid `.strmtool-json` cache files without any remote probing. |

---

## 💡 Common Workflows

### 1. Fresh Setup & Daily Use
Configure the allowed source domains first. Newly added `.strm` movies, shows, and music tracks will be extracted in the background and cached to `.strmtool-json`. If playback or library scans reset the file size, StrmTool automatically restores it in the background.

**Multiple versions** — Extraction, cache export and restore process each STRM version separately, even when the primary file is a local MKV. After upgrading, run **Extract Strm Media Info** once to process existing versions with no audio or video streams. You can keep the versions merged and leave forced refresh off.

### 2. First-Time Setup on an Existing Library
1. Run **Export Strm Media Info Cache** once to save already-probed library items into local `.strmtool-json` files (zero network requests).
2. Run **Extract Strm Media Info** to probe and cache any remaining `.strm` items that still lack media info.

### 3. Rebuilding a Library or Migrating Mount Paths
- **Same URLs / Paths**: Keep each media folder’s `strmmeta/` subfolder or its legacy cache files with the media. After scanning the library, run **Restore Strm Media Info from Cache** (or **Extract Strm Media Info**) to restore all media streams and specs locally in seconds.
- **Changed Cloud Domain / Mount Path (Same Underlying Media Files)**:
  1. Disable **Verify STRM content fingerprint** in plugin settings and save.
  2. Run **Restore Strm Media Info from Cache** to reuse the existing caches without remote probing.
  3. *(Note: Reading caches while validation is disabled does not rewrite the stored fingerprint; re-enabling validation later will still reject mismatched fingerprints and trigger re-probing.)*

---

## 📌 Notes & FAQ

1. **Will external subtitles or external audio tracks be lost?**
   - No. StrmTool merges and preserves external subtitles and audio tracks discovered by Jellyfin when saving or restoring media streams.
   - Local external subtitles and lyrics (`.lrc`/`.elrc`/`.txt`) in the same folder as the `.strm` file are cached by filename only and automatically resolved back to absolute paths on read, making directory moves portable.
2. **What if I replace a media source with a higher quality version (e.g., 1080p → 4K) under the same `.strm` filename?**
   - As long as **Verify STRM content fingerprint** is enabled (default) and the URL inside the `.strm` file changes, running **Extract Strm Media Info** will detect the fingerprint mismatch, re-probe the remote source, and update resolution, bitrate, runtime, and file size.
   - If your `.strm` file uses a static redirect URL whose text content never changes when the underlying file changes, temporarily enable both **Ignore existing media streams** and **Ignore cache and force remote probe**, run the extraction task, and then turn both options back off.
