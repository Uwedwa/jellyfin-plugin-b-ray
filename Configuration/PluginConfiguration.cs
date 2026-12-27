using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.XRay.Configuration;

public class WorkerNodeConfig
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;

    public string Token { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public int Workers { get; set; } = 1;

    /// <summary>
    /// "all" (Live + Pre-Scan), "live" (Live Only), or "prescan" (Pre-Scan Only).
    /// </summary>
    public string Role { get; set; } = "all";
}

public class PluginConfiguration : BasePluginConfiguration
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Optional in-memory index.html script injection via IStartupFilter.
    /// Defaults to false; File Transformation is recommended for standard setups.
    /// </summary>
    public bool EnableBuiltInWebInjection { get; set; } = false;

    // Legacy single-worker fields (kept for seamless backward compatibility)
    public string WorkerUrl { get; set; } = "http://localhost:8790";

    public string WorkerToken { get; set; } = string.Empty;

    // "This Machine" built-in local node
    public bool EnableLocalNode { get; set; } = false;

    public string LocalNodeUrl { get; set; } = "http://127.0.0.1:8790";

    public string LocalNodeToken { get; set; } = string.Empty;

    public int LocalNodeWorkers { get; set; } = 1;

    public string LocalNodeRole { get; set; } = "all";

    // Additional remote worker nodes (e.g. Pi 5, Gaming PC)
    public List<WorkerNodeConfig> RemoteNodes { get; set; } = new();

    public string TmdbApiKey { get; set; } = string.Empty;

    public string JellyfinInternalUrl { get; set; } = "http://localhost:8096";

    public bool EnableFaceRecognition { get; set; } = true;

    public bool EnableMusicRecognition { get; set; } = true;

    public bool EnableTvMazeGuestCast { get; set; } = true;

    public bool SaveSidecarFiles { get; set; } = true;

    public string SidecarFormat { get; set; } = "json"; // "json" or "xml"

    public int AudioWindowSeconds { get; set; } = 12;

    public int CacheBucketSeconds { get; set; } = 2;

    public bool EnableBackgroundPreScan { get; set; } = true;

    /// <summary>
    /// "all" (scan all libraries), "include" (only PreScanLibraryIds), or "exclude" (skip PreScanLibraryIds).
    /// </summary>
    public string PreScanLibraryFilterMode { get; set; } = "all";

    public List<string> PreScanLibraryIds { get; set; } = new();

    public bool PrioritizeWatching { get; set; } = true;

    /// <summary>
    /// "all" (all Jellyfin users) or "selected" (only PriorityUserIds).
    /// </summary>
    public string PriorityUserScope { get; set; } = "all";

    public List<string> PriorityUserIds { get; set; } = new();

    public bool UsePriorityStrategy { get; set; } = true;

    public string PriorityPreScanStrategy { get; set; } = "TwoPass"; // "Progressive", "TwoPass", "SceneDetect"

    public string PreScanStrategy { get; set; } = "Progressive"; // "Progressive", "TwoPass", "SceneDetect"

    public double SceneChangeThreshold { get; set; } = 0.3;

    public int PreScanStepSeconds { get; set; } = 20;

    /// <summary>
    /// When enabled with 2+ pre-scan workers across active nodes, splits workers into parallel Coarse (Pass 1) and Fine/Main (Pass 2+) lanes.
    /// </summary>
    public bool EnableParallelPassSplit { get; set; } = false;

    /// <summary>
    /// Number of pre-scan workers reserved for the Coarse (Pass 1) lane; remaining workers handle Fine/Main (Pass 2+).
    /// </summary>
    public int CoarseWorkerShare { get; set; } = 1;

    public int PreScanDelayMs { get; set; } = 1500;

    public int LogRetentionHours { get; set; } = 24;
}
