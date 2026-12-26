# Jellyfin B-Ray (X-Ray) — Technical Architecture & Roadmap

## 1. Completed Features (Current System)

### Player & Overlay (`Web/xray-overlay.js`)
- **Full-Screen Cinematic Pause Overlay:** Hides Jellyfin's top and bottom OSD layers when paused; clicking empty space resumes playback.
- **Native Top & Bottom Bar Hover:** Moving the cursor to the top `90px` reveals `.osdHeader` (back arrow, title, SyncPlay, Cast), and moving to the bottom `150px` reveals `.videoOsdBottom` (controls, Trickplay preview bubble, subtitle/audio/settings menus).
- **Jellyfin Media Player (mpv) Support:** Full support on native mpv clients without an HTML5 `<video>` tag via `.btnPause` (`play_arrow` ↔ `pause`) and `.osdPositionText`.
- **Manual Refresh (`↻`) & Cooldown:** Refresh icon next to the title runs `force=true` to re-analyze the exact second (`Scanning...` → green `✓`). Unlimited for `Administrator`, server-side `60s` cooldown for other users.
- **Back Button, Menu & `theme-videos` Protection:** Passes through clicks when a menu/dialog is open (`bray-menu-open`); ignores SPA `pushState` / back navigation and `.backgroundContainer` / `.themeVideo` background videos.
- **Anime Character Recognition (Experimental):** Dedicated `anime` mode using anime face detection + CCIP feature/metric ONNX models (plus optional AniList metadata).
- **Interactive Collector Sleeve (`Primary` + Spinning `Disc`):** Bottom-right physical sleeve positioned cleanly above the bottom OSD bar (`bottom: 152px` desktop / `138px` compact). Hovering (`mouseenter`) slides the poster left and holds it open so both poster and full spinning disc are visible; leaving (`mouseleave`) flips the disc between front (`z-index: 3`) and tucked underneath (`z-index: 1`) smoothly. Includes `discSpinEpoch` continuity across re-renders, bounded `missingDiscIds` / `missingPosterIds` 404 caching, `hideOverlay()` state reset, GPU `will-change` hints, `prefers-reduced-motion` support, and auto-hide on narrow/short viewports (`<=720px` width or `<=580px` height).
- **Clean Client-Cancel Handling (`Controllers/XRayController.cs`):** Returns `HTTP 499` when a client cancels an in-flight `/XRay/Analyze` request (e.g., resuming playback) instead of logging an unhandled `500` error.
- **Modular Architecture (`v0.6.0`):** Extracted `SidecarStore` (LRU cache, dirty flush, atomic `.tmp → mv`, schema migration), `WorkerPool` (slot queues, circuit breaker, unencrypted HTTP remote warnings), and `PortraitCache` (bounded registry + SSRF-safe downloader with `AllowAutoRedirect = false`).
- **Security Hardening (`v0.6.0`):** Per-user `/XRay/Analyze` rate limit (`1` concurrent / `6` per `10s`, `HTTP 429`), startup-cached `CanAccessItem` reflection (`fail-closed`), private/loopback/CGNAT/IPv6 SSRF IP blocking in `PortraitCache`, and `GET /XRay/Users` for admin user scoping.
- **Watch-Priority Pre-Scanning & Dangerous Settings (`v0.6.0`):** `PrioritizeWatching` (default ON), `PriorityUserScope` (`all` / `selected`), `PriorityUserIds` checkboxes, independent `PriorityPreScanStrategy` (`TwoPass` / `Progressive` / `SceneDetect`), upcoming-first then previous episode ordering, and `PreScanDelayMs` moved into a dedicated warning card.
- **Unit Tests & CI:** xUnit plugin tests in `tests/Jellyfin.Plugin.XRay.Tests/` covering `SidecarStore`, `WorkerPool`, and `PortraitCache`, plus `29` pytest tests in `b-ray-worker` covering security/SSRF pinning, anime matching, and music circuit breaker — executed in GitHub Actions CI.

### Distributed Multi-Worker Pool (`Configuration/`, `Services/XRayService.cs`, `Tasks/XRayPreScanTask.cs`)
- **Built-in "This Machine" Node:** Configurable local worker card (`http://127.0.0.1:8790`) with Enable toggle, concurrency (`1–32`), role routing (`Live + Pre-Scan`, `Live Only`, `Pre-Scan Only`), and a copy-ready Docker command.
- **Remote Worker Pool ("Add Remote Node"):** Dynamic add/remove for remote worker nodes, per-node `SemaphoreSlim(maxWorkers)` concurrency slot limits, role routing, and `/XRay/TestNodes` health checks.
- **Dynamic Failover:** If a node stops responding, a 30-second circuit breaker routes jobs to remaining healthy nodes and automatically retries once the cooldown expires.

### Hybrid 1-Second Analysis Engine (`Services/XRayService.cs`, `Tasks/XRayPreScanTask.cs`)
- **Stale-While-Revalidate:** `/XRay/Cached` returns the nearest cached entry (`±25s`) in `<30ms`; if the exact second is missing (`exact=false`) or music has not been checked, `/XRay/Analyze` analyzes that exact timestamp live without rounding.
- **Multi-Pass & Strategic Background Pre-Scanner:**
  - *Progressive (Default):* Gradual refinement (`15s → 5s → 1s`) for fast full-library coverage.
  - *Two-Pass:* Classic `20s → 1s` two-pass scanning.
  - *Scene-Change (Optional):* Targets scene cuts via `ffmpeg select='gt(scene,0.3)'` on pass 1, followed by `1s` fine pass.
- **Sidecar JSON Versioning:** Tracks `schema_version` (`1`) and the active `model_version` (e.g. `buffalo_l`, or whichever `FACE_MODEL` you configure) in `.xray.json`; if you switch face models, cached face entries are automatically refreshed while music data is preserved.
- **Live Pause Priority & Disk Protection:** Background pre-scanning (`IsLivePauseActive`) immediately pauses while a user is viewing an active pause overlay. `.xray.json` is minified (`WriteIndented = false`) and atomically flushed via `.tmp` every 20 new frames and at item completion.
- **Music Recognition Improvements:** Centered audio window (`pos - 6s .. pos + 6s`, total `12s`) + automatic fallback on 5.1/7.1 surround tracks that strips the center dialogue channel and retries once using `FL+FR`.
- **Multi-Angle Face Recognition:** Optional TMDB API key fetches additional reference angles per actor with `.npy` embedding caching on the worker.
- **Optional TVMaze Guest Cast & 2-Tab Settings UI:** Split configuration into `General & Recognition` and `Worker Nodes`, with an optional toggle for TVMaze episode guest cast queries.
- **Live Scan Status & ETA Banner:** Real-time banner at the top of plugin settings showing active pass (`15s` / `5s` / `1s`), currently processed file/episode, progress percentage, and ETA.
- **Persistent Plugin Logs & Retention:** Configurable disk log retention (`24h`, `72h`, `7d`, or `Disabled`) in `bray-logs.jsonl` with an in-settings log viewer.

### Deployment Note
- Overwriting a DLL in-place on a running Jellyfin container with `cp` can break `.NET` mmap resource streams. Updates should always be copied to a temporary file in the same directory and applied with atomic `mv -f`.

---

## 2. Completed in `v0.7.0`
- **Multi-ABI Jellyfin `10.x+` Releases:** Build & release matrix for Jellyfin `10.10.7` (`net8.0`), `10.11` (`net9.0`), and `12.4+` (`net10.0`) with automatic `manifest.json` multi-entry publishing.
- **One-Click & RAM-Only SSH Worker Installer:** Dashboard **Quick Install Worker** card generating `docker run`, `docker-compose.yml`, `PowerShell`, and one-line `install.sh` commands, plus optional **RAM-only SSH auto-deploy** (`POST /XRay/DeployWorker` using `SSH.NET`; credentials never saved or logged).
- **Worker GPU Provider Auto-Selection:** Automatic `CUDAExecutionProvider` detection with graceful `CPUExecutionProvider` fallback and `/health` `"providers"` reporting across InsightFace, anime detection, and CCIP models.
- **Worker Self-Learning Toggle & SSRF IP Pinning:** Added `SELF_LEARN_ENABLED` (keeping all 4 quality guards intact) and DNS-rebinding/TOCTOU IP pinning (`Host` header + TLS `sni_hostname`).
- **Unbundled Model Weights & Persistent Volumes:** Pretrained `buffalo_l` weights are not baked into Docker images and persist in `/app/.insightface`.

## 3. Planned Features (Community Roadmap)
- **Unknown Faces Discovery Pool:** Collect unmatched face embeddings across scenes, cluster similar unknown faces automatically, and let users manually assign clusters to cast members to enrich their `.npy` memory.
- **Smart Analysis Optimization:** Frame-similarity / scene-cut skipping to avoid redundant re-analysis, multi-frame verification for low-confidence matches, and smarter worker load balancing.
- **Self-Learning History & Rollback:** Optional audit history and one-click rollback for recently learned `.npy` embeddings.
- **Pre-Scan Library Filter:** Allow users to include/exclude specific Jellyfin libraries from background pre-scanning.
- **Native Client Compatibility:** Android TV and Swiftfin are native players that do not execute Web/JS overlays; B-Ray continues to expose clean REST endpoints (`/XRay/Cached`, `/XRay/Analyze`) for any future native integration.
