# jellyfin-plugin-b-ray (B-Ray)

> **Early Access / Erken Erişim:** This project is in active early-access development. Features, configuration, and UI are actively evolving.

A Prime Video X-Ray style pause overlay plugin for **Jellyfin** (`net10.0`), featuring real-time actor face recognition, Shazam music identification, TVMaze/TMDb guest cast enrichment, and background pre-scanning via [b-ray-worker](https://github.com/Uwedwa/b-ray-worker).

## Installation (Jellyfin Plugin Repository)

1. In Jellyfin, open **Dashboard → Plugins → Repositories** and click **Add (+)**.
2. Give it a name (e.g. `B-Ray`) and paste the Repository URL:
   ```
   https://raw.githubusercontent.com/Uwedwa/jellyfin-plugin-b-ray/main/manifest.json
   ```
3. Go to **Catalog**, install **B-Ray**, and restart Jellyfin.
4. Pair it with a running [b-ray-worker](https://github.com/Uwedwa/b-ray-worker) instance in the plugin settings.

## Features

- **Pause Screen Overlay:** Displays recognized actors (with character names & portraits) and identified music tracks on the playback pause screen.
- **Face Recognition:** Extracts video frames via FFmpeg and matches faces against cast + guest actor portraits using InsightFace on `b-ray-worker`.
- **Music Identification:** Identifies background songs using ShazamIO on `b-ray-worker`.
- **Guest Cast Support:** Enriches episode cast lists with guest stars (TVMaze / TMDb) and caches local portraits.
- **Pre-Scan Scheduled Task:** Background task to pre-index faces and tracks across your library.

## Building from Source

1. Copy the following Jellyfin server assemblies from your Jellyfin installation into `refs/`:
   - `Jellyfin.Data.dll`
   - `Jellyfin.Extensions.dll`
   - `MediaBrowser.Common.dll`
   - `MediaBrowser.Controller.dll`
   - `MediaBrowser.Model.dll`
2. Build with .NET 10 SDK:
   ```bash
   dotnet build -c Release
   ```
