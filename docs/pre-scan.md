# Pre-Scan Modes, ETA & Benchmarks

Background pre-scanning is optional—if you prefer on-demand pause analysis only, turn off `EnableBackgroundPreScan` (see [configuration.md](configuration.md)).

## Strategies

| Strategy (config string) | Passes | Notes |
| :--- | :--- | :--- |
| **`Progressive`** *(recommended)* | `15s → 5s → 1s` | Fastest coarse library-wide coverage before refining down to `1s`. |
| **`TwoPass`** | `20s → 1s` | Uses `PreScanStepSeconds` for Pass 1, then refines to `1s`. |
| **`SceneDetect`** *(experimental)* | `Scene-Change → 1s` | Uses `ffmpeg gt(scene)` with `SceneChangeThreshold` (falls back to `PreScanStepSeconds` if no cuts are detected). |

Later passes **reuse** already-cached timestamps from earlier passes (`GetExistingSidecarBucketsAsync`). Because of that, total full-depth scan time is dominated by the **`1s` column** below—choosing `Progressive` or `TwoPass` doesn't shorten total time; it simply gives you coarse coverage across your whole library much sooner.

## Starting, Monitoring & ETA

- **Start / schedule:** **Dashboard → Scheduled Tasks**
- **Monitor progress:** Live progress/ETA banner at the top of **Dashboard → Plugins → B-Ray**
- **ETA caveat:** Fluctuations in face density per scene, disk I/O, live-pause interruptions, and `ShazamIO` latency can make the ETA jump around (especially on long runs). I've worked hard to make it reasonably accurate, so treat it as a rough ballpark rather than an exact countdown.

## Reference Benchmarks (`buffalo_l`, pure inference only)

| Device | Test frame | Faces | Time / frame | 45m @ `1s` (2700f) | 45m @ `5s` (540f) | 45m @ `10s` (270f) | 45m @ `15s` (180f) |
| :--- | :--- | :---: | :---: | :---: | :---: | :---: | :---: |
| **RTX 5060 Laptop GPU** (`CUDA`) | `t1` (`1280×886`) | 6 | `180.20 ms` | `8.11 min` | `1.62 min` | `0.81 min` | `0.54 min` |
| **RTX 5060 Laptop GPU** (`CUDA`) | Empty `1080p` | 0 | `17.07 ms` | `0.77 min` | `0.15 min` | `0.08 min` | `0.05 min` |
| **Raspberry Pi 5** (`CPU`) | `t1` (`1280×886`) | 6 | `8,241.84 ms` | `~6.2 h` | `~1.2 h` | `37.1 min` | `24.7 min` |
| **Raspberry Pi 5** (`CPU`) | Empty `1080p` | 0 | `452.75 ms` | `20.4 min` | `4.1 min` | `2.0 min` | `1.4 min` |

> [!IMPORTANT]
> **`PreScanDelayMs` dominates GPU scan time:** With the default `PreScanDelayMs` (`1500 ms` — see [configuration.md](configuration.md)), a single worker slot spends **`2,700 × 1.5s = 67.5 minutes` just sleeping** during a 45-minute episode's `1s` pass—far longer than RTX 5060 inference (`1–8 min`). Lower `PreScanDelayMs` or raise worker concurrency if you want faster GPU pre-scans.
>
> **Rough full-library estimate (`< 1,000` items) on an RTX 5060-class GPU:** With tuned `PreScanDelayMs` (low sleep) and typical scenes averaging 0–2 faces (**~2–5 min** of pure inference per 45-min episode at `1s`), a small library (~500–1,000 episodes/movies) should finish in roughly **~1–3 days** (vs weeks on a CPU-only node like a Raspberry Pi 5). Leaving `PreScanDelayMs` at `1500 ms` on a single worker slot will stretch that out significantly.

*Benchmark notes: `t1` is InsightFace's standard single sample frame (`1280×886`, 6 faces). Tested on **RTX 5060 Laptop GPU** (8 GB VRAM, `CUDAExecutionProvider`, 100 runs) and **Raspberry Pi 5** (4 cores, 16 GB RAM, `CPUExecutionProvider`, default ONNX threads, 10 runs). Real-world scans also add `ffmpeg` extraction/disk I/O and `ShazamIO` latency. The gap between 0 faces and 6 faces comes from per-face alignment/embedding extraction (not batched yet), which is the clearest future speedup target.*

## Tip for Multi-Node Pools

Assign dedicated GPU hardware `Role: prescan` (or `all`) and keep lightweight always-on hardware as `Role: live` (or `all`) so pause requests stay responsive during heavy library scans.
