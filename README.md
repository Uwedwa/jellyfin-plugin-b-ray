# B-Ray for Jellyfin

![Release](https://img.shields.io/github/v/release/Uwedwa/jellyfin-plugin-b-ray?include_prereleases&sort=semver&label=release)
![.NET 10](https://img.shields.io/badge/.NET-10.0-purple)
![Jellyfin 12.4+](https://img.shields.io/badge/Jellyfin-12.4%2B-00A4DC)
![License: MIT](https://img.shields.io/badge/license-MIT-green)
![Worker Image](https://img.shields.io/badge/worker-ghcr.io%2Fuwedwa%2Fb--ray--worker-0db7ed)

> [!WARNING]
> **Early Access & Requirement:** B-Ray is built and tested against **Jellyfin `12.4.0` (`.NET 10`)**. Older **Jellyfin `10.x` (`10.10` / `10.11`) releases are not supported**, and `12.0–12.3` have not been tested (use **`12.4+`**). It is still in active early access development, and reaching a full v1.0 release may take a long time. That said, **outside of anime**, day-to-day live-action face recognition and music identification are generally working reliably. Configuration schemas and worker APIs may still change between releases—keep your plugin and `b-ray-worker` updated together when upgrading.

> [!NOTE]
> **A quick personal note:** I know the list of caveats below can make it look like there are a lot of downsides, so don't let background pre-scanning scare you off. In normal use, you don't even need pre-scanning—when you pause a movie or episode, results usually show up in **~5 seconds on a GPU worker** (on a **Raspberry Pi 5 CPU**, expect roughly **~1–10 seconds** depending on how many faces are in the frame), so you'll barely notice anything behind the scenes. I only built the `:cuda` GPU worker for people who want to use their GPU—I've only used it twice myself, and while it sped things up significantly both times, my Raspberry Pi 5 usually handles everything I need. Just give it a try! I plan to polish things further, though as a **2nd-year university student**, this is still a **hobby project** that I can only work on in my spare time.

**B-Ray** brings an Amazon Prime Video X-Ray style interactive overlay to Jellyfin. While watching movies or series, it identifies on-screen cast members via facial recognition, detects background music/soundtracks, and enriches episode guest cast metadata—all inside a clean, non-intrusive player overlay.

![B-Ray Overlay Demo](docs/preview.jpg)
*Five cast members recognized at once plus background music identification. Yes, it sounds ridiculous, but that song is genuinely what's playing in this scene.*

---

## Architecture (Plugin ↔ Worker)

B-Ray splits UI/orchestration from heavy AI inference: the **Jellyfin plugin** (`jellyfin-plugin-b-ray`) handles the player overlay, `ffmpeg` frame/audio extraction, caching, and metadata enrichment, while one or more separate **[`b-ray-worker`](https://github.com/Uwedwa/b-ray-worker)** containers run InsightFace/ONNX face recognition and ShazamIO audio fingerprinting.

**How it works:** When you pause a movie or episode, the overlay first checks whether that moment is already cached in a sidecar file (`.xray.json` / `.xray.xml`) and shows it instantly if found. If not, the plugin grabs the exact paused video frame and a short audio clip with `ffmpeg`, then sends them to your `b-ray-worker`. The worker compares any detected faces against cached embeddings of the show/movie's Jellyfin cast portraits (and optionally identifies the background song via `ShazamIO`), returns the matches to Jellyfin, displays them on screen, and saves the result to the cache so the same scene never has to be analyzed twice.

---

## Requirements & Compatibility

| Category | Status | Notes |
| :--- | :--- | :--- |
| **Jellyfin Server** | **12.4+ (`.NET 10`)** | Built & tested on `Jellyfin 12.4.0` (`net10.0`); `10.x` not supported, `12.0–12.3` untested |
| **Jellyfin Web** | ✅ Supported | Requires injecting `<script src="/XRay/client.js"></script>` |
| **Jellyfin Desktop (MPV)** | ✅ Supported | Uses the injected Web UI script (requires a Jellyfin Desktop build compatible with `12.4.x`) |
| **Native Android TV / Swiftfin** | ❌ Not supported | Native apps do not execute injected Web JS overlays |

**Metadata prerequisite:** Face recognition matches frames against actor portraits stored in Jellyfin. Make sure your series/movies already have cast metadata and portraits fetched by your metadata providers (and enable **TMDB** / **TVMaze** if you want fuller cast/guest coverage)—otherwise faces cannot be matched.

---

## Features

- **Real-Time Face Recognition:** Matches on-screen actors against Jellyfin cast portraits (plus optional TMDB/TVMaze metadata) using `b-ray-worker`.
- **Music & Soundtrack Identification:** Samples the current audio window to identify background songs, openings, and OST tracks via `ShazamIO`.
- **Optional TVMaze Guest Cast Lookup:** Enriches TV episodes with guest star appearances from TVMaze (can be disabled in settings).
- **Distributed Multi-Node Workers:** Offload inference to one or more CPU or CUDA `b-ray-worker` containers on your LAN/VPN, optionally routing `live` (pause) and `prescan` (background) roles across machines.
- **Optional Background Pre-Scanning & Sidecar Caching:** Cache results alongside your media (`.xray.json` or `.xray.xml`) for instant lookup during playback.

---

## Privacy & Security

**Face data and video frames stay on your network:**
- **Face embeddings (`.npy`) and video frames never leave your LAN/worker.** All face detection, embedding extraction, and matching happen locally inside your `b-ray-worker` container(s).
- **Audio recognition:** Only a short extracted audio clip (`AudioWindowSeconds`) is sent externally to Shazam via `ShazamIO` when music recognition is enabled.
- **Metadata only:** Optional external requests to TMDB, TVMaze, and AniList are used solely for cast/character metadata and portraits (these queries include the title/ID being looked up).

**Endpoint authorization (Jellyfin plugin API):**
- **Anonymous (`AllowAnonymous`):** `/XRay/client.js` (overlay script) and `/XRay/Portrait/{id}` (cached actor portrait image only—anonymous because browser `<img>` tags cannot send Jellyfin `Authorization` headers; `{id}` is sanitized to `[a-zA-Z0-9_-]` inside the portraits directory to prevent path traversal).
- **Authenticated user (`Authorize`):** `/XRay/Cached` and `/XRay/Analyze`.
- **Admin only (`RequiresElevation`):** `/XRay/TestWorker`, `/XRay/TestNodes`, `/XRay/Status`, `/XRay/Logs`, and `/XRay/Logs/Clear`.

**Securing `b-ray-worker`:**
- **Do not expose `b-ray-worker` directly to the public internet.** Keep it on the same Docker network as Jellyfin, bound to `127.0.0.1` on the same host, or bound to your private LAN/VPN IP on a separate machine.
- Generate a strong bearer token before starting the worker:
  ```bash
  openssl rand -hex 32
  ```
- The worker fails closed when `XRAY_WORKER_TOKEN` is empty.

---

## Known Limitations & Performance

- **Anime Recognition Is Still Immature:** Anime character detection and matching (CCIP + optional `.ass`/`.ssa` speaker hints) are experimental. Side profiles, heavy shading, stylized lighting, and crowded scenes frequently cause missed or inconsistent matches.
- **Pre-Scanning Is Optional:** If you don't want background scanning, set `EnableBackgroundPreScan` to `false` (it defaults to `true` in `PluginConfiguration`) and just pause any movie/episode on demand—results typically arrive in **~5 seconds on a GPU worker**, or **~1–10 seconds on a Raspberry Pi 5 CPU** depending on face count. If you leave full library pre-scanning enabled, **even a relatively small library (`< 1,000` items) can take days—or even weeks—to finish**, especially on CPU-only nodes.
  - Total scan time depends on CPU/GPU tier, disk I/O during `ffmpeg` extraction (HDD/NAS vs SSD), `PreScanDelayMs`, and external `ShazamIO` network latency.
- **Pre-Scan Modes & ETA:**
  - **Strategies (exact config strings):** **`Progressive`** (`15s → 5s → 1s`, *recommended* — fastest coarse library-wide coverage before refining to `1s`), **`TwoPass`** (`20s → 1s`), and **`SceneDetect`** (`Scene-Change + 1s`, experimental `ffmpeg gt(scene)`).
  - **How they relate to the benchmark table:** Later passes **reuse** already-cached timestamps from earlier passes (`GetExistingSidecarBucketsAsync`). So full-depth total scan time is dominated by the **`1s` column**; choosing `Progressive` or `TwoPass` doesn't shorten total time—it just gets coarse results across your whole library much sooner.
  - **Where to start & monitor:** Start or schedule pre-scanning under **Dashboard → Scheduled Tasks**, and watch the live progress/ETA banner at the top of **Dashboard → Plugins → B-Ray**.
  - **ETA caveat:** Fluctuations in face density per scene, disk I/O, live-pause interruptions, and `ShazamIO` latency can make the ETA jump around (especially on long runs). I've worked hard to make it reasonably accurate, so treat it as a rough ballpark rather than an exact countdown.
  - **Reference benchmarks (`buffalo_l`, same test frames — pure inference only):**

    | Device | Test frame | Faces | Time / frame | 45m @ `1s` (2700f) | 45m @ `5s` (540f) | 45m @ `10s` (270f) | 45m @ `15s` (180f) |
    | :--- | :--- | :---: | :---: | :---: | :---: | :---: | :---: |
    | **RTX 5060 Laptop GPU** (`CUDA`) | `t1` (`1280×886`) | 6 | `180.20 ms` | `8.11 min` | `1.62 min` | `0.81 min` | `0.54 min` |
    | **RTX 5060 Laptop GPU** (`CUDA`) | Empty `1080p` | 0 | `17.07 ms` | `0.77 min` | `0.15 min` | `0.08 min` | `0.05 min` |
    | **Raspberry Pi 5** (`CPU`) | `t1` (`1280×886`) | 6 | `8,241.84 ms` | `~6.2 h` | `~1.2 h` | `37.1 min` | `24.7 min` |
    | **Raspberry Pi 5** (`CPU`) | Empty `1080p` | 0 | `452.75 ms` | `20.4 min` | `4.1 min` | `2.0 min` | `1.4 min` |

    *Pure inference only—real-world scans add `ffmpeg` extraction/disk I/O, `PreScanDelayMs`, and `ShazamIO` latency. `t1` is InsightFace's standard single sample frame (`1280×886`, 6 faces). Tested on: **RTX 5060 Laptop GPU** (8 GB VRAM, `CUDAExecutionProvider`, 100 runs) and **Raspberry Pi 5** (4 cores, 16 GB RAM, `CPUExecutionProvider`, default ONNX threads, 10 runs). Typical scenes (0–2 faces) fall between the two rows for each device. The gap between 0 faces and 6 faces comes from per-face alignment/embedding extraction (not batched yet), which is also the clearest future speedup target.*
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

B-Ray does **not** hard-depend on a specific injector plugin—it exposes the overlay script at `/XRay/client.js`. Load it into Jellyfin Web using any of these options:

- **[File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation):** Transform `index.html` at runtime to add `<script src="/XRay/client.js"></script>` before `</body>`.
- **[JavaScript Injector](https://github.com/n00bcodr/Jellyfin-JavaScript-Injector):** Add a custom JS snippet pointing to `/XRay/client.js` (or `const s=document.createElement('script');s.src='/XRay/client.js';document.head.appendChild(s);`).
- **Reverse Proxy (`sub_filter` / HTML rewrite):** Inject `<script src="/XRay/client.js"></script>` before `</body>`. On Nginx, add `proxy_set_header Accept-Encoding "";` so compressed responses are not skipped by `sub_filter`.

Hard-refresh your browser (`Ctrl+Shift+R`) after adding the script.

### 3. Deploy the Companion Worker (`b-ray-worker`)

Pre-built images are published to GHCR—no local build required:
- **CPU (`:latest`):** multi-arch (`linux/amd64` and `linux/arm64`)
- **NVIDIA GPU (`:cuda`):** **`linux/amd64` only**

The InsightFace **`buffalo_l`** weights are **baked into both Docker images at build time**, so live-action face recognition does **not** require downloading models on first startup. The worker `/health` endpoint responds without a bearer token, so Docker healthchecks work out of the box.

> **Version compatibility:** Currently `ghcr.io/uwedwa/b-ray-worker` publishes rolling `:latest` (CPU) and `:cuda` tags (plus semver tags such as `:0.5.1` / `:0.5.1-cuda` on tagged releases). Once you pick a tagged release, **pin to its semver tag** rather than `:latest` / `:cuda` to avoid mismatches after updates.

> **Running Jellyfin in Docker?** Put `b-ray-worker` on the **same Docker Compose network** as Jellyfin. You don't need to publish any host `ports:`—just set **`WorkerUrl`** to `http://b-ray-worker:8765` and **`JellyfinInternalUrl`** to `http://jellyfin:8096` (never `localhost` / `127.0.0.1`). Find your Jellyfin network name with `docker network ls`:
>
> ```yaml
> services:
>   b-ray-worker:
>     # ...same service settings as below (omit ports)...
>     networks: [jellyfin_net]
>
> networks:
>   jellyfin_net:
>     external: true # Replace with the network name from `docker network ls`
> ```
>
> **Running Jellyfin natively (not in Docker)?** Bind `127.0.0.1:8790:8765` on the same host, or `<LAN_IP>:8790:8765` when the worker runs on a separate machine on your private LAN/VPN.

#### Docker Compose — CPU (`docker compose up -d`)

```yaml
services:
  b-ray-worker:
    image: ghcr.io/uwedwa/b-ray-worker:latest
    container_name: b-ray-worker
    restart: unless-stopped
    ports:
      - "127.0.0.1:8790:8765" # Omit if Jellyfin shares this Docker network
    environment:
      - XRAY_WORKER_TOKEN=replace-with-output-of-openssl-rand-hex-32
    volumes:
      - ./cache:/app/cache
    healthcheck:
      test: ["CMD", "python3", "-c", "import urllib.request; urllib.request.urlopen('http://127.0.0.1:8765/health')"]
      interval: 30s
      timeout: 5s
      retries: 3
```

#### Docker Compose — NVIDIA GPU (CUDA)

Requires the NVIDIA Container Toolkit. Actual speed depends on your GPU tier, disk speed, and `PreScanDelayMs`.

```yaml
services:
  b-ray-worker:
    image: ghcr.io/uwedwa/b-ray-worker:cuda
    container_name: b-ray-worker
    restart: unless-stopped
    ports:
      - "127.0.0.1:8790:8765" # Omit if Jellyfin shares this Docker network
    environment:
      - XRAY_WORKER_TOKEN=replace-with-output-of-openssl-rand-hex-32
    volumes:
      - ./cache:/app/cache
    deploy:
      resources:
        reservations:
          devices:
            - driver: nvidia
              count: all
              capabilities: [gpu]
    healthcheck:
      test: ["CMD", "python3", "-c", "import urllib.request; urllib.request.urlopen('http://127.0.0.1:8765/health')"]
      interval: 30s
      timeout: 5s
      retries: 3
```

#### Docker Run (CPU / CUDA)

```bash
# CPU
docker run -d \
  --name b-ray-worker \
  --restart unless-stopped \
  -p 127.0.0.1:8790:8765 \
  -e XRAY_WORKER_TOKEN=replace-with-output-of-openssl-rand-hex-32 \
  -v "$PWD/cache:/app/cache" \
  ghcr.io/uwedwa/b-ray-worker:latest

# NVIDIA GPU (CUDA)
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
| **Jellyfin Internal URL** (`JellyfinInternalUrl`) | `http://localhost:8096` | Internal URL workers use to fetch actor portraits and metadata from Jellyfin (use `http://jellyfin:8096` on a shared Docker network, or your LAN IP on a separate host). |
| **TMDB API Key** (`TmdbApiKey`) | *(empty)* | Optional TMDB v3 API key to improve character matching and supplement missing cast/guest metadata. |
| **Enable Face Recognition** (`EnableFaceRecognition`) | `true` | Enables actor face matching via connected worker node(s). |
| **Enable Music Recognition** (`EnableMusicRecognition`) | `true` | Enables audio fingerprinting via `ShazamIO`. |
| **Enable TVMaze Guest Cast** (`EnableTvMazeGuestCast`) | `true` | Queries TVMaze for episode guest stars. Disable to avoid external TVMaze lookups. |
| **Audio Window (Seconds)** (`AudioWindowSeconds`) | `12` | Audio sample duration (seconds) sent for music identification. |
| **Cache Bucket (Seconds)** (`CacheBucketSeconds`) | `2` | Buckets timestamps so repeated seeks hit cached entries. |
| **Save Sidecar Files** (`SaveSidecarFiles`) | `true` | Persists results next to media files. If your media library is **read-only**, disable this or ensure Jellyfin has write permission; otherwise sidecar writes fail and results won't persist across restarts. |
| **Sidecar Format** (`SidecarFormat`) | `json` | Sidecar output format: `json` (`.xray.json`) or `xml` (`.xray.xml`). |
| **Enable Background Pre-Scan** (`EnableBackgroundPreScan`) | `true` | Enables the scheduled background pre-scan task. Set to `false` if you prefer on-demand pause analysis only. |
| **Pre-Scan Strategy** (`PreScanStrategy`) | `Progressive` | Exact XML/config values: **`Progressive`** (`15s → 5s → 1s`, *recommended*), **`TwoPass`** (`20s → 1s`), or **`SceneDetect`** (`Scene-Change + 1s`, experimental). |
| **Scene Change Threshold** (`SceneChangeThreshold`) | `0.3` | Sensitivity (`0.1`–`0.9`). Used **only** by the **`SceneDetect`** strategy; lower detects more cuts. |
| **Pre-Scan Step (Seconds)** (`PreScanStepSeconds`) | `20` | Coarse Pass 1 step in seconds (min `5`). Used by **`TwoPass`**, and as a fallback in **`SceneDetect`** if no scene cuts are found. |
| **Pre-Scan Delay (ms)** (`PreScanDelayMs`) | `1500` | Cooldown between worker calls during pre-scans to avoid saturating CPU/GPU/disk I/O. |
| **Persistent Log Retention** (`LogRetentionHours`) | `24` | Disk log retention (`24`, `72`, `168` hours, or `0` to disable). |

### Tab 2: Worker Nodes

> **Single worker setup?** Configure only **Primary Worker URL** and **Primary Worker Token**, and leave **`EnableLocalNode` set to `false`**. Only enable **Local Node** / **Remote Nodes** when splitting work across multiple worker entries.

| Setting | Default | Description |
| :--- | :--- | :--- |
| **Primary Worker URL** (`WorkerUrl`) | `http://localhost:8790` | Base URL of your main `b-ray-worker` container (`http://b-ray-worker:8765` on a shared Docker network). |
| **Primary Worker Token** (`WorkerToken`) | *(empty)* | Bearer token matching `XRAY_WORKER_TOKEN` on the worker. |
| **Enable Local Node** (`EnableLocalNode`) | `false` | Adds a separate local/primary entry to the multi-node pool. Keep `false` for single-worker setups. |
| **Local Node URL / Token** | *(empty)* | Endpoint and bearer token for the local pool entry. |
| **Local Node Workers** (`LocalNodeWorkers`) | `1` | Max concurrent jobs (`1–32`) for the local node. |
| **Local Node Role** (`LocalNodeRole`) | `all` | Task routing: `all` (Live + Pre-Scan), `live` (Live Only), or `prescan` (Pre-Scan Only). |
| **Remote Nodes** (`RemoteNodes`) | `[]` | Additional worker nodes (LAN/VPN). Each node supports **URL**, **Token**, **Workers** (`1–32`), and **Role** (`all`, `live`, `prescan`). |

---

## Cache & Data Cleanup

| Data | Location | How to clear |
| :--- | :--- | :--- |
| **Face embeddings (`.npy`) & worker cache** | Worker volume `/app/cache` (`$PWD/cache` on host) | Stop the worker and delete files inside `./cache` (embeddings rebuild automatically on next scan). |
| **Scene analysis sidecars** | Next to your media files (`.xray.json` / `.xray.xml`) | Delete the matching `.xray.json` / `.xray.xml` file(s) to force re-analysis. |
| **Persistent plugin logs** | Jellyfin plugin data directory (`bray-logs.jsonl`) | Set `LogRetentionHours` to `0` or remove `bray-logs.jsonl`. |

---

## Troubleshooting

- **Worker unreachable / `401 Unauthorized`:** If Jellyfin runs in Docker, remember `127.0.0.1` inside the Jellyfin container is **not** your host—put both containers on the same Docker network and use `http://b-ray-worker:8765`. Otherwise verify `GET http://<worker-ip>:8790/health` and confirm `WorkerToken` matches `XRAY_WORKER_TOKEN`.
- **Overlay does not appear when pausing:** Verify `<script src="/XRay/client.js"></script>` is actually injected into Jellyfin Web (via File Transformation, JavaScript Injector, or reverse proxy) and remember native Android TV / Swiftfin apps are not supported. Hard-refresh (`Ctrl+Shift+R`) after updates.
- **No faces detected:** Ensure your media has cast metadata and portraits in Jellyfin, and that `JellyfinInternalUrl` is reachable **from the worker container** (do not leave `localhost` if the worker runs on another machine or Docker container).
- **Music never matches:** Check that the worker has outbound internet access for `ShazamIO` and that `EnableMusicRecognition` is enabled.

---

## Third-Party Credits & Licenses

The **B-Ray** plugin source code is licensed under **[MIT](LICENSE)**. Third-party models, libraries, and data providers carry their own separate terms:

- **[InsightFace](https://github.com/deepinsight/insightface) (`buffalo_l`):** Pretrained face recognition models are governed by InsightFace's own license (including non-commercial research restrictions). Review upstream licensing before any commercial use.
- **CCIP (Anime Character Recognition, [`deepghs/imgutils`](https://github.com/deepghs/imgutils)):** Pretrained anime character embedding models carry their own upstream license terms. Review before any commercial or redistributed use.
- **[ShazamIO](https://github.com/shazamio/ShazamIO):** Unofficial asynchronous Python client used for audio fingerprinting.
- **[TMDB](https://www.themoviedb.org/):** *This product uses the TMDB API but is not endorsed or certified by TMDB.*
- **[TVMaze](https://www.tvmaze.com/api):** Episode guest cast metadata provided under TVMaze's API terms (CC BY-SA).
- **[AniList](https://anilist.co/):** Used for optional anime character/metadata lookups.

---

## Roadmap

Planned features and improvements are tracked in [ROADMAP.md](ROADMAP.md).
