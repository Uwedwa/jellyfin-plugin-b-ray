using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Serialization;
using Jellyfin.Plugin.XRay.Models;
using MediaBrowser.Controller.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XRay.Services;

/// <summary>
/// Manages in-memory LRU caching, dirty-tracking, schema/model versioning,
/// field-level merging, and atomic disk persistence for .xray.json/.xray.xml sidecars.
/// </summary>
public sealed class SidecarStore
{
    public const int CurrentSchemaVersion = 1;
    public const string CurrentModelVersion = "buffalo_l";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private readonly ILogger? _logger;
    private readonly int _maxMemoryCacheItems;
    private readonly ConcurrentDictionary<string, CacheEntry> _memoryCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _memoryCacheLru = new();
    private readonly Dictionary<string, LinkedListNode<string>> _memoryCacheLruNodes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirtySidecars = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    private sealed class CacheEntry
    {
        public required XRaySidecarData Data { get; init; }
        public required string SidecarPath { get; init; }
        public required string ItemName { get; init; }
        public required string Format { get; init; }
    }

    public SidecarStore(ILogger? logger = null, int maxMemoryCacheItems = 30)
    {
        _logger = logger;
        _maxMemoryCacheItems = Math.Max(1, maxMemoryCacheItems);
    }

    public int CachedCount => _memoryCache.Count;

    public bool IsDirty(string key)
    {
        _ioLock.Wait();
        try
        {
            var prefix = key + "|";
            return _dirtySidecars.Contains(key) || _dirtySidecars.Any(k => k.StartsWith(prefix, StringComparison.Ordinal));
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public static string GetSidecarPath(string mediaPath, string format)
    {
        var ext = string.Equals(format, "xml", StringComparison.OrdinalIgnoreCase) ? ".xray.xml" : ".xray.json";
        var dir = Path.GetDirectoryName(mediaPath) ?? Path.GetTempPath();
        var baseName = Path.GetFileNameWithoutExtension(mediaPath);
        return Path.Combine(dir, baseName + ext);
    }

    public static string GetSidecarPath(BaseItem item, string format) => GetSidecarPath(item.Path, format);

    public Task<XRaySidecarData> LoadAsync(BaseItem item, string format, CancellationToken ct) =>
        LoadByPathAsync(item.Id.ToString("N"), item.Name, GetSidecarPath(item, format), format, ct);

    private static string MakeCacheKey(string key, string sidecarPath) => $"{key}|{sidecarPath}";

    private static XRayActor CloneActor(XRayActor a) => new()
    {
        Id = a.Id,
        Name = a.Name,
        Character = a.Character,
        ImageUrl = a.ImageUrl,
        Confidence = a.Confidence,
        TmdbId = a.TmdbId
    };

    private static XRayMusic? CloneMusic(XRayMusic? m) => m == null ? null : new XRayMusic
    {
        Title = m.Title,
        Artist = m.Artist,
        CoverUrl = m.CoverUrl,
        ShazamUrl = m.ShazamUrl
    };

    private static XRaySceneEntry CloneScene(XRaySceneEntry s) => new()
    {
        BucketSeconds = s.BucketSeconds,
        MusicChecked = s.MusicChecked,
        FaceChecked = s.FaceChecked,
        Music = CloneMusic(s.Music),
        Actors = s.Actors.Select(CloneActor).ToList()
    };

    private static XRaySidecarData CloneSidecar(XRaySidecarData d) => new()
    {
        ItemId = d.ItemId,
        ItemName = d.ItemName,
        SchemaVersion = d.SchemaVersion,
        ModelVersion = d.ModelVersion,
        Scenes = d.Scenes.Select(CloneScene).ToList()
    };

    public async Task<XRaySidecarData> LoadByPathAsync(string key, string itemName, string sidecarPath, string format, CancellationToken ct)
    {
        var cacheKey = MakeCacheKey(key, sidecarPath);
        if (_memoryCache.TryGetValue(cacheKey, out _))
        {
            await _ioLock.WaitAsync(ct);
            try
            {
                if (_memoryCache.TryGetValue(cacheKey, out var lockedCached))
                {
                    TouchLruUnlocked(cacheKey);
                    return CloneSidecar(lockedCached.Data);
                }
            }
            finally
            {
                _ioLock.Release();
            }
        }

        await _ioLock.WaitAsync(ct);
        try
        {
            return CloneSidecar(await LoadUnlockedAsync(key, itemName, sidecarPath, format, ct));
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<(List<XRayActor>? Actors, XRayMusic? Music, bool MusicChecked, bool FaceChecked, int BestDist, bool Found)> FindNearestSceneAsync(
        BaseItem item,
        string format,
        int posSeconds,
        CancellationToken ct)
    {
        var key = item.Id.ToString("N");
        var sidecarPath = GetSidecarPath(item, format);
        await _ioLock.WaitAsync(ct);
        try
        {
            var sidecar = await LoadUnlockedAsync(key, item.Name, sidecarPath, format, ct);
            XRaySceneEntry? nearest = null;
            long bestDist = long.MaxValue;
            foreach (var s in sidecar.Scenes)
            {
                var d = Math.Abs((long)s.BucketSeconds - posSeconds);
                if (d < bestDist)
                {
                    bestDist = d;
                    nearest = s;
                }
            }
            if (nearest == null)
            {
                return (null, null, false, false, int.MaxValue, false);
            }
            return (nearest.Actors.ToList(), nearest.Music, nearest.MusicChecked, nearest.FaceChecked == true, (int)Math.Min(bestDist, int.MaxValue), true);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<(XRaySceneEntry? Scene, List<XRayActor>? ActorsSnapshot)> GetExactSceneAsync(
        BaseItem item,
        string format,
        int bucketSeconds,
        CancellationToken ct)
    {
        var key = item.Id.ToString("N");
        var sidecarPath = GetSidecarPath(item, format);
        await _ioLock.WaitAsync(ct);
        try
        {
            var sidecar = await LoadUnlockedAsync(key, item.Name, sidecarPath, format, ct);
            var existing = sidecar.Scenes.FirstOrDefault(s => s.BucketSeconds == bucketSeconds);
            if (existing == null) return (null, null);
            var cloned = CloneScene(existing);
            return (cloned, cloned.Actors.ToList());
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public Task SaveSceneAsync(BaseItem item, XRaySceneEntry entry, string format, CancellationToken ct, bool flushToDisk = true) =>
        SaveSceneByPathAsync(item.Id.ToString("N"), item.Name, GetSidecarPath(item, format), entry, format, ct, flushToDisk);

    public async Task SaveSceneByPathAsync(
        string key,
        string itemName,
        string sidecarPath,
        XRaySceneEntry entry,
        string format,
        CancellationToken ct,
        bool flushToDisk = true)
    {
        var cacheKey = MakeCacheKey(key, sidecarPath);
        await _ioLock.WaitAsync(ct);
        try
        {
            var target = await LoadUnlockedAsync(key, itemName, sidecarPath, format, ct);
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
            _dirtySidecars.Add(cacheKey);

            if (flushToDisk)
            {
                await WriteSidecarUnlockedAsync(sidecarPath, target, ct);
                _dirtySidecars.Remove(cacheKey);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not write X-Ray sidecar {Path}", sidecarPath);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public Task FlushAsync(BaseItem item, string format, CancellationToken ct, bool evictAfterFlush = false, Action<Guid>? onEvict = null) =>
        FlushByKeyAsync(item.Id.ToString("N"), GetSidecarPath(item, format), ct, evictAfterFlush, () => onEvict?.Invoke(item.Id));

    public async Task FlushByKeyAsync(string key, string sidecarPath, CancellationToken ct, bool evictAfterFlush = false, Action? onEvict = null)
    {
        var cacheKey = MakeCacheKey(key, sidecarPath);
        await _ioLock.WaitAsync(ct);
        try
        {
            if (!_memoryCache.TryGetValue(cacheKey, out var cached))
            {
                if (evictAfterFlush)
                {
                    EvictUnlocked(cacheKey);
                    onEvict?.Invoke();
                }
                return;
            }
            await WriteSidecarUnlockedAsync(sidecarPath, cached.Data, ct);
            _dirtySidecars.Remove(cacheKey);
            if (evictAfterFlush)
            {
                EvictUnlocked(cacheKey);
                onEvict?.Invoke();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not flush X-Ray sidecar {Path}", sidecarPath);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public void Evict(string key)
    {
        _ioLock.Wait();
        try
        {
            var prefix = key + "|";
            var matching = _memoryCache.Keys.Where(k => k == key || k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (var mk in matching)
            {
                if (_dirtySidecars.Contains(mk))
                {
                    _logger?.LogWarning("Refusing to evict dirty X-Ray sidecar {Key} before flush", mk);
                    continue;
                }
                EvictUnlocked(mk);
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public Task<HashSet<int>> GetExistingBucketsAsync(BaseItem item, string format, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(item.Path)) return Task.FromResult(new HashSet<int>());
        return GetExistingBucketsByPathAsync(item.Id.ToString("N"), GetSidecarPath(item, format), ct);
    }

    public async Task<HashSet<int>> GetExistingBucketsByPathAsync(string key, string sidecarPath, CancellationToken ct = default)
    {
        var cacheKey = MakeCacheKey(key, sidecarPath);
        var buckets = new HashSet<int>();
        await _ioLock.WaitAsync(ct);
        try
        {
            if (_memoryCache.TryGetValue(cacheKey, out var cached))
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
            if (!File.Exists(sidecarPath)) return buckets;
            XRaySidecarData? data;
            if (sidecarPath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            {
                var serializer = new XmlSerializer(typeof(XRaySidecarData));
                using var fs = File.OpenRead(sidecarPath);
                using var xr = XmlReader.Create(fs, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                data = serializer.Deserialize(xr) as XRaySidecarData;
            }
            else
            {
                var raw = await File.ReadAllTextAsync(sidecarPath, ct);
                data = JsonSerializer.Deserialize<XRaySidecarData>(raw, JsonOpts);
            }
            if (data?.Scenes != null &&
                (data.SchemaVersion == 0 || data.SchemaVersion == CurrentSchemaVersion) &&
                (string.IsNullOrWhiteSpace(data.ModelVersion) || string.Equals(data.ModelVersion, CurrentModelVersion, StringComparison.OrdinalIgnoreCase)))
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
            _logger?.LogDebug(ex, "Could not read existing sidecar buckets for {Path}", sidecarPath);
        }
        return buckets;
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

    private void EvictUnlocked(string key)
    {
        _memoryCache.TryRemove(key, out _);
        _dirtySidecars.Remove(key);
        if (_memoryCacheLruNodes.TryGetValue(key, out var node))
        {
            _memoryCacheLru.Remove(node);
            _memoryCacheLruNodes.Remove(key);
        }
    }

    private async Task<XRaySidecarData> LoadUnlockedAsync(string key, string itemName, string sidecarPath, string format, CancellationToken ct)
    {
        var cacheKey = MakeCacheKey(key, sidecarPath);
        if (_memoryCache.TryGetValue(cacheKey, out var cached))
        {
            TouchLruUnlocked(cacheKey);
            return cached.Data;
        }

        XRaySidecarData data;
        if (File.Exists(sidecarPath))
        {
            try
            {
                if (sidecarPath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    var serializer = new XmlSerializer(typeof(XRaySidecarData));
                    using var fs = File.OpenRead(sidecarPath);
                    using var xr = XmlReader.Create(fs, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                    data = (serializer.Deserialize(xr) as XRaySidecarData) ?? new XRaySidecarData();
                }
                else
                {
                    var raw = await File.ReadAllTextAsync(sidecarPath, ct);
                    data = JsonSerializer.Deserialize<XRaySidecarData>(raw, JsonOpts) ?? new XRaySidecarData();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Could not parse existing X-Ray sidecar {Path}; starting fresh.", sidecarPath);
                data = new XRaySidecarData();
            }
        }
        else
        {
            data = new XRaySidecarData();
        }

        data.Scenes ??= new();
        data.ItemId = key;
        data.ItemName = itemName;
        ApplyVersionMigration(data);

        var node = _memoryCacheLru.Last;
        while (_memoryCache.Count >= _maxMemoryCacheItems && node != null)
        {
            var prevNode = node.Previous;
            var lruKey = node.Value;
            if (string.Equals(lruKey, cacheKey, StringComparison.Ordinal))
            {
                node = prevNode;
                continue;
            }
            if (_memoryCache.TryGetValue(lruKey, out var candidate) && _dirtySidecars.Contains(lruKey))
            {
                try
                {
                    await WriteSidecarUnlockedAsync(candidate.SidecarPath, candidate.Data, CancellationToken.None);
                    _dirtySidecars.Remove(lruKey);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Failed to flush dirty evicted X-Ray sidecar for {Path}; keeping in cache", candidate.SidecarPath);
                    node = prevNode;
                    continue;
                }
            }
            _memoryCacheLru.Remove(node);
            _memoryCacheLruNodes.Remove(lruKey);
            _memoryCache.TryRemove(lruKey, out _);
            node = prevNode;
        }

        _memoryCache[cacheKey] = new CacheEntry
        {
            Data = data,
            SidecarPath = sidecarPath,
            ItemName = itemName,
            Format = format
        };
        TouchLruUnlocked(cacheKey);
        return data;
    }

    private static void ApplyVersionMigration(XRaySidecarData data)
    {
        if (data.SchemaVersion == 0 && string.IsNullOrWhiteSpace(data.ModelVersion))
        {
            data.SchemaVersion = CurrentSchemaVersion;
            data.ModelVersion = CurrentModelVersion;
        }
        else if (data.SchemaVersion != CurrentSchemaVersion ||
                 !string.Equals(data.ModelVersion, CurrentModelVersion, StringComparison.OrdinalIgnoreCase))
        {
            data.Scenes.RemoveAll(s => !s.MusicChecked && s.Music == null);
            foreach (var s in data.Scenes)
            {
                s.Actors.Clear();
                s.FaceChecked = false;
            }
            data.SchemaVersion = CurrentSchemaVersion;
            data.ModelVersion = CurrentModelVersion;
        }
    }

    private static async Task WriteSidecarUnlockedAsync(string sidecarPath, XRaySidecarData sidecar, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(sidecarPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmpPath = sidecarPath + ".tmp";
        try
        {
            if (sidecarPath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            {
                var serializer = new XmlSerializer(typeof(XRaySidecarData));
                await using (var fs = File.Create(tmpPath))
                {
                    serializer.Serialize(fs, sidecar);
                }
                File.Move(tmpPath, sidecarPath, true);
            }
            else
            {
                var raw = JsonSerializer.Serialize(sidecar, JsonOpts);
                await using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(raw);
                    await fs.WriteAsync(bytes, ct);
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tmpPath, sidecarPath, true);
            }
        }
        catch
        {
            try
            {
                if (File.Exists(tmpPath)) File.Delete(tmpPath);
            }
            catch { }
            throw;
        }
    }
}
