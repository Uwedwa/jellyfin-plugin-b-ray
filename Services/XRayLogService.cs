using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Jellyfin.Plugin.XRay.Services;

public sealed class XRayScanStatus
{
    public string PluginVersion { get; set; } = "0.2.0.0";
    public bool IsRunning { get; set; }
    public string State { get; set; } = "Idle";
    public string Strategy { get; set; } = string.Empty;
    public string CurrentPassName { get; set; } = string.Empty;
    public int PassIndex { get; set; }
    public int TotalPasses { get; set; }
    public int CurrentStepSeconds { get; set; }
    public string CurrentItemName { get; set; } = string.Empty;
    public int CurrentItemIndex { get; set; }
    public int TotalItems { get; set; }
    public int CurrentItemSecond { get; set; }
    public int CurrentItemTotalSeconds { get; set; }
    public double OverallProgressPercent { get; set; }
    public double? EtaSeconds { get; set; }
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public DateTime? LastCompletedAtUtc { get; set; }
}

public sealed class XRayLogEntry
{
    public DateTime TimestampUtc { get; set; }
    public string Level { get; set; } = "INFO";
    public string Category { get; set; } = "General";
    public string Message { get; set; } = string.Empty;
}

public sealed class XRayLogService
{
    private const int MaxMemoryEntries = 400;
    private readonly object _statusLock = new();
    private readonly object _logLock = new();
    private readonly List<XRayLogEntry> _entries = new();
    private readonly string _logFilePath;
    private int _writesSincePrune;
    private bool _loadedFromDisk;

    private XRayScanStatus _status = new()
    {
        PluginVersion = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "0.2.0.0"
    };

    public XRayLogService()
    {
        var dataFolder = Plugin.Instance?.DataFolderPath;
        if (string.IsNullOrWhiteSpace(dataFolder))
        {
            dataFolder = AppContext.BaseDirectory;
        }
        Directory.CreateDirectory(dataFolder);
        _logFilePath = Path.Combine(dataFolder, "bray-logs.jsonl");
    }

    public void UpdateStatus(Action<XRayScanStatus> updater)
    {
        lock (_statusLock)
        {
            updater(_status);
            _status.UpdatedAtUtc = DateTime.UtcNow;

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
            else if (!_status.IsRunning)
            {
                _status.EtaSeconds = null;
            }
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
                LastCompletedAtUtc = _status.LastCompletedAtUtc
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
                var item = JsonSerializer.Deserialize<XRayLogEntry>(line);
                if (item != null)
                {
                    _entries.Add(item);
                }
            }

            if (_entries.Count > MaxMemoryEntries)
            {
                _entries.RemoveRange(0, _entries.Count - MaxMemoryEntries);
            }
        }
        catch
        {
            // Ignore malformed lines
        }
    }

    private void PruneExpiredLocked(int retentionHours)
    {
        var cutoff = DateTime.UtcNow.AddHours(-retentionHours);
        var beforeCount = _entries.Count;
        _entries.RemoveAll(e => e.TimestampUtc < cutoff);

        if (_entries.Count != beforeCount && File.Exists(_logFilePath))
        {
            try
            {
                var tmp = _logFilePath + ".tmp";
                File.WriteAllLines(tmp, _entries.Select(e => JsonSerializer.Serialize(e)));
                File.Move(tmp, _logFilePath, overwrite: true);
            }
            catch
            {
                // Ignore
            }
        }
    }
}
