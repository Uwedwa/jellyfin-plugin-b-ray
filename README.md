# B-Ray for Jellyfin

> [!WARNING]
> **Early Access:** B-Ray is currently in active early access development. Features, configuration schemas, and worker APIs may evolve between releases.
>
> **Known Limitations:**
> - **Anime Recognition Is Still Immature:** Anime character detection and matching (CCIP + optional `.ass`/`.ssa` speaker hints) are experimental and not yet mature. Side profiles, heavy shading, stylized lighting, and crowded scenes can lead to missed or inaccurate matches.
> - **Background Pre-Scanning Is Slow on Large/Medium Libraries:** Even on relatively small libraries (`< 1,000` items), running a full background pre-scan—especially on CPU-only workers or with I/O-friendly `PreScanDelayMs` delays—can take **days or even weeks** to finish. An NVIDIA GPU worker (`:cuda`) is strongly recommended if you want faster library-wide scanning.

**B-Ray** brings an Amazon Prime Video X-Ray style interactive overlay to Jellyfin. While watching movies or series, B-Ray identifies on-screen actors via facial recognition, detects background music/soundtracks, and fetches episode guest cast metadata—displaying everything in a clean, non-intrusive player overlay.

![B-Ray Overlay Demo](docs/preview.jpg)
*Yes, it sounds ridiculous, but that song is genuinely what's playing in this scene.*

---

## Features

- **Real-Time Face Recognition:** Matches actors on screen against Jellyfin cast photos (and TMDB/TVMaze metadata) using `b-ray-worker`.
- **Music & Soundtrack Identification:** Samples the current audio window to identify background songs, openings, and OST tracks.
- **Optional TVMaze Guest Cast Lookup:** Automatically enriches TV episodes with guest star appearances from TVMaze (can be toggled off in settings).
- **Distributed Worker Architecture:** Offload heavy AI inference (ONNX/InsightFace + audio fingerprinting) to one or more `b-ray-worker` containers on your LAN or remote GPU machines.
- **Background Pre-Scanning & Sidecar Caching:** Pre-scan media using scene-change detection or fixed intervals and save results as sidecar files for instant playback lookup.

---

## Quick Start

### 1. Install the Plugin in Jellyfin (1-Click Repository)

1. Open your **Jellyfin Dashboard** → **Plugins** → **Repositories**.
2. Click **+** (Add) and enter:
   - **Repository Name:** `B-Ray`
   - **Repository URL:** `https://raw.githubusercontent.com/Uwedwa/jellyfin-plugin-b-ray/main/manifest.json`
3. Go to **Catalog**, find **B-Ray**, and click **Install**.
4. Restart Jellyfin.

### 2. Deploy the Companion Worker (`b-ray-worker`)

B-Ray requires at least one running instance of [`b-ray-worker`](https://github.com/Uwedwa/b-ray-worker). You can run it with a single command using the pre-built multi-arch image (`linux/amd64` and `linux/arm64`)—no local build required.

#### Using Docker Compose (`docker compose up -d`)

Create a `docker-compose.yml`:

```yaml
services:
  b-ray-worker:
    image: ghcr.io/uwedwa/b-ray-worker:latest
    container_name: b-ray-worker
    restart: unless-stopped
    ports:
      - "8790:8765"
    environment:
      - XRAY_WORKER_TOKEN=change-this-to-a-strong-token
    volumes:
      - ./cache:/app/cache
```

Start the worker:

```bash
docker compose up -d
```

#### Using Docker Run

```bash
docker run -d \
  --name b-ray-worker \
  --restart unless-stopped \
  -p 8790:8765 \
  -e XRAY_WORKER_TOKEN=change-this-to-a-strong-token \
  -v ./cache:/app/cache \
  ghcr.io/uwedwa/b-ray-worker:latest
```

#### NVIDIA GPU (CUDA) Support

For machines with an NVIDIA GPU (requires NVIDIA Container Toolkit), use the `:cuda` image tag for ~15–20ms inference per frame:

```bash
docker run -d \
  --name b-ray-worker \
  --restart unless-stopped \
  --gpus all \
  -p 8790:8765 \
  -e XRAY_WORKER_TOKEN=change-this-to-a-strong-token \
  -v ./cache:/app/cache \
  ghcr.io/uwedwa/b-ray-worker:cuda
```

---

## Configuration Reference

The B-Ray plugin settings page in Jellyfin is organized into **two tabs**:

### Tab 1: General & Recognition

| Setting | Default | Description |
| :--- | :--- | :--- |
| **Enable B-Ray** (`Enabled`) | `true` | Master toggle to enable or disable the B-Ray overlay and recognition endpoints across Jellyfin. |
| **Jellyfin Internal URL** (`JellyfinInternalUrl`) | `http://localhost:8096` | Internal URL (e.g., `http://192.168.1.50:8096`) that remote `b-ray-worker` nodes use to download actor headshots and item metadata directly from your Jellyfin server. |
| **TMDB API Key** (`TmdbApiKey`) | *(empty)* | Optional TMDB v3 API key. Improves character name matching and provides fallback cast/guest metadata when local Jellyfin metadata is incomplete. |
| **Enable Face Recognition** (`EnableFaceRecognition`) | `true` | Enables actor facial recognition on video frames via the connected worker node(s). |
| **Enable Music Recognition** (`EnableMusicRecognition`) | `true` | Enables audio fingerprinting/identification for background music and soundtracks. |
| **Enable TVMaze Guest Cast** (`EnableTvMazeGuestCast`) | `true` | Queries TVMaze for episode-specific guest stars. Disable this if you want purely local/TMDB metadata or want to avoid external TVMaze API calls. |
| **Audio Window (Seconds)** (`AudioWindowSeconds`) | `8` | Length of the audio clip (in seconds) extracted around the current timestamp for music recognition. |
| **Cache Bucket (Seconds)** (`CacheBucketSeconds`) | `5` | Groups recognition queries into time buckets (e.g., 5-second windows) so repeated seeks or multiple viewers hit cached results instead of re-running inference. |
| **Save Sidecar Files** (`SaveSidecarFiles`) | `true` | Persists recognized cast and music timelines alongside your media files so previously scanned episodes/movies load instantaneously. |
| **Sidecar Format** (`SidecarFormat`) | `json` | Output format for saved X-Ray sidecar files. |
| **Enable Background Pre-Scan** (`EnableBackgroundPreScan`) | `false` | Allows Jellyfin scheduled/background tasks to pre-scan library items ahead of playback. |
| **Pre-Scan Strategy** (`PreScanStrategy`) | `scene` | Frame sampling mode during background pre-scans: `scene` (extracts frames at scene cuts for accuracy and efficiency) or `fixed` (samples at fixed time intervals). |
| **Scene Change Threshold** (`SceneChangeThreshold`) | `0.3` | Sensitivity threshold (`0.1`–`0.9`) for scene-cut detection when `PreScanStrategy` is set to `scene`. Lower values detect more cuts; higher values only trigger on major scene transitions. |
| **Pre-Scan Step (Seconds)** (`PreScanStepSeconds`) | `10` | Interval in seconds between sampled frames when using `fixed` interval scanning (or as a fallback ceiling). |
| **Pre-Scan Delay (ms)** (`PreScanDelayMs`) | `250` | Pause in milliseconds between worker requests during background pre-scans to prevent saturating CPU/GPU resources during active streams. |
| **Persistent Log Retention** (`LogRetentionHours`) | `24` | How long B-Ray retains pre-scan and worker event logs on disk (`24` Hours, `72` Hours, `168` Hours / 7 Days, or `0` to disable). |

---

### Tab 2: Worker Nodes

B-Ray supports a primary worker plus optional local and remote worker nodes for parallel processing or role specialization.

| Setting | Default | Description |
| :--- | :--- | :--- |
| **Primary Worker URL** (`WorkerUrl`) | `http://localhost:8790` | Base URL of your main `b-ray-worker` instance (e.g., `http://192.168.1.50:8790`). |
| **Primary Worker Token** (`WorkerToken`) | *(empty)* | Authentication bearer token matching the `XRAY_WORKER_TOKEN` environment variable on the worker container. |
| **Enable Local Node** (`EnableLocalNode`) | `false` | Registers a dedicated local/primary worker node entry inside the multi-node scheduler pool. |
| **Local Node URL** (`LocalNodeUrl`) | *(empty)* | Endpoint URL for the local node (e.g., `http://127.0.0.1:8790`). |
| **Local Node Token** (`LocalNodeToken`) | *(empty)* | Auth token for the local node. |
| **Local Node Workers** (`LocalNodeWorkers`) | `1` | Maximum concurrent jobs (`1–32`) the plugin will dispatch to the local node. |
| **Local Node Role** (`LocalNodeRole`) | `all` | Task specialization for the local node (`all`, `face`, or `music`). |
| **Remote Nodes** (`RemoteNodes`) | `[]` | Additional worker nodes (e.g., a gaming PC or GPU server on your LAN/VPN). Each entry defines a **URL**, **Token**, **Workers** (`1–32` concurrency), and **Role** (`all`, `face`, `music`) so face recognition and music recognition can be routed to different machines. |

---

## Roadmap

Planned features and upcoming improvements are tracked in [ROADMAP.md](ROADMAP.md).
