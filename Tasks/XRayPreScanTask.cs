using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.XRay.Configuration;
using Jellyfin.Plugin.XRay.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XRay.Tasks;

public class XRayPreScanTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly XRayService _xrayService;
    private readonly XRayLogService _logService;
    private readonly ISessionManager _sessionManager;
    private readonly IUserDataManager _userDataManager;
    private readonly IUserManager _userManager;
    private readonly ILogger<XRayPreScanTask> _logger;

    private static readonly object UserReflectLock = new();
    private static volatile bool _userReflectInit;
    private static MethodInfo? _usersPropGetter;
    private static MethodInfo? _getUserByIdMethod;

    public XRayPreScanTask(
        ILibraryManager libraryManager,
        XRayService xrayService,
        XRayLogService logService,
        ISessionManager sessionManager,
        IUserDataManager userDataManager,
        IUserManager userManager,
        ILogger<XRayPreScanTask> logger)
    {
        _libraryManager = libraryManager;
        _xrayService = xrayService;
        _logService = logService;
        _sessionManager = sessionManager;
        _userDataManager = userDataManager;
        _userManager = userManager;
        _logger = logger;
        EnsureUserReflection();
    }

    private void EnsureUserReflection()
    {
        if (_userReflectInit) return;
        lock (UserReflectLock)
        {
            if (_userReflectInit) return;
            _usersPropGetter = _userManager.GetType().GetProperty("Users", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetGetMethod()
                ?? typeof(IUserManager).GetProperty("Users")?.GetGetMethod()
                ?? _userManager.GetType().GetInterfaces().Select(i => i.GetProperty("Users")?.GetGetMethod()).FirstOrDefault(m => m != null)
                ?? _userManager.GetType().GetMethod("GetUsers", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null)
                ?? typeof(IUserManager).GetMethod("GetUsers", Type.EmptyTypes)
                ?? _userManager.GetType().GetMethod("GetAllUsers", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null)
                ?? typeof(IUserManager).GetMethod("GetAllUsers", Type.EmptyTypes);
            _getUserByIdMethod = _userManager.GetType().GetMethod("GetUserById", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Guid) }, null)
                ?? typeof(IUserManager).GetMethod("GetUserById", new[] { typeof(Guid) });
            _userReflectInit = true;
        }
    }

    public string Name => "B-Ray Library Pre-Scanner";

    public string Key => "BRayPreScanner";

    public string Description => "Pre-scans movies and TV shows (prioritizing actively watched content, excluding anime) on the AI worker so pauses are instant.";

    public string Category => "B-Ray";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return new[]
        {
            new TaskTriggerInfo
            {
#if NET8_0
                Type = TaskTriggerInfo.TriggerStartup
#else
                Type = TaskTriggerInfoType.StartupTrigger
#endif
            }
        };
    }

    private static (string Name, int Step, int Start, int EndMargin, double Weight, bool SceneDetect)[] BuildPasses(string? rawStrategy, int coarseStep)
    {
        var strategy = string.IsNullOrWhiteSpace(rawStrategy) ? "Progressive" : rawStrategy.Trim();
        return strategy.Equals("TwoPass", StringComparison.OrdinalIgnoreCase)
            ? new[]
            {
                (Name: "Pass 1 (Coarse)", Step: coarseStep, Start: 20, EndMargin: 20, Weight: 0.3, SceneDetect: false),
                (Name: "Pass 2 (1s Fine)", Step: 1, Start: 5, EndMargin: 15, Weight: 0.7, SceneDetect: false)
            }
            : strategy.Equals("SceneDetect", StringComparison.OrdinalIgnoreCase)
            ? new[]
            {
                (Name: "Pass 1 (Scene-Change)", Step: 15, Start: 15, EndMargin: 20, Weight: 0.3, SceneDetect: true),
                (Name: "Pass 2 (1s Fine)", Step: 1, Start: 5, EndMargin: 15, Weight: 0.7, SceneDetect: false)
            }
            : new[]
            {
                (Name: "Pass 1 (15s)", Step: 15, Start: 15, EndMargin: 20, Weight: 0.2, SceneDetect: false),
                (Name: "Pass 2 (5s)", Step: 5, Start: 5, EndMargin: 15, Weight: 0.3, SceneDetect: false),
                (Name: "Pass 3 (1s Fine)", Step: 1, Start: 5, EndMargin: 15, Weight: 0.5, SceneDetect: false)
            };
    }

    private List<Guid> GetTargetUserIds(PluginConfiguration cfg)
    {
        var ids = new HashSet<Guid>();
        var selectedOnly = string.Equals(cfg.PriorityUserScope, "selected", StringComparison.OrdinalIgnoreCase);

        if (selectedOnly)
        {
            if (cfg.PriorityUserIds != null)
            {
                foreach (var raw in cfg.PriorityUserIds)
                {
                    if (Guid.TryParse(raw, out var g) && g != Guid.Empty)
                    {
                        ids.Add(g);
                    }
                }
            }
            return ids.ToList();
        }

        try
        {
            if (_usersPropGetter?.Invoke(_userManager, null) is System.Collections.IEnumerable usersEnum)
            {
                foreach (var u in usersEnum)
                {
                    if (u == null) continue;
                    var idVal = u.GetType().GetProperty("Id")?.GetValue(u);
                    if (idVal is Guid g && g != Guid.Empty)
                    {
                        ids.Add(g);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not enumerate Jellyfin users for B-Ray priority scanning.");
        }

        return ids.ToList();
    }

    /// <summary>
    /// Orders items so actively played / resume / recently watched movies and series come first.
    /// For any prioritized series: episodes from the anchor (current/last watched) onward come first (S/E asc),
    /// followed by earlier episodes of that same series (S/E asc).
    /// </summary>
    public static List<BaseItem> OrderSeriesAroundAnchor(IReadOnlyList<BaseItem> seriesEpisodes, int anchorSeason, int anchorEpisode)
    {
        var ordered = seriesEpisodes
            .OfType<Episode>()
            .OrderBy(e => e.ParentIndexNumber ?? 0)
            .ThenBy(e => e.IndexNumber ?? 0)
            .ToList();

        var upcoming = new List<BaseItem>();
        var previous = new List<BaseItem>();

        foreach (var ep in ordered)
        {
            var s = ep.ParentIndexNumber ?? 0;
            var e = ep.IndexNumber ?? 0;
            if (s > anchorSeason || (s == anchorSeason && e >= anchorEpisode))
            {
                upcoming.Add(ep);
            }
            else
            {
                previous.Add(ep);
            }
        }

        upcoming.AddRange(previous);
        return upcoming;
    }

    private (List<BaseItem> PriorityItems, List<BaseItem> RemainingItems) PartitionByWatchPriority(
        List<BaseItem> allItems,
        PluginConfiguration cfg)
    {
        if (!cfg.PrioritizeWatching)
        {
            return (new List<BaseItem>(), allItems);
        }

        var targetUserIds = GetTargetUserIds(cfg);
        if (targetUserIds.Count == 0 && string.Equals(cfg.PriorityUserScope, "selected", StringComparison.OrdinalIgnoreCase))
        {
            return (new List<BaseItem>(), allItems);
        }

        var targetUserSet = new HashSet<Guid>(targetUserIds);
        var movieAnchors = new Dictionary<Guid, (bool Active, DateTime LastPlayed)>();
        var seriesAnchors = new Dictionary<Guid, (bool Active, DateTime LastPlayed, int Season, int Episode)>();

        var itemById = allItems.GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());

        // 1) Active playback sessions (highest priority)
        try
        {
            foreach (var session in _sessionManager.Sessions)
            {
                if (session == null || session.NowPlayingItem == null) continue;
                var sessionUserId = session.UserId;
                if (targetUserSet.Count > 0 && !targetUserSet.Contains(sessionUserId)) continue;

                var npId = session.NowPlayingItem.Id;
                if (!itemById.TryGetValue(npId, out var matched)) continue;

                var now = DateTime.UtcNow;
                if (matched is Episode ep && ep.SeriesId != Guid.Empty)
                {
                    var s = ep.ParentIndexNumber ?? 0;
                    var e = ep.IndexNumber ?? 0;
                    seriesAnchors[ep.SeriesId] = (true, now, s, e);
                }
                else
                {
                    movieAnchors[matched.Id] = (true, now);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not inspect active sessions for B-Ray priority.");
        }

        // 2) Resume / recently watched items per scoped user
        var userEntries = new List<(Guid UserId, object UserObj)>();
        foreach (var uid in targetUserIds)
        {
            try
            {
                var uObj = _getUserByIdMethod?.Invoke(_userManager, new object[] { uid });
                if (uObj != null) userEntries.Add((uid, uObj));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not resolve user {UserId} for B-Ray priority.", uid);
            }
        }

        if (userEntries.Count > 0)
        {
            var getUserDataMethod = _userDataManager.GetType()
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "GetUserData" && m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType == typeof(BaseItem));
            var firstParamIsGuid = getUserDataMethod != null && getUserDataMethod.GetParameters()[0].ParameterType == typeof(Guid);

            if (getUserDataMethod != null)
            {
                foreach (var item in allItems)
                {
                    foreach (var (uid, uObj) in userEntries)
                    {
                        try
                        {
                            var ud = getUserDataMethod.Invoke(_userDataManager, new object[] { firstParamIsGuid ? uid : uObj, item });
                            if (ud == null) continue;
                            var udType = ud.GetType();
                            var posTicks = (long)(udType.GetProperty("PlaybackPositionTicks")?.GetValue(ud) ?? 0L);
                            var lastPlayed = udType.GetProperty("LastPlayedDate")?.GetValue(ud) as DateTime?;
                            var isResume = posTicks > 0;

                            if (!isResume && (!lastPlayed.HasValue || (DateTime.UtcNow - lastPlayed.Value).TotalDays > 30))
                            {
                                continue;
                            }

                            var playedAt = lastPlayed ?? DateTime.MinValue;
                            if (item is Episode ep && ep.SeriesId != Guid.Empty)
                            {
                                var s = ep.ParentIndexNumber ?? 0;
                                var e = ep.IndexNumber ?? 0;
                                if (!seriesAnchors.TryGetValue(ep.SeriesId, out var prev) ||
                                    (!prev.Active && (playedAt > prev.LastPlayed || (isResume && playedAt == prev.LastPlayed))))
                                {
                                    seriesAnchors[ep.SeriesId] = (false, playedAt, s, e);
                                }
                            }
                            else
                            {
                                if (!movieAnchors.TryGetValue(item.Id, out var prev) || (!prev.Active && playedAt > prev.LastPlayed))
                                {
                                    movieAnchors[item.Id] = (false, playedAt);
                                }
                            }
                        }
                        catch
                        {
                            // ignore single user-data lookup failures
                        }
                    }
                }
            }
        }

        if (movieAnchors.Count == 0 && seriesAnchors.Count == 0)
        {
            return (new List<BaseItem>(), allItems);
        }

        var episodesBySeries = allItems
            .OfType<Episode>()
            .Where(ep => ep.SeriesId != Guid.Empty)
            .GroupBy(ep => ep.SeriesId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<BaseItem>)g.Cast<BaseItem>().ToList());

        var prioritizedEntries = new List<(bool Active, DateTime LastPlayed, List<BaseItem> Items)>();
        var prioritizedIds = new HashSet<Guid>();

        foreach (var kv in seriesAnchors)
        {
            if (!episodesBySeries.TryGetValue(kv.Key, out var eps)) continue;
            var orderedEps = OrderSeriesAroundAnchor(eps, kv.Value.Season, kv.Value.Episode);
            prioritizedEntries.Add((kv.Value.Active, kv.Value.LastPlayed, orderedEps));
            foreach (var ep in orderedEps) prioritizedIds.Add(ep.Id);
        }

        foreach (var kv in movieAnchors)
        {
            if (!itemById.TryGetValue(kv.Key, out var movie)) continue;
            prioritizedEntries.Add((kv.Value.Active, kv.Value.LastPlayed, new List<BaseItem> { movie }));
            prioritizedIds.Add(movie.Id);
        }

        var priorityItems = prioritizedEntries
            .OrderByDescending(e => e.Active)
            .ThenByDescending(e => e.LastPlayed)
            .SelectMany(e => e.Items)
            .ToList();

        var remainingItems = allItems
            .Where(i => !prioritizedIds.Contains(i.Id))
            .ToList();

        return (priorityItems, remainingItems);
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg == null || !cfg.Enabled || !cfg.EnableBackgroundPreScan || !cfg.EnableFaceRecognition || !cfg.SaveSidecarFiles || _xrayService.GetPreScanConcurrency() <= 0)
        {
            _logService.UpdateStatus(s =>
            {
                s.IsRunning = false;
                s.State = "Idle";
            });
            progress.Report(100);
            return;
        }

        _logService.UpdateStatus(s =>
        {
            s.IsRunning = true;
            s.State = "Waiting (Startup)";
            s.StartedAtUtc = DateTime.UtcNow;
            s.OverallProgressPercent = 0;
            s.Strategy = string.Empty;
            s.CurrentItemName = string.Empty;
            s.CurrentPassName = string.Empty;
            s.PassIndex = 0;
            s.TotalPasses = 0;
            s.CurrentStepSeconds = 0;
            s.CurrentItemIndex = 0;
            s.TotalItems = 0;
            s.CurrentItemSecond = 0;
            s.CurrentItemTotalSeconds = 0;
            s.EtaSeconds = null;
            s.CustomEtaManaged = false;
            s.LaneSplitActive = false;
            s.CoarseLaneStatus = string.Empty;
            s.FineLaneStatus = string.Empty;
        });

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _logService.Log("INFO", "PreScan", "Pre-scan cancelled during startup.");
            _logService.UpdateStatus(s =>
            {
                s.IsRunning = false;
                s.State = "Cancelled";
                s.EtaSeconds = null;
                s.CustomEtaManaged = false;
                s.LaneSplitActive = false;
                s.CoarseLaneStatus = string.Empty;
                s.FineLaneStatus = string.Empty;
            });
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "B-Ray pre-scan startup wait failed.");
            _logService.UpdateStatus(s =>
            {
                s.IsRunning = false;
                s.State = "Error";
                s.EtaSeconds = null;
                s.CustomEtaManaged = false;
                s.LaneSplitActive = false;
                s.CoarseLaneStatus = string.Empty;
                s.FineLaneStatus = string.Empty;
            });
            return;
        }

        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Episode, BaseItemKind.Movie },
            IsVirtualItem = false,
            Recursive = true
        })
        .Where(i => !string.IsNullOrWhiteSpace(i.Path)
            && !_xrayService.ShouldSkipPreScan(i))
        .OrderByDescending(i => i.DateCreated)
        .ToList();

        var filterMode = (cfg.PreScanLibraryFilterMode ?? "all").Trim().ToLowerInvariant();
        var filterIds = new HashSet<string>(
            (cfg.PreScanLibraryIds ?? new List<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Replace("-", "").ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);

        if ((filterMode == "include" || filterMode == "exclude") && filterIds.Count > 0)
        {
            var getColFolders = _libraryManager.GetType()
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "GetCollectionFolders" && m.GetParameters().Length == 1);
            if (getColFolders != null)
            {
                var beforeCount = items.Count;
                items = items.Where(item =>
                {
                    try
                    {
                        var foldersObj = getColFolders.Invoke(_libraryManager, new object[] { item }) as System.Collections.IEnumerable;
                        var matched = false;
                        if (foldersObj != null)
                        {
                            foreach (var folder in foldersObj)
                            {
                                if (folder is BaseItem bf && filterIds.Contains(bf.Id.ToString("N")))
                                {
                                    matched = true;
                                    break;
                                }
                            }
                        }
                        return filterMode == "include" ? matched : !matched;
                    }
                    catch
                    {
                        return filterMode != "include";
                    }
                }).ToList();
                _logService.Log("INFO", "PreScan", $"Library filter ({filterMode}): {beforeCount} -> {items.Count} items.");
            }
        }

        if (items.Count == 0)
        {
            _logService.UpdateStatus(s =>
            {
                s.IsRunning = false;
                s.State = "Idle";
                s.OverallProgressPercent = 100;
            });
            progress.Report(100);
            return;
        }

        var coarseStep = Math.Max(5, cfg.PreScanStepSeconds);
        var delayMs = Math.Max(50, cfg.PreScanDelayMs);
        var mainStrategy = string.IsNullOrWhiteSpace(cfg.PreScanStrategy) ? "Progressive" : cfg.PreScanStrategy;
        var priorityStrategy = cfg.UsePriorityStrategy && !string.IsNullOrWhiteSpace(cfg.PriorityPreScanStrategy)
            ? cfg.PriorityPreScanStrategy
            : mainStrategy;

        var (priorityItems, remainingItems) = PartitionByWatchPriority(items, cfg);
        var mainPasses = BuildPasses(mainStrategy, coarseStep);
        var priorityPasses = BuildPasses(priorityStrategy, coarseStep);

        long totalTargetFrames = 0;
        long doneFrames = 0;
        long newlyProcessedFrames = 0;
        var scanStartedUtc = DateTime.UtcNow;
        var etaLock = new object();
        double activeScanSeconds = 0;
        long lastFrameTickUtc = DateTime.UtcNow.Ticks;

        double? UpdateAndComputeEta(long doneNow, long newlyNow, int minSamples)
        {
            var nowTicks = DateTime.UtcNow.Ticks;
            var prevTicks = Interlocked.Exchange(ref lastFrameTickUtc, nowTicks);
            var deltaSec = (nowTicks - prevTicks) / (double)TimeSpan.TicksPerSecond;
            double activeSnap;
            // Ignore long idle/pause/rebuild gaps so ETA never spikes to 2000h+
            lock (etaLock)
            {
                if (deltaSec > 0 && deltaSec < 30.0)
                {
                    activeScanSeconds += deltaSec;
                }
                activeSnap = activeScanSeconds;
            }
            if (newlyNow < minSamples || totalTargetFrames <= doneNow || activeSnap <= 0.1)
            {
                return null;
            }
            var rate = newlyNow / activeSnap;
            if (rate <= 0.0001) return null;
            return Math.Max(0, (totalTargetFrames - doneNow) / rate);
        }

        async Task CountTargetsAsync(List<BaseItem> list, (string Name, int Step, int Start, int EndMargin, double Weight, bool SceneDetect)[] passes)
        {
            for (int ci = 0; ci < list.Count; ci++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = list[ci];
                if (ci % 25 == 0)
                {
                    _logService.UpdateStatus(s =>
                    {
                        s.State = "Indexing Sidecars";
                        s.CurrentItemIndex = ci + 1;
                        s.TotalItems = list.Count;
                    });
                }
                var totalSeconds = (int)((item.RunTimeTicks ?? 0) / TimeSpan.TicksPerSecond);
                if (totalSeconds < 60) continue;
                var uniqueTargets = new HashSet<int>();
                foreach (var p in passes)
                {
                    for (int s = p.Start; s < totalSeconds - p.EndMargin; s += p.Step)
                    {
                        uniqueTargets.Add(s);
                    }
                }
                totalTargetFrames += uniqueTargets.Count;
                var existingBuckets = await _xrayService.GetExistingSidecarBucketsAsync(item, cfg.SidecarFormat, cancellationToken);
                foreach (var b in existingBuckets)
                {
                    if (uniqueTargets.Contains(b)) doneFrames++;
                }
            }
        }

        if (priorityItems.Count > 0)
        {
            await CountTargetsAsync(priorityItems, priorityPasses);
        }
        await CountTargetsAsync(remainingItems, mainPasses);

        double initialPct = totalTargetFrames > 0 ? Math.Clamp(100.0 * doneFrames / totalTargetFrames, 0.0, 99.9) : 0.0;
        _logService.UpdateStatus(s =>
        {
            s.CustomEtaManaged = true;
            s.OverallProgressPercent = initialPct;
            s.EtaSeconds = null;
            s.LaneSplitActive = false;
            s.CoarseLaneStatus = string.Empty;
            s.FineLaneStatus = string.Empty;
        });
        progress.Report(initialPct);

        _logService.Log("INFO", "PreScan",
            $"Started pre-scan: {priorityItems.Count} priority items [{priorityStrategy}], {remainingItems.Count} library items [{mainStrategy}] ({doneFrames}/{totalTargetFrames} frames cached, delay={delayMs}ms).");

        try
        {
            Interlocked.Exchange(ref lastFrameTickUtc, DateTime.UtcNow.Ticks);
            var fmt = string.Equals(cfg.SidecarFormat, "xml", StringComparison.OrdinalIgnoreCase) ? "xml" : "json";
            var inFlightItems = new System.Collections.Concurrent.ConcurrentDictionary<Guid, byte>();
            var laneStopRequested = 0;

            async Task<bool> RunPhaseAsync(
                string phaseLabel,
                string strategyName,
                (string Name, int Step, int Start, int EndMargin, double Weight, bool SceneDetect)[] passes,
                List<BaseItem> phaseItems,
                int? maxConcurrencyOverride = null,
                int passIndexOffset = 0,
                int? totalPassesOverride = null,
                string? laneName = null)
            {
                if (phaseItems.Count == 0) return true;
                for (int passIdx = 0; passIdx < passes.Length; passIdx++)
                {
                    var pass = passes[passIdx];
                    var passKey = pass.SceneDetect
                        ? $"{strategyName}:{pass.Name}:thr={cfg.SceneChangeThreshold.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)}:fmt={fmt}"
                        : $"{strategyName}:{pass.Name}:step={pass.Step}:fmt={fmt}";
                    var completedIds = _logService.GetCompletedItemIdsForPass(passKey);
                    var phaseCheckpointed = phaseItems.Count(i => completedIds.Contains(i.Id.ToString("N")));
                    _logger.LogInformation("B-Ray [{Phase}] {Pass} [{Strategy}] started for {Count} items (step={Step}s, delay={Delay}ms, checkpointed={DoneCount})",
                        phaseLabel, pass.Name, strategyName, phaseItems.Count, pass.Step, delayMs, phaseCheckpointed);
                    _logService.Log("INFO", "PreScan", $"[{phaseLabel}] {pass.Name} [{strategyName}] started ({phaseItems.Count} items, {phaseCheckpointed} checkpointed).");

                    var workQueue = new List<BaseItem>(phaseItems);
                    var deferred = new List<BaseItem>();
                    var maxDeferredWaits = 1800; // up to 60m waiting for sibling lane on long movies
                    var deferredWaits = 0;
                    while (workQueue.Count > 0)
                    {
                    deferred.Clear();
                    var progressedThisRound = false;
                    for (int idx = 0; idx < workQueue.Count; idx++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (Volatile.Read(ref laneStopRequested) != 0)
                        {
                            return false;
                        }
                        var liveCfg = Plugin.Instance?.Configuration;
                        if (liveCfg != null && (!liveCfg.Enabled || !liveCfg.EnableBackgroundPreScan || !liveCfg.EnableFaceRecognition || !liveCfg.SaveSidecarFiles))
                        {
                            Interlocked.Exchange(ref laneStopRequested, 1);
                            _logService.Log("INFO", "PreScan", "Pre-scan stopped because B-Ray or background pre-scan was disabled in settings.");
                            return false;
                        }
                        var item = workQueue[idx];
                        if (completedIds.Contains(item.Id.ToString("N")))
                        {
                            continue;
                        }
                        var totalSeconds = (int)((item.RunTimeTicks ?? 0) / TimeSpan.TicksPerSecond);
                        if (totalSeconds < 60) continue;
                        if (!inFlightItems.TryAdd(item.Id, 0))
                        {
                            deferred.Add(item);
                            continue;
                        }
                        progressedThisRound = true;

                        var displayName = item is Episode ep && !string.IsNullOrWhiteSpace(ep.SeriesName)
                            ? $"{ep.SeriesName} - S{ep.ParentIndexNumber ?? 0:D2}E{ep.IndexNumber ?? 0:D2} ({ep.Name})"
                            : item.Name;

                        var effectivePassIdx = passIndexOffset + passIdx + 1;
                        var effectiveTotalPasses = totalPassesOverride ?? passes.Length;
                        _logService.UpdateStatus(s =>
                        {
                            s.IsRunning = true;
                            s.State = "Scanning";
                            s.Strategy = $"{phaseLabel}: {strategyName}";
                            s.CurrentPassName = pass.Name;
                            s.PassIndex = effectivePassIdx;
                            s.TotalPasses = effectiveTotalPasses;
                            s.CurrentStepSeconds = pass.Step;
                            s.CurrentItemName = displayName;
                            s.CurrentItemIndex = idx + 1;
                            s.TotalItems = phaseItems.Count;
                            s.CurrentItemSecond = 0;
                            s.CurrentItemTotalSeconds = totalSeconds;
                            if (laneName == "coarse")
                            {
                                s.CoarseLaneStatus = $"{phaseLabel} {pass.Name} · [{idx + 1}/{phaseItems.Count}] {displayName}";
                            }
                            else if (laneName == "fine")
                            {
                                s.FineLaneStatus = $"{phaseLabel} {pass.Name} · [{idx + 1}/{phaseItems.Count}] {displayName}";
                            }
                        });

                        int unsavedCount = 0;
                        int consecutiveErrors = 0;
                        int itemErrorCount = 0;
                        bool abortedItem = false;
                        try
                        {
                            List<int> targetSeconds = pass.SceneDetect
                                ? await _xrayService.DetectSceneChangesAsync(item.Path, cfg.SceneChangeThreshold, totalSeconds, cancellationToken)
                                : BuildStepSeconds(pass.Start, totalSeconds - pass.EndMargin, pass.Step);

                            if (targetSeconds.Count == 0 && pass.SceneDetect)
                            {
                                targetSeconds = BuildStepSeconds(pass.Start, totalSeconds - pass.EndMargin, pass.Step);
                            }

                            var existingBuckets = await _xrayService.GetExistingSidecarBucketsAsync(item, cfg.SidecarFormat, cancellationToken);
                            if (existingBuckets.Count > 0)
                            {
                                targetSeconds = targetSeconds.Where(s => !existingBuckets.Contains(s)).ToList();
                            }

                            if (targetSeconds.Count == 0)
                            {
                                _logService.MarkPassItemCompleted(passKey, item.Id);
                                continue;
                            }

                            var concurrency = _xrayService.GetPreScanConcurrency();
                            if (concurrency <= 0)
                            {
                                Interlocked.Exchange(ref laneStopRequested, 1);
                                _logService.Log("INFO", "PreScan", "Pre-scan stopped because no pre-scan worker nodes are enabled.");
                                return false;
                            }
                            if (maxConcurrencyOverride.HasValue && maxConcurrencyOverride.Value > 0)
                            {
                                concurrency = Math.Min(concurrency, maxConcurrencyOverride.Value);
                            }

                            var liveDelayMs = Math.Max(50, liveCfg?.PreScanDelayMs ?? delayMs);
                            if (concurrency <= 1)
                            {
                                foreach (var sec in targetSeconds)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    if (Volatile.Read(ref laneStopRequested) != 0)
                                    {
                                        abortedItem = true;
                                        break;
                                    }
                                    while (_xrayService.IsLivePauseActive)
                                    {
                                        _logService.UpdateStatus(s => s.State = "Paused (Live Playback)");
                                        await Task.Delay(400, cancellationToken);
                                    }
                                    _logService.UpdateStatus(s =>
                                    {
                                        s.State = "Scanning";
                                        s.CurrentItemSecond = sec;
                                    });

                                    bool flushNow = unsavedCount >= 19;
                                    var resp = await _xrayService.AnalyzeAsync(
                                        item.Id,
                                        sec * TimeSpan.TicksPerSecond,
                                        cancellationToken,
                                        skipMusic: true,
                                        isBackground: true,
                                        flushToDisk: flushNow);

                                    if (!string.IsNullOrEmpty(resp.Error))
                                    {
                                        itemErrorCount++;
                                        if (resp.Error.Contains("moov atom not found", StringComparison.OrdinalIgnoreCase))
                                        {
                                            abortedItem = true;
                                            _logService.Log("WARN", "PreScan", $"Skipped corrupt media {displayName}: {resp.Error}");
                                            break;
                                        }
                                        consecutiveErrors++;
                                        if (consecutiveErrors >= 3)
                                        {
                                            abortedItem = true;
                                            _logService.Log("WARN", "PreScan", $"Skipped remaining frames for {displayName} after 3 errors: {resp.Error}");
                                            break;
                                        }
                                        continue;
                                    }
                                    consecutiveErrors = 0;

                                    if (!resp.Cached)
                                    {
                                        unsavedCount = flushNow ? 0 : unsavedCount + 1;
                                        var newly = Interlocked.Increment(ref newlyProcessedFrames);
                                        var done = Math.Min(totalTargetFrames, Interlocked.Increment(ref doneFrames));
                                        var pctNow = totalTargetFrames > 0 ? Math.Clamp(100.0 * done / totalTargetFrames, 0.0, 99.9) : 0.0;
                                        double? etaNow = UpdateAndComputeEta(done, newly, 5);
                                        var reported = false;
                                        _logService.UpdateStatus(s =>
                                        {
                                            if (pctNow >= s.OverallProgressPercent)
                                            {
                                                s.OverallProgressPercent = pctNow;
                                                s.EtaSeconds = etaNow;
                                                reported = true;
                                            }
                                        });
                                        if (reported) progress.Report(pctNow);
                                        var freshDelayMs = Math.Max(50, Plugin.Instance?.Configuration?.PreScanDelayMs ?? liveDelayMs);
                                        await Task.Delay(freshDelayMs, cancellationToken);
                                    }
                                }
                            }
                            else
                            {
                                using var poolGate = new SemaphoreSlim(concurrency, concurrency);
                                var tasks = new List<Task>();
                                var abortFlag = 0;
                                try
                                {
                                    foreach (var sec in targetSeconds)
                                    {
                                        cancellationToken.ThrowIfCancellationRequested();
                                        if (Volatile.Read(ref laneStopRequested) != 0 || Volatile.Read(ref abortFlag) != 0 || Volatile.Read(ref consecutiveErrors) >= 3)
                                        {
                                            abortedItem = true;
                                            break;
                                        }
                                        while (_xrayService.IsLivePauseActive)
                                        {
                                            _logService.UpdateStatus(s => s.State = "Paused (Live Playback)");
                                            await Task.Delay(400, cancellationToken);
                                        }

                                        await poolGate.WaitAsync(cancellationToken);
                                        var targetSec = sec;
                                        tasks.Add(Task.Run(async () =>
                                        {
                                            try
                                            {
                                                if (Volatile.Read(ref laneStopRequested) != 0 || Volatile.Read(ref abortFlag) != 0 || Volatile.Read(ref consecutiveErrors) >= 3) return;
                                                var resp = await _xrayService.AnalyzeAsync(
                                                    item.Id,
                                                    targetSec * TimeSpan.TicksPerSecond,
                                                    cancellationToken,
                                                    skipMusic: true,
                                                    isBackground: true,
                                                    flushToDisk: false);

                                                _logService.UpdateStatus(s =>
                                                {
                                                    if (!_xrayService.IsLivePauseActive) s.State = "Scanning";
                                                    if (targetSec > s.CurrentItemSecond) s.CurrentItemSecond = targetSec;
                                                });

                                                if (!string.IsNullOrEmpty(resp.Error))
                                                {
                                                    Interlocked.Increment(ref itemErrorCount);
                                                    if (Interlocked.Increment(ref consecutiveErrors) >= 3)
                                                    {
                                                        if (Interlocked.Exchange(ref abortFlag, 1) == 0)
                                                        {
                                                            _logService.Log("WARN", "PreScan", $"Skipped remaining frames for {displayName} after 3 errors: {resp.Error}");
                                                        }
                                                    }
                                                    return;
                                                }
                                                Interlocked.Exchange(ref consecutiveErrors, 0);

                                                if (!resp.Cached)
                                                {
                                                    var cnt = Interlocked.Increment(ref unsavedCount);
                                                    var newly = Interlocked.Increment(ref newlyProcessedFrames);
                                                    var done = Math.Min(totalTargetFrames, Interlocked.Increment(ref doneFrames));
                                                    if (newly % 5 == 0)
                                                    {
                                                        var pctNow = totalTargetFrames > 0 ? Math.Clamp(100.0 * done / totalTargetFrames, 0.0, 99.9) : 0.0;
                                                        double? etaNow = UpdateAndComputeEta(done, newly, 10);
                                                        _logService.UpdateStatus(s =>
                                                        {
                                                            if (pctNow >= s.OverallProgressPercent)
                                                            {
                                                                s.OverallProgressPercent = pctNow;
                                                                s.EtaSeconds = etaNow;
                                                            }
                                                        });
                                                        progress.Report(pctNow);
                                                    }
                                                    if (cnt >= 20 && Interlocked.Exchange(ref unsavedCount, 0) >= 20)
                                                    {
                                                        await _xrayService.FlushSidecarAsync(item, cancellationToken);
                                                    }
                                                }
                                            }
                                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                                            {
                                                throw;
                                            }
                                            catch (Exception ex)
                                            {
                                                Interlocked.Increment(ref itemErrorCount);
                                                if (Interlocked.Increment(ref consecutiveErrors) >= 3)
                                                {
                                                    if (Interlocked.Exchange(ref abortFlag, 1) == 0)
                                                    {
                                                        _logService.Log("WARN", "PreScan", $"Skipped remaining frames for {displayName} after 3 errors: {ex.Message}");
                                                    }
                                                }
                                                _logger.LogDebug(ex, "B-Ray concurrent frame task failed for {Item}@{Sec}s", displayName, targetSec);
                                            }
                                            finally
                                            {
                                                poolGate.Release();
                                            }
                                        }));
                                    }
                                }
                                finally
                                {
                                    if (tasks.Count > 0)
                                    {
                                        try { await Task.WhenAll(tasks); } catch { }
                                    }
                                    if (Volatile.Read(ref abortFlag) != 0)
                                    {
                                        abortedItem = true;
                                    }
                                }
                                cancellationToken.ThrowIfCancellationRequested();
                            }

                            if (Volatile.Read(ref unsavedCount) > 0)
                            {
                                await _xrayService.FlushSidecarAsync(item, cancellationToken, evictAfterFlush: true);
                                unsavedCount = 0;
                            }
                            else
                            {
                                _xrayService.EvictItemCache(item.Id);
                            }
                            if (!cancellationToken.IsCancellationRequested && !abortedItem && Volatile.Read(ref itemErrorCount) == 0 && Volatile.Read(ref consecutiveErrors) < 3)
                            {
                                _logService.MarkPassItemCompleted(passKey, item.Id);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            if (Volatile.Read(ref unsavedCount) > 0)
                            {
                                try
                                {
                                    using var flushCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                                    await _xrayService.FlushSidecarAsync(item, flushCts.Token, evictAfterFlush: true);
                                }
                                catch { }
                            }
                            throw;
                        }
                        catch (Exception ex)
                        {
                            if (Volatile.Read(ref unsavedCount) > 0)
                            {
                                try
                                {
                                    using var flushCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                                    await _xrayService.FlushSidecarAsync(item, flushCts.Token, evictAfterFlush: true);
                                }
                                catch { }
                            }
                            _logger.LogWarning(ex, "B-Ray Pre-Scan skipped failed item {ItemName}", item.Name);
                            _logService.Log("WARN", "PreScan", $"Skipped {item.Name}: {ex.Message}");
                        }
                        finally
                        {
                            inFlightItems.TryRemove(item.Id, out _);
                        }

                        var doneSnap = Math.Min(totalTargetFrames, Interlocked.Read(ref doneFrames));
                        var newlySnap = Interlocked.Read(ref newlyProcessedFrames);
                        var pct = totalTargetFrames > 0
                            ? Math.Clamp(100.0 * doneSnap / totalTargetFrames, 0.0, 99.9)
                            : ((passIdx + ((idx + 1.0) / phaseItems.Count)) / passes.Length) * 100.0;
                        double? etaSnap = totalTargetFrames > 0
                            ? UpdateAndComputeEta(doneSnap, newlySnap, 5)
                            : null;
                        _logService.UpdateStatus(s =>
                        {
                            if (pct >= s.OverallProgressPercent)
                            {
                                s.OverallProgressPercent = pct;
                                s.EtaSeconds = etaSnap;
                            }
                        });
                        progress.Report(pct);
                    }
                    if (deferred.Count > 0 && Volatile.Read(ref laneStopRequested) == 0)
                    {
                        if (!progressedThisRound)
                        {
                            deferredWaits++;
                            if (deferredWaits > maxDeferredWaits)
                            {
                                _logService.Log("WARN", "PreScan", $"[{phaseLabel}] {pass.Name}: {deferred.Count} deferred item(s) still held by sibling lane after max wait; will retry next run.");
                                break;
                            }
                            await Task.Delay(2000, cancellationToken);
                        }
                        else
                        {
                            deferredWaits = 0;
                        }
                        workQueue = new List<BaseItem>(deferred);
                    }
                    else
                    {
                        break;
                    }
                    }
                }
                return true;
            }

            var priorityCoarse = priorityPasses.Take(1).ToArray();
            var priorityFine = priorityPasses.Skip(1).ToArray();
            var mainCoarse = mainPasses.Take(1).ToArray();
            var mainFine = mainPasses.Skip(1).ToArray();

            var totalPreScanWorkers = _xrayService.GetPreScanConcurrency();
            if (cfg.EnableParallelPassSplit && totalPreScanWorkers >= 2)
            {
                var coarseWorkers = Math.Clamp(cfg.CoarseWorkerShare, 1, totalPreScanWorkers - 1);
                var fineWorkers = totalPreScanWorkers - coarseWorkers;
                _logService.Log("INFO", "PreScan", $"Parallel pass split enabled: total={totalPreScanWorkers} workers (Coarse={coarseWorkers}, Fine/Main={fineWorkers}).");
                _logService.UpdateStatus(s =>
                {
                    s.LaneSplitActive = true;
                    s.CoarseLaneStatus = $"Coarse ({coarseWorkers}w): starting...";
                    s.FineLaneStatus = $"Fine/Main ({fineWorkers}w): starting...";
                });

                async Task<bool> RunCoarseLaneAsync()
                {
                    if (priorityItems.Count > 0 && priorityCoarse.Length > 0)
                    {
                        if (!await RunPhaseAsync("Priority", priorityStrategy, priorityCoarse, priorityItems, coarseWorkers, 0, priorityPasses.Length, "coarse")) return false;
                    }
                    if (remainingItems.Count > 0 && mainCoarse.Length > 0)
                    {
                        if (!await RunPhaseAsync("Library", mainStrategy, mainCoarse, remainingItems, coarseWorkers, 0, mainPasses.Length, "coarse")) return false;
                    }
                    _logService.UpdateStatus(s => s.CoarseLaneStatus = "Done");
                    return true;
                }

                async Task<bool> RunFineLaneAsync()
                {
                    if (priorityItems.Count > 0 && priorityFine.Length > 0)
                    {
                        if (!await RunPhaseAsync("Priority", priorityStrategy, priorityFine, priorityItems, fineWorkers, priorityCoarse.Length, priorityPasses.Length, "fine")) return false;
                    }
                    if (remainingItems.Count > 0 && mainFine.Length > 0)
                    {
                        if (!await RunPhaseAsync("Library", mainStrategy, mainFine, remainingItems, fineWorkers, mainCoarse.Length, mainPasses.Length, "fine")) return false;
                    }
                    _logService.UpdateStatus(s => s.FineLaneStatus = "Done");
                    return true;
                }

                var laneResults = await Task.WhenAll(RunCoarseLaneAsync(), RunFineLaneAsync());
                if (!laneResults.All(r => r))
                {
                    _logService.UpdateStatus(s => { s.IsRunning = false; s.State = "Stopped"; s.EtaSeconds = null; s.LaneSplitActive = false; s.CoarseLaneStatus = string.Empty; s.FineLaneStatus = string.Empty; });
                    return;
                }
            }
            else
            {
                _logService.UpdateStatus(s => { s.LaneSplitActive = false; s.CoarseLaneStatus = string.Empty; s.FineLaneStatus = string.Empty; });
                // Sequential mode: always finish ALL Coarse (Pass 1) coverage across Priority + Library before starting 1s Fine passes
                if (priorityItems.Count > 0 && priorityCoarse.Length > 0)
                {
                    if (!await RunPhaseAsync("Priority", priorityStrategy, priorityCoarse, priorityItems, null, 0, priorityPasses.Length))
                    {
                        _logService.UpdateStatus(s => { s.IsRunning = false; s.State = "Stopped"; s.EtaSeconds = null; });
                        return;
                    }
                }
                if (remainingItems.Count > 0 && mainCoarse.Length > 0)
                {
                    if (!await RunPhaseAsync("Library", mainStrategy, mainCoarse, remainingItems, null, 0, mainPasses.Length))
                    {
                        _logService.UpdateStatus(s => { s.IsRunning = false; s.State = "Stopped"; s.EtaSeconds = null; });
                        return;
                    }
                }
                if (priorityItems.Count > 0 && priorityFine.Length > 0)
                {
                    if (!await RunPhaseAsync("Priority", priorityStrategy, priorityFine, priorityItems, null, priorityCoarse.Length, priorityPasses.Length))
                    {
                        _logService.UpdateStatus(s => { s.IsRunning = false; s.State = "Stopped"; s.EtaSeconds = null; });
                        return;
                    }
                }
                if (remainingItems.Count > 0 && mainFine.Length > 0)
                {
                    if (!await RunPhaseAsync("Library", mainStrategy, mainFine, remainingItems, null, mainCoarse.Length, mainPasses.Length))
                    {
                        _logService.UpdateStatus(s => { s.IsRunning = false; s.State = "Stopped"; s.EtaSeconds = null; });
                        return;
                    }
                }
            }

            _logger.LogInformation("B-Ray pre-scan completed ({Priority} priority + {Library} library items).", priorityItems.Count, remainingItems.Count);
            _logService.Log("INFO", "PreScan", $"Pre-scan completed ({priorityItems.Count} priority [{priorityStrategy}], {remainingItems.Count} library [{mainStrategy}]).");
            _logService.UpdateStatus(s =>
            {
                s.IsRunning = false;
                s.State = "Completed";
                s.OverallProgressPercent = 100;
                s.LastCompletedAtUtc = DateTime.UtcNow;
                s.EtaSeconds = 0;
                s.LaneSplitActive = false;
                s.CoarseLaneStatus = string.Empty;
                s.FineLaneStatus = string.Empty;
            });
            progress.Report(100);
        }
        catch (OperationCanceledException)
        {
            _logService.Log("INFO", "PreScan", "Pre-scan cancelled.");
            _logService.UpdateStatus(s =>
            {
                s.IsRunning = false;
                s.State = "Cancelled";
                s.EtaSeconds = null;
                s.LaneSplitActive = false;
                s.CoarseLaneStatus = string.Empty;
                s.FineLaneStatus = string.Empty;
            });
            throw;
        }
        catch (Exception ex)
        {
            _logService.Log("ERROR", "PreScan", $"Pre-scan failed: {ex.Message}");
            _logService.UpdateStatus(s =>
            {
                s.IsRunning = false;
                s.State = "Error";
                s.EtaSeconds = null;
                s.LaneSplitActive = false;
                s.CoarseLaneStatus = string.Empty;
                s.FineLaneStatus = string.Empty;
            });
            throw;
        }
    }

    private static List<int> BuildStepSeconds(int start, int endExclusive, int step)
    {
        var list = new List<int>();
        for (int s = start; s < endExclusive; s += step)
        {
            list.Add(s);
        }
        return list;
    }
}
