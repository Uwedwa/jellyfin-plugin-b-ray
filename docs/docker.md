# Docker Setup (`b-ray-worker`)

Pre-built images are published to GHCR—no local build required:
- **CPU (`:latest`):** multi-arch (`linux/amd64` and `linux/arm64`)
- **NVIDIA GPU (`:cuda`):** **`linux/amd64` only**

The InsightFace **`buffalo_l`** weights are **NOT baked into the Docker images** at build time (upstream weights are licensed for non-commercial research only). On first startup, the worker downloads the model selected via `FACE_MODEL` (default: `buffalo_l`) into `/app/.insightface`. Always mount **both** `./cache:/app/cache` and `./insightface:/app/.insightface` so embeddings and downloaded model weights survive container recreation without re-downloading. The worker `/health` endpoint responds without a bearer token, so Docker healthchecks work out of the box.

> **Version pinning:** Once you pick a tagged release (e.g., `:0.8.0` or `:0.8.0-cuda`), **pin to its semver tag** rather than rolling `:latest` / `:cuda` to avoid API mismatches after updates.

> **Generate a token first:**
> ```bash
> openssl rand -hex 32
> ```

---

## Running Jellyfin in Docker (Recommended)

Put `b-ray-worker` on the **same Docker network** as Jellyfin. You don't need to publish any host `ports:`—just set:
- **`WorkerUrl`** → `http://b-ray-worker:8765`
- **`JellyfinInternalUrl`** → `http://jellyfin:8096` *(never `localhost` / `127.0.0.1`)*

Find your Jellyfin network name with `docker network ls`, then attach the worker:

```yaml
services:
  b-ray-worker:
    # ...same image/env/volumes/healthcheck as below (omit ports)...
    networks: [jellyfin_net]

networks:
  jellyfin_net:
    external: true # Replace with the network name from `docker network ls`
```

---

## Running Jellyfin Natively (Not in Docker)

Bind `127.0.0.1:8790:8765` on the same host, or `<LAN_IP>:8790:8765` when the worker runs on a separate machine on your private LAN/VPN.

> **Important (`JellyfinInternalUrl`):** Because `b-ray-worker` runs inside a Docker container, leaving `JellyfinInternalUrl` as `http://localhost:8096` will **not** work — `localhost` points to the worker container itself. Set **`JellyfinInternalUrl`** to your Jellyfin host's LAN IP (e.g. `http://192.168.1.50:8096`) and add that IP/host to the worker's `ALLOWED_INTERNAL_IMAGE_HOSTS`.

---

## Docker Compose — CPU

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
      - FACE_MODEL=choose-a-model  # e.g. buffalo_l, buffalo_s, buffalo_sc, or antelopev2
      - SELF_LEARN_ENABLED=true
      - ALLOWED_INTERNAL_IMAGE_HOSTS=jellyfin  # use 'jellyfin' on shared Docker network, or your server LAN IP for native Jellyfin
    volumes:
      - ./cache:/app/cache
      - ./insightface:/app/.insightface
    healthcheck:
      test: ["CMD", "python3", "-c", "import urllib.request; urllib.request.urlopen('http://127.0.0.1:8765/health')"]
      interval: 30s
      timeout: 5s
      retries: 3
```

---

## Docker Compose — NVIDIA GPU (CUDA, `amd64` only)

Requires the NVIDIA Container Toolkit.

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
      - FACE_MODEL=choose-a-model  # e.g. buffalo_l, buffalo_s, buffalo_sc, or antelopev2
      - SELF_LEARN_ENABLED=true
      - ALLOWED_INTERNAL_IMAGE_HOSTS=jellyfin  # use 'jellyfin' on shared Docker network, or your server LAN IP for native Jellyfin
    volumes:
      - ./cache:/app/cache
      - ./insightface:/app/.insightface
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

---

## `docker run` Alternatives

```bash
# CPU (amd64 / arm64)
docker run -d \
  --name b-ray-worker \
  --restart unless-stopped \
  -p 127.0.0.1:8790:8765 \
  -e XRAY_WORKER_TOKEN=replace-with-output-of-openssl-rand-hex-32 \
  -e SELF_LEARN_ENABLED=true \
  -e ALLOWED_INTERNAL_IMAGE_HOSTS=192.168.1.50 \
  -v "$PWD/cache:/app/cache" \
  -v "$PWD/insightface:/app/.insightface" \
  ghcr.io/uwedwa/b-ray-worker:latest

# NVIDIA GPU (CUDA, amd64 only)
docker run -d \
  --name b-ray-worker \
  --restart unless-stopped \
  --gpus all \
  -p 127.0.0.1:8790:8765 \
  -e XRAY_WORKER_TOKEN=replace-with-output-of-openssl-rand-hex-32 \
  -e SELF_LEARN_ENABLED=true \
  -e ALLOWED_INTERNAL_IMAGE_HOSTS=192.168.1.50 \
  -v "$PWD/cache:/app/cache" \
  -v "$PWD/insightface:/app/.insightface" \
  ghcr.io/uwedwa/b-ray-worker:cuda
```
