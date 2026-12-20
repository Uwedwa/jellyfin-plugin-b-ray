# B-Ray for Jellyfin

![Version](https://img.shields.io/badge/version-0.5.1-blue)
![.NET 10](https://img.shields.io/badge/.NET-10.0-purple)
![Jellyfin 10.11+](https://img.shields.io/badge/Jellyfin-10.11%2B-00A4DC)
![License: MIT](https://img.shields.io/badge/license-MIT-green)
![Worker Image](https://img.shields.io/badge/worker-ghcr.io%2Fuwedwa%2Fb--ray--worker-0db7ed)

> [!WARNING]
> **Early Access & Requirement:** B-Ray requires **Jellyfin 10.11+ (`.NET 10`)**. It is still in active early access development, and reaching a full v1.0 release may take a long time. That said, **outside of anime**, day-to-day live-action face recognition and music identification are generally working reliably. Configuration schemas and worker APIs may still change between releases.

**B-Ray** brings an Amazon Prime Video X-Ray style interactive overlay to Jellyfin. While watching movies or series, it identifies on-screen cast members via facial recognition, detects background music/soundtracks, and enriches episode guest cast metadata—all inside a clean, non-intrusive player overlay.

![B-Ray Overlay Demo](docs/preview.jpg)
*Five cast members recognized at once plus background music identification. Yes, it sounds ridiculous, but that song is genuinely what's playing in this scene.*

---

## Architecture (Plugin ↔ Worker)

B-Ray splits UI/orchestration from heavy AI inference: the **Jellyfin plugin** (`jellyfin-plugin-b-ray`) handles the player overlay, `ffmpeg` frame/audio extraction, caching, and metadata enrichment, while one or more separate **[`b-ray-worker`](https://github.com/Uwedwa/b-ray-worker)** containers run InsightFace/ONNX face recognition and ShazamIO audio fingerprinting.

---

## Requirements & Compatibility

| Category | Status | Notes |
| :--- | :--- | :--- |
| **Jellyfin Server** | **10.11+ (`.NET 10`)** | Built against `net10.0` Jellyfin server assemblies |
| **Jellyfin Web** | ✅ Supported | Requires injecting `<script src="/XRay/client.js"></script>` |
| **Jellyfin Desktop (MPV)** | ✅ Supported | Uses the injected Web UI script |
| **Native Android TV / Swiftfin** | ❌ Not supported | Native apps do not execute injected Web JS overlays |

**Metadata prerequisite:** Face recognition matches frames against actor portraits stored in Jellyfin. Make sure your series/movies already have cast metadata and portraits fetched by your metadata providers (and enable **TMDB** / **TVMaze** if you want fuller cast/guest coverage)—otherwise faces cannot be matched.

---

## Features

- **Real-Time Face Recognition:** Matches on-screen actors against Jellyfin cast portraits (plus optional TMDB/TVMaze metadata) using `b-ray-worker`.
- **Music & Soundtrack Identification:** Samples the current audio window to identify background songs, openings, and OST tracks via `ShazamIO`.
- **Optional TVMaze Guest Cast Lookup:** Enriches TV episodes with guest star appearances from TVMaze (can be disabled in settings).
- **Distributed Multi-Node Workers:** Offload inference to one or more CPU or CUDA `b-ray-worker` containers on your LAN/VPN, optionally splitting `face` and `music` roles across machines.
- **Optional Background Pre-Scanning & Sidecar Caching:** Cache results alongside your media (`.xray.json` or `.xray.xml`) for instant lookup during playback.

---

## Privacy & Security

**Face data and video frames stay on your network:**
- **Face embeddings (`.npy`) and video frames never leave your LAN/worker.** All face detection, embedding extraction, and matching happen locally inside your `b-ray-worker` container(s).
- **Audio recognition:** Only a short extracted audio clip (`AudioWindowSeconds`) is sent externally to Shazam via `ShazamIO` when music recognition is enabled.
- **Metadata only:** Optional external requests to TMDB, TVMaze, and AniList are used solely for cast/character metadata and portraits.

**Securing `b-ray-worker`:**
- **Do not expose `b-ray-worker` directly to the public internet.** Keep it bound to `127.0.0.1` on the same host, or to your private LAN/VPN IP when running on a separate machine.
- Generate a strong bearer token before starting the worker:
  ```bash
  openssl rand -hex 32
  ```
- The worker fails closed when `XRAY_WORKER_TOKEN` is empty.

---

## Known Limitations & Performance

- **Anime Recognition Is Still Immature:** Anime character detection and matching (CCIP + optional `.ass`/`.ssa` speaker hints) are experimental. Side profiles, heavy shading, stylized lighting, and crowded scenes frequently cause missed or inconsistent matches.
- **Pre-Scanning Is Optional & Hardware-Dependent:** `EnableBackgroundPreScan` defaults to **`false`**—you can pause any movie/episode immediately and let B-Ray analyze and cache scenes on demand as you watch.
  - If you enable full library pre-scanning, **even a relatively small library (`< 1,000` items) can take days—or even weeks—to finish.**
  - Total scan time does **not** depend on GPU speed alone. It is influenced by:
    - CPU vs GPU tier (CUDA GPUs vary widely in throughput; CPU-only nodes like Raspberry Pi are much slower)
    - Disk I/O during `ffmpeg` frame/audio extraction (HDD/NAS vs SSD)
    - Intentional throttling via `PreScanDelayMs`
    - External `ShazamIO` network latency (unaffected by your GPU)
  - Using a dedicated GPU node with `Role: face` and a lightweight node with `Role: music` can help balance load.
- **Unofficial Shazam Client:** Music recognition uses `ShazamIO`, an unofficial client. Upstream service changes can temporarily or permanently break music matching. A more permanent solution/alternative is actively being explored.
- **Legacy Internal Naming:** Although the project is named **B-Ray**, some internal identifiers (`XRAY_WORKER_TOKEN`, `.xray.json` / `.xray.xml` sidecars, `/XRay/*` routes) remain `XRay` for backwards compatibility.

---

## Quick Start

### 1. Install the Plugin in Jellyfin (1-Click Repository)

1. Open **Jellyfin Dashboard** → **Plugins** → **Repositories**.
2. Click **+** and add:
   - **Repository Name:** `B-Ray`
   - **Repository URL:** `https://raw.githubusercontent.com/Uwedwa/jellyfin-plugin-b-ray/main/manifest.json`
3. Go to **Catalog**, install **B-Ray**, and restart Jellyfin.

### 2. Inject `/XRay/client.js` into Jellyfin Web

B-Ray does **not** hard-depend on a specific injector plugin—it exposes the overlay script at `/XRay/client.js` (anonymous endpoint). Load that script into Jellyfin Web using any of these options:

- **[File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation):** Transform `index.html` at runtime to add `<script src="/XRay/client.js"></script>` before `</body>`.
- **[JavaScript Injector](https://github.com/n00bcodr/Jellyfin-JavaScript-Injector):** Add a custom JS snippet pointing to `/XRay/client.js` (or `const s=document.createElement('script');s.src='/XRay/client.js';document.head.appendChild(s);`).
- **Reverse Proxy (`sub_filter` / HTML rewrite):** Inject `<script src="/XRay/client.js"></script>` before `</body>` when serving Jellyfin Web.

Hard-refresh your browser (`Ctrl+Shift+R`) after adding the script.

### 3. Deploy the Companion Worker (`b-ray-worker`)

Pre-built multi-arch images (`linux/amd64` and `linux/arm64`) are published to GHCR—no local build required.

> **Port binding:** The examples below bind to `127.0.0.1:8790:8765` (same machine as Jellyfin). If the worker runs on a **separate machine**, replace `127.0.0.1` with that machine's private LAN/VPN IP (for example, `192.168.1.50:8790:8765`) so it stays off public interfaces.

#### Docker Compose (`docker compose up -d`)

```yaml
services:
  b-ray-worker:
    image: ghcr.io/uwedwa/b-ray-worker:latest
    container_name: b-ray-worker
    restart: unless-stopped
    ports:
      - "127.0.0.1:8790:8765"
    environment:
      - XRAY_WORKER_TOKEN=replace-with-output-of-openssl-rand-hex-32
    volumes:
      - ./cache:/app/cache
```

#### Docker Run

```bash
docker run -d \
  --name b-ray-worker \
  --restart unless-stopped \
  -p 127.0.0.1:8790:8765 \
  -e XRAY_WORKER_TOKEN=replace-with-output-of-openssl-rand-hex-32 \
  -v "$PWD/cache:/app/cache" \
  ghcr.io/uwedwa/b-ray-worker:latest
```

#### NVIDIA GPU (CUDA)

On systems with an NVIDIA GPU and NVIDIA Container Toolkit, use the `:cuda` image tag (actual speed depends on your GPU model, disk speed, and `PreScanDelayMs`):

```bash
docker run -d \
  --name b-ray-worker \
  --restart unless-stopped \
  --gpus all \
  -p 127.0.0.1:8790:8765 \
  -e XRAY_WORKER_TOKEN=replace-with-output-of-openssl-rand-hex-32 \
  -v "$PWD/cache:/app/cache" \
  ghcr.io/uwedwa/b-ray-worker:cuda
```

### How to Use

1. **Pause any movie or episode** in Jellyfin Web or Jellyfin Desktop—the B-Ray overlay appears automatically with recognized cast members and any matched background music.
2. Click **`All ›`** in the overlay header to expand the full episode/movie cast list and details.
3. Click the **Refresh (`↻`)** icon next to the title to force a fresh re-scan of the exact paused second (unlimited for admins; `60s` cooldown for other users).
4. Click empty space or resume playback to dismiss the overlay; move your cursor to the top or bottom edge to reveal Jellyfin's native OSD controls.

---

## Configuration Reference

### Tab 1: General & Recognition

| Setting | Default | Description |
| :--- | :--- | :--- |
| **Enable B-Ray** (`Enabled`) | `true` | Master toggle for the overlay and recognition endpoints. |
| **Jellyfin Internal URL** (`JellyfinInternalUrl`) | `http://localhost:8096` | Internal URL (e.g., `http://192.168.1.50:8096`) that workers use to fetch actor portraits and metadata from Jellyfin. |
| **TMDB API Key** (`TmdbApiKey`) | *(empty)* | Optional TMDB v3 API key to improve character matching and supplement missing cast/guest metadata. |
| **Enable Face Recognition** (`EnableFaceRecognition`) | `true` | Enables actor face matching via connected worker node(s). |
| **Enable Music Recognition** (`EnableMusicRecognition`) | `true` | Enables audio fingerprinting via `ShazamIO`. |
| **Enable TVMaze Guest Cast** (`EnableTvMazeGuestCast`) | `true` | Queries TVMaze for episode guest stars. Disable to avoid external TVMaze lookups. |
| **Audio Window (Seconds)** (`AudioWindowSeconds`) | `8` | Audio sample duration (seconds) sent for music identification. |
| **Cache Bucket (Seconds)** (`CacheBucketSeconds`) | `5` | Buckets timestamps so repeated seeks hit cached entries. |
| **Save Sidecar Files** (`SaveSidecarFiles`) | `true` | Persists results next to media files. If your media library is **read-only**, disable this or ensure Jellyfin has write permission; otherwise sidecar writes fail and results won't persist across restarts. |
| **Sidecar Format** (`SidecarFormat`) | `json` | Sidecar output format: `json` (`.xray.json`) or `xml` (`.xray.xml`). |
| **Enable Background Pre-Scan** (`EnableBackgroundPreScan`) | `false` | Enables the scheduled background pre-scan task. Leave `false` if you prefer on-demand pause analysis. |
| **Pre-Scan Strategy** (`PreScanStrategy`) | `scene` | `scene` (samples at scene cuts) or `fixed` (fixed interval). |
| **Scene Change Threshold** (`SceneChangeThreshold`) | `0.3` | Sensitivity (`0.1`–`0.9`) for `scene` mode. Lower detects more cuts. |
| **Pre-Scan Step (Seconds)** (`PreScanStepSeconds`) | `10` | Interval in seconds for `fixed` scanning (or fallback ceiling). |
| **Pre-Scan Delay (ms)** (`PreScanDelayMs`) | `250` | Cooldown between worker calls during pre-scans to avoid saturating CPU/GPU/disk I/O. |
| **Persistent Log Retention** (`LogRetentionHours`) | `24` | Disk log retention (`24`, `72`, `168` hours, or `0` to disable). |

### Tab 2: Worker Nodes

> **Single worker setup?** Configure only **Primary Worker URL** and **Primary Worker Token**, and leave **`EnableLocalNode` set to `false`**. Only enable **Local Node** / **Remote Nodes** when splitting work across multiple worker entries.

| Setting | Default | Description |
| :--- | :--- | :--- |
| **Primary Worker URL** (`WorkerUrl`) | `http://localhost:8790` | Base URL of your main `b-ray-worker` container. |
| **Primary Worker Token** (`WorkerToken`) | *(empty)* | Bearer token matching `XRAY_WORKER_TOKEN` on the worker. |
| **Enable Local Node** (`EnableLocalNode`) | `false` | Adds a separate local/primary entry to the multi-node pool. Keep `false` for single-worker setups. |
| **Local Node URL / Token** | *(empty)* | Endpoint and bearer token for the local pool entry. |
| **Local Node Workers** (`LocalNodeWorkers`) | `1` | Max concurrent jobs (`1–32`) for the local node. |
| **Local Node Role** (`LocalNodeRole`) | `all` | Task specialization: `all`, `face`, or `music`. |
| **Remote Nodes** (`RemoteNodes`) | `[]` | Additional worker nodes (LAN/VPN). Each node supports **URL**, **Token**, **Workers** (`1–32`), and **Role** (`all`, `face`, `music`). |

---

## Cache & Data Cleanup

| Data | Location | How to clear |
| :--- | :--- | :--- |
| **Face embeddings (`.npy`) & worker cache** | Worker volume `/app/cache` (`$PWD/cache` on host) | Stop the worker and delete files inside `./cache` (embeddings rebuild automatically on next scan). |
| **Scene analysis sidecars** | Next to your media files (`.xray.json` / `.xray.xml`) | Delete the matching `.xray.json` / `.xray.xml` file(s) to force re-analysis. |
| **Persistent plugin logs** | Jellyfin plugin data directory (`bray-logs.jsonl`) | Set `LogRetentionHours` to `0` or remove `bray-logs.jsonl`. |

---

## Troubleshooting

- **Worker unreachable / `401 Unauthorized`:** Confirm `b-ray-worker` is running (`GET http://<worker-ip>:8790/health`), bound to an interface reachable from Jellyfin (`127.0.0.1` only works on the same host), and that `WorkerToken` matches `XRAY_WORKER_TOKEN` exactly.
- **Overlay does not appear when pausing:** Verify `<script src="/XRay/client.js"></script>` is actually injected into Jellyfin Web (via File Transformation, JavaScript Injector, or reverse proxy) and remember native Android TV / Swiftfin apps are not supported. Hard-refresh (`Ctrl+Shift+R`) after updates.
- **No faces detected:** Ensure your media has cast metadata and portraits in Jellyfin, and that `JellyfinInternalUrl` is reachable **from the worker container** (do not leave `localhost` if the worker runs on another machine or isolated Docker network).
- **Music never matches:** Check that the worker has outbound internet access for `ShazamIO` and that `EnableMusicRecognition` is enabled.

---

## Third-Party Credits & Licenses

The **B-Ray** plugin source code is licensed under **[MIT](LICENSE)**. Third-party models, libraries, and data providers carry their own separate terms:

- **[InsightFace](https://github.com/deepinsight/insightface) (`buffalo_l`):** Pretrained face recognition models are governed by InsightFace's own license (including non-commercial research restrictions). Review upstream licensing before any commercial use.
- **[ShazamIO](https://github.com/shazamio/ShazamIO):** Unofficial asynchronous Python client used for audio fingerprinting.
- **[TMDB](https://www.themoviedb.org/):** *This product uses the TMDB API but is not endorsed or certified by TMDB.*
- **[TVMaze](https://www.tvmaze.com/api):** Episode guest cast metadata provided under TVMaze's API terms (CC BY-SA).
- **[AniList](https://anilist.co/):** Used for optional anime character/metadata lookups.

---

## Roadmap

Planned features and improvements are tracked in [ROADMAP.md](ROADMAP.md).
