using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.XRay.Models;
using MediaBrowser.Model.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XRay.Services;

public class XRayService
{
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<XRayService> _logger;
    private readonly XRayLogService _logService;
    private readonly SidecarStore _sidecarStore;
    private readonly WorkerPool _workerPool;
    private readonly PortraitCache _portraitCache;
    private const int MaxAuxCacheItems = 2000;
    private readonly ConcurrentDictionary<Guid, List<XRayActor>> _extraCastCache = new();
    private readonly ConcurrentDictionary<Guid, List<XRayActor>> _aniListCastCache = new();
    private readonly ConcurrentDictionary<Guid, int> _tvMazeShowIdCache = new();
    private readonly ConcurrentDictionary<Guid, Lazy<Task<List<XRayActor>>>> _aniListInflight = new();
    private readonly ConcurrentDictionary<Guid, Lazy<Task<List<XRayActor>>>> _extraCastInflight = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _aniListNegUntil = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _extraCastNegUntil = new();
    private readonly ConcurrentDictionary<Guid, bool> _syncedToJellyfinCache = new();
    private readonly SemaphoreSlim _dbPeopleLock = new(1, 1);
    private int _activeLiveRequests;

    public bool IsLivePauseActive => Volatile.Read(ref _activeLiveRequests) > 0;

    public XRayService(
        ILibraryManager libraryManager,
        IMediaEncoder mediaEncoder,
        IHttpClientFactory httpClientFactory,
        XRayLogService logService,
        SidecarStore sidecarStore,
        WorkerPool workerPool,
        PortraitCache portraitCache,
        ILogger<XRayService> logger)
    {
        _libraryManager = libraryManager;
        _mediaEncoder = mediaEncoder;
        _httpClientFactory = httpClientFactory;
        _logService = logService;
        _sidecarStore = sidecarStore;
        _workerPool = workerPool;
        _portraitCache = portraitCache;
        _logger = logger;
    }

    public static List<Configuration.WorkerNodeConfig> GetEffectiveNodes(Configuration.PluginConfiguration? cfg) =>
        WorkerPool.GetEffectiveNodes(cfg);

    public int GetPreScanConcurrency() =>
        WorkerPool.GetPreScanConcurrency(Plugin.Instance?.Configuration);

    public Task<(bool Ok, string Detail)> TestWorkerAsync(CancellationToken ct) =>
        _workerPool.TestWorkerAsync(Plugin.Instance?.Configuration, ct);

    public Task<List<WorkerPool.NodeHealthResult>> TestAllNodesAsync(CancellationToken ct) =>
        _workerPool.TestAllNodesAsync(Plugin.Instance?.Configuration, ct);

    private static readonly SemaphoreSlim PreviewFfmpegLock = new(2, 2);

    private static int ClampPreviewSecond(BaseItem item, int seconds)
    {
        var maxSec = item.RunTimeTicks.HasValue && item.RunTimeTicks.Value > 0
            ? (int)Math.Clamp(item.RunTimeTicks.Value / TimeSpan.TicksPerSecond, 0, int.MaxValue)
            : int.MaxValue;
        return Math.Clamp(seconds, 0, maxSec);
    }

    public async Task<byte[]?> ExtractClipSnapshotAsync(Guid itemId, int seconds, CancellationToken ct)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item == null || item.MediaType != MediaType.Video || string.IsNullOrWhiteSpace(item.Path) || !File.Exists(item.Path))
        {
            return null;
        }
        var ffmpegPath = _mediaEncoder.EncoderPath;
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            return null;
        }
        var startSec = Math.Max(0, ClampPreviewSecond(item, seconds) - 2);
        var tmpFile = Path.Combine(Path.GetTempPath(), $"bray-clip-{Guid.NewGuid():N}.mp4");
        try
        {
            var args = new List<string>
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                "-protocol_whitelist", "file",
                "-ss", startSec.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-i", item.Path,
                "-t", "6",
                "-an", "-sn", "-dn",
                "-vf", "scale='min(640,iw)':-2",
                "-c:v", "libx264",
                "-preset", "ultrafast",
                "-crf", "28",
                "-pix_fmt", "yuv420p",
                "-movflags", "+faststart",
                tmpFile
            };
            await PreviewFfmpegLock.WaitAsync(ct);
            (int exitCode, string _) res;
            try { res = await RunFfmpegAsync(ffmpegPath, args, ct, 20); }
            finally { PreviewFfmpegLock.Release(); }
            var (exitCode, _) = res;
            if (exitCode != 0 || !File.Exists(tmpFile) || new FileInfo(tmpFile).Length == 0)
            {
                return null;
            }
            return await File.ReadAllBytesAsync(tmpFile, ct);
        }
        finally
        {
            try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
        }
    }

    public async Task<byte[]?> ExtractFrameSnapshotAsync(Guid itemId, int seconds, CancellationToken ct)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item == null || item.MediaType != MediaType.Video || string.IsNullOrWhiteSpace(item.Path) || !File.Exists(item.Path))
        {
            return null;
        }
        var ffmpegPath = _mediaEncoder.EncoderPath;
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            return null;
        }
        var sec = ClampPreviewSecond(item, seconds);
        var tmpFile = Path.Combine(Path.GetTempPath(), $"bray-snap-{Guid.NewGuid():N}.jpg");
        try
        {
            var preSeek = Math.Max(0, sec - 2);
            var fineSeek = sec - preSeek;
            var args = new List<string>
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                "-protocol_whitelist", "file",
                "-ss", preSeek.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-i", item.Path,
                "-ss", fineSeek.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-an", "-sn", "-dn",
                "-frames:v", "1",
                "-vf", "scale='min(1280,iw)':-2",
                "-pix_fmt", "yuvj420p",
                "-q:v", "3",
                tmpFile
            };
            await PreviewFfmpegLock.WaitAsync(ct);
            (int exitCode, string _) res;
            try { res = await RunFfmpegAsync(ffmpegPath, args, ct, 12); }
            finally { PreviewFfmpegLock.Release(); }
            var (exitCode, _) = res;
            if (exitCode != 0 || !File.Exists(tmpFile) || new FileInfo(tmpFile).Length == 0)
            {
                return null;
            }
            return await File.ReadAllBytesAsync(tmpFile, ct);
        }
        finally
        {
            try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
        }
    }

    public async Task<XRayAnalyzeResponse> GetCachedAsync(Guid itemId, long positionTicks, CancellationToken ct)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg == null || !cfg.Enabled)
        {
            return new XRayAnalyzeResponse { Enabled = false };
        }

        var item = _libraryManager.GetItemById(itemId);
        if (item == null || item.MediaType != MediaType.Video || string.IsNullOrWhiteSpace(item.Path) || !File.Exists(item.Path))
        {
            return new XRayAnalyzeResponse { Enabled = false };
        }

        var posSeconds = (int)Math.Clamp(Math.Round((double)positionTicks / TimeSpan.TicksPerSecond), 0, int.MaxValue);
        var (seriesName, episodeLabel) = GetMediaLabels(item);
        var logoItemId = GetLogoItemId(item);
        var isAnimated = IsAnimatedItem(item);
        var allCast = BuildCachedEnrichedCastDtos(item, cfg);

        var (nearestActors, nearestMusic, nearestMusicChecked, nearestFaceChecked, bestDist, found) =
            await _sidecarStore.FindNearestSceneAsync(item, cfg.SidecarFormat, posSeconds, ct);

        var hasNearby = found && bestDist <= 25;
        var isExact = found && bestDist == 0;
        var animeTopCast = isAnimated ? allCast.Take(5).ToList() : new List<XRayActor>();
        var actors = hasNearby
            ? (isAnimated && (nearestActors == null || nearestActors.Count == 0) ? animeTopCast : (nearestActors ?? new List<XRayActor>()))
            : (isAnimated ? animeTopCast : new List<XRayActor>());

        return new XRayAnalyzeResponse
        {
            Enabled = true,
            Cached = hasNearby,
            Exact = isExact && (!cfg.EnableFaceRecognition || nearestFaceChecked),
            MusicChecked = isExact && (!cfg.EnableMusicRecognition || nearestMusicChecked),
            PositionSeconds = posSeconds,
            ItemId = item.Id.ToString("N"),
            ItemName = item.Name,
            SeriesName = seriesName,
            EpisodeLabel = episodeLabel,
            Overview = item.Overview,
            LogoItemId = logoItemId,
            Actors = actors,
            AllCast = allCast,
            Music = hasNearby ? nearestMusic : null
        };
    }

    public async Task<XRayAnalyzeResponse> AnalyzeAsync(Guid itemId, long positionTicks, CancellationToken ct, bool skipMusic = false, bool isBackground = false, bool flushToDisk = true, bool force = false)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg == null || !cfg.Enabled)
        {
            return new XRayAnalyzeResponse { Enabled = false };
        }

        var item = _libraryManager.GetItemById(itemId);
        if (item == null || item.MediaType != MediaType.Video || string.IsNullOrWhiteSpace(item.Path) || !File.Exists(item.Path))
        {
            return new XRayAnalyzeResponse { Enabled = false };
        }

        if (!isBackground)
        {
            Interlocked.Increment(ref _activeLiveRequests);
        }

        try
        {
        var posSeconds = (int)Math.Clamp(Math.Round((double)positionTicks / TimeSpan.TicksPerSecond), 0, int.MaxValue);
        // Canlı duraklatmada yuvarlama yapma (tam 1 saniye hassasiyet)
        var bucket = posSeconds;

        var (seriesName, episodeLabel) = GetMediaLabels(item);
        var logoItemId = GetLogoItemId(item);
        var isAnimated = IsAnimatedItem(item);

        XRaySceneEntry? existing = null;
        List<XRayActor>? existingActors = null;
        if (!force)
        {
            (existing, existingActors) = await _sidecarStore.GetExactSceneAsync(item, cfg.SidecarFormat, bucket, ct);
        }

        if (existing != null)
        {
            var needFaceExisting = existing.FaceChecked != true && cfg.EnableFaceRecognition;
            var needMusicExisting = !skipMusic && !existing.MusicChecked && cfg.EnableMusicRecognition;
            if (!needFaceExisting && !needMusicExisting)
            {
                var cachedActors = existingActors ?? new List<XRayActor>();
                var cachedCast = BuildCachedEnrichedCastDtos(item, cfg);
                return new XRayAnalyzeResponse
                {
                    Enabled = true,
                    Cached = true,
                    Exact = true,
                    MusicChecked = existing.MusicChecked,
                    PositionSeconds = posSeconds,
                    ItemId = item.Id.ToString("N"),
                    ItemName = item.Name,
                    SeriesName = seriesName,
                    EpisodeLabel = episodeLabel,
                    Overview = item.Overview,
                    LogoItemId = logoItemId,
                    Actors = isAnimated && cachedActors.Count == 0 ? cachedCast : cachedActors,
                    AllCast = cachedCast,
                    Music = existing.Music
                };
            }
        }

        var allCast = (!isBackground || existing == null || existing.FaceChecked != true)
            ? await BuildEnrichedCastDtosAsync(item, cfg, ct)
            : BuildCachedEnrichedCastDtos(item, cfg);

        var tempDir = Path.Combine(Path.GetTempPath(), "jellyfin_xray_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var framePath = Path.Combine(tempDir, "frame.jpg");
            var audioPath = Path.Combine(tempDir, "audio.mp3");

            var ffmpeg = _mediaEncoder.EncoderPath;
            if (string.IsNullOrWhiteSpace(ffmpeg))
            {
                return new XRayAnalyzeResponse { Error = "FFmpeg encoder path not available." };
            }

            var needFace = cfg.EnableFaceRecognition && (existing == null || existing.FaceChecked != true);
            if (needFace)
            {
                string[] frameArgs;
                if (isBackground)
                {
                    frameArgs = new[]
                    {
                        "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                        "-protocol_whitelist", "file",
                        "-threads", "2",
                        "-ss", posSeconds.ToString(CultureInfo.InvariantCulture),
                        "-i", item.Path,
                        "-an", "-sn", "-dn",
                        "-frames:v", "1", "-pix_fmt", "yuvj420p", "-q:v", "2", framePath
                    };
                }
                else
                {
                    var preSeek = Math.Max(0, posSeconds - 2);
                    var fineSeek = posSeconds - preSeek;
                    frameArgs = new[]
                    {
                        "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                        "-protocol_whitelist", "file",
                        "-threads", "2",
                        "-ss", preSeek.ToString(CultureInfo.InvariantCulture),
                        "-i", item.Path,
                        "-ss", fineSeek.ToString(CultureInfo.InvariantCulture),
                        "-an", "-sn", "-dn",
                        "-frames:v", "1", "-pix_fmt", "yuvj420p", "-q:v", "2", framePath
                    };
                }
                var (frameExit, err) = await RunFfmpegAsync(ffmpeg, frameArgs, ct, timeoutSeconds: 45);
                if (frameExit == 0 && (!File.Exists(framePath) || new FileInfo(framePath).Length == 0))
                {
                    var totalSec = (int)((item.RunTimeTicks ?? 0) / TimeSpan.TicksPerSecond);
                    if (isBackground && totalSec > 0 && posSeconds >= Math.Max(0, totalSec - 120))
                    {
                        if (cfg.SaveSidecarFiles)
                        {
                            var eofEntry = new XRaySceneEntry
                            {
                                BucketSeconds = bucket,
                                Actors = new List<XRayActor>(),
                                Music = existing?.Music,
                                MusicChecked = existing?.MusicChecked == true,
                                FaceChecked = true
                            };
                            await _sidecarStore.SaveSceneAsync(item, eofEntry, cfg.SidecarFormat, ct, flushToDisk);
                        }
                        return new XRayAnalyzeResponse
                        {
                            Enabled = true,
                            Cached = false,
                            Exact = true,
                            PositionSeconds = posSeconds,
                            ItemId = item.Id.ToString("N"),
                            ItemName = item.Name,
                            SeriesName = seriesName,
                            EpisodeLabel = episodeLabel,
                            Overview = item.Overview,
                            LogoItemId = logoItemId,
                            Actors = new List<XRayActor>(),
                            AllCast = allCast
                        };
                    }
                    _logger.LogWarning("X-Ray frame extract produced 0 bytes for {Path} at {Sec}s (exit 0; truncated/unreadable stream?): {Err}", item.Path, posSeconds, err);
                    return new XRayAnalyzeResponse { Error = "Truncated or unreadable video stream (0 bytes)." };
                }
                if (frameExit != 0 || !File.Exists(framePath) || new FileInfo(framePath).Length == 0)
                {
                    _logger.LogWarning("X-Ray frame extract failed for {Path} at {Sec}s (exit {Exit}): {Err}", item.Path, posSeconds, frameExit, err);
                    var isUnreadable = !string.IsNullOrEmpty(err) && err.Contains("moov atom not found", StringComparison.OrdinalIgnoreCase);
                    return new XRayAnalyzeResponse { Error = isUnreadable ? "Corrupt media file (moov atom not found)." : "Failed to extract video frame." };
                }
            }

            var window = Math.Clamp(cfg.AudioWindowSeconds, 5, 25);
            var audioStart = Math.Max(0, posSeconds - (window / 2));

            var audioStreams = item.GetMediaStreams()?.Where(s => s.Type == MediaStreamType.Audio).ToList();
            var activeAudio = audioStreams?.FirstOrDefault(s => s.IsDefault) ?? audioStreams?.FirstOrDefault();
            var audioOk = false;
            if (cfg.EnableMusicRecognition && !skipMusic && (existing == null || !existing.MusicChecked))
            {
                var audioArgs = new List<string>
                {
                    "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                    "-protocol_whitelist", "file",
                    "-threads", "1",
                    "-ss", audioStart.ToString(CultureInfo.InvariantCulture),
                    "-t", window.ToString(CultureInfo.InvariantCulture),
                    "-i", item.Path
                };
                if (activeAudio != null)
                {
                    audioArgs.Add("-map");
                    audioArgs.Add($"0:{activeAudio.Index}");
                }
                audioArgs.AddRange(new[] { "-vn", "-sn", "-dn", "-acodec", "libmp3lame", "-q:a", "4", audioPath });
                var (audioExit, _) = await RunFfmpegAsync(ffmpeg, audioArgs.ToArray(), ct);
                audioOk = audioExit == 0 && File.Exists(audioPath) && new FileInfo(audioPath).Length > 0;
            }

            var hasFrame = needFace && File.Exists(framePath) && new FileInfo(framePath).Length > 0;
            var hasAudio = !skipMusic && (existing == null || !existing.MusicChecked) && audioOk;
            var castList = hasFrame ? BuildCastPayload(item, cfg.JellyfinInternalUrl, allCast, preferEnrichedFirst: isAnimated) : new List<object>();
            var speakerHints = (hasFrame && isAnimated) ? await ExtractAssSpeakerHintsAsync(item, posSeconds, tempDir, ct) : new List<string>();
            var workerMode = isAnimated ? "anime" : "live";
            var displayLabel = item is MediaBrowser.Controller.Entities.TV.Episode ep
                ? (!string.IsNullOrWhiteSpace(ep.SeriesName)
                    ? $"{ep.SeriesName} - S{ep.ParentIndexNumber ?? 0:D2}E{ep.IndexNumber ?? 0:D2}"
                    : (item.Name ?? string.Empty))
                : (item.ProductionYear.HasValue ? $"{item.Name} ({item.ProductionYear.Value})" : (item.Name ?? string.Empty));

            (List<XRayActor> Actors, XRayMusic? Music, bool MusicOk) workerResult = (new List<XRayActor>(), null, false);
            if (hasFrame || hasAudio)
            {
                workerResult = await CallWorkerAsync(cfg, hasFrame ? framePath : null, hasAudio ? audioPath : null, castList, isBackground, ct, workerMode, speakerHints, itemId.ToString("N"), itemId.ToString("N"), displayLabel, posSeconds);
            }

            // 5.1/7.1 sesli içeriklerde ilk Shazam boş dönerse merkez (diyalog) kanalını çıkarıp sadece FL+FR (müzik) ile 1 kez daha dene
            if (hasAudio && workerResult.Music == null)
            {
                var audioChannels = activeAudio?.Channels ?? 2;
                if (audioChannels > 2)
                {
                    var musicOnlyPath = Path.Combine(tempDir, "audio_flfr.mp3");
                    var flfrArgs = new List<string>
                    {
                        "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                        "-protocol_whitelist", "file",
                        "-threads", "1",
                        "-ss", audioStart.ToString(CultureInfo.InvariantCulture),
                        "-t", window.ToString(CultureInfo.InvariantCulture),
                        "-i", item.Path
                    };
                    if (activeAudio != null)
                    {
                        flfrArgs.Add("-map");
                        flfrArgs.Add($"0:{activeAudio.Index}");
                    }
                    flfrArgs.AddRange(new[] { "-vn", "-sn", "-dn", "-af", "pan=stereo|c0=FL|c1=FR", "-acodec", "libmp3lame", "-q:a", "4", musicOnlyPath });
                    var (flfrExit, _) = await RunFfmpegAsync(ffmpeg, flfrArgs.ToArray(), ct);
                    if (flfrExit == 0 && File.Exists(musicOnlyPath) && new FileInfo(musicOnlyPath).Length > 0)
                    {
                        try
                        {
                            var retry = await CallWorkerAsync(cfg, null, musicOnlyPath, new List<object>(), isBackground, ct, workerMode, null, itemId.ToString("N"), itemId.ToString("N"), displayLabel, posSeconds);
                            if (retry.Music != null)
                            {
                                workerResult = (workerResult.Actors, retry.Music, true);
                            }
                            else if (retry.MusicOk)
                            {
                                workerResult = (workerResult.Actors, workerResult.Music, true);
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "FL+FR surround music retry failed for {Item} at {Sec}s", item.Name, posSeconds);
                        }
                    }
                }
            }

            var storedActors = hasFrame
                ? workerResult.Actors
                : (existing != null ? existing.Actors.ToList() : new List<XRayActor>());

            var entry = new XRaySceneEntry
            {
                BucketSeconds = bucket,
                Actors = storedActors,
                Music = existing?.MusicChecked == true ? existing.Music : workerResult.Music,
                MusicChecked = (existing?.MusicChecked == true) || (hasAudio && workerResult.MusicOk),
                FaceChecked = hasFrame || (existing?.FaceChecked == true)
            };

            if (cfg.SaveSidecarFiles)
            {
                await _sidecarStore.SaveSceneAsync(item, entry, cfg.SidecarFormat, ct, flushToDisk);
            }

            var responseActors = isAnimated && entry.Actors.Count == 0 ? allCast.Take(5).ToList() : entry.Actors;
            return new XRayAnalyzeResponse
            {
                Enabled = true,
                Cached = false,
                Exact = true,
                MusicChecked = entry.MusicChecked,
                PositionSeconds = posSeconds,
                ItemId = item.Id.ToString("N"),
                ItemName = item.Name,
                SeriesName = seriesName,
                EpisodeLabel = episodeLabel,
                Overview = item.Overview,
                LogoItemId = logoItemId,
                Actors = responseActors,
                AllCast = allCast,
                Music = entry.Music
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "X-Ray analysis failed for {ItemId} at {Seconds}s", itemId, posSeconds);
            if (!isBackground)
            {
                _logService.Log("WARN", "Live", $"Analyze failed for {item.Name} at {posSeconds}s: {ex.Message}");
            }
            return new XRayAnalyzeResponse { Error = isBackground ? ex.Message : "Analysis failed. Check server logs." };
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
            catch
            {
            }
        }
        }
        finally
        {
            if (!isBackground)
            {
                Interlocked.Decrement(ref _activeLiveRequests);
            }
        }
    }

    private List<object> BuildCastPayload(BaseItem item, string jellyfinBaseUrl, List<XRayActor>? enrichedCast = null, bool preferEnrichedFirst = false)
    {
        var baseUrl = jellyfinBaseUrl.TrimEnd('/');
        var itemPeople = new List<PersonInfo>(_libraryManager.GetPeople(item));
        var seriesPeople = new List<PersonInfo>();

        if (item is Episode ep && ep.SeriesId != Guid.Empty)
        {
            var series = _libraryManager.GetItemById(ep.SeriesId);
            if (series != null)
            {
                seriesPeople.AddRange(_libraryManager.GetPeople(series));
            }
        }

        var result = new List<object>();
        var dedup = new CastDeduplicator();

        var isAnimated = IsAnimatedItem(item);
        void AddEnriched()
        {
            if (enrichedCast == null) return;
            foreach (var extra in enrichedCast)
            {
                if (result.Count >= 80) break;
                if (string.IsNullOrWhiteSpace(extra.Name) || string.IsNullOrWhiteSpace(extra.ImageUrl)) continue;
                string? tmdbPersonId = !string.IsNullOrWhiteSpace(extra.TmdbId)
                    ? extra.TmdbId
                    : (extra.Id.StartsWith("tmdb-", StringComparison.Ordinal) ? extra.Id.Substring(5) : null);

                var checkCharacter = isAnimated || extra.Id.StartsWith("tvmaze-", StringComparison.Ordinal);
                if (!dedup.TryAdd(extra.Name, tmdbPersonId, extra.Character, checkCharacter))
                {
                    continue;
                }

                if (isExternalId(extra.Id))
                {
                    EnsurePortraitRegistered(extra.Id, extra.ImageUrl, queueDownload: false);
                }
                var workerImgUrl = isExternalId(extra.Id)
                    ? $"{baseUrl}/XRay/Portrait/{Uri.EscapeDataString(extra.Id)}"
                    : extra.ImageUrl;
                result.Add(new
                {
                    id = extra.Id,
                    tmdb_id = tmdbPersonId,
                    name = extra.Name,
                    character = extra.Character,
                    image_url = workerImgUrl
                });
            }
        }

        void AddPeopleList(IEnumerable<PersonInfo> people)
        {
            foreach (var p in people
                .Where(p => p.Type == PersonKind.Actor || p.Type == PersonKind.GuestStar))
            {
                if (result.Count >= 80) break;
                var personEntity = _libraryManager.GetPerson(p.Name);
                var pid = personEntity != null ? personEntity.Id.ToString("N") : p.Name;
                string? tmdbId = null;
                if (personEntity != null && personEntity.ProviderIds != null)
                {
                    personEntity.ProviderIds.TryGetValue("Tmdb", out tmdbId);
                }
                var imgUrl = personEntity != null
                    ? $"{baseUrl}/Items/{personEntity.Id:N}/Images/Primary?maxWidth=400"
                    : p.ImageUrl;

                if (string.IsNullOrWhiteSpace(imgUrl))
                {
                    continue;
                }

                if (!dedup.TryAdd(p.Name, tmdbId, p.Role, checkCharacter: isAnimated))
                {
                    continue;
                }

                result.Add(new
                {
                    id = pid,
                    tmdb_id = tmdbId,
                    name = p.Name,
                    character = string.IsNullOrWhiteSpace(p.Role) ? null : p.Role,
                    image_url = imgUrl
                });
            }
        }

        if (preferEnrichedFirst && isAnimated && enrichedCast != null)
        {
            var aniOnly = enrichedCast.Where(e => e.Id.StartsWith("anilist-", StringComparison.Ordinal)).ToList();
            if (aniOnly.Count > 0)
            {
                foreach (var extra in aniOnly)
                {
                    if (result.Count >= 80) break;
                    if (string.IsNullOrWhiteSpace(extra.ImageUrl)) continue;
                    var charName = extra.Character ?? extra.Name;
                    if (!dedup.TryAdd(extra.Name, null, charName, checkCharacter: true, allowMultiRolePerActor: true))
                    {
                        continue;
                    }
                    EnsurePortraitRegistered(extra.Id, extra.ImageUrl, queueDownload: false);
                    result.Add(new
                    {
                        id = extra.Id,
                        tmdb_id = (string?)null,
                        name = extra.Name,
                        character = extra.Character,
                        image_url = $"{baseUrl}/XRay/Portrait/{Uri.EscapeDataString(extra.Id)}"
                    });
                }
                _logger.LogInformation("X-Ray anime cast payload for {ItemName}: {Count} characters", item.Name, result.Count);
                return result;
            }
        }
        if (preferEnrichedFirst)
        {
            AddEnriched();
        }

        AddPeopleList(itemPeople);
        if (!preferEnrichedFirst)
        {
            AddEnriched();
        }
        AddPeopleList(seriesPeople);

        _logger.LogInformation("X-Ray cast payload for {ItemName}: {Count} actors", item.Name, result.Count);
        return result;
    }

    private static bool isExternalId(string? id)
    {
        return !string.IsNullOrEmpty(id) &&
               (id.StartsWith("tvmaze-", StringComparison.Ordinal) ||
                id.StartsWith("tmdb-", StringComparison.Ordinal) ||
                id.StartsWith("anilist-", StringComparison.Ordinal));
    }

    public string GetPortraitsDirectory() => _portraitCache.GetPortraitsDirectory();

    public string GetSafePortraitPath(string id) => _portraitCache.GetSafePortraitPath(id);

    private static string? SanitizeHttpUrl(string? url) => PortraitCache.SanitizeHttpUrl(url);

    public Task<string?> GetOrDownloadPortraitAsync(string id, CancellationToken ct) =>
        _portraitCache.GetOrDownloadAsync(id, ct);

    private static void TrimAuxCache<TKey, TVal>(ConcurrentDictionary<TKey, TVal> cache, int maxSize) where TKey : notnull
    {
        if (cache.Count <= maxSize) return;
        var toRemove = cache.Keys.Take(Math.Max(1, maxSize / 4)).ToList();
        foreach (var k in toRemove)
        {
            cache.TryRemove(k, out _);
        }
    }

    private void EnsurePortraitRegistered(string id, string? remoteUrl, bool queueDownload) =>
        _portraitCache.EnsureRegistered(id, remoteUrl, queueDownload);

    private void CachePortraitInBackground(string id, string remoteUrl) =>
        _portraitCache.EnsureRegistered(id, remoteUrl, queueDownload: true);

    public bool IsAnimatedItem(BaseItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.Path) &&
            (item.Path.Contains("/anime/", StringComparison.OrdinalIgnoreCase) ||
             item.Path.Contains("\\anime\\", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (item.Genres.Any(g => g.Equals("Anime", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (item is Episode ep && ep.SeriesId != Guid.Empty)
        {
            var series = _libraryManager.GetItemById(ep.SeriesId);
            if (series != null && series.Genres.Any(g => g.Equals("Anime", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true for anime as well as Western Animation/Animasyon titles
    /// so background live-action pre-scanning skips all animated media
    /// without forcing anime-only CCIP/AniList mode during live playback.
    /// </summary>
    public bool ShouldSkipPreScan(BaseItem item)
    {
        if (IsAnimatedItem(item)) return true;

        static bool IsNonAnimeAnimationGenre(string g) =>
            g.Equals("Animation", StringComparison.OrdinalIgnoreCase) ||
            g.Equals("Animasyon", StringComparison.OrdinalIgnoreCase);

        if (item.Genres.Any(IsNonAnimeAnimationGenre))
        {
            return true;
        }

        if (item is Episode ep && ep.SeriesId != Guid.Empty)
        {
            var series = _libraryManager.GetItemById(ep.SeriesId);
            if (series != null && series.Genres.Any(IsNonAnimeAnimationGenre))
            {
                return true;
            }
        }

        return false;
    }

    private string? GetLogoItemId(BaseItem item)
    {
        if (item.HasImage(ImageType.Logo))
        {
            return item.Id.ToString("N");
        }

        if (item is Episode ep && ep.SeriesId != Guid.Empty)
        {
            var series = _libraryManager.GetItemById(ep.SeriesId);
            if (series != null && series.HasImage(ImageType.Logo))
            {
                return series.Id.ToString("N");
            }
        }

        return null;
    }

    private (string? SeriesName, string? EpisodeLabel) GetMediaLabels(BaseItem item)
    {
        if (item is Episode ep)
        {
            var sNum = ep.ParentIndexNumber ?? 0;
            var eNum = ep.IndexNumber ?? 0;
            var epLabel = $"S{sNum:D2} · E{eNum:D2}";
            return (ep.SeriesName, epLabel);
        }

        return (item.ProductionYear?.ToString(CultureInfo.InvariantCulture), null);
    }

    private List<XRayActor> BuildAllCastDtos(BaseItem item, string jellyfinBaseUrl)
    {
        var baseUrl = jellyfinBaseUrl.TrimEnd('/');
        var allPeople = new List<PersonInfo>(_libraryManager.GetPeople(item));
        if (item is Episode ep && ep.SeriesId != Guid.Empty)
        {
            var series = _libraryManager.GetItemById(ep.SeriesId);
            if (series != null)
            {
                allPeople.AddRange(_libraryManager.GetPeople(series));
            }
        }

        var list = new List<XRayActor>();
        var dedup = new CastDeduplicator();
        var isAnimated = IsAnimatedItem(item);
        foreach (var p in allPeople
            .Where(p => p.Type == PersonKind.Actor || p.Type == PersonKind.GuestStar))
        {
            var personEntity = _libraryManager.GetPerson(p.Name);
            if (personEntity == null) continue;
            string? tmdbId = null;
            if (personEntity.ProviderIds != null)
            {
                personEntity.ProviderIds.TryGetValue("Tmdb", out tmdbId);
            }
            if (!dedup.TryAdd(p.Name, tmdbId, p.Role, checkCharacter: isAnimated)) continue;
            list.Add(new XRayActor
            {
                Id = personEntity.Id.ToString("N"),
                Name = p.Name,
                Character = string.IsNullOrWhiteSpace(p.Role) ? null : p.Role,
                ImageUrl = $"{baseUrl}/Items/{personEntity.Id:N}/Images/Primary?maxWidth=400",
                Confidence = 1.0,
                TmdbId = tmdbId
            });
        }
        return list;
    }

    private List<XRayActor> BuildCachedEnrichedCastDtos(BaseItem item, Configuration.PluginConfiguration cfg)
    {
        var baseCast = BuildAllCastDtos(item, cfg.JellyfinInternalUrl);
        if (IsAnimatedItem(item))
        {
            var (seasonItem, seriesItem) = ResolveAniListTargets(item);
            List<XRayActor>? aniCached = null;
            if (seasonItem != null && _aniListCastCache.TryGetValue(seasonItem.Id, out var sc) && sc.Count > 0)
            {
                aniCached = sc;
            }
            else if (_aniListCastCache.TryGetValue(seriesItem.Id, out var rc) && rc.Count > 0)
            {
                aniCached = rc;
            }
            if (aniCached != null)
            {
                foreach (var a in aniCached)
                {
                    if (isExternalId(a.Id)) EnsurePortraitRegistered(a.Id, a.ImageUrl, queueDownload: false);
                }
                return MergeCastDtos(aniCached, baseCast, deduplicateByCharacter: true);
            }
        }
        if (!_extraCastCache.TryGetValue(item.Id, out var extra) || extra.Count == 0)
        {
            return baseCast;
        }
        foreach (var a in extra)
        {
            if (isExternalId(a.Id)) EnsurePortraitRegistered(a.Id, a.ImageUrl, queueDownload: false);
        }
        return MergeCastDtos(baseCast, extra, deduplicateByCharacter: IsAnimatedItem(item));
    }

    private async Task<List<XRayActor>> BuildEnrichedCastDtosAsync(BaseItem item, Configuration.PluginConfiguration cfg, CancellationToken ct)
    {
        var baseCast = BuildAllCastDtos(item, cfg.JellyfinInternalUrl);
        if (IsAnimatedItem(item))
        {
            var aniCast = await GetAniListCastAsync(item, ct);
            if (aniCast.Count > 0)
            {
                return MergeCastDtos(aniCast, baseCast, deduplicateByCharacter: true);
            }
        }
        var extra = await GetExtraCastAsync(item, cfg, ct);
        if (extra.Count == 0)
        {
            return baseCast;
        }
        return MergeCastDtos(baseCast, extra, deduplicateByCharacter: IsAnimatedItem(item));
    }

    private (BaseItem? seasonItem, BaseItem seriesItem) ResolveAniListTargets(BaseItem item)
    {
        if (item is Episode ep)
        {
            var season = ep.SeasonId != Guid.Empty ? _libraryManager.GetItemById(ep.SeasonId) : null;
            var series = ep.SeriesId != Guid.Empty ? (_libraryManager.GetItemById(ep.SeriesId) ?? item) : item;
            return (season, series);
        }
        return (null, item);
    }

    private async Task<List<XRayActor>> GetAniListCastAsync(BaseItem item, CancellationToken ct)
    {
        var (seasonItem, seriesItem) = ResolveAniListTargets(item);
        var cacheItem = seasonItem ?? seriesItem;

        if (_aniListCastCache.TryGetValue(cacheItem.Id, out var cached))
        {
            foreach (var a in cached)
            {
                if (isExternalId(a.Id)) EnsurePortraitRegistered(a.Id, a.ImageUrl, queueDownload: false);
            }
            return cached;
        }
        if (_aniListNegUntil.TryGetValue(cacheItem.Id, out var negUntil) && DateTime.UtcNow < negUntil)
        {
            return new List<XRayActor>();
        }

        var lazy = _aniListInflight.GetOrAdd(cacheItem.Id, _ => new Lazy<Task<List<XRayActor>>>(() => FetchAniListCastCoreAsync(seasonItem, seriesItem)));
        return await lazy.Value.WaitAsync(ct);
    }

    private async Task<List<XRayActor>> FetchAniListCastCoreAsync(BaseItem? seasonItem, BaseItem seriesItem)
    {
        var cacheKeyItem = seasonItem ?? seriesItem;
        var collected = new List<XRayActor>();
        try
        {
            int? aniListId = null;
            string? searchTitle = null;

            // Prefer the specific season's AniList ID / title so multi-season anime show that season's popular cast
            if (seasonItem?.ProviderIds != null &&
                seasonItem.ProviderIds.TryGetValue("AniList", out var seasonRawId) &&
                int.TryParse(seasonRawId, out var parsedSeasonId))
            {
                aniListId = parsedSeasonId;
            }
            else if (seasonItem != null && (seasonItem.IndexNumber ?? 0) >= 2 && !string.IsNullOrWhiteSpace(seriesItem.Name))
            {
                searchTitle = $"{seriesItem.Name} Season {seasonItem.IndexNumber}";
            }
            else if (seriesItem.ProviderIds != null &&
                     seriesItem.ProviderIds.TryGetValue("AniList", out var rawId) &&
                     int.TryParse(rawId, out var parsedId))
            {
                aniListId = parsedId;
            }
            else
            {
                searchTitle = seriesItem.Name;
            }

            async Task<JsonDocument?> QueryAniListAsync(int? id, string? search)
            {
                var query = id.HasValue
                    ? @"query ($id: Int) { Media(id: $id, type: ANIME) { characters(sort: [ROLE, FAVOURITES_DESC], perPage: 30) { edges { node { id name { full } image { large } } voiceActors(language: JAPANESE) { name { full } } } } } }"
                    : @"query ($search: String) { Media(search: $search, type: ANIME) { characters(sort: [ROLE, FAVOURITES_DESC], perPage: 30) { edges { node { id name { full } image { large } } voiceActors(language: JAPANESE) { name { full } } } } } }";
                var variables = id.HasValue ? (object)new { id = id.Value } : new { search = search ?? string.Empty };
                var payload = JsonSerializer.Serialize(new { query, variables });
                var client = _httpClientFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(6);
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var resp = await client.PostAsync("https://graphql.anilist.co", content);
                if (!resp.IsSuccessStatusCode)
                {
                    return null;
                }
                var json = await resp.Content.ReadAsStringAsync();
                return JsonDocument.Parse(json);
            }

            using var primaryDoc = await QueryAniListAsync(aniListId, searchTitle);
            JsonDocument? doc = primaryDoc;
            JsonDocument? fallbackDoc = null;

            bool HasEdges(JsonDocument? d) =>
                d != null &&
                d.RootElement.ValueKind == JsonValueKind.Object &&
                d.RootElement.TryGetProperty("data", out var dataEl) &&
                dataEl.ValueKind == JsonValueKind.Object &&
                dataEl.TryGetProperty("Media", out var mediaEl) &&
                mediaEl.ValueKind == JsonValueKind.Object &&
                mediaEl.TryGetProperty("characters", out var charsEl) &&
                charsEl.ValueKind == JsonValueKind.Object &&
                charsEl.TryGetProperty("edges", out var edgesEl) &&
                edgesEl.ValueKind == JsonValueKind.Array &&
                edgesEl.GetArrayLength() > 0;

            // Fall back to the parent series if season-specific lookup returned nothing
            if (!HasEdges(doc) && seasonItem != null)
            {
                int? seriesAniId = seriesItem.ProviderIds != null &&
                                   seriesItem.ProviderIds.TryGetValue("AniList", out var sRaw) &&
                                   int.TryParse(sRaw, out var parsedSeriesId)
                    ? parsedSeriesId
                    : null;
                int? fallbackId = (seriesAniId.HasValue && seriesAniId != aniListId) ? seriesAniId : null;
                fallbackDoc = await QueryAniListAsync(fallbackId, seriesItem.Name);
                doc = fallbackDoc;
            }

            try
            {
                if (!HasEdges(doc))
                {
                    TrimAuxCache(_aniListNegUntil, MaxAuxCacheItems);
                    _aniListNegUntil[cacheKeyItem.Id] = DateTime.UtcNow.AddMinutes(30);
                    return collected;
                }

                var edgesEl = doc!.RootElement.GetProperty("data").GetProperty("Media").GetProperty("characters").GetProperty("edges");
                foreach (var edge in edgesEl.EnumerateArray())
                {
                    if (edge.ValueKind != JsonValueKind.Object || !edge.TryGetProperty("node", out var nodeEl) || nodeEl.ValueKind != JsonValueKind.Object) continue;
                    var charName = nodeEl.TryGetProperty("name", out var cnEl) && cnEl.ValueKind == JsonValueKind.Object && cnEl.TryGetProperty("full", out var cnfEl) && cnfEl.ValueKind == JsonValueKind.String ? cnfEl.GetString() : null;
                    var charImg = nodeEl.TryGetProperty("image", out var ciEl) && ciEl.ValueKind == JsonValueKind.Object && ciEl.TryGetProperty("large", out var cilEl) && cilEl.ValueKind == JsonValueKind.String ? SanitizeHttpUrl(cilEl.GetString()) : null;
                    if (string.IsNullOrWhiteSpace(charName) || string.IsNullOrWhiteSpace(charImg)) continue;

                    string? vaName = null;
                    if (edge.TryGetProperty("voiceActors", out var vaArr) && vaArr.ValueKind == JsonValueKind.Array)
                    {
                        var firstVa = vaArr.EnumerateArray().FirstOrDefault();
                        if (firstVa.ValueKind == JsonValueKind.Object && firstVa.TryGetProperty("name", out var vnEl) && vnEl.ValueKind == JsonValueKind.Object && vnEl.TryGetProperty("full", out var vnfEl) && vnfEl.ValueKind == JsonValueKind.String)
                        {
                            vaName = vnfEl.GetString();
                        }
                    }

                    var cid = nodeEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out var parsedCid)
                        ? parsedCid.ToString(CultureInfo.InvariantCulture)
                        : charName;
                    var extId = $"anilist-{cid}";
                    CachePortraitInBackground(extId, charImg);
                    collected.Add(new XRayActor
                    {
                        Id = extId,
                        Name = string.IsNullOrWhiteSpace(vaName) ? charName : vaName,
                        Character = charName,
                        ImageUrl = charImg,
                        Confidence = 1.0
                    });
                }
            }
            finally
            {
                fallbackDoc?.Dispose();
            }

            TrimAuxCache(_aniListCastCache, MaxAuxCacheItems);
            _aniListCastCache[cacheKeyItem.Id] = collected;
            _aniListNegUntil.TryRemove(cacheKeyItem.Id, out _);
        }
        catch (Exception ex)
        {
            TrimAuxCache(_aniListNegUntil, MaxAuxCacheItems);
            _aniListNegUntil[cacheKeyItem.Id] = DateTime.UtcNow.AddMinutes(5);
            _logger.LogDebug(ex, "AniList cast fetch skipped for {Item}", cacheKeyItem.Name);
        }
        finally
        {
            _aniListInflight.TryRemove(cacheKeyItem.Id, out _);
        }
        return collected;
    }

    private async Task<List<string>> ExtractAssSpeakerHintsAsync(BaseItem item, int posSeconds, string tempDir, CancellationToken ct)
    {
        var hints = new List<string>();
        try
        {
            var winStart = Math.Max(0, posSeconds - 4);
            var winEnd = posSeconds + 4;
            var ignoredTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "sign", "signs", "op", "ed", "opening", "ending", "note", "notes",
                "title", "credits", "fx", "karaoke", "default", "typesetting", "ts"
            };

            List<string> ParseAssDialogueHints(string assContent)
            {
                var found = new List<string>();
                if (string.IsNullOrWhiteSpace(assContent)) return found;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var inEvents = false;
                int startIdx = 1, endIdx = 2, actorIdx = 4, fieldCount = 10;

                foreach (var rawLine in assContent.Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0) continue;
                    if (line.StartsWith("[", StringComparison.Ordinal))
                    {
                        inEvents = line.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
                        continue;
                    }
                    if (inEvents && line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                    {
                        var cols = line.Substring(7).Split(',').Select(c => c.Trim().ToLowerInvariant()).ToArray();
                        if (cols.Length >= 4)
                        {
                            fieldCount = cols.Length;
                            var si = Array.IndexOf(cols, "start");
                            var ei = Array.IndexOf(cols, "end");
                            var ai = Array.IndexOf(cols, "name");
                            if (ai < 0) ai = Array.IndexOf(cols, "actor");
                            if (si >= 0) startIdx = si;
                            if (ei >= 0) endIdx = ei;
                            if (ai >= 0) actorIdx = ai;
                        }
                        continue;
                    }
                    if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase)) continue;
                    var parts = line.Substring(9).Split(',', fieldCount);
                    var maxReq = Math.Max(startIdx, Math.Max(endIdx, actorIdx));
                    if (parts.Length <= maxReq) continue;
                    if (!TryParseAssTime(parts[startIdx], out var sSec) || !TryParseAssTime(parts[endIdx], out var eSec)) continue;
                    if (eSec < winStart || sSec > winEnd) continue;

                    var actor = parts[actorIdx].Trim();
                    if (actor.Length < 2 || int.TryParse(actor, out _) || ignoredTags.Contains(actor)) continue;
                    if (seen.Add(actor))
                    {
                        found.Add(actor);
                        if (found.Count >= 10) break;
                    }
                }
                return found;
            }

            static int ScoreAssTrackName(string fileName, string baseStem, bool isForced)
            {
                var lower = fileName.ToLowerInvariant();
                if (isForced || lower.Contains(".signs", StringComparison.Ordinal) || lower.Contains(".sign.", StringComparison.Ordinal) ||
                    lower.Contains(".songs", StringComparison.Ordinal) || lower.Contains(".forced", StringComparison.Ordinal) ||
                    lower.Contains(".karaoke", StringComparison.Ordinal))
                {
                    return 2;
                }
                return Path.GetFileNameWithoutExtension(fileName).Equals(baseStem, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            }

            var dir = Path.GetDirectoryName(item.Path);
            var baseName = Path.GetFileNameWithoutExtension(item.Path);
            if (!string.IsNullOrWhiteSpace(dir) && !string.IsNullOrWhiteSpace(baseName) && Directory.Exists(dir))
            {
                var extFiles = Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly)
                    .Where(f =>
                    {
                        var ext = Path.GetExtension(f);
                        if (!string.Equals(ext, ".ass", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(ext, ".ssa", StringComparison.OrdinalIgnoreCase))
                            return false;
                        var stem = Path.GetFileNameWithoutExtension(f);
                        return stem.Equals(baseName, StringComparison.OrdinalIgnoreCase) ||
                               stem.StartsWith(baseName + ".", StringComparison.OrdinalIgnoreCase);
                    })
                    .OrderBy(f => ScoreAssTrackName(Path.GetFileName(f), baseName, false))
                    .ThenBy(f => f, StringComparer.OrdinalIgnoreCase);

                foreach (var extAss in extFiles)
                {
                    if (new FileInfo(extAss).Length > 10 * 1024 * 1024) continue;
                    var text = await File.ReadAllTextAsync(extAss, ct);
                    var parsed = ParseAssDialogueHints(text);
                    if (parsed.Count > 0) return parsed;
                }
            }

            var streams = item.GetMediaStreams()?.Where(s =>
                s.Type == MediaStreamType.Subtitle &&
                (string.Equals(s.Codec, "ass", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(s.Codec, "ssa", StringComparison.OrdinalIgnoreCase))).ToList();

            var extStream = streams?
                .Where(s => s.IsExternal && !string.IsNullOrWhiteSpace(s.Path) && File.Exists(s.Path))
                .OrderBy(s => ScoreAssTrackName(Path.GetFileName(s.Path!), baseName ?? string.Empty, s.IsForced))
                .FirstOrDefault();
            if (extStream != null)
            {
                if (new FileInfo(extStream.Path!).Length <= 10 * 1024 * 1024)
                {
                    var parsed = ParseAssDialogueHints(await File.ReadAllTextAsync(extStream.Path!, ct));
                    if (parsed.Count > 0) return parsed;
                }
            }

            var assStream = streams?.FirstOrDefault(s => !s.IsExternal && s.IsDefault && !s.IsForced)
                ?? streams?.FirstOrDefault(s => !s.IsExternal && !s.IsForced)
                ?? streams?.FirstOrDefault(s => !s.IsExternal);
            var ffmpeg = _mediaEncoder.EncoderPath;
            if (assStream != null && !string.IsNullOrWhiteSpace(ffmpeg))
            {
                var subPath = Path.Combine(tempDir, "sub.ass");
                var start = Math.Max(0, posSeconds - 6);
                var subArgs = new[]
                {
                    "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                    "-protocol_whitelist", "file",
                    "-threads", "1",
                    "-ss", start.ToString(CultureInfo.InvariantCulture),
                    "-copyts",
                    "-t", "45",
                    "-i", item.Path,
                    "-vn", "-an", "-dn",
                    "-map", $"0:{assStream.Index}",
                    "-c:s", "ass", subPath
                };
                var (subExit, _) = await RunFfmpegAsync(ffmpeg, subArgs, ct, timeoutSeconds: 8);
                if (subExit == 0 && File.Exists(subPath) && new FileInfo(subPath).Length > 0)
                {
                    hints = ParseAssDialogueHints(await File.ReadAllTextAsync(subPath, ct));
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ASS speaker hint extraction skipped for {Item}", item.Name);
        }
        return hints;
    }

    private static bool TryParseAssTime(string raw, out double seconds)
    {
        seconds = 0;
        var p = raw.Trim().Split(':');
        if (p.Length != 3) return false;
        if (!int.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)) return false;
        if (!int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m)) return false;
        if (!double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) return false;
        seconds = h * 3600 + m * 60 + s;
        return true;
    }

    private static List<XRayActor> MergeCastDtos(List<XRayActor> baseCast, List<XRayActor> extra, bool deduplicateByCharacter = false)
    {
        var merged = new List<XRayActor>(baseCast.Count + extra.Count);
        var dedup = new CastDeduplicator();
        foreach (var actor in baseCast)
        {
            if (dedup.TryAdd(actor.Name, ExtractTmdbId(actor), actor.Character, deduplicateByCharacter, allowMultiRolePerActor: deduplicateByCharacter))
            {
                merged.Add(actor);
            }
        }
        foreach (var actor in extra)
        {
            var checkCharacter = deduplicateByCharacter || actor.Id.StartsWith("tvmaze-", StringComparison.Ordinal);
            if (dedup.TryAdd(actor.Name, ExtractTmdbId(actor), actor.Character, checkCharacter, allowMultiRolePerActor: deduplicateByCharacter))
            {
                merged.Add(actor);
            }
        }
        return merged;
    }

    private static string? ExtractTmdbId(XRayActor actor)
    {
        if (!string.IsNullOrWhiteSpace(actor.TmdbId)) return actor.TmdbId;
        return actor.Id.StartsWith("tmdb-", StringComparison.Ordinal) ? actor.Id.Substring(5) : null;
    }

    /// <summary>
    /// Deduplicates cast members across Jellyfin, TMDB, and TVMaze using TMDB person IDs,
    /// diacritic/punctuation-normalized names, middle-initial matching, and (for TVMaze) character names.
    /// </summary>
    private sealed class CastDeduplicator
    {
        private static readonly Regex PunctuationRegex = new(@"[\.\-\'’_,]+", RegexOptions.Compiled);
        private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);
        private static readonly Regex ParenSuffixRegex = new(@"\s*\([^)]*\)\s*", RegexOptions.Compiled);
        private static readonly HashSet<string> GenericRoles = new(StringComparer.Ordinal)
        {
            "self", "himself", "herself", "narrator", "voice", "uncredited", "unknown",
            "guard", "cop", "officer", "police officer", "doctor", "nurse", "reporter",
            "soldier", "waiter", "waitress", "driver", "man", "woman", "boy", "girl"
        };

        private readonly HashSet<string> _tmdbIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _normalizedNames = new(StringComparer.Ordinal);
        private readonly HashSet<string> _twoTokenNames = new(StringComparer.Ordinal);
        private readonly HashSet<string> _initialedFirstLast = new(StringComparer.Ordinal);
        private readonly HashSet<string> _characterNames = new(StringComparer.Ordinal);

        public bool TryAdd(string? name, string? tmdbId = null, string? character = null, bool checkCharacter = false, bool allowMultiRolePerActor = false)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;

            if (!allowMultiRolePerActor && !string.IsNullOrWhiteSpace(tmdbId) && _tmdbIds.Contains(tmdbId.Trim()))
            {
                return false;
            }

            var normName = NormalizeText(name);
            if (string.IsNullOrEmpty(normName)) return false;

            var normChar = NormalizeCharacter(character);
            if (allowMultiRolePerActor && checkCharacter && normChar != null)
            {
                if (_characterNames.Contains(normChar))
                {
                    return false;
                }
                _characterNames.Add(normChar);
                _normalizedNames.Add(normName);
                if (!string.IsNullOrWhiteSpace(tmdbId))
                {
                    _tmdbIds.Add(tmdbId.Trim());
                }
                return true;
            }

            if (_normalizedNames.Contains(normName))
            {
                return false;
            }

            var tokens = normName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 2)
            {
                var flKey = $"{tokens[0]}|{tokens[1]}";
                if (_initialedFirstLast.Contains(flKey))
                {
                    return false;
                }
            }
            else if (tokens.Length == 3 && tokens[1].Length == 1)
            {
                var twoKey = $"{tokens[0]} {tokens[2]}";
                if (_twoTokenNames.Contains(twoKey))
                {
                    return false;
                }
            }

            if (checkCharacter && normChar != null && _characterNames.Contains(normChar))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(tmdbId))
            {
                _tmdbIds.Add(tmdbId.Trim());
            }
            _normalizedNames.Add(normName);
            if (tokens.Length == 2)
            {
                _twoTokenNames.Add(normName);
            }
            else if (tokens.Length == 3 && tokens[1].Length == 1)
            {
                _initialedFirstLast.Add($"{tokens[0]}|{tokens[2]}");
            }
            if (normChar != null)
            {
                _characterNames.Add(normChar);
            }

            return true;
        }

        private static string NormalizeText(string input)
        {
            var decomposed = input.Trim().Replace('ı', 'i').Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (var ch in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                {
                    sb.Append(ch);
                }
            }
            var stripped = PunctuationRegex.Replace(sb.ToString().ToLowerInvariant(), " ");
            return WhitespaceRegex.Replace(stripped, " ").Trim();
        }

        private static string? NormalizeCharacter(string? character)
        {
            if (string.IsNullOrWhiteSpace(character)) return null;
            var cleaned = ParenSuffixRegex.Replace(character, " ");
            var norm = NormalizeText(cleaned);
            if (norm.Length < 2 || GenericRoles.Contains(norm)) return null;
            return norm;
        }
    }

    private async Task<List<XRayActor>> GetExtraCastAsync(BaseItem item, Configuration.PluginConfiguration cfg, CancellationToken ct)
    {
        if (_extraCastCache.TryGetValue(item.Id, out var cached))
        {
            foreach (var a in cached)
            {
                if (isExternalId(a.Id)) EnsurePortraitRegistered(a.Id, a.ImageUrl, queueDownload: false);
            }
            return cached;
        }
        if (_extraCastNegUntil.TryGetValue(item.Id, out var negUntil) && DateTime.UtcNow < negUntil)
        {
            return new List<XRayActor>();
        }

        var lazy = _extraCastInflight.GetOrAdd(item.Id, _ => new Lazy<Task<List<XRayActor>>>(() => FetchExtraCastCoreAsync(item, cfg)));
        return await lazy.Value.WaitAsync(ct);
    }

    private async Task<List<XRayActor>> FetchExtraCastCoreAsync(BaseItem item, Configuration.PluginConfiguration cfg)
    {
        try
        {
        var collected = new List<XRayActor>();
        var dedup = new CastDeduplicator();
        foreach (var p in _libraryManager.GetPeople(item).Where(p => p.Type == PersonKind.Actor || p.Type == PersonKind.GuestStar))
        {
            var pe = _libraryManager.GetPerson(p.Name);
            if (pe == null) continue;
            string? tid = null;
            pe.ProviderIds?.TryGetValue("Tmdb", out tid);
            dedup.TryAdd(p.Name, tid, p.Role);
        }
        if (item is Episode baseEp && baseEp.SeriesId != Guid.Empty)
        {
            var baseSeries = _libraryManager.GetItemById(baseEp.SeriesId);
            if (baseSeries != null)
            {
                foreach (var p in _libraryManager.GetPeople(baseSeries).Where(p => p.Type == PersonKind.Actor || p.Type == PersonKind.GuestStar))
                {
                    var pe = _libraryManager.GetPerson(p.Name);
                    if (pe == null) continue;
                    string? tid = null;
                    pe.ProviderIds?.TryGetValue("Tmdb", out tid);
                    dedup.TryAdd(p.Name, tid, p.Role);
                }
            }
        }
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(6);
        var hadTransientError = false;

        // 1) TMDB episode/movie credits (guest_stars + cast)
        if (!string.IsNullOrWhiteSpace(cfg.TmdbApiKey))
        {
            try
            {
                string? tmdbUrl = null;
                if (item is Episode ep && ep.SeriesId != Guid.Empty && ep.ParentIndexNumber.HasValue && ep.IndexNumber.HasValue)
                {
                    var series = _libraryManager.GetItemById(ep.SeriesId);
                    if (series?.ProviderIds != null && series.ProviderIds.TryGetValue("Tmdb", out var sTmdb) && !string.IsNullOrWhiteSpace(sTmdb))
                    {
                        tmdbUrl = $"https://api.themoviedb.org/3/tv/{Uri.EscapeDataString(sTmdb.Trim())}/season/{ep.ParentIndexNumber.Value}/episode/{ep.IndexNumber.Value}/credits?api_key={Uri.EscapeDataString(cfg.TmdbApiKey)}";
                    }
                }
                else if (item.ProviderIds != null && item.ProviderIds.TryGetValue("Tmdb", out var mTmdb) && !string.IsNullOrWhiteSpace(mTmdb))
                {
                    tmdbUrl = $"https://api.themoviedb.org/3/movie/{Uri.EscapeDataString(mTmdb.Trim())}/credits?api_key={Uri.EscapeDataString(cfg.TmdbApiKey)}";
                }

                if (tmdbUrl != null)
                {
                    var json = await client.GetStringAsync(tmdbUrl);
                    using var doc = JsonDocument.Parse(json);
                    foreach (var propName in new[] { "guest_stars", "cast" })
                    {
                        if (!doc.RootElement.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
                        foreach (var el in arr.EnumerateArray())
                        {
                            if (el.ValueKind != JsonValueKind.Object) continue;
                            var name = el.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
                            var prof = el.TryGetProperty("profile_path", out var pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null;
                            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(prof)) continue;
                            if (!prof.StartsWith("/", StringComparison.Ordinal) || prof.Contains("..") || prof.Contains('@') || prof.Contains('?') || prof.Contains('#')) continue;
                            var cid = el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out var parsedCid)
                                ? parsedCid.ToString(CultureInfo.InvariantCulture)
                                : name;
                            var ch = el.TryGetProperty("character", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() : null;
                            if (!dedup.TryAdd(name, cid, ch)) continue;
                            var extId = $"tmdb-{cid}";
                            var remoteImg = $"https://image.tmdb.org/t/p/w500{prof}";
                            CachePortraitInBackground(extId, remoteImg);
                            collected.Add(new XRayActor
                            {
                                Id = extId,
                                Name = name,
                                Character = string.IsNullOrWhiteSpace(ch) ? null : ch,
                                ImageUrl = remoteImg,
                                Confidence = 1.0,
                                TmdbId = cid
                            });
                        }
                    }
                }
            }
            catch (HttpRequestException hex) when (hex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                _logger.LogDebug("TMDB returned 404 for {Item}", item.Name);
            }
            catch (Exception ex)
            {
                hadTransientError = true;
                _logger.LogDebug("TMDB extra cast fetch skipped for {Item}: {ErrType}", item.Name, ex.GetType().Name);
            }
        }

        // 2) TVMaze episode guestcast fallback (great for shows where TMDB lacks guest_stars like Flashpoint)
        if (cfg.EnableTvMazeGuestCast && item is Episode episode && episode.SeriesId != Guid.Empty && episode.ParentIndexNumber.HasValue && episode.IndexNumber.HasValue)
        {
            try
            {
                if (!_tvMazeShowIdCache.TryGetValue(episode.SeriesId, out var showId))
                {
                    var series = _libraryManager.GetItemById(episode.SeriesId);
                    if (series != null)
                    {
                        string? lookupUrl = null;
                        if (series.ProviderIds != null && series.ProviderIds.TryGetValue("Tvdb", out var tvdb) && !string.IsNullOrWhiteSpace(tvdb))
                        {
                            lookupUrl = $"https://api.tvmaze.com/lookup/shows?thetvdb={Uri.EscapeDataString(tvdb)}";
                        }
                        else if (series.ProviderIds != null && series.ProviderIds.TryGetValue("Imdb", out var imdb) && !string.IsNullOrWhiteSpace(imdb))
                        {
                            lookupUrl = $"https://api.tvmaze.com/lookup/shows?imdb={Uri.EscapeDataString(imdb)}";
                        }
                        else if (!string.IsNullOrWhiteSpace(series.Name))
                        {
                            lookupUrl = $"https://api.tvmaze.com/singlesearch/shows?q={Uri.EscapeDataString(series.Name)}";
                        }

                        if (lookupUrl != null)
                        {
                            var sJson = await client.GetStringAsync(lookupUrl);
                            using var sDoc = JsonDocument.Parse(sJson);
                            if (sDoc.RootElement.ValueKind == JsonValueKind.Object &&
                                sDoc.RootElement.TryGetProperty("id", out var sidEl) && sidEl.ValueKind == JsonValueKind.Number && sidEl.TryGetInt32(out var parsedSid))
                            {
                                showId = parsedSid;
                                TrimAuxCache(_tvMazeShowIdCache, MaxAuxCacheItems);
                                _tvMazeShowIdCache[episode.SeriesId] = showId;
                            }
                        }
                    }
                }

                if (showId > 0)
                {
                    var epUrl = $"https://api.tvmaze.com/shows/{showId}/episodebynumber?season={episode.ParentIndexNumber.Value}&number={episode.IndexNumber.Value}";
                    var epJson = await client.GetStringAsync(epUrl);
                    using var epDoc = JsonDocument.Parse(epJson);
                    if (epDoc.RootElement.ValueKind == JsonValueKind.Object &&
                        epDoc.RootElement.TryGetProperty("id", out var epIdEl) && epIdEl.ValueKind == JsonValueKind.Number && epIdEl.TryGetInt32(out var parsedEpId))
                    {
                        var gcUrl = $"https://api.tvmaze.com/episodes/{parsedEpId}/guestcast";
                        var gcJson = await client.GetStringAsync(gcUrl);
                        using var gcDoc = JsonDocument.Parse(gcJson);
                        if (gcDoc.RootElement.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var g in gcDoc.RootElement.EnumerateArray())
                            {
                                if (g.ValueKind != JsonValueKind.Object || !g.TryGetProperty("person", out var pEl) || pEl.ValueKind != JsonValueKind.Object) continue;
                                var name = pEl.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
                                if (string.IsNullOrWhiteSpace(name)) continue;

                                string? img = null;
                                if (pEl.TryGetProperty("image", out var iEl) && iEl.ValueKind == JsonValueKind.Object)
                                {
                                    if (iEl.TryGetProperty("medium", out var mEl) && mEl.ValueKind == JsonValueKind.String) img = mEl.GetString();
                                    if (string.IsNullOrWhiteSpace(img) && iEl.TryGetProperty("original", out var oEl) && oEl.ValueKind == JsonValueKind.String) img = oEl.GetString();
                                }
                                img = SanitizeHttpUrl(img);
                                if (string.IsNullOrWhiteSpace(img)) continue;

                                string? ch = null;
                                if (g.TryGetProperty("character", out var cEl) && cEl.ValueKind == JsonValueKind.Object && cEl.TryGetProperty("name", out var cnEl) && cnEl.ValueKind == JsonValueKind.String)
                                {
                                    ch = cnEl.GetString();
                                }

                                if (!dedup.TryAdd(name, null, ch, checkCharacter: true)) continue;

                                var pid = pEl.TryGetProperty("id", out var pidEl) && pidEl.ValueKind == JsonValueKind.Number && pidEl.TryGetInt64(out var parsedPid)
                                    ? parsedPid.ToString(CultureInfo.InvariantCulture)
                                    : name;
                                var extId = $"tvmaze-{pid}";
                                CachePortraitInBackground(extId, img);
                                collected.Add(new XRayActor
                                {
                                    Id = extId,
                                    Name = name,
                                    Character = string.IsNullOrWhiteSpace(ch) ? null : ch,
                                    ImageUrl = img,
                                    Confidence = 1.0
                                });
                            }
                        }
                    }
                }
            }
            catch (HttpRequestException hex) when (hex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                _logger.LogDebug("TVMaze returned 404 for {Item}", item.Name);
            }
            catch (Exception ex)
            {
                hadTransientError = true;
                _logger.LogDebug(ex, "TVMaze guestcast fetch skipped for {Item}", item.Name);
            }
        }

        if (!hadTransientError)
        {
            TrimAuxCache(_extraCastCache, MaxAuxCacheItems);
            _extraCastCache[item.Id] = collected;
            _extraCastNegUntil.TryRemove(item.Id, out _);
        }
        else if (collected.Count == 0)
        {
            TrimAuxCache(_extraCastNegUntil, MaxAuxCacheItems);
            _extraCastNegUntil[item.Id] = DateTime.UtcNow.AddMinutes(5);
        }
        if (collected.Count > 0 && _syncedToJellyfinCache.TryAdd(item.Id, true))
        {
            TrimAuxCache(_syncedToJellyfinCache, MaxAuxCacheItems);
            _ = Task.Run(async () =>
            {
                try
                {
                    await SyncExtraCastToJellyfinAsync(item, collected);
                }
                catch (Exception ex)
                {
                    _syncedToJellyfinCache.TryRemove(item.Id, out _);
                    _logger.LogDebug(ex, "SyncExtraCastToJellyfinAsync failed for {Item}", item.Name);
                }
            });
        }
        return collected;
        }
        finally
        {
            _extraCastInflight.TryRemove(item.Id, out _);
        }
    }

    private async Task SyncExtraCastToJellyfinAsync(BaseItem item, List<XRayActor> extra)
    {
        await _dbPeopleLock.WaitAsync();
        try
        {
            var existing = new List<PersonInfo>(_libraryManager.GetPeople(item));
            var dedup = new CastDeduplicator();
            foreach (var p in existing)
            {
                dedup.TryAdd(p.Name);
            }
            var added = 0;

            foreach (var actor in extra)
            {
                if (string.IsNullOrWhiteSpace(actor.Name) || !dedup.TryAdd(actor.Name)) continue;
                existing.Add(new PersonInfo
                {
                    Name = actor.Name,
                    Role = actor.Character ?? string.Empty,
                    Type = PersonKind.GuestStar,
                    ImageUrl = actor.ImageUrl
                });
                added++;
            }

            if (added > 0)
            {
                await _libraryManager.UpdatePeopleAsync(item, existing, CancellationToken.None);
                _logger.LogInformation("B-Ray synced {Count} guest stars into Jellyfin Cast for {ItemName}", added, item.Name);
            }
        }
        finally
        {
            _dbPeopleLock.Release();
        }
    }

    private Task<(List<XRayActor> Actors, XRayMusic? Music, bool MusicOk)> CallWorkerAsync(
        Configuration.PluginConfiguration cfg,
        string? framePath,
        string? audioPath,
        List<object> cast,
        bool isBackground,
        CancellationToken ct,
        string mode = "live",
        List<string>? speakerHints = null,
        string? mediaKey = null,
        string? itemId = null,
        string? mediaTitle = null,
        int? timestampSec = null) =>
        _workerPool.CallWorkerAsync(cfg, framePath, audioPath, cast, isBackground, ct, mode, speakerHints, mediaKey, itemId, mediaTitle, timestampSec);

    private static async Task<(int ExitCode, string Stderr)> RunFfmpegAsync(string ffmpegPath, IReadOnlyList<string> args, CancellationToken ct, int timeoutSeconds = 25)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var effCt = timeoutCts.Token;

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var proc = new Process { StartInfo = startInfo };
        proc.Start();
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(effCt);
        var stderrTask = proc.StandardError.ReadToEndAsync(effCt);
        try
        {
            await proc.WaitForExitAsync(effCt);
            await stdoutTask;
            var stderr = await stderrTask;
            return (proc.ExitCode, stderr);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
            try { await stdoutTask; } catch { }
            try { await stderrTask; } catch { }
            if (ct.IsCancellationRequested) throw;
            return (-1, $"FFmpeg timed out after {timeoutSeconds}s.");
        }
    }

    public void EvictItemCache(Guid itemId)
    {
        _sidecarStore.Evict(itemId.ToString("N"));
        _extraCastCache.TryRemove(itemId, out _);
        _extraCastNegUntil.TryRemove(itemId, out _);
        _aniListCastCache.TryRemove(itemId, out _);
        _aniListNegUntil.TryRemove(itemId, out _);
    }

    public Task<HashSet<int>> GetExistingSidecarBucketsAsync(BaseItem item, string format, CancellationToken ct = default) =>
        _sidecarStore.GetExistingBucketsAsync(item, format, ct);

    private static readonly Regex PtsTimeRegex = new(@"pts_time:([0-9]+(?:\.[0-9]+)?)", RegexOptions.Compiled);

    public async Task<List<int>> DetectSceneChangesAsync(string videoPath, double threshold, int maxSeconds, CancellationToken ct)
    {
        var result = new SortedSet<int>();
        var ffmpeg = _mediaEncoder.EncoderPath;
        if (string.IsNullOrWhiteSpace(ffmpeg) || string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
        {
            return new List<int>();
        }

        var clamped = double.IsFinite(threshold) ? Math.Clamp(threshold, 0.1, 0.9) : 0.3;
        var args = new[]
        {
            "-nostdin",
            "-threads", "1",
            "-skip_frame", "nokey",
            "-protocol_whitelist", "file",
            "-i", videoPath,
            "-an", "-sn", "-dn",
            "-vf", $"scale=320:-1,select='gt(scene,{clamped.ToString(CultureInfo.InvariantCulture)})',showinfo",
            "-f", "null", "-"
        };
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(300));
        var effCt = timeoutCts.Token;
        using var proc = new Process { StartInfo = startInfo };
        proc.Start();
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(effCt);
        try
        {
            while (await proc.StandardError.ReadLineAsync(effCt) is { } line)
            {
                var m = PtsTimeRegex.Match(line);
                if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
                {
                    var sec = (int)Math.Round(t);
                    if (sec >= 5 && sec < maxSeconds - 15)
                    {
                        result.Add(sec);
                    }
                }
            }
            await proc.WaitForExitAsync(effCt);
            await stdoutTask;
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
            try { await stdoutTask; } catch { }
            if (ct.IsCancellationRequested) throw;
        }
        catch (Exception ex)
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
            try { await stdoutTask; } catch { }
            _logger.LogDebug(ex, "DetectSceneChangesAsync failed for {Path}", videoPath);
        }
        return result.ToList();
    }

    public Task FlushSidecarAsync(BaseItem item, CancellationToken ct, bool evictAfterFlush = false)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg == null || !cfg.SaveSidecarFiles) return Task.CompletedTask;
        return _sidecarStore.FlushAsync(item, cfg.SidecarFormat, ct, evictAfterFlush, id => _extraCastCache.TryRemove(id, out _));
    }
}
