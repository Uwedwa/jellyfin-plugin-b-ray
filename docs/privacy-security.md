# Privacy & Security

## Data Flow

**Face data and video frames stay on your network:**
- **Face embeddings (`.npy`) and video frames never leave your LAN/worker.** All face detection, embedding extraction, and matching run locally inside your `b-ray-worker` container(s).
- **Audio recognition:** Only a short extracted audio clip (`AudioWindowSeconds`) is sent externally to Shazam via `ShazamIO` when music recognition is enabled.
- **Metadata only:** Optional external requests to TMDB, TVMaze, and AniList are used solely for cast/character metadata and portraits (these queries include the title/ID being looked up).

## Jellyfin Plugin Endpoint Authorization

- **Anonymous (`AllowAnonymous`):**
  - `/XRay/client.js` (player overlay script)
  - `/XRay/Portrait/{id}` (cached actor portrait image only—anonymous because browser `<img>` tags cannot attach Jellyfin `Authorization` headers; `{id}` is sanitized to `[a-zA-Z0-9_-]` inside the portraits directory to prevent path traversal)
- **Authenticated user (`Authorize`):** `/XRay/Cached` and `/XRay/Analyze`
- **Admin only (`RequiresElevation`):** `/XRay/TestWorker`, `/XRay/TestNodes`, `/XRay/Status`, `/XRay/Logs`, and `/XRay/Logs/Clear`

## Securing `b-ray-worker`

- **Do not expose `b-ray-worker` directly to the public internet.** Keep it on the same Docker network as Jellyfin, bound to `127.0.0.1` on the same host, or bound to your private LAN/VPN IP on a separate machine (see [docker.md](docker.md)).
- Generate a strong bearer token with `openssl rand -hex 32` and set it as both `XRAY_WORKER_TOKEN` (worker) and `WorkerToken` (plugin).
- The worker fails closed when `XRAY_WORKER_TOKEN` is empty.
