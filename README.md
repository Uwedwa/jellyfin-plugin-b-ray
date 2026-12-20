# B-Ray for Jellyfin

![Version](https://img.shields.io/badge/version-0.5.1-blue)
![.NET 10](https://img.shields.io/badge/.NET-10.0-purple)
![License: MIT](https://img.shields.io/badge/license-MIT-green)
![Worker Image](https://img.shields.io/badge/worker-ghcr.io%2Fuwedwa%2Fb--ray--worker-0db7ed)

> [!WARNING]
> **Early Access:** B-Ray is still in active early access development, and reaching a full v1.0 release may take a long time. That said, **outside of anime**, day-to-day live-action face recognition and music identification are generally working reliably. Configuration schemas and worker APIs may still change between releases.

**B-Ray** brings an Amazon Prime Video X-Ray style interactive overlay to Jellyfin. While watching movies or series, it identifies on-screen cast members via facial recognition, detects background music/soundtracks, and enriches episode guest cast metadata—all inside a clean, non-intrusive player overlay.

![B-Ray Overlay Demo](docs/preview.jpg)
*Five cast members recognized at once plus background music identification. Yes, it sounds ridiculous, but that song is genuinely what's playing in this scene.*

---

## Architecture (Plugin ↔ Worker)

B-Ray splits UI/orchestration from heavy AI inference: the **Jellyfin plugin** (`jellyfin-plugin-b-ray`) handles the player overlay, `ffmpeg` frame/audio extraction, caching, and metadata enrichment, while one or more separate **[`b-ray-worker`](https://github.com/Uwedwa/b-ray-worker)** containers run InsightFace/ONNX face recognition and ShazamIO audio fingerprinting.

---

## Compatibility

| Category | Status | Notes |
| :--- | :--- | :--- |
| **Jellyfin Server** | `.NET 10` (`10.11+`) | Built against `net10.0` Jellyfin server assemblies |
| **Jellyfin Web** | ✅ Supported | Requires **JavaScript Injector** plugin |
| **Jellyfin Desktop (MPV)** | ✅ Supported | Requires **JavaScript Injector** plugin |
| **Native Android TV / Swiftfin** | ❌ Not supported | Native apps do not execute injected Web JS overlays |

---

## Features

- **Real-Time Face Recognition:** Matches on-screen actors against Jellyfin cast portraits (plus optional TMDB/TVMaze metadata) using `b-ray-worker`.
- **Music & Soundtrack Identification:** Samples the current audio window to identify background songs, openings, and OST tracks via `ShazamIO`.
- **Optional TVMaze Guest Cast Lookup:** Enriches TV episodes with guest star appearances from TVMaze (can be disabled in settings).
- **Distributed Multi-Node Workers:** Offload inference to one or more CPU or CUDA `b-ray-worker` containers on your LAN/VPN, optionally splitting `face` and `music` roles across machines.
- **Optional Background Pre-Scanning & Sidecar Caching:** Cache results alongside your media (`.xray.json` or `.xray.xml`) for instant lookup during playback.

---

## Privacy & Security

**Your media and biometric data stay on your network:**
- **Face embeddings (`.npy`) and video frames never leave your LAN/worker.** All face detection, embedding extraction, and matching happen locally inside your `b-ray-worker` container(s).
- **Audio recognition:** Only a short extracted audio clip (`AudioWindowSeconds`) is sent externally to Shazam via `ShazamIO` when music recognition is enabled.
- **Metadata only:** Optional external requests to TMDB, TVMaze, and AniList are used solely for cast/character metadata and portraits.

**Securing `b-ray-worker`:**
- **Do not expose `b-ray-worker` directly to the public internet.** Keep it on your private LAN, behind Tailscale/WireGuard, or behind a properly protected reverse proxy.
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
4. Make sure the **JavaScript Injector** plugin is installed so `/XRay/client.js` loads in Jellyfin Web / Desktop.

### 2. Deploy the Companion Worker (`b-ray-worker`)

Pre-built multi-arch images (`linux/amd64` and `linux/arm64`) are published to GHCR—no local build required.

#### Docker Compose (`docker compose up -d`)

```yaml
services:
  b-ray-worker:
    image: ghcr.io/uwedwa/b-ray-worker:latest
    container_name: b-ray-worker
    restart: unless-stopped
    ports:
      - "8790:8765"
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
  -p 8790:8765 \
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
  -p 8790:8765 \
  -e XRAY_WORKER_TOKEN=replace-with-output-of-openssl-rand-hex-32 \
  -v "$PWD/cache:/app/cache" \
  ghcr.io/uwedwa/b-ray-worker:cuda
```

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

## Troubleshooting

- **Worker unreachable / `401 Unauthorized`:** Confirm `b-ray-worker` is running (`GET http://<worker-ip>:8790/health`), reachable from the Jellyfin container/host, and that `WorkerToken` matches `XRAY_WORKER_TOKEN` exactly.
- **Overlay does not appear when pausing:** Verify the **JavaScript Injector** plugin is installed and enabled, and remember native Android TV / Swiftfin apps are not supported (test in Jellyfin Web or Jellyfin Desktop). Hard-refresh the Web client (`Ctrl+Shift+R`) after updates.
- **No faces detected:** Ensure `JellyfinInternalUrl` is reachable **from the worker container** (do not leave `localhost` if the worker runs on another machine or Docker network) so it can download cast portraits.
- **Music never matches:** Check that the worker has outbound internet access for `ShazamIO` and that `EnableMusicRecognition` is enabled.

---

## License & Roadmap

- **License:** [MIT](LICENSE)
- **Roadmap:** Planned features and improvements are tracked in [ROADMAP.md](ROADMAP.md).
