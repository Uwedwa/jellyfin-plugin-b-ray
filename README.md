# B-Ray for Jellyfin

![Release](https://img.shields.io/github/v/release/Uwedwa/jellyfin-plugin-b-ray?include_prereleases&sort=semver&label=release)
![CI Build](https://github.com/Uwedwa/jellyfin-plugin-b-ray/actions/workflows/ci.yml/badge.svg)
![.NET 10](https://img.shields.io/badge/.NET-10.0-purple)
![Jellyfin 12.4+](https://img.shields.io/badge/Jellyfin-12.4%2B-00A4DC)
![License: MIT](https://img.shields.io/badge/license-MIT-green)
![Worker Image](https://img.shields.io/badge/worker-ghcr.io%2Fuwedwa%2Fb--ray--worker-0db7ed)

> [!WARNING]
> **Early Access & Requirement:** B-Ray requires **Jellyfin `12.4+` (`.NET 10`)** (`10.x` is not supported; `12.0–12.3` untested). Reaching v1.0 may take a long time, and worker APIs may change between releases—keep the plugin and `b-ray-worker` updated together. Outside of anime (which is still experimental), live-action face recognition and music identification generally work reliably.

> [!NOTE]
> **A quick personal note:** Don't let pre-scanning scare you off—in normal use, pausing a movie or episode usually shows results in **~5 seconds on a GPU worker** (or **~1–10 seconds on a Raspberry Pi 5 CPU** depending on face count). I've been using it non-stop for the past **2 weeks**, and so far it hasn't given me a single wrong match (**except anime—that part is still my source of shame for now**). I only built the `:cuda` GPU worker for people who want to use their GPU; I've used it twice myself, and while it sped things up a lot, my Raspberry Pi 5 usually handles everything I need. As a **2nd-year university student**, this is a **hobby project** I maintain in my spare time.

**B-Ray** brings an Amazon Prime Video X-Ray style pause overlay to Jellyfin—identifying on-screen cast members via facial recognition, detecting background music via `ShazamIO` *(unofficial client; a more permanent alternative is actively being explored)*, and enriching episode guest cast metadata.

![B-Ray Overlay Demo](docs/preview.jpg)
*Five cast members recognized at once plus background music identification. Yes, it sounds ridiculous, but that song is genuinely what's playing in this scene.*

## How It Works

When you pause a movie or episode, B-Ray checks whether that moment is already cached in a `.xray.json` sidecar file and shows it instantly if found. Otherwise, the plugin extracts the paused frame and a short audio clip via `ffmpeg`, sends them to your **[`b-ray-worker`](https://github.com/Uwedwa/b-ray-worker)** container to match faces against Jellyfin cast portraits (and optionally identify music), displays the matches on screen, and caches the result so the same scene is never analyzed twice.

## Requirements

- **Jellyfin Server `12.4+` (`.NET 10`)** and a running **`b-ray-worker`** container.
- **Jellyfin Web** or **Jellyfin Desktop (MPV compatible with `12.4.x`)** with `/XRay/client.js` injected. Native Android TV / Swiftfin apps are not supported.
- **Cast metadata & portraits** already populated in Jellyfin (otherwise faces cannot be matched).

## Quick Start

1. **Install the plugin:** In **Dashboard → Plugins → Repositories**, add `https://raw.githubusercontent.com/Uwedwa/jellyfin-plugin-b-ray/main/manifest.json`, install **B-Ray** from Catalog, and restart Jellyfin.
2. **Inject `/XRay/client.js`:** Recommended: use **[File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation)** to load `<script src="/XRay/client.js"></script>` into Jellyfin Web. *(Alternatively, enable **Built-in Web Script Injection** in B-Ray settings — off by default; injects the script tag into `/web/index.html` in memory without modifying files on disk.)* Hard-refresh (`Ctrl+Shift+R`).
3. **Deploy `b-ray-worker`:** Follow **[docs/docker.md](docs/docker.md)** for Docker Compose (CPU / CUDA), network setup, and `WorkerUrl` / token configuration.

**Using it:** Pause any movie or episode to open the overlay, click **`All ›`** for the full cast list, hover/click the bottom-right **Collector Sleeve** to slide the poster open and swap the spinning disc in front/underneath, click **`↻`** to re-scan the exact second, or click empty space to resume playback.

## What's New in `v0.6.x`

- **Built-in Web Script Injection (Optional, Off by Default):** Toggleable in-memory `IStartupFilter` (`EnableBuiltInWebInjection = false`) that injects `<script src="/XRay/client.js"></script>` into `/web/index.html` without touching files on disk. **[File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation)** remains the primary recommended method.
- **Simplified Sidecar UI:** Standardized settings on **`.xray.json`** (removed XML format selector; legacy `.xray.xml` files remain readable if present).
- **Watch-Priority Pre-Scanning:** Prioritizes actively playing, resume, and recently watched shows/movies first (default ON). Supports scoping to **All Users (Global)** or **Selected Users Only**, choosing an independent strategy (`TwoPass` / `Progressive` / `SceneDetect`) for prioritized items, and ordering TV episodes from the current/last-watched episode onward before earlier episodes.
- **Dangerous / Advanced Settings:** Moved `Pre-Scan Frame Delay (ms)` into a dedicated warning card explaining CPU and mechanical HDD I/O impact.
- **Modular Architecture:** Split `XRayService` into focused components (`SidecarStore`, `WorkerPool`, `PortraitCache`).
- **Security Hardening:** Added strict SSRF IP/redirect validation in `PortraitCache`, per-user `/XRay/Analyze` rate limiting (`1` concurrent / `6` per `10s`, `HTTP 429`), startup-cached access-check reflection with `fail-closed` behavior, and unencrypted HTTP remote worker warnings.
- **Unit Tests & Multi-Target CI:** Added 29 xUnit tests wired into GitHub Actions (`ci.yml`) with Jellyfin `12.4` (`net10.0`) and experimental `10.11` (`net9.0`) build targets.

## Documentation

| Guide | Contents |
| :--- | :--- |
| **[Docker Setup](docs/docker.md)** | CPU & CUDA Compose examples, healthcheck, Docker networking, image tags |
| **[Configuration](docs/configuration.md)** | All plugin settings & defaults *(single source of truth)*, worker roles, cache cleanup |
| **[Pre-Scan & Benchmarks](docs/pre-scan.md)** | Strategies (`Progressive` recommended), ETA caveat, RTX 5060 vs Pi 5 stats, delay math |
| **[Privacy & Security](docs/privacy-security.md)** | Data flow, endpoint authorization, bearer tokens, worker exposure rules |
| **[Troubleshooting](docs/troubleshooting.md)** | Connectivity / `401`, missing overlay, no faces detected, music matching |
| **[Roadmap](ROADMAP.md)** | Planned features and future improvements |

## Third-Party Credits & Licenses

The **B-Ray** plugin source code is licensed under **[MIT](LICENSE)**. Third-party models, libraries, and APIs carry their own terms:

- **[InsightFace](https://github.com/deepinsight/insightface) (`buffalo_l`):** Pretrained face recognition models (subject to InsightFace's own license, including non-commercial research restrictions). *Planned `b-ray-worker` update: remove bundled weights from the container image so users select & download their preferred model (`buffalo_l` recommended or Apache-2.0 `YuNet` + `SFace`) on first run.*
- **CCIP ([`deepghs/imgutils`](https://github.com/deepghs/imgutils)):** Pretrained anime character embedding models (subject to upstream license terms).
- **[ShazamIO](https://github.com/shazamio/ShazamIO):** Unofficial asynchronous Python client for audio fingerprinting.
- **[TMDB](https://www.themoviedb.org/):** *This product uses the TMDB API but is not endorsed or certified by TMDB.*
- **[TVMaze](https://www.tvmaze.com/api):** Episode guest cast metadata (CC BY-SA).
- **[AniList](https://anilist.co/):** Optional anime character/metadata lookups.
