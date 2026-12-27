using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.XRay.Models;
using Jellyfin.Plugin.XRay.Services;
using MediaBrowser.Controller.Library;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Renci.SshNet;

namespace Jellyfin.Plugin.XRay.Controllers;

[ApiController]
[Route("XRay")]
public class XRayController : ControllerBase
{
    private const int NonAdminRefreshCooldownSeconds = 60;
    private const int NonAdminAnalyzeWindowSeconds = 10;
    private const int NonAdminAnalyzeMaxPerWindow = 6;
    private static readonly ConcurrentDictionary<string, DateTime> LastForceRefreshByUser = new();
    private static readonly ConcurrentDictionary<string, Queue<DateTime>> AnalyzeWindowByUser = new();
    private static readonly ConcurrentDictionary<string, byte> ActiveAnalyzeByUser = new();

    private static readonly object ReflectionInitLock = new();
    private static bool _reflectionInitialized;
    private static MethodInfo? _getUserByIdMethod;
    private static MethodInfo? _usersPropertyGetter;

    private readonly XRayService _xrayService;
    private readonly XRayLogService _logService;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly ILogger<XRayController>? _logger;

    public XRayController(
        XRayService xrayService,
        XRayLogService logService,
        ILibraryManager libraryManager,
        IUserManager userManager,
        ILogger<XRayController>? logger = null)
    {
        _xrayService = xrayService;
        _logService = logService;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _logger = logger;
        EnsureReflectionInitialized();
    }

    private static MethodInfo? ResolveUsersGetter(IUserManager userManager)
    {
        return typeof(IUserManager).GetProperty("Users", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod()
            ?? userManager.GetType().GetProperty("Users", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetGetMethod()
            ?? userManager.GetType().GetInterfaces()
                .Select(i => i.GetProperty("Users")?.GetGetMethod())
                .FirstOrDefault(m => m != null)
            ?? userManager.GetType().GetMethod("GetUsers", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null)
            ?? typeof(IUserManager).GetMethod("GetUsers", Type.EmptyTypes)
            ?? userManager.GetType().GetMethod("GetAllUsers", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null)
            ?? typeof(IUserManager).GetMethod("GetAllUsers", Type.EmptyTypes);
    }

    private void EnsureReflectionInitialized()
    {
        if (_reflectionInitialized) return;
        lock (ReflectionInitLock)
        {
            if (_reflectionInitialized) return;
            _getUserByIdMethod = _userManager.GetType().GetMethod("GetUserById", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Guid) }, null)
                ?? typeof(IUserManager).GetMethod("GetUserById", new[] { typeof(Guid) });
            _usersPropertyGetter = ResolveUsersGetter(_userManager);
            if (_getUserByIdMethod == null)
            {
                _logger?.LogWarning("B-Ray startup self-check: IUserManager.GetUserById(Guid) was not found; non-admin item access checks will fail closed.");
            }
            if (_usersPropertyGetter == null)
            {
                _logger?.LogWarning("B-Ray startup self-check: IUserManager.Users / GetUsers() was not found on {Type}.", _userManager.GetType().FullName);
            }
            _reflectionInitialized = true;
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, MethodInfo?> IsVisibleStandaloneByType = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, MethodInfo?> IsVisibleFallbackByType = new();

    private bool CanAccessItem(Guid itemId)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item == null) return false;
        if (User?.IsInRole("Administrator") == true) return true;

        var userIdStr = User?.FindFirst("Jellyfin-UserId")?.Value
            ?? User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(userIdStr, out var callerGuid) || callerGuid == Guid.Empty) return false;

        var user = _getUserByIdMethod?.Invoke(_userManager, new object[] { callerGuid });
        if (user == null) return false;

        var itemType = item.GetType();
        var userType = user.GetType();
        var standalone = IsVisibleStandaloneByType.GetOrAdd(itemType, t => t.GetMethod("IsVisibleStandalone", new[] { userType }));
        if (standalone != null)
        {
            return standalone.Invoke(item, new[] { user }) is true;
        }
        var fallback = IsVisibleFallbackByType.GetOrAdd(itemType, t => t.GetMethod("IsVisible", new[] { userType, typeof(bool) }));
        if (fallback != null)
        {
            return fallback.Invoke(item, new[] { user, false }) is true;
        }

        _logger?.LogWarning("B-Ray item visibility check methods were not found on {ItemType}; denying access.", itemType.FullName);
        return false;
    }

    private bool TryAcquireUserAnalyzeQuota(string userKey, out string? errorMessage)
    {
        errorMessage = null;
        if (!ActiveAnalyzeByUser.TryAdd(userKey, 0))
        {
            errorMessage = "Another analysis request is already running for your account.";
            return false;
        }

        var now = DateTime.UtcNow;
        if (AnalyzeWindowByUser.Count > 512)
        {
            foreach (var kv in AnalyzeWindowByUser)
            {
                lock (kv.Value)
                {
                    while (kv.Value.Count > 0 && (now - kv.Value.Peek()).TotalSeconds >= NonAdminAnalyzeWindowSeconds)
                    {
                        kv.Value.Dequeue();
                    }
                    if (kv.Value.Count == 0)
                    {
                        AnalyzeWindowByUser.TryRemove(kv.Key, out _);
                    }
                }
            }
        }

        var queue = AnalyzeWindowByUser.GetOrAdd(userKey, _ => new Queue<DateTime>());
        lock (queue)
        {
            while (queue.Count > 0 && (now - queue.Peek()).TotalSeconds >= NonAdminAnalyzeWindowSeconds)
            {
                queue.Dequeue();
            }
            if (queue.Count >= NonAdminAnalyzeMaxPerWindow)
            {
                ActiveAnalyzeByUser.TryRemove(userKey, out _);
                errorMessage = $"Too many analyze requests. Please wait a few seconds (limit: {NonAdminAnalyzeMaxPerWindow}/{NonAdminAnalyzeWindowSeconds}s).";
                return false;
            }
            queue.Enqueue(now);
        }
        return true;
    }

    [HttpGet("client.js")]
    [AllowAnonymous]
    public ActionResult GetClientScript()
    {
        var asm = Assembly.GetExecutingAssembly();
        const string resourceName = "Jellyfin.Plugin.XRay.Web.xray-overlay.js";
        using var stream = asm.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            return NotFound();
        }

        using var reader = new StreamReader(stream);
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        return Content(reader.ReadToEnd(), "application/javascript");
    }

    [HttpGet("Portrait/{id}")]
    [AllowAnonymous]
    public async Task<ActionResult> GetPortrait(string id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128) return BadRequest();
        var path = await _xrayService.GetOrDownloadPortraitAsync(id, ct);
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
        {
            return NotFound();
        }
        Response.Headers["Cache-Control"] = "public, max-age=604800";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return PhysicalFile(path, "image/jpeg");
    }

    [HttpGet("TestWorker")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> TestWorker(CancellationToken ct)
    {
        var (ok, detail) = await _xrayService.TestWorkerAsync(ct);
        return Ok(new { ok, detail });
    }

    [HttpGet("TestNodes")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult> TestNodes(CancellationToken ct)
    {
        var nodes = await _xrayService.TestAllNodesAsync(ct);
        return Ok(new { nodes });
    }

    [HttpGet("Users")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult GetUsers()
    {
        var list = new List<object>();
        try
        {
            var usersObj = _usersPropertyGetter?.Invoke(_userManager, null) as System.Collections.IEnumerable;
            if (usersObj == null)
            {
                _logger?.LogWarning("B-Ray /XRay/Users: user enumeration returned null (getter={Getter}). Methods={Methods}",
                    _usersPropertyGetter?.Name ?? "null",
                    string.Join(",", _userManager.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance).Select(m => m.Name).Distinct()));
            }
            if (usersObj != null)
            {
                foreach (var u in usersObj)
                {
                    if (u == null) continue;
                    var t = u.GetType();
                    var idVal = t.GetProperty("Id")?.GetValue(u);
                    var nameVal = t.GetProperty("Username")?.GetValue(u)?.ToString()
                        ?? t.GetProperty("Name")?.GetValue(u)?.ToString();
                    if (idVal is Guid g && !string.IsNullOrWhiteSpace(nameVal))
                    {
                        list.Add(new { id = g.ToString("N"), name = nameVal });
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not enumerate Jellyfin users for B-Ray priority config.");
        }
        return Ok(new { users = list });
    }

    [HttpGet("Libraries")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult GetLibraries()
    {
        var list = new List<object>();
        try
        {
            var getVirtualFolders = _libraryManager.GetType().GetMethod("GetVirtualFolders", Type.EmptyTypes);
            if (getVirtualFolders?.Invoke(_libraryManager, null) is System.Collections.IEnumerable folders)
            {
                foreach (var f in folders)
                {
                    if (f == null) continue;
                    var t = f.GetType();
                    var idRaw = t.GetProperty("ItemId")?.GetValue(f)?.ToString()
                        ?? t.GetProperty("Id")?.GetValue(f)?.ToString();
                    var name = t.GetProperty("Name")?.GetValue(f)?.ToString();
                    var ctype = t.GetProperty("CollectionType")?.GetValue(f)?.ToString() ?? string.Empty;
                    if (ctype.Equals("books", StringComparison.OrdinalIgnoreCase) ||
                        ctype.Equals("music", StringComparison.OrdinalIgnoreCase) ||
                        ctype.Equals("audiobooks", StringComparison.OrdinalIgnoreCase) ||
                        ctype.Equals("boxsets", StringComparison.OrdinalIgnoreCase) ||
                        ctype.Equals("playlists", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (!string.IsNullOrWhiteSpace(idRaw) && !string.IsNullOrWhiteSpace(name))
                    {
                        var normId = Guid.TryParse(idRaw, out var g) ? g.ToString("N") : idRaw.Replace("-", "").ToLowerInvariant();
                        list.Add(new { id = normId, name, collectionType = ctype });
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not enumerate Jellyfin libraries for B-Ray pre-scan filter.");
        }
        return Ok(new { libraries = list });
    }

    [HttpGet("Status")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult GetStatus()
    {
        return Ok(_logService.GetStatusSnapshot());
    }

    [HttpGet("Logs")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult GetLogs([FromQuery] int limit = 100)
    {
        var retentionHours = Plugin.Instance?.Configuration?.LogRetentionHours ?? 24;
        var entries = _logService.GetLogs(limit);
        return Ok(new XRayLogsResponse
        {
            RetentionHours = retentionHours,
            Entries = entries
        });
    }

    [HttpPost("Logs/Clear")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult ClearLogs()
    {
        _logService.ClearLogs();
        return Ok(new { cleared = true });
    }

    [HttpGet("Cached")]
    [Authorize]
    public async Task<ActionResult> Cached([FromQuery] Guid itemId, [FromQuery] long positionTicks, CancellationToken ct)
    {
        if (!CanAccessItem(itemId)) return NotFound();
        var result = await _xrayService.GetCachedAsync(itemId, positionTicks, ct);
        return Ok(result);
    }

    [HttpGet("Analyze")]
    [Authorize]
    public async Task<ActionResult> Analyze([FromQuery] Guid itemId, [FromQuery] long positionTicks, [FromQuery] bool force = false, CancellationToken ct = default)
    {
        if (!CanAccessItem(itemId)) return NotFound();

        var isAdmin = User?.IsInRole("Administrator") == true;
        string? rateLimitKey = null;
        if (!isAdmin)
        {
            rateLimitKey = User?.FindFirst("Jellyfin-UserId")?.Value
                ?? User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                ?? User?.Identity?.Name;
            if (string.IsNullOrWhiteSpace(rateLimitKey))
            {
                return Forbid();
            }

            if (force && LastForceRefreshByUser.TryGetValue(rateLimitKey, out var prevForce))
            {
                var elapsedPre = (DateTime.UtcNow - prevForce).TotalSeconds;
                if (elapsedPre < NonAdminRefreshCooldownSeconds)
                {
                    var remainPre = (int)Math.Ceiling(NonAdminRefreshCooldownSeconds - elapsedPre);
                    return Ok(new XRayAnalyzeResponse
                    {
                        Enabled = true,
                        CooldownSeconds = Math.Max(1, remainPre),
                        Error = $"Cooldown active ({remainPre}s)"
                    });
                }
            }

            if (!TryAcquireUserAnalyzeQuota(rateLimitKey, out var rateErr))
            {
                return StatusCode(429, new XRayAnalyzeResponse
                {
                    Enabled = true,
                    Error = rateErr
                });
            }

            if (force)
            {
                var now = DateTime.UtcNow;
                if (LastForceRefreshByUser.Count > 512)
                {
                    foreach (var kv in LastForceRefreshByUser)
                    {
                        if ((now - kv.Value).TotalSeconds >= NonAdminRefreshCooldownSeconds)
                        {
                            LastForceRefreshByUser.TryRemove(kv.Key, out _);
                        }
                    }
                }

                var allowed = false;
                var remain = 0;
                LastForceRefreshByUser.AddOrUpdate(
                    rateLimitKey,
                    _ => { allowed = true; return now; },
                    (_, last) =>
                    {
                        var elapsed = (now - last).TotalSeconds;
                        if (elapsed < NonAdminRefreshCooldownSeconds)
                        {
                            allowed = false;
                            remain = (int)Math.Ceiling(NonAdminRefreshCooldownSeconds - elapsed);
                            return last;
                        }
                        allowed = true;
                        return now;
                    });

                if (!allowed)
                {
                    ActiveAnalyzeByUser.TryRemove(rateLimitKey, out _);
                    return Ok(new XRayAnalyzeResponse
                    {
                        Enabled = true,
                        CooldownSeconds = Math.Max(1, remain),
                        Error = $"Cooldown active ({remain}s)"
                    });
                }
            }
        }

        try
        {
            var result = await _xrayService.AnalyzeAsync(itemId, positionTicks, ct, skipMusic: false, isBackground: false, flushToDisk: true, force: force);
            return Ok(result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return StatusCode(499);
        }
        finally
        {
            if (rateLimitKey != null)
            {
                ActiveAnalyzeByUser.TryRemove(rateLimitKey, out _);
            }
        }
    }

    public sealed class WorkerDeployRequest
    {
        public string? Host { get; set; }
        public int SshPort { get; set; } = 22;
        public string? Username { get; set; }
        public string? AuthMode { get; set; } = "password";
        public string? Password { get; set; }
        public string? PrivateKey { get; set; }
        public string? Passphrase { get; set; }
        public int WorkerPort { get; set; } = 8790;
        public string? Compute { get; set; } = "cpu";
        public string? Target { get; set; } = "remote";
        public string? DataDir { get; set; } = "./b-ray-worker-data";
        public string? WorkerToken { get; set; }
        public string? AllowedJellyfinHost { get; set; }
        public bool SelfLearnEnabled { get; set; } = true;
    }

    private static readonly Regex SafeHostRegex = new(@"^[A-Za-z0-9][A-Za-z0-9.\-:]*\z", RegexOptions.Compiled);

    private static bool IsValidHost(string host) =>
        !string.IsNullOrWhiteSpace(host) &&
        (SafeHostRegex.IsMatch(host) || System.Net.IPAddress.TryParse(host.Trim('[', ']'), out _));
    private static readonly Regex SafeUserRegex = new(@"^[A-Za-z0-9._\-]{1,64}\z", RegexOptions.Compiled);
    private static readonly Regex SafePathRegex = new(@"^[A-Za-z0-9./][A-Za-z0-9._\-/]{0,179}\z", RegexOptions.Compiled);
    private static readonly Regex SafeTokenRegex = new(@"^[A-Za-z0-9._\-]{16,128}\z", RegexOptions.Compiled);

    private static string RedactSecret(string? input, params string[] secrets)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input ?? string.Empty;
        }
        var res = input;
        foreach (var secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret))
            {
                res = res.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
            }
        }
        return res;
    }

    private static string BuildDeployComposeYaml(
        string image,
        string bind,
        string token,
        string allowedHost,
        string dataDir,
        bool selfLearn,
        bool cuda)
    {
        var sb = new StringBuilder();
        sb.AppendLine("services:");
        sb.AppendLine("  b-ray-worker:");
        sb.AppendLine($"    image: {image}");
        sb.AppendLine("    container_name: b-ray-worker");
        sb.AppendLine("    restart: unless-stopped");
        sb.AppendLine("    ports:");
        sb.AppendLine($"      - \"{bind}\"");
        sb.AppendLine("    environment:");
        sb.AppendLine($"      - XRAY_WORKER_TOKEN={token}");
        sb.AppendLine("      - FACE_MODEL=buffalo_l");
        sb.AppendLine($"      - SELF_LEARN_ENABLED={(selfLearn ? "true" : "false")}");
        sb.AppendLine($"      - ALLOWED_INTERNAL_IMAGE_HOSTS={allowedHost}");
        sb.AppendLine("      - MUSIC_PROVIDER=shazamio");
        sb.AppendLine("    volumes:");
        sb.AppendLine("      - ./cache:/app/cache");
        sb.AppendLine("      - ./insightface:/app/.insightface");
        sb.AppendLine("    healthcheck:");
        sb.AppendLine("      test: [\"CMD\", \"python3\", \"-c\", \"import urllib.request; urllib.request.urlopen('http://127.0.0.1:8765/health')\"]");
        sb.AppendLine("      interval: 30s");
        sb.AppendLine("      timeout: 5s");
        sb.AppendLine("      retries: 3");
        if (cuda)
        {
            sb.AppendLine("    deploy:");
            sb.AppendLine("      resources:");
            sb.AppendLine("        reservations:");
            sb.AppendLine("          devices:");
            sb.AppendLine("            - driver: nvidia");
            sb.AppendLine("              count: all");
            sb.AppendLine("              capabilities: [gpu]");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Deploys b-ray-worker to a local or remote Linux host over SSH.
    /// Credentials (password / private key / passphrase) are held strictly in RAM
    /// for the duration of this single HTTP request and are NEVER written to disk or logs.
    /// </summary>
    [HttpPost("DeployWorker")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> DeployWorker([FromBody] WorkerDeployRequest req, CancellationToken ct)
    {
        if (req == null)
        {
            return BadRequest(new { ok = false, error = "Invalid request body." });
        }

        var host = (req.Host ?? string.Empty).Trim();
        var user = (req.Username ?? string.Empty).Trim();
        var authMode = (req.AuthMode ?? "password").Trim().ToLowerInvariant();
        var compute = (req.Compute ?? "cpu").Trim().ToLowerInvariant();
        var target = (req.Target ?? "remote").Trim().ToLowerInvariant();
        var dataDir = (req.DataDir ?? "./b-ray-worker-data").Trim().TrimEnd('/', '\\');
        if (string.IsNullOrEmpty(dataDir)) dataDir = "./b-ray-worker-data";
        var token = (req.WorkerToken ?? string.Empty).Trim();
        var allowedHost = (req.AllowedJellyfinHost ?? "10.0.3.3").Trim();

        if (!IsValidHost(host))
            return BadRequest(new { ok = false, error = "Invalid SSH host." });
        if (req.SshPort < 1 || req.SshPort > 65535)
            return BadRequest(new { ok = false, error = "SSH port must be between 1 and 65535." });
        if (!SafeUserRegex.IsMatch(user))
            return BadRequest(new { ok = false, error = "Invalid SSH username." });
        if (req.WorkerPort < 1024 || req.WorkerPort > 65535)
            return BadRequest(new { ok = false, error = "Worker port must be between 1024 and 65535." });
        if (!SafePathRegex.IsMatch(dataDir) || dataDir.Contains(".."))
            return BadRequest(new { ok = false, error = "Invalid data directory path (no spaces or '..')." });
        if (!SafeTokenRegex.IsMatch(token))
            return BadRequest(new { ok = false, error = "Worker token must be 16-128 chars (A-Z, a-z, 0-9, ._ -)." });
        if (!IsValidHost(allowedHost))
            return BadRequest(new { ok = false, error = "Invalid allowed Jellyfin host." });
        if (target != "local" && target != "remote")
            return BadRequest(new { ok = false, error = "target must be 'local' or 'remote'." });
        if (compute != "cpu" && compute != "cuda")
            return BadRequest(new { ok = false, error = "compute must be 'cpu' or 'cuda'." });
        if (authMode != "password" && authMode != "key")
            return BadRequest(new { ok = false, error = "authMode must be 'password' or 'key'." });
        if (authMode == "password" && (string.IsNullOrEmpty(req.Password) || req.Password.Length > 1024))
            return BadRequest(new { ok = false, error = "SSH password is required (max 1024 chars)." });
        if (authMode == "key" && (string.IsNullOrWhiteSpace(req.PrivateKey) || req.PrivateKey.Length > 32768))
            return BadRequest(new { ok = false, error = "SSH private key is required (max 32 KB)." });
        if (req.Passphrase != null && req.Passphrase.Length > 1024)
            return BadRequest(new { ok = false, error = "SSH key passphrase is too long (max 1024 chars)." });

        var isCuda = compute == "cuda";
        var image = isCuda ? "ghcr.io/uwedwa/b-ray-worker:cuda" : "ghcr.io/uwedwa/b-ray-worker:latest";
        var bind = target == "local" ? $"127.0.0.1:{req.WorkerPort}:8765" : $"{req.WorkerPort}:8765";
        var composeYaml = BuildDeployComposeYaml(image, bind, token, allowedHost, dataDir, req.SelfLearnEnabled, isCuda);
        var composeB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(composeYaml));

        // Capture credentials locally, then clear the request DTO references right away.
        var pwd = req.Password;
        var keyText = req.PrivateKey;
        var passphrase = req.Passphrase;
        req.Password = null;
        req.PrivateKey = null;
        req.Passphrase = null;

        byte[]? keyBytes = null;
        MemoryStream? keyStream = null;
        PrivateKeyFile? keyFile = null;
        var steps = new List<string>();

        try
        {
            return await Task.Run<IActionResult>(() =>
            {
                ct.ThrowIfCancellationRequested();
                AuthenticationMethod authMethod;
                if (authMode == "key")
                {
                    keyBytes = Encoding.UTF8.GetBytes(keyText!);
                    keyStream = new MemoryStream(keyBytes, writable: false);
                    keyFile = string.IsNullOrEmpty(passphrase)
                        ? new PrivateKeyFile(keyStream)
                        : new PrivateKeyFile(keyStream, passphrase);
                    authMethod = new PrivateKeyAuthenticationMethod(user, keyFile);
                }
                else
                {
                    authMethod = new PasswordAuthenticationMethod(user, pwd!);
                }

                var connInfo = new ConnectionInfo(host, req.SshPort, user, authMethod)
                {
                    Timeout = TimeSpan.FromSeconds(15)
                };

                using var ssh = new SshClient(connInfo);
                using var ctReg = ct.Register(() =>
                {
                    try { if (ssh.IsConnected) ssh.Disconnect(); } catch { }
                });
                ssh.Connect();
                steps.Add($"Connected to {host}:{req.SshPort} as {user} (credentials in RAM only).");

                string RunCmd(string cmdText, int timeoutSec = 180)
                {
                    ct.ThrowIfCancellationRequested();
                    using var c = ssh.CreateCommand(cmdText);
                    c.CommandTimeout = TimeSpan.FromSeconds(timeoutSec);
                    var output = c.Execute();
                    if (c.ExitStatus != 0)
                    {
                        var err = string.IsNullOrWhiteSpace(c.Error) ? output : c.Error;
                        throw new InvalidOperationException(
                            $"Command failed (exit {c.ExitStatus}): {RedactSecret(err.Trim(), token, composeB64, pwd ?? string.Empty, passphrase ?? string.Empty, keyText ?? string.Empty)}");
                    }
                    return RedactSecret(output.Trim(), token, composeB64, pwd ?? string.Empty, passphrase ?? string.Empty, keyText ?? string.Empty);
                }

                // 1. Check docker & compose availability
                var dockerVer = RunCmd("docker --version", 15);
                steps.Add($"Docker detected: {dockerVer}");

                using var composeCheck = ssh.CreateCommand("docker compose version");
                composeCheck.CommandTimeout = TimeSpan.FromSeconds(15);
                composeCheck.Execute();
                var composeCmd = composeCheck.ExitStatus == 0 ? "docker compose" : "docker-compose";
                steps.Add($"Using compose CLI: {composeCmd}");

                // 2. Create persistent data dirs & upload docker-compose.b-ray.yml via base64
                RunCmd($"mkdir -p -- '{dataDir}/cache' '{dataDir}/insightface'", 15);
                RunCmd($"umask 077 && printf '%s' '{composeB64}' | base64 -d > '{dataDir}/docker-compose.b-ray.yml' && chmod 600 '{dataDir}/docker-compose.b-ray.yml'", 20);
                steps.Add($"Uploaded compose config to {dataDir}/docker-compose.b-ray.yml (chmod 600)");

                // 3. Pull & start container
                RunCmd($"{composeCmd} -f '{dataDir}/docker-compose.b-ray.yml' pull", 300);
                steps.Add($"Pulled image {image}");
                RunCmd($"{composeCmd} -f '{dataDir}/docker-compose.b-ray.yml' up -d", 60);
                steps.Add("Container b-ray-worker started.");

                // 4. Probe /health on remote host (non-fatal if model download takes time)
                using var healthProbe = ssh.CreateCommand(
                    $"command -v curl >/dev/null 2>&1 || {{ echo 'NO_CURL'; exit 0; }}; for i in 1 2 3 4 5; do curl -fsS http://127.0.0.1:{req.WorkerPort}/health && exit 0; sleep 2; done; echo 'HEALTH_PENDING'");
                healthProbe.CommandTimeout = TimeSpan.FromSeconds(25);
                var healthOut = RedactSecret(healthProbe.Execute().Trim(), token, composeB64, pwd ?? string.Empty, passphrase ?? string.Empty, keyText ?? string.Empty);
                steps.Add(healthOut == "NO_CURL"
                    ? "Worker container started (curl not installed on target; skipped /health probe)."
                    : healthOut == "HEALTH_PENDING"
                        ? "Worker container started (first run may still be downloading model weights)."
                        : $"Health OK: {healthOut}");

                ssh.Disconnect();
                return Ok(new { ok = true, steps, health = healthOut });
            }, ct);
        }
        catch (Exception ex)
        {
            var safeMsg = RedactSecret(ex.Message, token, composeB64, pwd ?? string.Empty, passphrase ?? string.Empty, keyText ?? string.Empty);
            steps.Add($"ERROR: {safeMsg}");
            _logger?.LogWarning("B-Ray SSH deploy failed for {Host}: {Message}", host, safeMsg);
            return Ok(new { ok = false, steps, error = safeMsg });
        }
        finally
        {
            // Explicitly clear sensitive credential buffers from RAM
            pwd = null;
            keyText = null;
            passphrase = null;
            if (keyBytes != null)
            {
                Array.Clear(keyBytes, 0, keyBytes.Length);
            }
            keyFile?.Dispose();
            keyStream?.Dispose();
        }
    }

    private static readonly Regex SafeClusterIdRegex = new(@"^unk_[a-f0-9]{6,24}\z", RegexOptions.Compiled);

    private static (string? BaseUrl, string? Token) GetPrimaryWorkerCredentials()
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg == null) return (null, null);
        if (cfg.EnableLocalNode && !string.IsNullOrWhiteSpace(cfg.LocalNodeUrl))
        {
            return (cfg.LocalNodeUrl.Trim().TrimEnd('/'), cfg.LocalNodeToken);
        }
        var remote = cfg.RemoteNodes?.FirstOrDefault(n => n.Enabled && !string.IsNullOrWhiteSpace(n.Url));
        if (remote != null)
        {
            return (remote.Url.Trim().TrimEnd('/'), remote.Token);
        }
        if (!string.IsNullOrWhiteSpace(cfg.WorkerUrl))
        {
            return (cfg.WorkerUrl.Trim().TrimEnd('/'), cfg.WorkerToken);
        }
        return (null, null);
    }

    private static readonly System.Net.Http.HttpClient WorkerProxyHttp = new(
        new System.Net.Http.SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private static System.Net.Http.HttpRequestMessage CreateWorkerProxyRequest(
        System.Net.Http.HttpMethod method,
        string url,
        string? token)
    {
        var msg = new System.Net.Http.HttpRequestMessage(method, url);
        if (!string.IsNullOrWhiteSpace(token))
        {
            msg.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token.Trim());
        }
        return msg;
    }

    public sealed class AssignUnknownFaceRequest
    {
        public string? PersonId { get; set; }
        public string? PersonName { get; set; }
        public string? Reason { get; set; }
    }

    [HttpGet("People")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult GetPeople([FromQuery] Guid? itemId = null, [FromQuery] string? q = null)
    {
        try
        {
            var results = new List<object>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var query = (q ?? string.Empty).Trim();

            if (itemId.HasValue && itemId.Value != Guid.Empty)
            {
                var item = _libraryManager.GetItemById(itemId.Value);
                if (item != null)
                {
                    var people = _libraryManager.GetPeople(item);
                    foreach (var p in people)
                    {
                        if (p == null || string.IsNullOrWhiteSpace(p.Name)) continue;
                        if (!string.IsNullOrEmpty(query) &&
                            !p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                            !(p.Role ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        var personEntity = _libraryManager.GetPerson(p.Name);
                        var pid = (personEntity != null && personEntity.Id != Guid.Empty) ? personEntity.Id.ToString("N") : string.Empty;
                        if (string.IsNullOrEmpty(pid) || !seen.Add(pid)) continue;
                        results.Add(new { id = pid, name = p.Name, role = p.Role ?? string.Empty, inCast = true });
                    }
                }
            }

            if (results.Count < 30 && (!string.IsNullOrEmpty(query) || results.Count == 0))
            {
                var items = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { BaseItemKind.Person },
                    SearchTerm = string.IsNullOrEmpty(query) ? null : query,
                    Limit = 40
                });
                foreach (var p in items)
                {
                    if (p == null || string.IsNullOrWhiteSpace(p.Name)) continue;
                    var pid = p.Id.ToString("N");
                    if (!seen.Add(pid)) continue;
                    results.Add(new { id = pid, name = p.Name, role = string.Empty, inCast = false });
                }
            }

            return Ok(new { people = results });
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to query people for Unknown Faces picker");
            return Ok(new { people = Array.Empty<object>(), error = ex.Message });
        }
    }

    private static readonly Regex SafePersonIdRegex = new(@"^[A-Za-z0-9._\-]{1,128}\z", RegexOptions.Compiled);

    [HttpGet("LearnHistory")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> GetLearnHistory([FromQuery] int limit = 40, CancellationToken ct = default)
    {
        var (baseUrl, token) = GetPrimaryWorkerCredentials();
        if (string.IsNullOrEmpty(baseUrl))
            return Ok(new { entries = Array.Empty<object>(), error = "No enabled worker node configured." });
        var clamped = Math.Clamp(limit, 1, 200);
        try
        {
            using var msg = CreateWorkerProxyRequest(System.Net.Http.HttpMethod.Get, $"{baseUrl}/cache/learn-history?limit={clamped}", token);
            using var resp = await WorkerProxyHttp.SendAsync(msg, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return new ContentResult { Content = body, ContentType = "application/json", StatusCode = (int)resp.StatusCode };
        }
        catch (Exception ex)
        {
            return Ok(new { entries = Array.Empty<object>(), error = ex.Message });
        }
    }

    [HttpPost("LearnHistory/{personId}/Rollback")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> RollbackLearnHistory(string personId, CancellationToken ct = default)
    {
        var pid = (personId ?? string.Empty).Trim();
        if (!SafePersonIdRegex.IsMatch(pid) || pid == "." || pid == ".." || pid.Contains(".."))
            return BadRequest(new { ok = false, error = "Invalid personId." });
        var (baseUrl, token) = GetPrimaryWorkerCredentials();
        if (string.IsNullOrEmpty(baseUrl))
            return BadRequest(new { ok = false, error = "No enabled worker node configured." });
        try
        {
            using var msg = CreateWorkerProxyRequest(System.Net.Http.HttpMethod.Post, $"{baseUrl}/cache/{Uri.EscapeDataString(pid)}/rollback", token);
            using var resp = await WorkerProxyHttp.SendAsync(msg, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return new ContentResult { Content = body, ContentType = "application/json", StatusCode = (int)resp.StatusCode };
        }
        catch (Exception ex)
        {
            return StatusCode(502, new { ok = false, error = ex.Message });
        }
    }

    [HttpGet("UnknownFaces/Feedback")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> GetUnknownFacesFeedback(CancellationToken ct)
    {
        var (baseUrl, token) = GetPrimaryWorkerCredentials();
        if (string.IsNullOrEmpty(baseUrl))
            return Ok(new { total = 0, by_reason = new { }, recent = Array.Empty<object>() });
        try
        {
            using var msg = CreateWorkerProxyRequest(System.Net.Http.HttpMethod.Get, $"{baseUrl}/unknown-faces/feedback", token);
            using var resp = await WorkerProxyHttp.SendAsync(msg, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return new ContentResult { Content = body, ContentType = "application/json", StatusCode = (int)resp.StatusCode };
        }
        catch (Exception ex)
        {
            return Ok(new { total = 0, by_reason = new { }, recent = Array.Empty<object>(), error = ex.Message });
        }
    }

    [HttpGet("ClipSnapshot")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> GetClipSnapshot([FromQuery] Guid itemId, [FromQuery] int sec = 0, CancellationToken ct = default)
    {
        if (itemId == Guid.Empty) return BadRequest();
        var bytes = await _xrayService.ExtractClipSnapshotAsync(itemId, sec, ct);
        if (bytes == null || bytes.Length == 0) return NotFound();
        Response.Headers["Cache-Control"] = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(bytes, "video/mp4");
    }

    [HttpGet("FrameSnapshot")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> GetFrameSnapshot([FromQuery] Guid itemId, [FromQuery] int sec = 0, CancellationToken ct = default)
    {
        if (itemId == Guid.Empty) return BadRequest();
        var bytes = await _xrayService.ExtractFrameSnapshotAsync(itemId, sec, ct);
        if (bytes == null || bytes.Length == 0) return NotFound();
        Response.Headers["Cache-Control"] = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(bytes, "image/jpeg");
    }

    [HttpGet("UnknownFaces")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> GetUnknownFaces(CancellationToken ct)
    {
        var (baseUrl, token) = GetPrimaryWorkerCredentials();
        if (string.IsNullOrEmpty(baseUrl))
            return Ok(new { enabled = false, clusters = Array.Empty<object>(), error = "No enabled worker node configured." });
        try
        {
            using var msg = CreateWorkerProxyRequest(System.Net.Http.HttpMethod.Get, $"{baseUrl}/unknown-faces", token);
            using var resp = await WorkerProxyHttp.SendAsync(msg, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return new ContentResult { Content = body, ContentType = "application/json", StatusCode = (int)resp.StatusCode };
        }
        catch (Exception ex)
        {
            return Ok(new { enabled = false, clusters = Array.Empty<object>(), error = ex.Message });
        }
    }

    [HttpGet("UnknownFaces/{clusterId}/Image")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> GetUnknownFaceImage(string clusterId, CancellationToken ct)
    {
        if (!SafeClusterIdRegex.IsMatch(clusterId)) return BadRequest();
        var (baseUrl, token) = GetPrimaryWorkerCredentials();
        if (string.IsNullOrEmpty(baseUrl)) return NotFound();
        try
        {
            using var msg = CreateWorkerProxyRequest(System.Net.Http.HttpMethod.Get, $"{baseUrl}/unknown-faces/{Uri.EscapeDataString(clusterId)}/image", token);
            using var resp = await WorkerProxyHttp.SendAsync(msg, ct);
            if (!resp.IsSuccessStatusCode) return NotFound();
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return File(bytes, "image/jpeg");
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to proxy unknown face thumbnail for {ClusterId}", clusterId);
            return StatusCode(502);
        }
    }

    [HttpPost("UnknownFaces/{clusterId}/Assign")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> AssignUnknownFace(string clusterId, [FromBody] AssignUnknownFaceRequest req, CancellationToken ct)
    {
        var pid = (req?.PersonId ?? string.Empty).Trim();
        if (!SafeClusterIdRegex.IsMatch(clusterId) || !SafePersonIdRegex.IsMatch(pid))
            return BadRequest(new { ok = false, error = "Invalid clusterId or personId." });
        var (baseUrl, token) = GetPrimaryWorkerCredentials();
        if (string.IsNullOrEmpty(baseUrl))
            return BadRequest(new { ok = false, error = "No enabled worker node configured." });
        try
        {
            var json = System.Text.Json.JsonSerializer.Serialize(new { person_id = pid, person_name = (req?.PersonName ?? string.Empty).Trim(), reason = (req?.Reason ?? string.Empty).Trim() });
            using var msg = CreateWorkerProxyRequest(System.Net.Http.HttpMethod.Post, $"{baseUrl}/unknown-faces/{Uri.EscapeDataString(clusterId)}/assign", token);
            msg.Content = new System.Net.Http.StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await WorkerProxyHttp.SendAsync(msg, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return new ContentResult { Content = body, ContentType = "application/json", StatusCode = (int)resp.StatusCode };
        }
        catch (Exception ex)
        {
            return StatusCode(502, new { ok = false, error = ex.Message });
        }
    }

    [HttpDelete("UnknownFaces/{clusterId}")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> DeleteUnknownFace(string clusterId, [FromQuery] string? reason = null, CancellationToken ct = default)
    {
        if (!SafeClusterIdRegex.IsMatch(clusterId)) return BadRequest();
        var (baseUrl, token) = GetPrimaryWorkerCredentials();
        if (string.IsNullOrEmpty(baseUrl)) return BadRequest(new { ok = false, error = "No enabled worker node configured." });
        try
        {
            var rParam = string.IsNullOrWhiteSpace(reason) ? string.Empty : $"?reason={Uri.EscapeDataString(reason.Trim())}";
            using var msg = CreateWorkerProxyRequest(System.Net.Http.HttpMethod.Delete, $"{baseUrl}/unknown-faces/{Uri.EscapeDataString(clusterId)}{rParam}", token);
            using var resp = await WorkerProxyHttp.SendAsync(msg, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return new ContentResult { Content = body, ContentType = "application/json", StatusCode = (int)resp.StatusCode };
        }
        catch (Exception ex)
        {
            return StatusCode(502, new { ok = false, error = ex.Message });
        }
    }
}
