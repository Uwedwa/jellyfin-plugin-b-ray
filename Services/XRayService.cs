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
using System.Xml.Serialization;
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
    private const int MaxMemoryCacheItems = 30;
    private const int MaxAuxCacheItems = 2000;
    private readonly ConcurrentDictionary<string, (XRaySidecarData Data, BaseItem Item)> _memoryCache = new();
    private readonly LinkedList<string> _memoryCacheLru = new();
    private readonly Dictionary<string, LinkedListNode<string>> _memoryCacheLruNodes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirtySidecars = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, List<XRayActor>> _extraCastCache = new();
    private readonly ConcurrentDictionary<Guid, List<XRayActor>> _aniListCastCache = new();
    private readonly ConcurrentDictionary<Guid, int> _tvMazeShowIdCache = new();
    private readonly ConcurrentDictionary<string, string> _portraitUrlMap = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _portraitInflight = new();
    private readonly ConcurrentDictionary<Guid, Lazy<Task<List<XRayActor>>>> _aniListInflight = new();
    private readonly ConcurrentDictionary<Guid, Lazy<Task<List<XRayActor>>>> _extraCastInflight = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _aniListNegUntil = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _extraCastNegUntil = new();
    private readonly ConcurrentDictionary<Guid, bool> _syncedToJellyfinCache = new();
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly SemaphoreSlim _dbPeopleLock = new(1, 1);
    private readonly ConcurrentDictionary<string, NodeRuntime> _nodeRuntimes = new();
    private int _activeLiveRequests;

    public bool IsLivePauseActive => Volatile.Read(ref _activeLiveRequests) > 0;

    private sealed class NodeRuntime
    {
        public readonly object SyncRoot = new();
        public readonly Queue<TaskCompletionSource<bool>> Waiters = new();
        public int Capacity { get; set; } = 1;
        public int ActiveJobs;
        public int ConsecutiveFailures;
        public long CircuitOpenUntilTicks;

        public Task AcquireSlotAsync(CancellationToken ct)
        {
            TaskCompletionSource<bool> tcs;
            lock (SyncRoot)
            {
                if (ActiveJobs < Capacity)
                {
                    ActiveJobs++;
                    return Task.CompletedTask;
                }
                tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Waiters.Enqueue(tcs);
            }
            return WaitWithCancelAsync(tcs, ct);
        }

        private async Task WaitWithCancelAsync(TaskCompletionSource<bool> tcs, CancellationToken ct)
        {
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            await tcs.Task.ConfigureAwait(false);
        }

        public void ReleaseSlot()
        {
            lock (SyncRoot)
            {
                if (ActiveJobs > 0) ActiveJobs--;
                while (ActiveJobs < Capacity && Waiters.Count > 0)
                {
                    var next = Waiters.Dequeue();
                    if (next.TrySetResult(true))
                    {
                        ActiveJobs++;
                        return;
                    }
                }
            }
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    public XRayService(
        ILibraryManager libraryManager,
        IMediaEncoder mediaEncoder,
        IHttpClientFactory httpClientFactory,
        XRayLogService logService,
        ILogger<XRayService> logger)
    {
        _libraryManager = libraryManager;
        _mediaEncoder = mediaEncoder;
        _httpClientFactory = httpClientFactory;
        _logService = logService;
        _logger = logger;
    }

    public static List<Configuration.WorkerNodeConfig> GetEffectiveNodes(Configuration.PluginConfiguration? cfg)
    {
        var list = new List<Configuration.WorkerNodeConfig>();
        if (cfg == null) return list;

        if (cfg.EnableLocalNode && !string.IsNullOrWhiteSpace(cfg.LocalNodeUrl))
        {
            list.Add(new Configuration.WorkerNodeConfig
            {
                Id = "local",
                Name = "This Machine",
                Url = cfg.LocalNodeUrl.Trim(),
                Token = cfg.LocalNodeToken ?? string.Empty,
                Enabled = true,
                Workers = Math.Clamp(cfg.LocalNodeWorkers, 1, 32),
                Role = NormalizeRole(cfg.LocalNodeRole)
            });
        }

        if (cfg.RemoteNodes != null)
        {
            for (int i = 0; i < cfg.RemoteNodes.Count; i++)
            {
                var n = cfg.RemoteNodes[i];
                if (n == null || !n.Enabled || string.IsNullOrWhiteSpace(n.Url)) continue;
                list.Add(new Configuration.WorkerNodeConfig
                {
                    Id = string.IsNullOrWhiteSpace(n.Id) ? $"remote-{i}" : n.Id,
                    Name = string.IsNullOrWhiteSpace(n.Name) ? $"Node {i + 1}" : n.Name.Trim(),
                    Url = n.Url.Trim(),
                    Token = n.Token ?? string.Empty,
                    Enabled = true,
                    Workers = Math.Clamp(n.Workers, 1, 32),
                    Role = NormalizeRole(n.Role)
                });
            }
        }

        // Legacy fallback: if neither Local nor RemoteNodes are configured, use legacy WorkerUrl
        if (list.Count == 0 && !cfg.EnableLocalNode && (cfg.RemoteNodes == null || cfg.RemoteNodes.Count == 0)
            && !string.IsNullOrWhiteSpace(cfg.WorkerUrl))
        {
            list.Add(new Configuration.WorkerNodeConfig
            {
                Id = "legacy",
                Name = "Default Worker",
                Url = cfg.WorkerUrl.Trim(),
                Token = cfg.WorkerToken ?? string.Empty,
                Enabled = true,
                Workers = 1,
                Role = "all"
            });
        }

        return list;
    }

    private static string NormalizeRole(string? role)
    {
        return role?.Trim().ToLowerInvariant() switch
        {
            "live" => "live",
            "prescan" => "prescan",
            _ => "all"
        };
    }

    public int GetPreScanConcurrency()
    {
        var nodes = GetEffectiveNodes(Plugin.Instance?.Configuration);
        var prescanPool = nodes.Where(n => n.Role is "all" or "prescan").Sum(n => Math.Clamp(n.Workers, 1, 32));
        if (prescanPool <= 0) return 0;
        var hasDedicatedLive = nodes.Any(n => n.Role == "live");
        var hasSharedAll = nodes.Any(n => n.Role == "all");
        var reserved = (!hasDedicatedLive && hasSharedAll && prescanPool >= 2) ? prescanPool - 1 : prescanPool;
        return Math.Clamp(reserved, 1, 32);
    }

    private NodeRuntime GetOrUpdateRuntime(Configuration.WorkerNodeConfig node)
    {
        var key = $"{node.Id}|{node.Url.TrimEnd('/')}";
        var rt = _nodeRuntimes.GetOrAdd(key, _ => new NodeRuntime
        {
            Capacity = Math.Clamp(node.Workers, 1, 32)
        });
        lock (rt.SyncRoot)
        {
            var newCap = Math.Clamp(node.Workers, 1, 32);
            if (rt.Capacity != newCap)
            {
                rt.Capacity = newCap;
                while (rt.ActiveJobs < rt.Capacity && rt.Waiters.Count > 0)
                {
                    var next = rt.Waiters.Dequeue();
                    if (next.TrySetResult(true))
                    {
                        rt.ActiveJobs++;
                    }
                }
            }
        }
        return rt;
    }

    public async Task<(bool Ok, string Detail)> TestWorkerAsync(CancellationToken ct)
    {
        var results = await TestAllNodesAsync(ct);
        if (results.Count == 0)
        {
            return (false, "No worker nodes enabled.");
        }
        var okCount = results.Count(r => r.Ok);
        var summary = string.Join(" | ", results.Select(r => $"{r.Name}: {(r.Ok ? "OK" : r.Detail)}"));
        return (okCount > 0, summary);
    }

    public async Task<List<NodeHealthResult>> TestAllNodesAsync(CancellationToken ct)
    {
        var cfg = Plugin.Instance?.Configuration;
        var nodes = GetEffectiveNodes(cfg);
        var tasks = nodes.Select(async node =>
        {
            var rt = GetOrUpdateRuntime(node);
            var sw = Stopwatch.StartNew();
            try
            {
                var client = _httpClientFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(5);
                var url = node.Url.TrimEnd('/') + "/health";
                using var resp = await client.GetAsync(url, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                sw.Stop();
                if (resp.IsSuccessStatusCode)
                {
                    Interlocked.Exchange(ref rt.ConsecutiveFailures, 0);
                    Interlocked.Exchange(ref rt.CircuitOpenUntilTicks, 0);
                }
                return new NodeHealthResult
                {
                    Id = node.Id,
                    Name = node.Name,
                    Url = node.Url,
                    Role = node.Role,
                    Workers = node.Workers,
                    Ok = resp.IsSuccessStatusCode,
                    LatencyMs = (int)sw.ElapsedMilliseconds,
                    ActiveJobs = Volatile.Read(ref rt.ActiveJobs),
                    Detail = $"HTTP {(int)resp.StatusCode}: {body}"
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
            {
                sw.Stop();
                return new NodeHealthResult
                {
                    Id = node.Id,
                    Name = node.Name,
                    Url = node.Url,
                    Role = node.Role,
                    Workers = node.Workers,
                    Ok = false,
                    LatencyMs = (int)sw.ElapsedMilliseconds,
                    ActiveJobs = Volatile.Read(ref rt.ActiveJobs),
                    Detail = ex.Message
                };
            }
        });

        return (await Task.WhenAll(tasks)).ToList();
    }

    public sealed class NodeHealthResult
    {
        [System.Text.Json.Serialization.JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [System.Text.Json.Serialization.JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [System.Text.Json.Serialization.JsonPropertyName("url")]
        public string Url { get; set; } = string.Empty;

        [System.Text.Json.Serialization.JsonPropertyName("role")]
        public string Role { get; set; } = "all";

        [System.Text.Json.Serialization.JsonPropertyName("workers")]
        public int Workers { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("latency_ms")]
        public int LatencyMs { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("active_jobs")]
        public int ActiveJobs { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("detail")]
        public string Detail { get; set; } = string.Empty;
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

        var posSeconds = (int)Math.Clamp(positionTicks / TimeSpan.TicksPerSecond, 0, int.MaxValue);
        var (seriesName, episodeLabel) = GetMediaLabels(item);
        var logoItemId = GetLogoItemId(item);
        var isAnimated = IsAnimatedItem(item);
        var allCast = BuildCachedEnrichedCastDtos(item, cfg);

        var sidecar = await LoadSidecarAsync(item, cfg.SidecarFormat, ct);
        XRaySceneEntry? nearest = null;
        int bestDist = int.MaxValue;
        List<XRayActor>? nearestActors = null;
        XRayMusic? nearestMusic = null;
        bool nearestMusicChecked = false;
        bool nearestFaceChecked = false;
        await _ioLock.WaitAsync(ct);
        try
        {
            foreach (var s in sidecar.Scenes)
            {
                var d = Math.Abs(s.BucketSeconds - posSeconds);
                if (d < bestDist)
                {
                    bestDist = d;
                    nearest = s;
                }
            }
            if (nearest != null)
            {
                nearestActors = nearest.Actors.ToList();
                nearestMusic = nearest.Music;
                nearestMusicChecked = nearest.MusicChecked;
                nearestFaceChecked = nearest.FaceChecked == true;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        var hasNearby = nearest != null && bestDist <= 25;
        var isExact = nearest != null && bestDist == 0;
        var actors = hasNearby
            ? (isAnimated && (nearestActors == null || nearestActors.Count == 0) ? allCast : (nearestActors ?? new List<XRayActor>()))
            : (isAnimated ? allCast : new List<XRayActor>());

        return new XRayAnalyzeResponse
        {
            Enabled = true,
            Cached = hasNearby,
            Exact = isExact && (!cfg.EnableFaceRecognition || nearestFaceChecked),
            MusicChecked = isExact && (!cfg.EnableMusicRecognition || nearestMusicChecked),
            PositionSeconds = posSeconds,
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
        var posSeconds = (int)Math.Clamp(positionTicks / TimeSpan.TicksPerSecond, 0, int.MaxValue);
        // Canlı duraklatmada yuvarlama yapma (tam 1 saniye hassasiyet)
        var bucket = posSeconds;

        var (seriesName, episodeLabel) = GetMediaLabels(item);
        var logoItemId = GetLogoItemId(item);
        var isAnimated = IsAnimatedItem(item);

        var sidecar = await LoadSidecarAsync(item, cfg.SidecarFormat, ct);
        XRaySceneEntry? existing = null;
        if (!force)
        {
            await _ioLock.WaitAsync(ct);
            try
            {
                existing = sidecar.Scenes.FirstOrDefault(s => s.BucketSeconds == bucket);
            }
            finally
            {
                _ioLock.Release();
            }
        }

        if (existing != null)
        {
            var needFaceExisting = existing.FaceChecked != true && cfg.EnableFaceRecognition;
            var needMusicExisting = !skipMusic && !existing.MusicChecked && cfg.EnableMusicRecognition;
            if (!needFaceExisting && !needMusicExisting)
            {
                List<XRayActor> cachedActors;
                await _ioLock.WaitAsync(ct);
                try
                {
                    cachedActors = existing.Actors.ToList();
                }
                finally
                {
                    _ioLock.Release();
                }
                var cachedCast = BuildCachedEnrichedCastDtos(item, cfg);
                return new XRayAnalyzeResponse
                {
                    Enabled = true,
                    Cached = true,
                    Exact = true,
                    MusicChecked = existing.MusicChecked,
                    PositionSeconds = posSeconds,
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
                var preSeek = Math.Max(0, posSeconds - 2);
                var fineSeek = posSeconds - preSeek;
                var frameArgs = new[]
                {
                    "-nostdin", "-y",
                    "-threads", "1",
                    "-ss", preSeek.ToString(CultureInfo.InvariantCulture),
                    "-i", item.Path,
                    "-ss", fineSeek.ToString(CultureInfo.InvariantCulture),
                    "-an", "-sn", "-dn",
                    "-frames:v", "1", "-pix_fmt", "yuvj420p", "-q:v", "2", framePath
                };
                var (_, err) = await RunFfmpegAsync(ffmpeg, frameArgs, ct);
                if (!File.Exists(framePath))
                {
                    _logger.LogWarning("X-Ray frame extract failed for {Path} at {Sec}s: {Err}", item.Path, posSeconds, err);
                    return new XRayAnalyzeResponse { Error = "Failed to extract video frame." };
                }
            }

            var window = Math.Clamp(cfg.AudioWindowSeconds, 5, 25);
            var audioStart = Math.Max(0, posSeconds - (window / 2));

            if (cfg.EnableMusicRecognition && !skipMusic && (existing == null || !existing.MusicChecked))
            {
                var audioArgs = new[]
                {
                    "-nostdin", "-y",
                    "-threads", "1",
                    "-ss", audioStart.ToString(CultureInfo.InvariantCulture),
                    "-t", window.ToString(CultureInfo.InvariantCulture),
                    "-i", item.Path,
                    "-vn", "-sn", "-dn", "-acodec", "libmp3lame", "-q:a", "4", audioPath
                };
                await RunFfmpegAsync(ffmpeg, audioArgs, ct);
            }

            var hasFrame = needFace && File.Exists(framePath);
            var hasAudio = !skipMusic && (existing == null || !existing.MusicChecked) && File.Exists(audioPath);
            var castList = hasFrame ? BuildCastPayload(item, cfg.JellyfinInternalUrl, allCast, preferEnrichedFirst: isAnimated) : new List<object>();
            var speakerHints = (hasFrame && isAnimated) ? await ExtractAssSpeakerHintsAsync(item, posSeconds, tempDir, ct) : new List<string>();
            var workerMode = isAnimated ? "anime" : "live";

            (List<XRayActor> Actors, XRayMusic? Music, bool MusicOk) workerResult = (new List<XRayActor>(), null, false);
            if (hasFrame || hasAudio)
            {
                workerResult = await CallWorkerAsync(cfg, hasFrame ? framePath : null, hasAudio ? audioPath : null, castList, isBackground, ct, workerMode, speakerHints);
            }

            // 5.1/7.1 sesli içeriklerde ilk Shazam boş dönerse merkez (diyalog) kanalını çıkarıp sadece FL+FR (müzik) ile 1 kez daha dene
            if (hasAudio && workerResult.Music == null)
            {
                var audioStreams = item.GetMediaStreams()?.Where(s => s.Type == MediaStreamType.Audio).ToList();
                var activeAudio = audioStreams?.FirstOrDefault(s => s.IsDefault) ?? audioStreams?.FirstOrDefault();
                var audioChannels = activeAudio?.Channels ?? 2;
                if (audioChannels > 2)
                {
                    var musicOnlyPath = Path.Combine(tempDir, "audio_flfr.mp3");
                    var flfrArgs = new[]
                    {
                        "-y", "-ss", audioStart.ToString(CultureInfo.InvariantCulture),
                        "-t", window.ToString(CultureInfo.InvariantCulture),
                        "-i", item.Path,
                        "-vn", "-af", "pan=stereo|c0=FL|c1=FR",
                        "-acodec", "libmp3lame", "-q:a", "4", musicOnlyPath
                    };
                    await RunFfmpegAsync(ffmpeg, flfrArgs, ct);
                    if (File.Exists(musicOnlyPath))
                    {
                        try
                        {
                            var retry = await CallWorkerAsync(cfg, null, musicOnlyPath, new List<object>(), isBackground, ct);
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
                await SaveSceneAsync(item, sidecar, entry, cfg.SidecarFormat, ct, flushToDisk);
            }

            var responseActors = isAnimated && entry.Actors.Count == 0 ? allCast : entry.Actors;
            return new XRayAnalyzeResponse
            {
                Enabled = true,
                Cached = false,
                Exact = true,
                MusicChecked = entry.MusicChecked,
                PositionSeconds = posSeconds,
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

    public static string GetPortraitsDirectory()
    {
        var baseDir = Plugin.Instance?.DataFolderPath;
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.Combine(Path.GetTempPath(), "jellyfin_xray_portraits");
        }
        var dir = Path.Combine(baseDir, "portraits");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string GetSafePortraitPath(string id)
    {
        var safe = new string(id.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
        if (string.IsNullOrWhiteSpace(safe)) safe = "unknown";
        return Path.Combine(GetPortraitsDirectory(), safe + ".jpg");
    }

    private static string? SanitizeHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.AbsoluteUri
            : null;
    }

    public async Task<string?> GetOrDownloadPortraitAsync(string id, CancellationToken ct)
    {
        var path = GetSafePortraitPath(id);
        if (File.Exists(path) && new FileInfo(path).Length > 100)
        {
            return path;
        }

        if (!_portraitUrlMap.TryGetValue(id, out var remoteUrl) || SanitizeHttpUrl(remoteUrl) == null)
        {
            return null;
        }

        var lazy = _portraitInflight.GetOrAdd(id, _ => new Lazy<Task<string?>>(() => DownloadPortraitCoreAsync(id, path, remoteUrl)));
        return await lazy.Value.WaitAsync(ct);
    }

    private async Task<string?> DownloadPortraitCoreAsync(string id, string path, string remoteUrl)
    {
        try
        {
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(8);
            using var resp = await client.GetAsync(remoteUrl, HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode) return null;
            var mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrEmpty(mediaType) && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            const int maxPortraitBytes = 5 * 1024 * 1024;
            if (resp.Content.Headers.ContentLength is > maxPortraitBytes)
            {
                return null;
            }
            await using var stream = await resp.Content.ReadAsStreamAsync();
            using var ms = new MemoryStream();
            var buffer = new byte[16384];
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length))) > 0)
            {
                if (ms.Length + read > maxPortraitBytes)
                {
                    return null;
                }
                ms.Write(buffer, 0, read);
            }
            if (ms.Length > 100)
            {
                var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
                await File.WriteAllBytesAsync(tmp, ms.ToArray());
                File.Move(tmp, path, true);
                return path;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not download portrait for {Id}", id);
        }
        finally
        {
            _portraitInflight.TryRemove(id, out _);
        }
        return null;
    }

    private static void TrimAuxCache<TKey, TVal>(ConcurrentDictionary<TKey, TVal> cache, int maxSize) where TKey : notnull
    {
        if (cache.Count <= maxSize) return;
        var toRemove = cache.Keys.Take(Math.Max(1, maxSize / 4)).ToList();
        foreach (var k in toRemove)
        {
            cache.TryRemove(k, out _);
        }
    }

    private void EnsurePortraitRegistered(string id, string? remoteUrl, bool queueDownload)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(remoteUrl)) return;
        if (remoteUrl.StartsWith("/", StringComparison.Ordinal)) return;
        var safeUrl = SanitizeHttpUrl(remoteUrl);
        if (safeUrl == null) return;
        TrimAuxCache(_portraitUrlMap, 20000);
        _portraitUrlMap[id] = safeUrl;
        if (!queueDownload) return;
        var path = GetSafePortraitPath(id);
        if (File.Exists(path) && new FileInfo(path).Length > 100) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await GetOrDownloadPortraitAsync(id, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Background portrait cache failed for {Id}", id);
            }
        });
    }

    private void CachePortraitInBackground(string id, string remoteUrl)
    {
        EnsurePortraitRegistered(id, remoteUrl, queueDownload: true);
    }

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
            var aniKey = item is Episode ep && ep.SeriesId != Guid.Empty ? ep.SeriesId : item.Id;
            if (_aniListCastCache.TryGetValue(aniKey, out var aniCached) && aniCached.Count > 0)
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

    private async Task<List<XRayActor>> GetAniListCastAsync(BaseItem item, CancellationToken ct)
    {
        var targetItem = item is Episode ep && ep.SeriesId != Guid.Empty
            ? (_libraryManager.GetItemById(ep.SeriesId) ?? item)
            : item;

        if (_aniListCastCache.TryGetValue(targetItem.Id, out var cached))
        {
            foreach (var a in cached)
            {
                if (isExternalId(a.Id)) EnsurePortraitRegistered(a.Id, a.ImageUrl, queueDownload: false);
            }
            return cached;
        }
        if (_aniListNegUntil.TryGetValue(targetItem.Id, out var negUntil) && DateTime.UtcNow < negUntil)
        {
            return new List<XRayActor>();
        }

        var lazy = _aniListInflight.GetOrAdd(targetItem.Id, _ => new Lazy<Task<List<XRayActor>>>(() => FetchAniListCastCoreAsync(targetItem)));
        try
        {
            return await lazy.Value.WaitAsync(ct);
        }
        finally
        {
            _aniListInflight.TryRemove(targetItem.Id, out _);
        }
    }

    private async Task<List<XRayActor>> FetchAniListCastCoreAsync(BaseItem targetItem)
    {
        var collected = new List<XRayActor>();
        try
        {
            int? aniListId = null;
            if (targetItem.ProviderIds != null && targetItem.ProviderIds.TryGetValue("AniList", out var rawId) && int.TryParse(rawId, out var parsedId))
            {
                aniListId = parsedId;
            }

            var query = aniListId.HasValue
                ? @"query ($id: Int) { Media(id: $id, type: ANIME) { characters(sort: [ROLE, RELEVANCE], perPage: 30) { edges { node { id name { full } image { large } } voiceActors(language: JAPANESE) { name { full } } } } } }"
                : @"query ($search: String) { Media(search: $search, type: ANIME) { characters(sort: [ROLE, RELEVANCE], perPage: 30) { edges { node { id name { full } image { large } } voiceActors(language: JAPANESE) { name { full } } } } } }";

            var variables = aniListId.HasValue
                ? (object)new { id = aniListId.Value }
                : new { search = targetItem.Name };

            var payload = JsonSerializer.Serialize(new { query, variables });
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(6);
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await client.PostAsync("https://graphql.anilist.co", content);
            if (!resp.IsSuccessStatusCode)
            {
                _aniListNegUntil[targetItem.Id] = DateTime.UtcNow.AddMinutes(resp.StatusCode == System.Net.HttpStatusCode.NotFound ? 360 : 5);
                return collected;
            }

            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                !dataEl.TryGetProperty("Media", out var mediaEl) ||
                mediaEl.ValueKind != JsonValueKind.Object ||
                !mediaEl.TryGetProperty("characters", out var charsEl) ||
                !charsEl.TryGetProperty("edges", out var edgesEl) ||
                edgesEl.ValueKind != JsonValueKind.Array)
            {
                _aniListNegUntil[targetItem.Id] = DateTime.UtcNow.AddMinutes(360);
                return collected;
            }

            foreach (var edge in edgesEl.EnumerateArray())
            {
                if (!edge.TryGetProperty("node", out var nodeEl) || nodeEl.ValueKind != JsonValueKind.Object) continue;
                var charName = nodeEl.TryGetProperty("name", out var cnEl) && cnEl.TryGetProperty("full", out var cnfEl) ? cnfEl.GetString() : null;
                var charImg = nodeEl.TryGetProperty("image", out var ciEl) && ciEl.TryGetProperty("large", out var cilEl) ? SanitizeHttpUrl(cilEl.GetString()) : null;
                if (string.IsNullOrWhiteSpace(charName) || string.IsNullOrWhiteSpace(charImg)) continue;

                string? vaName = null;
                if (edge.TryGetProperty("voiceActors", out var vaArr) && vaArr.ValueKind == JsonValueKind.Array)
                {
                    var firstVa = vaArr.EnumerateArray().FirstOrDefault();
                    if (firstVa.ValueKind == JsonValueKind.Object && firstVa.TryGetProperty("name", out var vnEl) && vnEl.TryGetProperty("full", out var vnfEl))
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

            TrimAuxCache(_aniListCastCache, MaxAuxCacheItems);
            _aniListCastCache[targetItem.Id] = collected;
            _aniListNegUntil.TryRemove(targetItem.Id, out _);
        }
        catch (Exception ex)
        {
            _aniListNegUntil[targetItem.Id] = DateTime.UtcNow.AddMinutes(5);
            _logger.LogDebug(ex, "AniList cast fetch skipped for {Item}", targetItem.Name);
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
                var parsed = ParseAssDialogueHints(await File.ReadAllTextAsync(extStream.Path!, ct));
                if (parsed.Count > 0) return parsed;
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
                    "-y", "-ss", start.ToString(CultureInfo.InvariantCulture),
                    "-copyts",
                    "-t", "12",
                    "-i", item.Path,
                    "-map", $"0:{assStream.Index}",
                    "-c:s", "ass", subPath
                };
                await RunFfmpegAsync(ffmpeg, subArgs, ct, timeoutSeconds: 8);
                if (File.Exists(subPath))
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
        try
        {
            return await lazy.Value.WaitAsync(ct);
        }
        finally
        {
            _extraCastInflight.TryRemove(item.Id, out _);
        }
    }

    private async Task<List<XRayActor>> FetchExtraCastCoreAsync(BaseItem item, Configuration.PluginConfiguration cfg)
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
                        tmdbUrl = $"https://api.themoviedb.org/3/tv/{sTmdb}/season/{ep.ParentIndexNumber.Value}/episode/{ep.IndexNumber.Value}/credits?api_key={Uri.EscapeDataString(cfg.TmdbApiKey)}";
                    }
                }
                else if (item.ProviderIds != null && item.ProviderIds.TryGetValue("Tmdb", out var mTmdb) && !string.IsNullOrWhiteSpace(mTmdb))
                {
                    tmdbUrl = $"https://api.themoviedb.org/3/movie/{mTmdb}/credits?api_key={Uri.EscapeDataString(cfg.TmdbApiKey)}";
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
                            var name = el.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                            var prof = el.TryGetProperty("profile_path", out var pEl) ? pEl.GetString() : null;
                            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(prof)) continue;
                            var cid = el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out var parsedCid)
                                ? parsedCid.ToString(CultureInfo.InvariantCulture)
                                : name;
                            var ch = el.TryGetProperty("character", out var cEl) ? cEl.GetString() : null;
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
                            if (sDoc.RootElement.TryGetProperty("id", out var sidEl) && sidEl.ValueKind == JsonValueKind.Number && sidEl.TryGetInt32(out var parsedSid))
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
                    if (epDoc.RootElement.TryGetProperty("id", out var epIdEl) && epIdEl.ValueKind == JsonValueKind.Number && epIdEl.TryGetInt32(out var parsedEpId))
                    {
                        var gcUrl = $"https://api.tvmaze.com/episodes/{parsedEpId}/guestcast";
                        var gcJson = await client.GetStringAsync(gcUrl);
                        using var gcDoc = JsonDocument.Parse(gcJson);
                        if (gcDoc.RootElement.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var g in gcDoc.RootElement.EnumerateArray())
                            {
                                if (!g.TryGetProperty("person", out var pEl)) continue;
                                var name = pEl.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                                if (string.IsNullOrWhiteSpace(name)) continue;

                                string? img = null;
                                if (pEl.TryGetProperty("image", out var iEl) && iEl.ValueKind == JsonValueKind.Object)
                                {
                                    if (iEl.TryGetProperty("medium", out var mEl)) img = mEl.GetString();
                                    if (string.IsNullOrWhiteSpace(img) && iEl.TryGetProperty("original", out var oEl)) img = oEl.GetString();
                                }
                                img = SanitizeHttpUrl(img);
                                if (string.IsNullOrWhiteSpace(img)) continue;

                                string? ch = null;
                                if (g.TryGetProperty("character", out var cEl) && cEl.ValueKind == JsonValueKind.Object && cEl.TryGetProperty("name", out var cnEl))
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
                    _logger.LogDebug(ex, "SyncExtraCastToJellyfinAsync failed for {Item}", item.Name);
                }
            });
        }
        return collected;
    }

    private async Task SyncExtraCastToJellyfinAsync(BaseItem item, List<XRayActor> extra)
    {
        await _dbPeopleLock.WaitAsync();
        try
        {
            var existing = new List<PersonInfo>(_libraryManager.GetPeople(item));
            var seen = new HashSet<string>(existing.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
            var added = 0;

            foreach (var actor in extra)
            {
                if (string.IsNullOrWhiteSpace(actor.Name) || !seen.Add(actor.Name)) continue;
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

    private async Task<(List<XRayActor> Actors, XRayMusic? Music, bool MusicOk)> CallWorkerAsync(
        Configuration.PluginConfiguration cfg,
        string? framePath,
        string? audioPath,
        List<object> cast,
        bool isBackground,
        CancellationToken ct,
        string mode = "live",
        List<string>? speakerHints = null)
    {
        var allNodes = GetEffectiveNodes(cfg);
        if (allNodes.Count == 0)
        {
            throw new InvalidOperationException("No AI worker nodes are enabled or configured.");
        }

        var desiredRole = isBackground ? "prescan" : "live";
        var roleNodes = allNodes.Where(n => n.Role == "all" || n.Role == desiredRole).ToList();
        if (roleNodes.Count == 0)
        {
            if (isBackground)
            {
                throw new InvalidOperationException("No worker nodes enabled for pre-scan.");
            }
            roleNodes = allNodes;
        }

        var nowTicks = DateTime.UtcNow.Ticks;
        var ordered = roleNodes
            .Select(n => (Node: n, Runtime: GetOrUpdateRuntime(n)))
            .OrderBy(x => Interlocked.Read(ref x.Runtime.CircuitOpenUntilTicks) > nowTicks ? 1 : 0)
            .ThenBy(x => (double)Volatile.Read(ref x.Runtime.ActiveJobs) / Math.Max(1, x.Node.Workers))
            .ThenBy(x => x.Node.Id == "local" ? 0 : 1)
            .ToList();

        Exception? lastEx = null;
        foreach (var (node, rt) in ordered)
        {
            var checkTicks = DateTime.UtcNow.Ticks;
            if (Interlocked.Read(ref rt.CircuitOpenUntilTicks) > checkTicks && ordered.Any(o => Interlocked.Read(ref o.Runtime.CircuitOpenUntilTicks) <= checkTicks))
            {
                continue;
            }

            await rt.AcquireSlotAsync(ct);
            try
            {
                var postAcquireTicks = DateTime.UtcNow.Ticks;
                if (Interlocked.Read(ref rt.CircuitOpenUntilTicks) > postAcquireTicks && ordered.Any(o => Interlocked.Read(ref o.Runtime.CircuitOpenUntilTicks) <= postAcquireTicks))
                {
                    continue;
                }
                var res = await SendToNodeAsync(node, cfg.TmdbApiKey, framePath, audioPath, cast, ct, mode, speakerHints);
                Interlocked.Exchange(ref rt.ConsecutiveFailures, 0);
                Interlocked.Exchange(ref rt.CircuitOpenUntilTicks, 0);
                return res;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastEx = ex;
                var fails = Interlocked.Increment(ref rt.ConsecutiveFailures);
                if (fails >= 2 || ex is HttpRequestException || ex is TaskCanceledException)
                {
                    Interlocked.Exchange(ref rt.CircuitOpenUntilTicks, DateTime.UtcNow.AddSeconds(30).Ticks);
                }
                _logger.LogWarning(ex, "B-Ray worker node '{Name}' ({Url}) failed; failing over if another node is available.", node.Name, node.Url);
                _logService.Log("WARN", "Worker", $"Node '{node.Name}' ({node.Url}) failed ({ex.GetType().Name}: {ex.Message}).");
            }
            finally
            {
                rt.ReleaseSlot();
            }
        }

        throw lastEx ?? new InvalidOperationException("All B-Ray worker nodes failed.");
    }

    private async Task<(List<XRayActor> Actors, XRayMusic? Music, bool MusicOk)> SendToNodeAsync(
        Configuration.WorkerNodeConfig node,
        string? tmdbApiKey,
        string? framePath,
        string? audioPath,
        List<object> cast,
        CancellationToken ct,
        string mode = "live",
        List<string>? speakerHints = null)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(90);

        using var form = new MultipartFormDataContent();
        if (!string.IsNullOrEmpty(framePath) && File.Exists(framePath))
        {
            var frameBytes = await File.ReadAllBytesAsync(framePath, ct);
            var frameContent = new ByteArrayContent(frameBytes);
            frameContent.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            form.Add(frameContent, "frame", "frame.jpg");
        }

        if (!string.IsNullOrEmpty(audioPath) && File.Exists(audioPath))
        {
            var audioBytes = await File.ReadAllBytesAsync(audioPath, ct);
            var audioContent = new ByteArrayContent(audioBytes);
            audioContent.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
            form.Add(audioContent, "audio", "audio.mp3");
        }

        form.Add(new StringContent(JsonSerializer.Serialize(cast)), "cast_json");
        form.Add(new StringContent(mode), "mode");
        if (speakerHints != null && speakerHints.Count > 0)
        {
            form.Add(new StringContent(JsonSerializer.Serialize(speakerHints)), "speaker_hints_json");
        }
        if (!string.IsNullOrWhiteSpace(tmdbApiKey))
        {
            form.Add(new StringContent(tmdbApiKey), "tmdb_api_key");
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, node.Url.TrimEnd('/') + "/analyze");
        req.Content = form;
        if (!string.IsNullOrWhiteSpace(node.Token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", node.Token);
        }

        using var resp = await client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var actors = root.TryGetProperty("actors", out var actorsEl)
            ? JsonSerializer.Deserialize<List<XRayActor>>(actorsEl.GetRawText(), JsonOpts) ?? new()
            : new();
        foreach (var a in actors)
        {
            if (!string.IsNullOrWhiteSpace(a.ImageUrl))
            {
                if (a.ImageUrl.StartsWith("/", StringComparison.Ordinal))
                {
                    if (a.ImageUrl.StartsWith("//", StringComparison.Ordinal) || a.ImageUrl.StartsWith("/\\", StringComparison.Ordinal))
                    {
                        a.ImageUrl = null;
                    }
                }
                else
                {
                    a.ImageUrl = SanitizeHttpUrl(a.ImageUrl);
                }
            }
        }

        XRayMusic? music = null;
        if (root.TryGetProperty("music", out var musicEl) && musicEl.ValueKind == JsonValueKind.Object)
        {
            music = JsonSerializer.Deserialize<XRayMusic>(musicEl.GetRawText(), JsonOpts);
            if (music != null)
            {
                music.CoverUrl = SanitizeHttpUrl(music.CoverUrl);
                music.ShazamUrl = SanitizeHttpUrl(music.ShazamUrl);
            }
        }

        var hasMusicErr = root.TryGetProperty("music_error", out var musicErrEl)
            && musicErrEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(musicErrEl.GetString());

        return (actors, music, !hasMusicErr);
    }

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

    private static string GetSidecarPath(BaseItem item, string format)
    {
        var ext = string.Equals(format, "xml", StringComparison.OrdinalIgnoreCase) ? ".xray.xml" : ".xray.json";
        var dir = Path.GetDirectoryName(item.Path) ?? Path.GetTempPath();
        var baseName = Path.GetFileNameWithoutExtension(item.Path);
        return Path.Combine(dir, baseName + ext);
    }

    private void TouchLruUnlocked(string key)
    {
        if (_memoryCacheLruNodes.TryGetValue(key, out var existingNode))
        {
            _memoryCacheLru.Remove(existingNode);
            _memoryCacheLru.AddFirst(existingNode);
        }
        else
        {
            var node = _memoryCacheLru.AddFirst(key);
            _memoryCacheLruNodes[key] = node;
        }
    }

    private async Task<XRaySidecarData> LoadSidecarAsync(BaseItem item, string format, CancellationToken ct)
    {
        var key = item.Id.ToString("N");
        if (_memoryCache.TryGetValue(key, out var cached))
        {
            return cached.Data;
        }

        await _ioLock.WaitAsync(ct);
        try
        {
            return await LoadSidecarUnlockedAsync(item, format, ct);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task<XRaySidecarData> LoadSidecarUnlockedAsync(BaseItem item, string format, CancellationToken ct)
    {
        var key = item.Id.ToString("N");
        if (_memoryCache.TryGetValue(key, out var cached))
        {
            TouchLruUnlocked(key);
            return cached.Data;
        }

        var path = GetSidecarPath(item, format);
        XRaySidecarData data;
        if (File.Exists(path))
        {
            try
            {
                if (path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    var serializer = new XmlSerializer(typeof(XRaySidecarData));
                    using var fs = File.OpenRead(path);
                    data = (serializer.Deserialize(fs) as XRaySidecarData) ?? new XRaySidecarData();
                }
                else
                {
                    var raw = await File.ReadAllTextAsync(path, ct);
                    data = JsonSerializer.Deserialize<XRaySidecarData>(raw, JsonOpts) ?? new XRaySidecarData();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not parse existing X-Ray sidecar {Path}; starting fresh.", path);
                data = new XRaySidecarData();
            }
        }
        else
        {
            data = new XRaySidecarData();
        }

        data.ItemId = key;
        data.ItemName = item.Name;

        const int currentSchemaVersion = 1;
        const string currentModelVersion = "buffalo_l";
        if (data.SchemaVersion == 0 || string.IsNullOrWhiteSpace(data.ModelVersion))
        {
            data.SchemaVersion = currentSchemaVersion;
            data.ModelVersion = currentModelVersion;
        }
        else if (data.SchemaVersion != currentSchemaVersion ||
                 !string.Equals(data.ModelVersion, currentModelVersion, StringComparison.OrdinalIgnoreCase))
        {
            data.Scenes.RemoveAll(s => !s.MusicChecked && s.Music == null);
            foreach (var s in data.Scenes)
            {
                s.Actors.Clear();
                s.FaceChecked = false;
            }
            data.SchemaVersion = currentSchemaVersion;
            data.ModelVersion = currentModelVersion;
        }

        while (_memoryCache.Count >= MaxMemoryCacheItems && _memoryCacheLru.Last != null)
        {
            var lruKey = _memoryCacheLru.Last.Value;
            if (string.Equals(lruKey, key, StringComparison.Ordinal)) break;
            _memoryCacheLru.RemoveLast();
            _memoryCacheLruNodes.Remove(lruKey);
            if (_memoryCache.TryRemove(lruKey, out var evicted) && _dirtySidecars.Remove(lruKey))
            {
                try
                {
                    await WriteSidecarUnlockedAsync(evicted.Item, evicted.Data, format, CancellationToken.None);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to flush dirty evicted X-Ray sidecar for {Path}", evicted.Item.Path);
                }
            }
        }

        _memoryCache[key] = (data, item);
        TouchLruUnlocked(key);
        return data;
    }

    private void EvictItemCacheUnlocked(string key, Guid itemId)
    {
        _memoryCache.TryRemove(key, out _);
        _dirtySidecars.Remove(key);
        if (_memoryCacheLruNodes.TryGetValue(key, out var node))
        {
            _memoryCacheLru.Remove(node);
            _memoryCacheLruNodes.Remove(key);
        }
        _extraCastCache.TryRemove(itemId, out _);
    }

    public void EvictItemCache(Guid itemId)
    {
        var key = itemId.ToString("N");
        _ioLock.Wait();
        try
        {
            EvictItemCacheUnlocked(key, itemId);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<HashSet<int>> GetExistingSidecarBucketsAsync(BaseItem item, string format, CancellationToken ct = default)
    {
        var buckets = new HashSet<int>();
        if (string.IsNullOrWhiteSpace(item.Path)) return buckets;
        var key = item.Id.ToString("N");
        await _ioLock.WaitAsync(ct);
        try
        {
            if (_memoryCache.TryGetValue(key, out var cached))
            {
                foreach (var s in cached.Data.Scenes)
                {
                    if (s.FaceChecked == true) buckets.Add(s.BucketSeconds);
                }
                return buckets;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        try
        {
            var path = GetSidecarPath(item, format);
            if (!File.Exists(path)) return buckets;
            XRaySidecarData? data = null;
            if (path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            {
                var serializer = new XmlSerializer(typeof(XRaySidecarData));
                using var fs = File.OpenRead(path);
                data = serializer.Deserialize(fs) as XRaySidecarData;
            }
            else
            {
                var raw = await File.ReadAllTextAsync(path, ct);
                data = JsonSerializer.Deserialize<XRaySidecarData>(raw, JsonOpts);
            }
            if (data?.Scenes != null &&
                (data.SchemaVersion == 0 || data.SchemaVersion == 1) &&
                (string.IsNullOrWhiteSpace(data.ModelVersion) || string.Equals(data.ModelVersion, "buffalo_l", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var s in data.Scenes)
                {
                    if (s.FaceChecked == true) buckets.Add(s.BucketSeconds);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read existing sidecar buckets for {Path}", item.Path);
        }
        return buckets;
    }

    public async Task<List<int>> DetectSceneChangesAsync(string videoPath, double threshold, int maxSeconds, CancellationToken ct)
    {
        var result = new SortedSet<int>();
        var ffmpeg = _mediaEncoder.EncoderPath;
        if (string.IsNullOrWhiteSpace(ffmpeg) || string.IsNullOrWhiteSpace(videoPath))
        {
            return new List<int>();
        }

        var clamped = Math.Clamp(threshold, 0.1, 0.9);
        var args = new[]
        {
            "-skip_frame", "nokey",
            "-i", videoPath,
            "-vf", $"scale=320:-1,select='gt(scene,{clamped.ToString(CultureInfo.InvariantCulture)})',showinfo",
            "-f", "null", "-"
        };
        var (_, stderr) = await RunFfmpegAsync(ffmpeg, args, ct, timeoutSeconds: 300);
        if (!string.IsNullOrWhiteSpace(stderr))
        {
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(stderr, @"pts_time:([0-9]+(?:\.[0-9]+)?)"))
            {
                if (double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
                {
                    var sec = (int)Math.Round(t);
                    if (sec >= 5 && sec < maxSeconds - 15)
                    {
                        result.Add(sec);
                    }
                }
            }
        }
        return result.ToList();
    }

    public async Task FlushSidecarAsync(BaseItem item, CancellationToken ct, bool evictAfterFlush = false)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg == null || !cfg.SaveSidecarFiles) return;
        var key = item.Id.ToString("N");

        await _ioLock.WaitAsync(ct);
        try
        {
            if (!_memoryCache.TryGetValue(key, out var cached))
            {
                if (evictAfterFlush)
                {
                    EvictItemCacheUnlocked(key, item.Id);
                }
                return;
            }
            await WriteSidecarUnlockedAsync(item, cached.Data, cfg.SidecarFormat, ct);
            _dirtySidecars.Remove(key);
            if (evictAfterFlush)
            {
                EvictItemCacheUnlocked(key, item.Id);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not flush X-Ray sidecar next to {Path}", item.Path);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task WriteSidecarUnlockedAsync(BaseItem item, XRaySidecarData sidecar, string format, CancellationToken ct)
    {
        var path = GetSidecarPath(item, format);
        var tmpPath = path + ".tmp";
        if (path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
        {
            var serializer = new XmlSerializer(typeof(XRaySidecarData));
            await using (var fs = File.Create(tmpPath))
            {
                serializer.Serialize(fs, sidecar);
            }
            File.Move(tmpPath, path, true);
        }
        else
        {
            var raw = JsonSerializer.Serialize(sidecar, JsonOpts);
            await File.WriteAllTextAsync(tmpPath, raw, ct);
            File.Move(tmpPath, path, true);
        }
    }

    private async Task SaveSceneAsync(BaseItem item, XRaySidecarData sidecar, XRaySceneEntry entry, string format, CancellationToken ct, bool flushToDisk = true)
    {
        var key = item.Id.ToString("N");
        await _ioLock.WaitAsync(ct);
        try
        {
            var target = await LoadSidecarUnlockedAsync(item, format, ct);
            var prev = target.Scenes.FirstOrDefault(s => s.BucketSeconds == entry.BucketSeconds);
            if (prev != null)
            {
                if (!entry.MusicChecked && prev.MusicChecked)
                {
                    entry.MusicChecked = true;
                    entry.Music = prev.Music;
                }
                if (entry.FaceChecked != true && prev.FaceChecked == true)
                {
                    entry.FaceChecked = true;
                    entry.Actors = prev.Actors.ToList();
                }
            }
            target.Scenes.RemoveAll(s => s.BucketSeconds == entry.BucketSeconds);
            target.Scenes.Add(entry);
            target.Scenes = target.Scenes.OrderBy(s => s.BucketSeconds).ToList();
            _dirtySidecars.Add(key);

            if (flushToDisk)
            {
                await WriteSidecarUnlockedAsync(item, target, format, ct);
                _dirtySidecars.Remove(key);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write X-Ray sidecar next to {Path}", item.Path);
        }
        finally
        {
            _ioLock.Release();
        }
    }
}
