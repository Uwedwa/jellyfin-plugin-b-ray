# Docker Setup (`b-ray-worker`)

Pre-built images are published to GHCR—no local build required:
- **CPU (`:latest`):** multi-arch (`linux/amd64` and `linux/arm64`)
- **NVIDIA GPU (`:cuda`):** **`linux/amd64` only**

The InsightFace **`buffalo_l`** weights are **baked into both Docker images at build time**, so live-action face recognition does **not** require downloading models on first startup. The worker `/health` endpoint responds without a bearer token, so Docker healthchecks work out of the box.

> **Version pinning:** Once you pick a tagged release (e.g., `:0.5.1` or `:0.5.1-cuda`), **pin to its semver tag** rather than rolling `:latest` / `:cuda` to avoid API mismatches after updates.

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
    volumes:
      - ./cache:/app/cache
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

---

## `docker run` Alternatives

```bash
# CPU (amd64 / arm64)
docker run -d \
  --name b-ray-worker \
  --restart unless-stopped \
  -p 127.0.0.1:8790:8765 \
  -e XRAY_WORKER_TOKEN=replace-with-output-of-openssl-rand-hex-32 \
  -v "$PWD/cache:/app/cache" \
  ghcr.io/uwedwa/b-ray-worker:latest

# NVIDIA GPU (CUDA, amd64 only)
docker run -d \
  --name b-ray-worker \
  --restart unless-stopped \
  --gpus all \
  -p 127.0.0.1:8790:8765 \
  -e XRAY_WORKER_TOKEN=replace-with-output-of-openssl-rand-hex-32 \
  -v "$PWD/cache:/app/cache" \
  ghcr.io/uwedwa/b-ray-worker:cuda
```
