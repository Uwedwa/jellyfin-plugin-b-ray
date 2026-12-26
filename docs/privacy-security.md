# Privacy & Security

## Data Flow

**Face data and video frames stay on your network:**
- **Face embeddings (`.npy`) and video frames never leave your LAN/worker.** All face detection, embedding extraction, and matching run locally inside your `b-ray-worker` container(s).
- **Self-learning (`SELF_LEARN_ENABLED`, default `true`):** When enabled, high-confidence matches (`0.58 <= score < 0.90`, `margin >= 0.05`, base similarity `>= 0.45`, max `5` refs per actor) are appended to the actor's local `.npy` cache on your worker. Set `SELF_LEARN_ENABLED=false` to disable automatic embedding updates and keep references read-only.
- **Audio recognition:** When music recognition is enabled, a short extracted audio clip (`AudioWindowSeconds`) is sent to the configured provider:
  - **Shazam** (via unofficial `ShazamIO` client — default, no key required)
  - **AudD** (if `MUSIC_PROVIDER=audd` and `AUDD_API_TOKEN` is set)
  - **ACRCloud** (if `MUSIC_PROVIDER=acrcloud` and `ACRCLOUD_*` keys are set)
  - **None** (if `MUSIC_PROVIDER=none` — no audio ever leaves your network)
- **Metadata only:** Optional external requests to TMDB, TVMaze, and AniList are used solely for cast/character metadata and portraits (these queries include the title/ID being looked up).

## Jellyfin Plugin Endpoint Authorization

- **Anonymous (`AllowAnonymous`):**
  - `/XRay/client.js` (player overlay script)
  - `/XRay/Portrait/{id}` (cached actor portrait image only—anonymous because browser `<img>` tags cannot attach Jellyfin `Authorization` headers; `{id}` is sanitized to `[a-zA-Z0-9_-]` inside the portraits directory to prevent path traversal)
- **Authenticated user (`Authorize`):** `/XRay/Cached` and `/XRay/Analyze`
- **Admin only (`RequiresElevation`):** `/XRay/TestWorker`, `/XRay/TestNodes`, `/XRay/Status`, `/XRay/Logs`, `/XRay/Logs/Clear`, `/XRay/Users`, and `/XRay/DeployWorker`

## RAM-Only SSH Worker Deployment

When using the optional **Auto-Deploy via SSH** feature in the dashboard (`POST /XRay/DeployWorker`):
- SSH passwords, private keys, and passphrases are held **strictly in RAM** for the duration of that single HTTP request.
- Private keys are loaded directly from an in-memory `MemoryStream` — **never written to disk, config XML, JSON, temp files, or logs**.
- Browser form inputs are cleared immediately before awaiting the server response, and backend `byte[]` buffers are explicitly cleared with `Array.Clear` in `finally`.
- Worker bearer tokens are redacted (`[REDACTED]`) from deployment output logs.
- All host, username, port, path, and token parameters are strictly validated against allowlist regexes to prevent command injection.

## Securing `b-ray-worker`

- **Do not expose `b-ray-worker` directly to the public internet.** Keep it on the same Docker network as Jellyfin, bound to `127.0.0.1` on the same host, or bound to your private LAN/VPN IP on a separate machine (see [docker.md](docker.md)).
- Generate a strong bearer token with `openssl rand -hex 32` and set it as both `XRAY_WORKER_TOKEN` (worker) and `WorkerToken` (plugin).
- The worker fails closed when `XRAY_WORKER_TOKEN` is empty.
- Outbound actor portrait fetches enforce **DNS resolution validation + IP pinning** (`Host` header + TLS `sni_hostname`) to block SSRF and DNS rebinding (TOCTOU) against private/loopback/link-local/CGNAT/reserved ranges, except hosts explicitly listed in `ALLOWED_INTERNAL_IMAGE_HOSTS`.
