using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.XRay.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XRay.Tasks;

public class XRayPreScanTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly XRayService _xrayService;
    private readonly XRayLogService _logService;
    private readonly ILogger<XRayPreScanTask> _logger;

    public XRayPreScanTask(
        ILibraryManager libraryManager,
        XRayService xrayService,
        XRayLogService logService,
        ILogger<XRayPreScanTask> logger)
    {
        _libraryManager = libraryManager;
        _xrayService = xrayService;
        _logService = logService;
        _logger = logger;
    }

    public string Name => "B-Ray Library Pre-Scanner";

    public string Key => "BRayPreScanner";

    public string Description => "Slowly pre-scans movies and TV shows (excluding anime) on the AI worker so pauses are instant.";

    public string Category => "B-Ray";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return new[]
        {
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.StartupTrigger
            }
        };
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg == null || !cfg.Enabled || !cfg.EnableBackgroundPreScan)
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
            s.CurrentItemName = string.Empty;
            s.CurrentPassName = string.Empty;
            s.EtaSeconds = null;
        });

        // Small startup delay so Jellyfin finishes booting before sending frames
        await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);

        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Episode, BaseItemKind.Movie },
            IsVirtualItem = false,
            Recursive = true
        })
        .Where(i => !string.IsNullOrWhiteSpace(i.Path)
            && !_xrayService.IsAnimatedItem(i))
        .OrderByDescending(i => i.DateCreated)
        .ToList();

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
        var strategy = string.IsNullOrWhiteSpace(cfg.PreScanStrategy) ? "Progressive" : cfg.PreScanStrategy;

        var passes = strategy.Equals("TwoPass", StringComparison.OrdinalIgnoreCase)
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

        long totalTargetFrames = 0;
        long doneFrames = 0;
        long newlyProcessedFrames = 0;
        var scanStartedUtc = DateTime.UtcNow;

        foreach (var item in items)
        {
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
                if (uniqueTargets.Contains(b))
                {
                    doneFrames++;
                }
            }
        }

        double initialPct = totalTargetFrames > 0 ? Math.Clamp(100.0 * doneFrames / totalTargetFrames, 0.0, 99.9) : 0.0;
        _logService.UpdateStatus(s =>
        {
            s.CustomEtaManaged = true;
            s.OverallProgressPercent = initialPct;
            s.EtaSeconds = null;
        });
        progress.Report(initialPct);

        _logService.Log("INFO", "PreScan", $"Started {strategy} pre-scan for {items.Count} items ({doneFrames}/{totalTargetFrames} frames already cached, delay={delayMs}ms).");

        try
        {
        for (int passIdx = 0; passIdx < passes.Length; passIdx++)
        {
            var pass = passes[passIdx];
            var passKey = pass.SceneDetect
                ? $"{strategy}:{pass.Name}:thr={cfg.SceneChangeThreshold:F2}"
                : $"{strategy}:{pass.Name}:step={pass.Step}";
            var completedIds = _logService.GetCompletedItemIdsForPass(passKey);
            _logger.LogInformation("B-Ray {Pass} [{Strategy}] started for {Count} non-anime items (step={Step}s, delay={Delay}ms, checkpointed={DoneCount})", pass.Name, strategy, items.Count, pass.Step, delayMs, completedIds.Count);
            _logService.Log("INFO", "PreScan", $"{pass.Name} [{strategy}] started ({items.Count} items, {completedIds.Count} already checkpointed, step={pass.Step}s).");

            for (int idx = 0; idx < items.Count; idx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var liveCfg = Plugin.Instance?.Configuration;
                if (liveCfg != null && (!liveCfg.Enabled || !liveCfg.EnableBackgroundPreScan))
                {
                    _logService.Log("INFO", "PreScan", "Pre-scan stopped because B-Ray or background pre-scan was disabled in settings.");
                    return;
                }
                var item = items[idx];

                if (completedIds.Contains(item.Id.ToString("N")))
                {
                    continue;
                }

                var runtimeTicks = item.RunTimeTicks ?? 0;
                var totalSeconds = (int)(runtimeTicks / TimeSpan.TicksPerSecond);
                if (totalSeconds < 60)
                {
                    continue;
                }

                var displayName = item is MediaBrowser.Controller.Entities.TV.Episode ep && !string.IsNullOrWhiteSpace(ep.SeriesName)
                    ? $"{ep.SeriesName} - S{ep.ParentIndexNumber ?? 0:D2}E{ep.IndexNumber ?? 0:D2} ({ep.Name})"
                    : item.Name;

                _logService.UpdateStatus(s =>
                {
                    s.IsRunning = true;
                    s.State = "Scanning";
                    s.Strategy = strategy;
                    s.CurrentPassName = pass.Name;
                    s.PassIndex = passIdx + 1;
                    s.TotalPasses = passes.Length;
                    s.CurrentStepSeconds = pass.Step;
                    s.CurrentItemName = displayName;
                    s.CurrentItemIndex = idx + 1;
                    s.TotalItems = items.Count;
                    s.CurrentItemSecond = 0;
                    s.CurrentItemTotalSeconds = totalSeconds;
                });

                int unsavedCount = 0;
                int consecutiveErrors = 0;
                int itemErrorCount = 0;
                bool abortedItem = false;
                try
                {
                    List<int> targetSeconds;
                if (pass.SceneDetect)
                {
                    targetSeconds = await _xrayService.DetectSceneChangesAsync(item.Path, cfg.SceneChangeThreshold, totalSeconds, cancellationToken);
                    if (targetSeconds.Count == 0)
                    {
                        targetSeconds = BuildStepSeconds(pass.Start, totalSeconds - pass.EndMargin, pass.Step);
                    }
                    else
                    {
                        var estimatedForItem = BuildStepSeconds(pass.Start, totalSeconds - pass.EndMargin, pass.Step).Count;
                        Interlocked.Add(ref totalTargetFrames, targetSeconds.Count - estimatedForItem);
                    }
                }
                else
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
                if (concurrency <= 1)
                {
                    foreach (var sec in targetSeconds)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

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
                            double? etaNow = newly >= 5
                                ? Math.Max(0, (DateTime.UtcNow - scanStartedUtc).TotalSeconds * ((totalTargetFrames - done) / (double)newly))
                                : null;
                            _logService.UpdateStatus(s =>
                            {
                                s.OverallProgressPercent = pctNow;
                                s.EtaSeconds = etaNow;
                            });
                            progress.Report(pctNow);
                            await Task.Delay(delayMs, cancellationToken);
                        }
                    }
                }
                else
                {
                    using var poolGate = new SemaphoreSlim(concurrency, concurrency);
                    var tasks = new List<Task>();
                    try
                    {
                        foreach (var sec in targetSeconds)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (Volatile.Read(ref consecutiveErrors) >= 3)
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
                                    if (Volatile.Read(ref consecutiveErrors) >= 3) return;
                                    var resp = await _xrayService.AnalyzeAsync(
                                        item.Id,
                                        targetSec * TimeSpan.TicksPerSecond,
                                        cancellationToken,
                                        skipMusic: true,
                                        isBackground: true,
                                        flushToDisk: false);

                                    _logService.UpdateStatus(s =>
                                    {
                                        if (!_xrayService.IsLivePauseActive)
                                        {
                                            s.State = "Scanning";
                                        }
                                        if (targetSec > s.CurrentItemSecond)
                                        {
                                            s.CurrentItemSecond = targetSec;
                                        }
                                    });

                                    if (!string.IsNullOrEmpty(resp.Error))
                                    {
                                        Interlocked.Increment(ref itemErrorCount);
                                        if (Interlocked.Increment(ref consecutiveErrors) == 3)
                                        {
                                            _logService.Log("WARN", "PreScan", $"Skipped remaining frames for {displayName} after 3 errors: {resp.Error}");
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
                                            double? etaNow = newly >= 10
                                                ? Math.Max(0, (DateTime.UtcNow - scanStartedUtc).TotalSeconds * ((totalTargetFrames - done) / (double)newly))
                                                : null;
                                            _logService.UpdateStatus(s =>
                                            {
                                                s.OverallProgressPercent = pctNow;
                                                s.EtaSeconds = etaNow;
                                            });
                                            progress.Report(pctNow);
                                        }
                                        if (cnt % 20 == 0)
                                        {
                                            await _xrayService.FlushSidecarAsync(item, cancellationToken);
                                        }
                                        await Task.Delay(delayMs, cancellationToken);
                                    }
                                }
                                finally
                                {
                                    poolGate.Release();
                                }
                            }, cancellationToken));
                        }
                    }
                    finally
                    {
                        if (tasks.Count > 0)
                        {
                            try { await Task.WhenAll(tasks); } catch { /* wait for all tasks before disposing poolGate */ }
                        }
                    }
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
                    if (!abortedItem && Volatile.Read(ref itemErrorCount) == 0 && Volatile.Read(ref consecutiveErrors) < 3)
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
                        catch { /* best-effort flush on cancel */ }
                    }
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "B-Ray Pre-Scan skipped failed item {ItemName}", item.Name);
                    _logService.Log("WARN", "PreScan", $"Skipped {item.Name}: {ex.Message}");
                }

                var doneSnap = Math.Min(totalTargetFrames, Interlocked.Read(ref doneFrames));
                var newlySnap = Interlocked.Read(ref newlyProcessedFrames);
                var pct = totalTargetFrames > 0
                    ? Math.Clamp(100.0 * doneSnap / totalTargetFrames, 0.0, 99.9)
                    : ((passIdx + ((idx + 1.0) / items.Count)) / passes.Length) * 100.0;
                double? etaSnap = newlySnap >= 5 && totalTargetFrames > 0
                    ? Math.Max(0, (DateTime.UtcNow - scanStartedUtc).TotalSeconds * ((totalTargetFrames - doneSnap) / (double)newlySnap))
                    : null;
                _logService.UpdateStatus(s =>
                {
                    s.OverallProgressPercent = pct;
                    s.EtaSeconds = etaSnap;
                });
                progress.Report(pct);
            }
        }

        _logger.LogInformation("B-Ray {Strategy} pre-scan completed.", strategy);
        _logService.Log("INFO", "PreScan", $"{strategy} pre-scan completed for {items.Count} items.");
        _logService.UpdateStatus(s =>
        {
            s.IsRunning = false;
            s.State = "Completed";
            s.OverallProgressPercent = 100;
            s.LastCompletedAtUtc = DateTime.UtcNow;
            s.EtaSeconds = 0;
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
