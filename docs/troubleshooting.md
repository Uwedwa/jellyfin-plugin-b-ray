# Troubleshooting

- **Worker unreachable / `401 Unauthorized`:**
  - If Jellyfin runs in Docker, `127.0.0.1` inside the Jellyfin container is **not** your host. Put both containers on the same Docker network and use `http://b-ray-worker:8765` (see [docker.md](docker.md)).
  - Otherwise check `GET http://<worker-ip>:8790/health` (no token required) and confirm `WorkerToken` matches `XRAY_WORKER_TOKEN` exactly.
- **Overlay does not appear when pausing:**
  - Verify `<script src="/XRay/client.js"></script>` is actually injected into Jellyfin Web (via File Transformation, JavaScript Injector, or reverse proxy `sub_filter`).
  - On Nginx `sub_filter`, make sure `proxy_set_header Accept-Encoding "";` is set so compressed responses are rewritten.
  - Native Android TV / Swiftfin apps are not supported. Hard-refresh (`Ctrl+Shift+R`) after updates.
- **No faces detected:**
  - Ensure your media already has cast metadata and actor portraits in Jellyfin.
  - Confirm `JellyfinInternalUrl` is reachable **from the worker container** (do not leave `localhost` if the worker runs on another machine or separate Docker container).
- **Music never matches:**
  - Confirm the worker has outbound internet access for `ShazamIO` and that `EnableMusicRecognition` is enabled.
  - Note: `ShazamIO` is an unofficial client; upstream service changes can temporarily break matching.
