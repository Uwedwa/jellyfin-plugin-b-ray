using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.XRay.Models;
using Jellyfin.Plugin.XRay.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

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
    private static MethodInfo? _isVisibleStandaloneMethod;
    private static MethodInfo? _isVisibleFallbackMethod;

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

    private void EnsureReflectionInitialized()
    {
        if (_reflectionInitialized) return;
        lock (ReflectionInitLock)
        {
            if (_reflectionInitialized) return;
            _getUserByIdMethod = _userManager.GetType().GetMethod("GetUserById", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Guid) }, null)
                ?? typeof(IUserManager).GetMethod("GetUserById", new[] { typeof(Guid) });
            _usersPropertyGetter = _userManager.GetType().GetProperty("Users", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod()
                ?? typeof(IUserManager).GetProperty("Users")?.GetGetMethod();
            if (_getUserByIdMethod == null)
            {
                _logger?.LogWarning("B-Ray startup self-check: IUserManager.GetUserById(Guid) was not found; non-admin item access checks will fail closed.");
            }
            _reflectionInitialized = true;
        }
    }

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

        lock (ReflectionInitLock)
        {
            _isVisibleStandaloneMethod ??= item.GetType().GetMethod("IsVisibleStandalone", new[] { user.GetType() });
            _isVisibleFallbackMethod ??= item.GetType().GetMethod("IsVisible", new[] { user.GetType(), typeof(bool) });
        }

        if (_isVisibleStandaloneMethod != null)
        {
            return _isVisibleStandaloneMethod.Invoke(item, new[] { user }) is true;
        }
        if (_isVisibleFallbackMethod != null)
        {
            return _isVisibleFallbackMethod.Invoke(item, new[] { user, false }) is true;
        }

        _logger?.LogWarning("B-Ray item visibility check methods were not found on {ItemType}; denying access.", item.GetType().FullName);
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
        var path = await _xrayService.GetOrDownloadPortraitAsync(id, ct);
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
        {
            return NotFound();
        }
        Response.Headers["Cache-Control"] = "public, max-age=604800";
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
                    return Ok(new XRayAnalyzeResponse
                    {
                        Enabled = true,
                        CooldownSeconds = Math.Max(1, remain),
                        Error = $"Cooldown active ({remain}s)"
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
}
