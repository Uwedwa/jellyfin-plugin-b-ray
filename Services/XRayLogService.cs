using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.XRay.Services;

public sealed class XRayScanStatus
{
    [JsonPropertyName("pluginVersion")]
    public string PluginVersion { get; set; } = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";

    [JsonPropertyName("isRunning")]
    public bool IsRunning { get; set; }

    [JsonPropertyName("state")]
    public string State { get; set; } = "Idle";

    [JsonPropertyName("strategy")]
    public string Strategy { get; set; } = string.Empty;

    [JsonPropertyName("currentPassName")]
    public string CurrentPassName { get; set; } = string.Empty;

    [JsonPropertyName("passIndex")]
    public int PassIndex { get; set; }

    [JsonPropertyName("totalPasses")]
    public int TotalPasses { get; set; }

    [JsonPropertyName("currentStepSeconds")]
    public int CurrentStepSeconds { get; set; }

    [JsonPropertyName("currentItemName")]
    public string CurrentItemName { get; set; } = string.Empty;

    [JsonPropertyName("currentItemIndex")]
    public int CurrentItemIndex { get; set; }

    [JsonPropertyName("totalItems")]
    public int TotalItems { get; set; }

    [JsonPropertyName("currentItemSecond")]
    public int CurrentItemSecond { get; set; }

    [JsonPropertyName("currentItemTotalSeconds")]
    public int CurrentItemTotalSeconds { get; set; }

    [JsonPropertyName("overallProgressPercent")]
    public double OverallProgressPercent { get; set; }

    [JsonPropertyName("etaSeconds")]
    public double? EtaSeconds { get; set; }

    [JsonPropertyName("startedAtUtc")]
    public DateTime? StartedAtUtc { get; set; }

    [JsonPropertyName("updatedAtUtc")]
    public DateTime? UpdatedAtUtc { get; set; }

    [JsonPropertyName("lastCompletedAtUtc")]
    public DateTime? LastCompletedAtUtc { get; set; }

    [JsonPropertyName("laneSplitActive")]
    public bool LaneSplitActive { get; set; }

    [JsonPropertyName("coarseLaneStatus")]
    public string CoarseLaneStatus { get; set; } = string.Empty;

    [JsonPropertyName("fineLaneStatus")]
    public string FineLaneStatus { get; set; } = string.Empty;

    [JsonIgnore]
    public bool CustomEtaManaged { get; set; }
}

public sealed class XRayLogEntry
{
    [JsonPropertyName("timestampUtc")]
    public DateTime TimestampUtc { get; set; }

    [JsonPropertyName("level")]
    public string Level { get; set; } = "INFO";

    [JsonPropertyName("category")]
    public string Category { get; set; } = "General";

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}

public sealed class XRayLogsResponse
{
    [JsonPropertyName("retentionHours")]
    public int RetentionHours { get; set; }

    [JsonPropertyName("entries")]
    public List<XRayLogEntry> Entries { get; set; } = new();
}

public sealed class PreScanCheckpointState
{
    public string ModelVersion { get; set; } = "buffalo_l";
    public Dictionary<string, HashSet<string>> CompletedByPass { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class XRayLogService
{
    private const int MaxMemoryEntries = 400;
    private readonly object _statusLock = new();
    private readonly object _logLock = new();
    private readonly object _checkpointLock = new();
    private readonly List<XRayLogEntry> _entries = new();
    private readonly string _logFilePath;
    private readonly string _checkpointFilePath;
    private PreScanCheckpointState? _checkpoint;
    private int _writesSincePrune;
    private bool _loadedFromDisk;
    private bool _needsDiskRewrite;

    private XRayScanStatus _status = new()
    {
        PluginVersion = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0"
    };

    public XRayLogService(IApplicationPaths? appPaths = null)
    {
        var dataFolder = Plugin.Instance?.DataFolderPath;
        if (string.IsNullOrWhiteSpace(dataFolder) && appPaths != null)
        {
            dataFolder = Path.Combine(appPaths.PluginsPath, "configurations", "Jellyfin.Plugin.XRay");
        }
        if (string.IsNullOrWhiteSpace(dataFolder))
        {
            dataFolder = AppContext.BaseDirectory;
        }
        Directory.CreateDirectory(dataFolder);
        _logFilePath = Path.Combine(dataFolder, "bray-logs.jsonl");
        _checkpointFilePath = Path.Combine(dataFolder, "bray-prescan-state.json");
    }

    public HashSet<string> GetCompletedItemIdsForPass(string passKey)
    {
        lock (_checkpointLock)
        {
            EnsureCheckpointLoadedLocked();
            if (_checkpoint!.CompletedByPass.TryGetValue(passKey, out var set))
            {
                return new HashSet<string>(set, StringComparer.OrdinalIgnoreCase);
            }
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void MarkPassItemCompleted(string passKey, Guid itemId)
    {
        var idStr = itemId.ToString("N");
        lock (_checkpointLock)
        {
            EnsureCheckpointLoadedLocked();
            if (!_checkpoint!.CompletedByPass.TryGetValue(passKey, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _checkpoint.CompletedByPass[passKey] = set;
            }
            if (!set.Add(idStr))
            {
                return;
            }

            var tmp = _checkpointFilePath + ".tmp";
            try
            {
                File.WriteAllText(tmp, JsonSerializer.Serialize(_checkpoint));
                File.Move(tmp, _checkpointFilePath, overwrite: true);
            }
            catch
            {
                set.Remove(idStr);
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    private void EnsureCheckpointLoadedLocked()
    {
        if (_checkpoint != null) return;
        try
        {
            if (File.Exists(_checkpointFilePath))
            {
                var raw = File.ReadAllText(_checkpointFilePath);
                var parsed = JsonSerializer.Deserialize<PreScanCheckpointState>(raw);
                if (parsed != null && string.Equals(parsed.ModelVersion, "buffalo_l", StringComparison.OrdinalIgnoreCase))
                {
                    var normalized = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                    if (parsed.CompletedByPass != null)
                    {
                        foreach (var kv in parsed.CompletedByPass)
                        {
                            normalized[kv.Key] = kv.Value != null
                                ? new HashSet<string>(kv.Value, StringComparer.OrdinalIgnoreCase)
                                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        }
                    }
                    parsed.CompletedByPass = normalized;
                    _checkpoint = parsed;
                    return;
                }
            }
        }
        catch
        {
        }
        _checkpoint = new PreScanCheckpointState();
    }

    public void UpdateStatus(Action<XRayScanStatus> updater)
    {
        lock (_statusLock)
        {
            updater(_status);
            _status.UpdatedAtUtc = DateTime.UtcNow;

            if (!updaterStatusCustomEta())
            {
                if (_status.IsRunning && _status.StartedAtUtc.HasValue && _status.OverallProgressPercent >= 0.25)
                {
                    var elapsedSec = (DateTime.UtcNow - _status.StartedAtUtc.Value).TotalSeconds;
                    var fraction = _status.OverallProgressPercent / 100.0;
                    if (elapsedSec > 1.0 && fraction > 0.0 && fraction < 1.0)
                    {
                        _status.EtaSeconds = Math.Max(0, elapsedSec * ((1.0 - fraction) / fraction));
                    }
                    else
                    {
                        _status.EtaSeconds = null;
                    }
                }
                else if (!_status.IsRunning && !string.Equals(_status.State, "Completed", StringComparison.Ordinal))
                {
                    _status.EtaSeconds = null;
                }
            }
            else if (!_status.IsRunning && !string.Equals(_status.State, "Completed", StringComparison.Ordinal))
            {
                _status.EtaSeconds = null;
            }

            bool updaterStatusCustomEta() => _status.CustomEtaManaged;
        }
    }

    public XRayScanStatus GetStatusSnapshot()
    {
        lock (_statusLock)
        {
            return new XRayScanStatus
            {
                PluginVersion = _status.PluginVersion,
                IsRunning = _status.IsRunning,
                State = _status.State,
                Strategy = _status.Strategy,
                CurrentPassName = _status.CurrentPassName,
                PassIndex = _status.PassIndex,
                TotalPasses = _status.TotalPasses,
                CurrentStepSeconds = _status.CurrentStepSeconds,
                CurrentItemName = _status.CurrentItemName,
                CurrentItemIndex = _status.CurrentItemIndex,
                TotalItems = _status.TotalItems,
                CurrentItemSecond = _status.CurrentItemSecond,
                CurrentItemTotalSeconds = _status.CurrentItemTotalSeconds,
                OverallProgressPercent = Math.Round(_status.OverallProgressPercent, 2),
                EtaSeconds = _status.EtaSeconds.HasValue ? Math.Round(_status.EtaSeconds.Value, 0) : null,
                StartedAtUtc = _status.StartedAtUtc,
                UpdatedAtUtc = _status.UpdatedAtUtc,
                LastCompletedAtUtc = _status.LastCompletedAtUtc,
                LaneSplitActive = _status.LaneSplitActive,
                CoarseLaneStatus = _status.CoarseLaneStatus,
                FineLaneStatus = _status.FineLaneStatus
            };
        }
    }

    public void Log(string level, string category, string message)
    {
        var retentionHours = Plugin.Instance?.Configuration?.LogRetentionHours ?? 24;
        if (retentionHours <= 0)
        {
            return;
        }

        var entry = new XRayLogEntry
        {
            TimestampUtc = DateTime.UtcNow,
            Level = level,
            Category = category,
            Message = message
        };

        lock (_logLock)
        {
            EnsureLoadedLocked();
            _entries.Add(entry);
            if (_entries.Count > MaxMemoryEntries)
            {
                _entries.RemoveRange(0, _entries.Count - MaxMemoryEntries);
                _needsDiskRewrite = true;
            }

            try
            {
                var line = JsonSerializer.Serialize(entry) + Environment.NewLine;
                File.AppendAllText(_logFilePath, line);
                _writesSincePrune++;
                if (_writesSincePrune >= 50)
                {
                    _writesSincePrune = 0;
                    PruneExpiredLocked(retentionHours);
                }
            }
            catch
            {
                // Ignore disk log write errors so scanning is never interrupted
            }
        }
    }

    public List<XRayLogEntry> GetLogs(int limit = 100)
    {
        var retentionHours = Plugin.Instance?.Configuration?.LogRetentionHours ?? 24;
        if (retentionHours <= 0)
        {
            return new List<XRayLogEntry>();
        }

        lock (_logLock)
        {
            EnsureLoadedLocked();
            PruneExpiredLocked(retentionHours);
            var clamped = Math.Clamp(limit, 1, MaxMemoryEntries);
            return _entries
                .AsEnumerable()
                .Reverse()
                .Take(clamped)
                .ToList();
        }
    }

    public void ClearLogs()
    {
        lock (_logLock)
        {
            _entries.Clear();
            _loadedFromDisk = true;
            _writesSincePrune = 0;
            _needsDiskRewrite = false;
            try
            {
                if (File.Exists(_logFilePath))
                {
                    File.Delete(_logFilePath);
                }
            }
            catch
            {
                // Ignore
            }
        }
    }

    private void EnsureLoadedLocked()
    {
        if (_loadedFromDisk)
        {
            return;
        }

        _loadedFromDisk = true;
        if (!File.Exists(_logFilePath))
        {
            return;
        }

        try
        {
            foreach (var line in File.ReadLines(_logFilePath))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }
                try
                {
                    var item = JsonSerializer.Deserialize<XRayLogEntry>(line);
                    if (item != null)
                    {
                        _entries.Add(item);
                    }
                }
                catch
                {
                    _needsDiskRewrite = true;
                }
            }

            if (_entries.Count > MaxMemoryEntries)
            {
                _entries.RemoveRange(0, _entries.Count - MaxMemoryEntries);
                _needsDiskRewrite = true;
            }
        }
        catch
        {
            // Ignore file read errors
        }
    }

    private void PruneExpiredLocked(int retentionHours)
    {
        var clampedHours = Math.Clamp(retentionHours, 1, 24 * 365);
        var cutoff = DateTime.UtcNow.AddHours(-clampedHours);
        var beforeCount = _entries.Count;
        _entries.RemoveAll(e => e.TimestampUtc < cutoff);

        if ((_entries.Count != beforeCount || _needsDiskRewrite) && File.Exists(_logFilePath))
        {
            var tmp = _logFilePath + ".tmp";
            try
            {
                File.WriteAllLines(tmp, _entries.Select(e => JsonSerializer.Serialize(e)));
                File.Move(tmp, _logFilePath, overwrite: true);
                _needsDiskRewrite = false;
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }
}
