using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.XRay.Configuration;
using Jellyfin.Plugin.XRay.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XRay.Services;

/// <summary>
/// Manages local and remote AI worker nodes, dynamic concurrency slot queues,
/// circuit-breaker failover, health checks, and unencrypted HTTP warnings.
/// </summary>
public sealed class WorkerPool
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly XRayLogService? _logService;
    private readonly ILogger? _logger;
    private readonly ConcurrentDictionary<string, NodeRuntime> _nodeRuntimes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _warnedHttpNodes = new(StringComparer.Ordinal);

    public sealed class NodeRuntime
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
                // Prune already-canceled waiters to prevent unbounded queue growth under rapid seek churn
                if (Waiters.Count > Capacity * 4)
                {
                    var live = new Queue<TaskCompletionSource<bool>>(Waiters.Count);
                    while (Waiters.Count > 0)
                    {
                        var w = Waiters.Dequeue();
                        if (!w.Task.IsCompleted) live.Enqueue(w);
                    }
                    while (live.Count > 0) Waiters.Enqueue(live.Dequeue());
                }
                tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Waiters.Enqueue(tcs);
            }
            return WaitWithCancelAsync(tcs, ct);
        }

        private static async Task WaitWithCancelAsync(TaskCompletionSource<bool> tcs, CancellationToken ct)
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

    public sealed class NodeHealthResult
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("url")]
        public string Url { get; set; } = string.Empty;

        [JsonPropertyName("role")]
        public string Role { get; set; } = "all";

        [JsonPropertyName("workers")]
        public int Workers { get; set; }

        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("latency_ms")]
        public int LatencyMs { get; set; }

        [JsonPropertyName("active_jobs")]
        public int ActiveJobs { get; set; }

        [JsonPropertyName("detail")]
        public string Detail { get; set; } = string.Empty;
    }

    public WorkerPool(IHttpClientFactory httpClientFactory, XRayLogService? logService = null, ILogger? logger = null)
    {
        _httpClientFactory = httpClientFactory;
        _logService = logService;
        _logger = logger;
    }

    public static List<WorkerNodeConfig> GetEffectiveNodes(PluginConfiguration? cfg)
    {
        var list = new List<WorkerNodeConfig>();
        if (cfg == null) return list;

        if (cfg.EnableLocalNode && !string.IsNullOrWhiteSpace(cfg.LocalNodeUrl))
        {
            list.Add(new WorkerNodeConfig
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
                list.Add(new WorkerNodeConfig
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

        if (list.Count == 0 && !cfg.EnableLocalNode && (cfg.RemoteNodes == null || cfg.RemoteNodes.Count == 0)
            && !string.IsNullOrWhiteSpace(cfg.WorkerUrl))
        {
            list.Add(new WorkerNodeConfig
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

    public static string NormalizeRole(string? role) =>
        role?.Trim().ToLowerInvariant() switch
        {
            "live" => "live",
            "prescan" => "prescan",
            _ => "all"
        };

    public static bool IsUnencryptedRemoteUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var host = uri.Host.Trim('[', ']');
        return !uri.IsLoopback &&
               !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase);
    }

    public static int GetPreScanConcurrency(PluginConfiguration? cfg)
    {
        var nodes = GetEffectiveNodes(cfg);
        var prescanPool = nodes.Where(n => n.Role is "all" or "prescan").Sum(n => Math.Clamp(n.Workers, 1, 32));
        if (prescanPool <= 0) return 0;
        var hasDedicatedLive = nodes.Any(n => n.Role == "live");
        var hasSharedAll = nodes.Any(n => n.Role == "all");
        var reserved = (!hasDedicatedLive && hasSharedAll && prescanPool >= 2) ? prescanPool - 1 : prescanPool;
        return Math.Clamp(reserved, 1, 32);
    }

    public NodeRuntime GetOrUpdateRuntime(WorkerNodeConfig node)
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
        WarnIfUnencryptedRemote(key, node);
        return rt;
    }

    public bool IsCircuitOpen(NodeRuntime rt, long nowTicks) =>
        Interlocked.Read(ref rt.CircuitOpenUntilTicks) > nowTicks;

    public void RecordFailure(NodeRuntime rt, Exception ex, int cooldownSeconds = 30)
    {
        var openUntil = Interlocked.Read(ref rt.CircuitOpenUntilTicks);
        var nowTicks = DateTime.UtcNow.Ticks;
        if (openUntil > 0 && nowTicks >= openUntil)
        {
            Interlocked.Exchange(ref rt.CircuitOpenUntilTicks, 0);
            Interlocked.Exchange(ref rt.ConsecutiveFailures, 0);
        }
        var fails = Interlocked.Increment(ref rt.ConsecutiveFailures);
        if (fails >= 2)
        {
            Interlocked.Exchange(ref rt.CircuitOpenUntilTicks, DateTime.UtcNow.AddSeconds(cooldownSeconds).Ticks);
        }
    }

    public void RecordSuccess(NodeRuntime rt)
    {
        Interlocked.Exchange(ref rt.ConsecutiveFailures, 0);
        Interlocked.Exchange(ref rt.CircuitOpenUntilTicks, 0);
    }

    private void WarnIfUnencryptedRemote(string key, WorkerNodeConfig node)
    {
        if (!IsUnencryptedRemoteUrl(node.Url)) return;
        if (!_warnedHttpNodes.TryAdd(key, 0)) return;
        var msg = $"Remote worker node '{node.Name}' ({node.Url}) uses unencrypted HTTP. Bearer token and TMDB API key may be exposed in transit unless protected by a VPN/tunnel (e.g. Tailscale/WireGuard) or HTTPS.";
        _logger?.LogWarning("B-Ray Security Warning: {Message}", msg);
        _logService?.Log("WARN", "Security", msg);
    }

    public async Task<(bool Ok, string Detail)> TestWorkerAsync(PluginConfiguration? cfg, CancellationToken ct)
    {
        var results = await TestAllNodesAsync(cfg, ct);
        if (results.Count == 0)
        {
            return (false, "No worker nodes enabled.");
        }
        var okCount = results.Count(r => r.Ok);
        var summary = string.Join(" | ", results.Select(r => $"{r.Name}: {(r.Ok ? "OK" : r.Detail)}"));
        return (okCount > 0, summary);
    }

    private static async Task<string> ReadStringBoundedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > 0 && content.Headers.ContentLength.Value > maxBytes)
        {
            throw new InvalidOperationException($"HTTP response exceeds maximum allowed size ({maxBytes} bytes).");
        }
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            if (ms.Length + read > maxBytes)
            {
                throw new InvalidOperationException($"HTTP response exceeds maximum allowed size ({maxBytes} bytes).");
            }
            ms.Write(buffer, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    public async Task<List<NodeHealthResult>> TestAllNodesAsync(PluginConfiguration? cfg, CancellationToken ct)
    {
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
                using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                var body = await ReadStringBoundedAsync(resp.Content, 64 * 1024, ct);
                sw.Stop();
                var isReady = resp.IsSuccessStatusCode;
                if (isReady && !string.IsNullOrWhiteSpace(body))
                {
                    try
                    {
                        using var hDoc = JsonDocument.Parse(body);
                        if (hDoc.RootElement.ValueKind == JsonValueKind.Object &&
                            hDoc.RootElement.TryGetProperty("ready", out var readyEl) &&
                            readyEl.ValueKind == JsonValueKind.False)
                        {
                            isReady = false;
                        }
                    }
                    catch
                    {
                        // Non-JSON health body: fall back to HTTP status code
                    }
                }
                if (isReady)
                {
                    RecordSuccess(rt);
                }
                return new NodeHealthResult
                {
                    Id = node.Id,
                    Name = node.Name,
                    Url = node.Url,
                    Role = node.Role,
                    Workers = node.Workers,
                    Ok = isReady,
                    LatencyMs = (int)sw.ElapsedMilliseconds,
                    ActiveJobs = Volatile.Read(ref rt.ActiveJobs),
                    Detail = isReady ? $"HTTP {(int)resp.StatusCode}: {body}" : $"Not ready (HTTP {(int)resp.StatusCode}): {body}"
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

    public async Task<(List<XRayActor> Actors, XRayMusic? Music, bool MusicOk)> CallWorkerAsync(
        PluginConfiguration cfg,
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
        int? timestampSec = null)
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
            .OrderBy(x => IsCircuitOpen(x.Runtime, nowTicks) ? 1 : 0)
            .ThenBy(x => (double)Volatile.Read(ref x.Runtime.ActiveJobs) / Math.Max(1, x.Node.Workers))
            .ThenBy(x => x.Node.Id == "local" ? 0 : 1)
            .ToList();

        Exception? lastEx = null;
        foreach (var (node, rt) in ordered)
        {
            var checkTicks = DateTime.UtcNow.Ticks;
            if (IsCircuitOpen(rt, checkTicks) && ordered.Any(o => !IsCircuitOpen(o.Runtime, checkTicks)))
            {
                continue;
            }

            await rt.AcquireSlotAsync(ct);
            try
            {
                var postAcquireTicks = DateTime.UtcNow.Ticks;
                if (IsCircuitOpen(rt, postAcquireTicks) && ordered.Any(o => !IsCircuitOpen(o.Runtime, postAcquireTicks)))
                {
                    continue;
                }
                var res = await SendToNodeAsync(node, cfg.TmdbApiKey, framePath, audioPath, cast, ct, mode, speakerHints, mediaKey, itemId, mediaTitle, timestampSec);
                RecordSuccess(rt);
                return res;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
            {
                lastEx = ex;
                _logger?.LogWarning(ex, "B-Ray worker node '{Name}' ({Url}) is temporarily unavailable (503); failing over without tripping circuit breaker.", node.Name, node.Url);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.RequestEntityTooLarge or System.Net.HttpStatusCode.UnprocessableEntity)
            {
                lastEx = ex;
                _logger?.LogWarning(ex, "B-Ray worker node '{Name}' ({Url}) rejected request with client error {Status}; not tripping circuit breaker.", node.Name, node.Url, ex.StatusCode);
                throw;
            }
            catch (Exception ex)
            {
                lastEx = ex;
                RecordFailure(rt, ex);
                _logger?.LogWarning(ex, "B-Ray worker node '{Name}' ({Url}) failed; failing over if another node is available.", node.Name, node.Url);
                _logService?.Log("WARN", "Worker", $"Node '{node.Name}' ({node.Url}) failed ({ex.GetType().Name}: {ex.Message}).");
            }
            finally
            {
                rt.ReleaseSlot();
            }
        }

        throw lastEx ?? new InvalidOperationException("All B-Ray worker nodes failed.");
    }

    private async Task<(List<XRayActor> Actors, XRayMusic? Music, bool MusicOk)> SendToNodeAsync(
        WorkerNodeConfig node,
        string? tmdbApiKey,
        string? framePath,
        string? audioPath,
        List<object> cast,
        CancellationToken ct,
        string mode = "live",
        List<string>? speakerHints = null,
        string? mediaKey = null,
        string? itemId = null,
        string? mediaTitle = null,
        int? timestampSec = null)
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
        if (!string.IsNullOrWhiteSpace(mediaKey))
        {
            form.Add(new StringContent(mediaKey), "media_key");
        }
        if (!string.IsNullOrWhiteSpace(itemId))
        {
            form.Add(new StringContent(itemId), "item_id");
        }
        if (!string.IsNullOrWhiteSpace(mediaTitle))
        {
            form.Add(new StringContent(mediaTitle), "title");
        }
        if (timestampSec.HasValue && timestampSec.Value >= 0)
        {
            form.Add(new StringContent(timestampSec.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)), "timestamp_sec");
        }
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
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", node.Token.Trim());
        }

        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var json = await ReadStringBoundedAsync(resp.Content, 4 * 1024 * 1024, ct);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var actors = root.TryGetProperty("actors", out var actorsEl) && actorsEl.ValueKind == JsonValueKind.Array
            ? (JsonSerializer.Deserialize<List<XRayActor>>(actorsEl.GetRawText(), JsonOpts) ?? new()).Where(x => x != null).ToList()
            : new();
        foreach (var a in actors)
        {
            if (a == null) continue;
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
                    a.ImageUrl = PortraitCache.SanitizeHttpUrl(a.ImageUrl);
                }
            }
        }

        XRayMusic? music = null;
        if (root.TryGetProperty("music", out var musicEl) && musicEl.ValueKind == JsonValueKind.Object)
        {
            music = JsonSerializer.Deserialize<XRayMusic>(musicEl.GetRawText(), JsonOpts);
            if (music != null)
            {
                music.CoverUrl = PortraitCache.SanitizeHttpUrl(music.CoverUrl);
                music.ShazamUrl = PortraitCache.SanitizeHttpUrl(music.ShazamUrl);
            }
        }

        var hasMusicErr = root.TryGetProperty("music_error", out var musicErrEl)
            && musicErrEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(musicErrEl.GetString());

        return (actors, music, !hasMusicErr);
    }
}
