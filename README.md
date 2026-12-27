# B-Ray for Jellyfin

**Pause. See who's on screen.** A Prime Video X-Ray style overlay for Jellyfin that shows the cast in the scene and the song that's playing.

[![Release](https://img.shields.io/github/v/release/Uwedwa/jellyfin-plugin-b-ray?include_prereleases&sort=semver&style=flat-square&label=Release&color=4c1)](https://github.com/Uwedwa/jellyfin-plugin-b-ray/releases)
[![CI Build](https://img.shields.io/github/actions/workflow/status/Uwedwa/jellyfin-plugin-b-ray/ci.yml?branch=main&style=flat-square&label=CI)](https://github.com/Uwedwa/jellyfin-plugin-b-ray/actions/workflows/ci.yml)
[![Downloads](https://img.shields.io/github/downloads/Uwedwa/jellyfin-plugin-b-ray/total?style=flat-square&label=Downloads&color=007ec6)](https://github.com/Uwedwa/jellyfin-plugin-b-ray/releases)
![Jellyfin](https://img.shields.io/badge/Jellyfin-10.10%E2%80%9312.0%2B-00A4DC?style=flat-square)
[![License](https://img.shields.io/github/license/Uwedwa/jellyfin-plugin-b-ray?style=flat-square&label=License&color=007ec6)](LICENSE)
[![Ask DeepWiki](https://img.shields.io/badge/DeepWiki-Ask-007ec6?style=flat-square)](https://deepwiki.com/Uwedwa/jellyfin-plugin-b-ray)

![B-Ray pause overlay with five recognized cast members and the current song](docs/preview.jpg)

## Features

- **Face recognition** matched against your Jellyfin cast portraits (CPU or NVIDIA CUDA)
- **Music identification** for the paused scene (`ShazamIO`, `AudD`, `ACRCloud`, or disabled)
- **Guest cast metadata** for TV episodes (optional TVMaze lookup)
- **Instant repeat lookups** thanks to `.xray.json` sidecar caching
- **Optional pre-scanning** with watch priority and **per-library include/exclude filters**
- **Unknown Faces discovery pool** — clusters unmatched faces with title/timestamp filter, **6s silent Clip / Frame lightbox preview** (no Continue Watching pollution), live actor autocomplete, clickable closest-match hint, and reason-aware `.npy` / `ignored_faces.npy` handling
- **Smart frame-skip optimization** (`dHash`) & low-confidence verification hints
- **Self-learning audit history & rollback** — inspect or roll back recently learned `.npy` embeddings (base ref always preserved)
- **Anime character recognition** *(dedicated anime mode with CCIP, experimental)*
- **Dashboard Worker Installer** — one-click Docker/Compose/PowerShell/Bash generator or **RAM-only SSH auto-deploy** (credentials never saved)

Typical live results: ~5 s on a GPU worker, ~1–10 s on a Raspberry Pi 5 CPU, depending on the number of faces.

> [!WARNING]
> **Early access.** Worker APIs may change between releases, so update the plugin and `b-ray-worker` together.

## Compatibility

| | Supported |
| :--- | :--- |
| Jellyfin Server 12.0+ (`net10.0`) | ✅ *(tested on 12.4)* |
| Jellyfin Server 10.11 (`net9.0`) | ✅ *(tested on 10.11)* |
| Jellyfin Server 10.10 (`net8.0`) | ✅ *(tested on 10.10.7)* |
| Jellyfin Web | ✅ |
| Jellyfin Desktop (MPV) | ✅ |
| Android TV, Swiftfin | ❌ *(native players do not run Web/JS overlays)* |

You also need cast metadata and portraits in Jellyfin. Without them, faces cannot be matched.

## Quick Start

### 1. Start the worker

Generate a token:

```bash
openssl rand -hex 32
```

Save this as `compose.yml` and run `docker compose up -d`:

```yaml
services:
  b-ray-worker:
    image: ghcr.io/uwedwa/b-ray-worker:latest  # pin a semver tag (e.g. :0.8.8) once it works
    restart: unless-stopped
    ports:
      - "127.0.0.1:8790:8765"
    environment:
      - XRAY_WORKER_TOKEN=paste-your-token-here
      - FACE_MODEL=choose-a-model  # e.g. buffalo_l, buffalo_s, buffalo_sc, or antelopev2
      - SELF_LEARN_ENABLED=true
      - ALLOWED_INTERNAL_IMAGE_HOSTS=192.168.1.50  # replace with your Jellyfin server LAN IP
    volumes:
      - ./cache:/app/cache
      - ./insightface:/app/.insightface
```

This setup is for Jellyfin running natively on the same machine. If Jellyfin runs in Docker, or you want the NVIDIA GPU image, see [Docker Setup](docs/docker.md).

### 2. Install the plugin

1. Go to **Dashboard → Plugins → Repositories** and add:
   ```
   https://raw.githubusercontent.com/Uwedwa/jellyfin-plugin-b-ray/main/manifest.json
   ```
2. Install **B-Ray** from the catalog and restart Jellyfin.
3. In the B-Ray settings (**Worker Nodes** tab), set:
   - **Primary Worker URL:** `http://127.0.0.1:8790` (for the setup above)
   - **Primary Worker Token:** the token from step 1
   - **Jellyfin Internal URL:** `http://<your-server-LAN-IP>:8096`. Because the worker runs in a container, `localhost` points to the container itself.
   - *(Tip: You can also use the built-in **Quick Install Worker** card to generate commands/scripts or auto-deploy to a local/remote Linux host via **RAM-only SSH**.)*

### 3. Load the overlay script

Use [File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation) *(recommended)* to add this to Jellyfin Web:

```html
<script src="/XRay/client.js"></script>
```

Alternatively, enable **Built-in Web Script Injection** in B-Ray settings. Then hard-refresh (`Ctrl+Shift+R`) and pause something.

## Using the Overlay

| Action | Result |
| :--- | :--- |
| Pause | Open the overlay |
| **All ›** | Show the full cast |
| **↻** | Re-scan the current second |
| Hover or click the sleeve (bottom right) | Slide out the poster and disc |
| Click empty space | Resume playback |

## How It Works

```mermaid
flowchart LR
    A[You pause] --> B{Cached?}
    B -- Yes --> E[Show overlay]
    B -- No --> C[Plugin grabs frame + audio with ffmpeg]
    C --> D[b-ray-worker matches faces and music]
    D --> F[Save to .xray.json]
    F --> E
```

## Privacy

- Video frames and face embeddings stay between your server and your workers.
- **Self-learning (`SELF_LEARN_ENABLED=true` by default):** High-confidence face matches can append extra reference angles (up to 5 per actor) to the local `.npy` cache on your worker. Set `SELF_LEARN_ENABLED=false` to keep embeddings read-only.
- With music recognition on, a short audio clip is sent to an external service: Shazam (via the unofficial `ShazamIO` client) by default, or **AudD** / **ACRCloud** if configured on the worker.
- Metadata lookups to TMDB, TVMaze, and AniList include the title or ID being looked up.
- Optional **SSH Auto-Deploy** keeps passwords/private keys strictly in RAM for a single request — never written to config, disk, or logs.
- **Never expose the worker to the public internet.**

Details: [Privacy & Security](docs/privacy-security.md)

## Documentation

| Guide | Contents |
| :--- | :--- |
| [Docker Setup](docs/docker.md) | CPU and CUDA Compose examples, networking, model volumes, image tags |
| [Configuration](docs/configuration.md) | All settings and defaults |
| [Pre-Scan & Benchmarks](docs/pre-scan.md) | Strategies and performance |
| [Privacy & Security](docs/privacy-security.md) | Data flow, endpoint auth, SSRF pinning, RAM-only SSH deploy |
| [Troubleshooting](docs/troubleshooting.md) | Common problems and how to collect logs |
| [Roadmap](ROADMAP.md) | Planned features |

## About

B-Ray is a hobby project maintained by a university student in spare time. Bug reports and PRs are welcome in [Issues](https://github.com/Uwedwa/jellyfin-plugin-b-ray/issues).

## Credits & Licenses

The plugin source code is [MIT](LICENSE) licensed. Third-party components have their own terms:

- [InsightFace](https://github.com/deepinsight/insightface) `buffalo_l` *(recommended default; upstream weights are licensed for **non-commercial research only**. You can select any supported `FACE_MODEL` such as `buffalo_s`, `buffalo_sc`, or `antelopev2`.)*
- [CCIP / deepghs imgutils](https://github.com/deepghs/imgutils) anime character models
- [ShazamIO](https://github.com/shazamio/ShazamIO), an unofficial Shazam client
- [SSH.NET](https://github.com/sshnet/SSH.NET) for optional RAM-only remote worker deployment
- [TMDB](https://www.themoviedb.org/): *This product uses the TMDB API but is not endorsed or certified by TMDB.*
- [TVMaze](https://www.tvmaze.com/api) episode guest cast data (CC BY-SA)
- [AniList](https://anilist.co/) optional anime metadata
