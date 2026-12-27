using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XRay.Services;

/// <summary>
/// Bounded portrait URL registry, disk cache, and SSRF-safe image downloader.
/// </summary>
public sealed class PortraitCache
{
    private const int MaxPortraitUrlEntries = 20_000;
    private const int MaxPortraitBytes = 5 * 1024 * 1024;
    private const int MaxRedirects = 3;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger? _logger;
    private readonly string? _portraitsDirOverride;
    private readonly ConcurrentDictionary<string, string> _portraitUrlMap = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _portraitInflight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _bgDownloadGate = new(4, 4);

    public PortraitCache(IHttpClientFactory httpClientFactory, ILogger? logger = null, string? portraitsDirOverride = null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _portraitsDirOverride = portraitsDirOverride;
    }

    public string GetPortraitsDirectory()
    {
        var baseDir = _portraitsDirOverride;
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            var dataDir = Plugin.Instance?.DataFolderPath;
            baseDir = string.IsNullOrWhiteSpace(dataDir)
                ? Path.Combine(Path.GetTempPath(), "jellyfin_xray_portraits")
                : Path.Combine(dataDir, "portraits");
        }
        Directory.CreateDirectory(baseDir);
        return baseDir;
    }

    public string GetSafePortraitPath(string id)
    {
        var safe = new string(id.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
        if (string.IsNullOrWhiteSpace(safe)) safe = "unknown";
        if (safe != id || safe.Length > 100)
        {
            var hashBytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id));
            var hex = Convert.ToHexString(hashBytes)[..10].ToLowerInvariant();
            var prefix = safe.Length > 80 ? safe[..80] : safe;
            safe = $"{prefix}_{hex}";
        }
        return Path.Combine(GetPortraitsDirectory(), safe + ".jpg");
    }

    public static string? SanitizeHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.AbsoluteUri
            : null;
    }

    public static bool IsBlockedIpAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.None) || ip.Equals(IPAddress.IPv6None))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 0) return true;                                  // 0.0.0.0/8
            if (b[0] == 10) return true;                                 // 10.0.0.0/8 (RFC1918)
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;   // 100.64.0.0/10 (CGNAT / Tailscale)
            if (b[0] == 127) return true;                                // 127.0.0.0/8 (loopback)
            if (b[0] == 169 && b[1] == 254) return true;                 // 169.254.0.0/16 (link-local)
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;    // 172.16.0.0/12 (RFC1918)
            if (b[0] == 192 && b[1] == 168) return true;                 // 192.168.0.0/16 (RFC1918)
            if (b[0] == 192 && b[1] == 0 && b[2] == 0) return true;      // 192.0.0.0/24 (IETF)
            if (b[0] == 192 && b[1] == 0 && b[2] == 2) return true;      // 192.0.2.0/24 (TEST-NET-1)
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return true;  // 198.18.0.0/15 (Benchmarking)
            if (b[0] == 198 && b[1] == 51 && b[2] == 100) return true;   // 198.51.100.0/24 (TEST-NET-2)
            if (b[0] == 203 && b[1] == 0 && b[2] == 113) return true;    // 203.0.113.0/24 (TEST-NET-3)
            if (b[0] >= 224) return true;                                // multicast / reserved
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6UniqueLocal)
            {
                return true;
            }
            var b = ip.GetAddressBytes();
            if ((b[0] & 0xe0) != 0x20) return true; // allow only global unicast 2000::/3
            if (b[0] == 0x20 && b[1] == 0x02) return true; // 2002::/16 6to4
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) return true; // 2001::/32 Teredo
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x02) return true; // 2001:2::/48 benchmarking
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && ((b[3] & 0xf0) == 0x10 || (b[3] & 0xf0) == 0x20)) return true; // ORCHID / ORCHIDv2
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return true; // 2001:db8::/32 docs
            if (b[0] == 0x3f && b[1] == 0xff && (b[2] & 0xf0) == 0x00) return true; // 3fff::/20 docs
            return false;
        }

        return true;
    }

    public static async Task<bool> IsSafePublicHttpUrlAsync(string? url, CancellationToken ct)
    {
        var sanitized = SanitizeHttpUrl(url);
        if (sanitized == null || !Uri.TryCreate(sanitized, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            return IPAddress.TryParse(uri.Host.Trim('[', ']'), out var literalIp) && !IsBlockedIpAddress(literalIp);
        }

        if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(uri.Host, ct);
            if (addresses.Length == 0) return false;
            return addresses.All(ip => !IsBlockedIpAddress(ip));
        }
        catch
        {
            return false;
        }
    }

    private static bool HasValidImageMagic(byte[] data, int length)
    {
        if (length < 12) return false;
        // JPEG: FF D8 FF
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return true;
        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) return true;
        // GIF: GIF8
        if (data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x38) return true;
        // WebP: RIFF....WEBP
        if (data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46 &&
            data[8] == 0x57 && data[9] == 0x45 && data[10] == 0x42 && data[11] == 0x50) return true;
        return false;
    }

    private static bool IsValidCachedFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= 100) return false;
            Span<byte> hdr = stackalloc byte[12];
            using var fs = File.OpenRead(path);
            var read = fs.Read(hdr);
            return read == 12 && HasValidImageMagic(hdr.ToArray(), read);
        }
        catch
        {
            return false;
        }
    }

    public void EnsureRegistered(string id, string? remoteUrl, bool queueDownload)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(remoteUrl)) return;
        if (remoteUrl.StartsWith("/", StringComparison.Ordinal)) return;
        var safeUrl = SanitizeHttpUrl(remoteUrl);
        if (safeUrl == null) return;

        if (_portraitUrlMap.Count > MaxPortraitUrlEntries)
        {
            var toRemove = _portraitUrlMap.Keys.Take(Math.Max(1, MaxPortraitUrlEntries / 4)).ToList();
            foreach (var k in toRemove)
            {
                _portraitUrlMap.TryRemove(k, out _);
            }
        }

        _portraitUrlMap[id] = safeUrl;
        if (!queueDownload) return;
        var path = GetSafePortraitPath(id);
        if (IsValidCachedFile(path)) return;

        _ = Task.Run(async () =>
        {
            var acquired = false;
            try
            {
                await _bgDownloadGate.WaitAsync().ConfigureAwait(false);
                acquired = true;
                await GetOrDownloadAsync(id, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Background portrait cache failed for {Id}", id);
            }
            finally
            {
                if (acquired) _bgDownloadGate.Release();
            }
        });
    }

    public async Task<string?> GetOrDownloadAsync(string id, CancellationToken ct)
    {
        var path = GetSafePortraitPath(id);
        if (IsValidCachedFile(path))
        {
            return path;
        }

        if (!_portraitUrlMap.TryGetValue(id, out var remoteUrl) || SanitizeHttpUrl(remoteUrl) == null)
        {
            return null;
        }

        var lazy = _portraitInflight.GetOrAdd(id, _ => new Lazy<Task<string?>>(() => DownloadCoreAsync(id, path, remoteUrl)));
        return await lazy.Value.WaitAsync(ct);
    }

    private async Task<string?> DownloadCoreAsync(string id, string path, string remoteUrl)
    {
        try
        {
            var currentUrl = remoteUrl;
            for (int hop = 0; hop <= MaxRedirects; hop++)
            {
                if (!Uri.TryCreate(currentUrl, UriKind.Absolute, out var checkUri) ||
                    (checkUri.Port != 80 && checkUri.Port != 443 && !checkUri.IsDefaultPort))
                {
                    _logger?.LogWarning("B-Ray blocked portrait URL with disallowed port for {Id}: {Url}", id, currentUrl);
                    return null;
                }
                using var checkCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                if (!await IsSafePublicHttpUrlAsync(currentUrl, checkCts.Token))
                {
                    _logger?.LogWarning("B-Ray blocked unsafe portrait URL for {Id}: {Url}", id, currentUrl);
                    return null;
                }

                var client = _httpClientFactory.CreateClient("xray-portrait");
                using var reqCts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                using var req = new HttpRequestMessage(HttpMethod.Get, currentUrl);
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);

                if (resp.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                    HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    var location = resp.Headers.Location;
                    if (location == null) return null;
                    var nextUrl = location.IsAbsoluteUri
                        ? location.AbsoluteUri
                        : new Uri(new Uri(currentUrl), location).AbsoluteUri;
                    if (Uri.TryCreate(nextUrl, UriKind.Absolute, out var nextUri) &&
                        string.Equals(checkUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(nextUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                    {
                        _logger?.LogWarning("B-Ray blocked HTTPS->HTTP portrait redirect downgrade for {Id}", id);
                        return null;
                    }
                    currentUrl = nextUrl;
                    continue;
                }

                if (!resp.IsSuccessStatusCode) return null;
                var mediaType = resp.Content.Headers.ContentType?.MediaType;
                if (!string.IsNullOrEmpty(mediaType) &&
                    (!mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(mediaType, "image/svg+xml", StringComparison.OrdinalIgnoreCase)))
                {
                    return null;
                }
                if (resp.Content.Headers.ContentLength is > MaxPortraitBytes)
                {
                    return null;
                }

                await using var stream = await resp.Content.ReadAsStreamAsync(reqCts.Token);
                using var ms = new MemoryStream();
                var buffer = new byte[16384];
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), reqCts.Token)) > 0)
                {
                    if (ms.Length + read > MaxPortraitBytes)
                    {
                        return null;
                    }
                    ms.Write(buffer, 0, read);
                }

                if (ms.Length > 100)
                {
                    var bytes = ms.ToArray();
                    if (!HasValidImageMagic(bytes, bytes.Length))
                    {
                        return null;
                    }
                    var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
                    try
                    {
                        await File.WriteAllBytesAsync(tmp, bytes);
                        File.Move(tmp, path, true);
                        return path;
                    }
                    catch
                    {
                        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                        throw;
                    }
                }
                return null;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not download portrait for {Id}", id);
        }
        finally
        {
            _portraitInflight.TryRemove(id, out _);
        }
        return null;
    }
}
