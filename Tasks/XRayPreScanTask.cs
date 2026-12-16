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
    private readonly ILogger<XRayPreScanTask> _logger;

    public XRayPreScanTask(
        ILibraryManager libraryManager,
        XRayService xrayService,
        ILogger<XRayPreScanTask> logger)
    {
        _libraryManager = libraryManager;
        _xrayService = xrayService;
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
            progress.Report(100);
            return;
        }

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
        .OrderByDescending(i => i.Path.Contains("Peaky Blinders", StringComparison.OrdinalIgnoreCase))
        .ThenByDescending(i => i.DateCreated)
        .ToList();

        if (items.Count == 0)
        {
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

        double baseProgress = 0.0;

        foreach (var pass in passes)
        {
            _logger.LogInformation("B-Ray {Pass} [{Strategy}] started for {Count} non-anime items (step={Step}s, delay={Delay}ms)", pass.Name, strategy, items.Count, pass.Step, delayMs);

            for (int idx = 0; idx < items.Count; idx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = items[idx];

                var runtimeTicks = item.RunTimeTicks ?? 0;
                var totalSeconds = (int)(runtimeTicks / TimeSpan.TicksPerSecond);
                if (totalSeconds < 60)
                {
                    continue;
                }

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
                }
                else
                {
                    targetSeconds = BuildStepSeconds(pass.Start, totalSeconds - pass.EndMargin, pass.Step);
                }

                int unsavedCount = 0;
                var concurrency = _xrayService.GetPreScanConcurrency();
                if (concurrency <= 1)
                {
                    foreach (var sec in targetSeconds)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        while (_xrayService.IsLivePauseActive)
                        {
                            await Task.Delay(400, cancellationToken);
                        }

                        bool flushNow = unsavedCount >= 19;
                        var resp = await _xrayService.AnalyzeAsync(
                            item.Id,
                            sec * TimeSpan.TicksPerSecond,
                            cancellationToken,
                            skipMusic: true,
                            isBackground: true,
                            flushToDisk: flushNow);

                        if (!resp.Cached)
                        {
                            unsavedCount = flushNow ? 0 : unsavedCount + 1;
                            await Task.Delay(delayMs, cancellationToken);
                        }
                    }
                }
                else
                {
                    using var poolGate = new SemaphoreSlim(concurrency, concurrency);
                    var tasks = new List<Task>();
                    foreach (var sec in targetSeconds)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        while (_xrayService.IsLivePauseActive)
                        {
                            await Task.Delay(400, cancellationToken);
                        }

                        await poolGate.WaitAsync(cancellationToken);
                        var targetSec = sec;
                        tasks.Add(Task.Run(async () =>
                        {
                            try
                            {
                                var resp = await _xrayService.AnalyzeAsync(
                                    item.Id,
                                    targetSec * TimeSpan.TicksPerSecond,
                                    cancellationToken,
                                    skipMusic: true,
                                    isBackground: true,
                                    flushToDisk: false);

                                if (!resp.Cached)
                                {
                                    var cnt = Interlocked.Increment(ref unsavedCount);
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

                    await Task.WhenAll(tasks);
                }

                    if (unsavedCount > 0)
                    {
                        await _xrayService.FlushSidecarAsync(item, cancellationToken, evictAfterFlush: true);
                    }
                    else
                    {
                        _xrayService.EvictItemCache(item.Id);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "B-Ray Pre-Scan skipped failed item {ItemName}", item.Name);
                }

                progress.Report((baseProgress + pass.Weight * ((idx + 1.0) / items.Count)) * 100.0);
            }

            baseProgress += pass.Weight;
        }

        _logger.LogInformation("B-Ray {Strategy} pre-scan completed.", strategy);
        progress.Report(100);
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
