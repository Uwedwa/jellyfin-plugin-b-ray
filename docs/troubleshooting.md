# Troubleshooting

## Worker unreachable / `401 Unauthorized`
- **Symptom:** Worker test shows `Offline` or `401 Unauthorized`.
- **Cause:** Wrong `WorkerUrl`, mismatched token, or `localhost` inside Docker.
- **Fix:**
  - If Jellyfin runs in Docker, `127.0.0.1` inside the Jellyfin container is **not** your host. Put both containers on the same Docker network and use `http://b-ray-worker:8765` (see [docker.md](docker.md)).
  - Check `GET http://<worker-ip>:8790/health` (no token required) and confirm `WorkerToken` matches `XRAY_WORKER_TOKEN` exactly.

## Overlay does not appear when pausing
- **Symptom:** Pausing playback never opens B-Ray.
- **Cause:** Script not injected into Jellyfin Web, stale browser cache, or unsupported native client.
- **Fix:**
  - Enable **Built-in Web Script Injection** in B-Ray settings *(easiest)*, **or** inject `<script src="/XRay/client.js"></script>` via [File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation) *(recommended)*.
  - If using Nginx `sub_filter`, add `proxy_set_header Accept-Encoding "";` so compressed responses are rewritten.
  - Native Android TV / Swiftfin apps are not supported. Hard-refresh (`Ctrl+Shift+R`) after updates.

## No faces detected
- **Symptom:** Overlay opens with no matched actors.
- **Cause:** Missing cast portraits in Jellyfin or worker cannot reach `JellyfinInternalUrl`.
- **Fix:**
  - Ensure your media already has cast metadata and actor portraits in Jellyfin.
  - Confirm `JellyfinInternalUrl` is reachable **from the worker container** (do **not** leave `http://localhost:8096` if the worker runs in Docker or on another machine — use your server's LAN IP and add it to `ALLOWED_INTERNAL_IMAGE_HOSTS`).

## Music never matches
- **Symptom:** Music section stays empty on paused scenes.
- **Cause:** Music recognition disabled, no outbound internet from worker, or provider rate-limit/outage.
- **Fix:**
  - Confirm `EnableMusicRecognition` is enabled and `MUSIC_PROVIDER` is not `none`.
  - Note: `ShazamIO` is an unofficial client; upstream changes can temporarily break matching. You can switch to `audd` or `acrcloud` on the worker.

## SSH Auto-Deploy fails
- **Symptom:** `Deploy Worker via SSH` returns an error in the step log.
- **Cause:** Missing `docker`/`docker compose` on target host, SSH auth error, or invalid data path.
- **Fix:**
  - Ensure the target Linux user can run `docker --version` and `docker compose version` without interactive sudo prompts.
  - Use a data directory without spaces or `..` (e.g. `./b-ray-worker-data` or `/opt/b-ray-worker`).

## Collecting Logs
- **Plugin logs:** **Dashboard → Plugins → B-Ray → General & Recognition → Recent Plugin Logs** (stored on disk in `bray-logs.jsonl` according to `Persistent Log Retention`).
- **Worker logs:** `docker logs --tail 100 b-ray-worker` (startup logs show the active ONNX execution providers, e.g. `CUDAExecutionProvider` vs `CPUExecutionProvider`).
- **Jellyfin server logs:** **Dashboard → Logs** (`log_YYYYMMDD.log`).
