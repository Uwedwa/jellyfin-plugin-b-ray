using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.XRay.Models;
using Jellyfin.Plugin.XRay.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.XRay.Controllers;

[ApiController]
[Route("XRay")]
public class XRayController : ControllerBase
{
    private const int NonAdminRefreshCooldownSeconds = 60;
    private static readonly ConcurrentDictionary<string, DateTime> LastForceRefreshByUser = new();

    private readonly XRayService _xrayService;
    private readonly XRayLogService _logService;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;

    public XRayController(XRayService xrayService, XRayLogService logService, ILibraryManager libraryManager, IUserManager userManager)
    {
        _xrayService = xrayService;
        _logService = logService;
        _libraryManager = libraryManager;
        _userManager = userManager;
    }

    private bool CanAccessItem(Guid itemId)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item == null) return false;
        if (User?.IsInRole("Administrator") == true) return true;

        var userIdStr = User?.FindFirst("Jellyfin-UserId")?.Value
            ?? User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(userIdStr, out var callerGuid) || callerGuid == Guid.Empty) return false;

        var user = _userManager.GetType().GetMethod("GetUserById", new[] { typeof(Guid) })?.Invoke(_userManager, new object[] { callerGuid });
        if (user == null) return false;
        var standalone = item.GetType().GetMethod("IsVisibleStandalone", new[] { user.GetType() });
        if (standalone != null)
        {
            return standalone.Invoke(item, new[] { user }) is true;
        }
        var fallback = item.GetType().GetMethod("IsVisible", new[] { user.GetType(), typeof(bool) });
        return fallback?.Invoke(item, new[] { user, false }) is true;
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

        if (force)
        {
            var isAdmin = User?.IsInRole("Administrator") == true;
            if (!isAdmin)
            {
                var userKey = User?.FindFirst("Jellyfin-UserId")?.Value
                    ?? User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                    ?? User?.Identity?.Name;
                if (string.IsNullOrWhiteSpace(userKey))
                {
                    return Forbid();
                }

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
                    userKey,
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
    }
}
