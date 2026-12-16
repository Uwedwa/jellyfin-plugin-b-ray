using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.XRay.Models;
using Jellyfin.Plugin.XRay.Services;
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

    public XRayController(XRayService xrayService, XRayLogService logService)
    {
        _xrayService = xrayService;
        _logService = logService;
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
        var result = await _xrayService.GetCachedAsync(itemId, positionTicks, ct);
        return Ok(result);
    }

    [HttpGet("Analyze")]
    [Authorize]
    public async Task<ActionResult> Analyze([FromQuery] Guid itemId, [FromQuery] long positionTicks, [FromQuery] bool force = false, CancellationToken ct = default)
    {
        if (force)
        {
            var isAdmin = User?.IsInRole("Administrator") == true;
            if (!isAdmin)
            {
                var userKey = User?.FindFirst("Jellyfin-UserId")?.Value
                    ?? User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                    ?? User?.Identity?.Name
                    ?? "user";
                var now = DateTime.UtcNow;
                if (LastForceRefreshByUser.TryGetValue(userKey, out var last)
                    && (now - last).TotalSeconds < NonAdminRefreshCooldownSeconds)
                {
                    var remain = (int)Math.Ceiling(NonAdminRefreshCooldownSeconds - (now - last).TotalSeconds);
                    return Ok(new XRayAnalyzeResponse
                    {
                        Enabled = true,
                        CooldownSeconds = Math.Max(1, remain),
                        Error = $"Cooldown active ({remain}s)"
                    });
                }

                LastForceRefreshByUser[userKey] = now;
            }
        }

        var result = await _xrayService.AnalyzeAsync(itemId, positionTicks, ct, skipMusic: false, isBackground: false, flushToDisk: true, force: force);
        return Ok(result);
    }
}
