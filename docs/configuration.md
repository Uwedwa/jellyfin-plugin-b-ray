# Configuration Reference

This page is the **single source of truth** for all plugin settings and defaults (synced with `PluginConfiguration.cs` as of `v0.6.1`).

## Tab 1: General & Recognition

| Setting | Default | Description |
| :--- | :--- | :--- |
| **Enable B-Ray** (`Enabled`) | `true` | Master toggle for the overlay and recognition endpoints. |
| **Built-in Web Script Injection** (`EnableBuiltInWebInjection`) | `false` | Optional in-memory `IStartupFilter` that injects `<script src="/XRay/client.js"></script>` into `/web/index.html` without touching files on disk. Recommended alternative: **[File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation)**. |
| **Jellyfin Internal URL** (`JellyfinInternalUrl`) | `http://localhost:8096` | Internal URL workers use to fetch actor portraits and metadata from Jellyfin (use `http://jellyfin:8096` on a shared Docker network, or your LAN IP on a separate host). |
| **TMDB API Key** (`TmdbApiKey`) | *(empty)* | Optional TMDB v3 API key to improve character matching and supplement missing cast/guest metadata. |
| **Enable Face Recognition** (`EnableFaceRecognition`) | `true` | Enables actor face matching via connected worker node(s). |
| **Enable Music Recognition** (`EnableMusicRecognition`) | `true` | Enables audio fingerprinting via the worker's configured `MUSIC_PROVIDER` (`shazamio` by default, or `audd` / `acrcloud` / `none`). |
| **Enable TVMaze Guest Cast** (`EnableTvMazeGuestCast`) | `true` | Queries TVMaze for episode guest stars. Disable to avoid external TVMaze lookups. |
| **Audio Window (Seconds)** (`AudioWindowSeconds`) | `12` | Audio sample duration (seconds) sent for music identification. |
| **Save Sidecar Files** (`SaveSidecarFiles`) | `true` | Persists results next to media files as **`.xray.json`**. If your media library is **read-only**, disable this or grant Jellyfin write permission; otherwise sidecar writes fail and results won't persist across restarts. |
| **Enable Background Pre-Scan** (`EnableBackgroundPreScan`) | `true` | Enables the scheduled background pre-scan task. Set to `false` if you prefer on-demand pause analysis only. |
| **Prioritize Watching & Resume Items** (`PrioritizeWatching`) | `true` | Scans actively playing, resume, and recently watched shows/movies first (upcoming episodes first, then earlier episodes). |
| **Watch Priority User Scope** (`PriorityUserScope`) | `all` | `all` (global across all Jellyfin users) or `selected` (only users checked in `PriorityUserIds`). |
| **Priority User IDs** (`PriorityUserIds`) | `[]` | Specific Jellyfin user IDs whose watch activity triggers priority scanning when `PriorityUserScope` is `selected`. |
| **Use Separate Priority Strategy** (`UsePriorityStrategy`) | `true` | Runs prioritized shows/movies with `PriorityPreScanStrategy` before continuing the rest of the library with `PreScanStrategy`. |
| **Priority Pre-Scan Strategy** (`PriorityPreScanStrategy`) | `TwoPass` | Strategy for prioritized items: `TwoPass`, `Progressive`, or `SceneDetect`. |
| **Pre-Scan Strategy** (`PreScanStrategy`) | `Progressive` | Library default strategy: **`Progressive`** (`15s → 5s → 1s`, *recommended*), **`TwoPass`** (`20s → 1s`), or **`SceneDetect`** (`Scene-Change + 1s`, experimental). |
| **Scene Change Threshold** (`SceneChangeThreshold`) | `0.3` | Sensitivity (`0.1`–`0.9`). Used **only** by the **`SceneDetect`** strategy; lower detects more cuts. |
| **Pre-Scan Step (Seconds)** (`PreScanStepSeconds`) | `20` | Coarse Pass 1 step in seconds (min `5`). Used by **`TwoPass`**, and as a fallback in **`SceneDetect`** if no scene cuts are found. |
| **Persistent Log Retention** (`LogRetentionHours`) | `24` | Disk log retention (`24`, `72`, `168` hours, or `0` to disable). |

### Dangerous / Advanced Settings

| Setting | Default | Description |
| :--- | :--- | :--- |
| **Pre-Scan Frame Delay (ms)** (`PreScanDelayMs`) | `1500` | Cooldown between worker calls during pre-scans (`50–10000 ms`). Lowering this increases CPU and mechanical HDD I/O load on your server. See [pre-scan.md](pre-scan.md) for its effect on total scan time. |

## Tab 2: Worker Nodes

> **Single worker setup?** Configure only **Primary Worker URL** and **Primary Worker Token**, and leave **`EnableLocalNode`** set to `false`. Only enable **Local Node** / **Remote Nodes** when splitting work across multiple worker entries.

| Setting | Default | Description |
| :--- | :--- | :--- |
| **Primary Worker URL** (`WorkerUrl`) | `http://localhost:8790` | Base URL of your main `b-ray-worker` container (`http://b-ray-worker:8765` on a shared Docker network). Unencrypted remote `http://` URLs emit a security warning log. |
| **Primary Worker Token** (`WorkerToken`) | *(empty)* | Bearer token matching `XRAY_WORKER_TOKEN` on the worker. |
| **Enable Local Node** (`EnableLocalNode`) | `false` | Adds a separate local/primary entry to the multi-node pool. Keep `false` for single-worker setups. |
| **Local Node URL / Token** | *(empty)* | Endpoint and bearer token for the local pool entry. |
| **Local Node Workers** (`LocalNodeWorkers`) | `1` | Max concurrent jobs (`1–32`) for the local node. |
| **Local Node Role** (`LocalNodeRole`) | `all` | Task routing: `all` (Live + Pre-Scan), `live` (Live Only), or `prescan` (Pre-Scan Only). |
| **Remote Nodes** (`RemoteNodes`) | `[]` | Additional worker nodes (LAN/VPN). Each node supports **URL**, **Token**, **Workers** (`1–32`), and **Role** (`all`, `live`, `prescan`). |

## Cache & Data Cleanup

| Data | Location | How to clear |
| :--- | :--- | :--- |
| **Face embeddings (`.npy`) & worker cache** | Worker volume `/app/cache` (`$PWD/cache` on host) | Stop the worker and delete files inside `./cache` (embeddings rebuild automatically on next scan). |
| **Downloaded face model weights** | Worker volume `/app/.insightface` (`$PWD/insightface` on host) | Delete `./insightface` to re-download or switch `FACE_MODEL`. |
| **Scene analysis sidecars** | Next to your media files (`.xray.json`) | Delete the matching `.xray.json` file(s) to force re-analysis. *(Legacy `.xray.xml` files remain readable if present.)* |
| **Persistent plugin logs** | Jellyfin plugin data directory (`bray-logs.jsonl`) | Set `LogRetentionHours` to `0` or remove `bray-logs.jsonl`. |
