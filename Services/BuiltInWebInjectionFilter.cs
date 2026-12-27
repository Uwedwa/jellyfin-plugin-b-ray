using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.XRay.Services;

/// <summary>
/// Optional in-memory ASP.NET Core middleware that injects &lt;script src="/XRay/client.js"&gt;&lt;/script&gt;
/// into Jellyfin Web's index.html response without modifying any files on disk.
/// Disabled by default (EnableBuiltInWebInjection = false).
/// </summary>
public sealed class BuiltInWebInjectionFilter : IStartupFilter
{
    public const string ClientScriptTag = "<script src=\"/XRay/client.js\"></script>";

    private readonly ILogger<BuiltInWebInjectionFilter>? _logger;

    public BuiltInWebInjectionFilter(ILogger<BuiltInWebInjectionFilter>? logger = null)
    {
        _logger = logger;
    }

    public static bool IsTargetWebIndexPath(PathString path)
    {
        var p = path.Value;
        if (string.IsNullOrEmpty(p)) return false;
        return p.Equals("/", StringComparison.OrdinalIgnoreCase) ||
               p.Equals("/web", StringComparison.OrdinalIgnoreCase) ||
               p.Equals("/web/", StringComparison.OrdinalIgnoreCase) ||
               p.Equals("/web/index.html", StringComparison.OrdinalIgnoreCase);
    }

    public static string InjectClientScript(string html, string pathBase = "")
    {
        if (string.IsNullOrEmpty(html)) return html;
        if (html.Contains("/XRay/client.js", StringComparison.OrdinalIgnoreCase))
        {
            return html;
        }
        var idx = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return html;
        }
        var prefix = string.IsNullOrEmpty(pathBase) ? string.Empty : pathBase.TrimEnd('/');
        var tag = string.IsNullOrEmpty(prefix)
            ? ClientScriptTag
            : $"<script src=\"{prefix}/XRay/client.js\"></script>";
        return html.Insert(idx, tag);
    }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                var cfg = Plugin.Instance?.Configuration;
                if (cfg == null || !cfg.Enabled || !cfg.EnableBuiltInWebInjection ||
                    !HttpMethods.IsGet(context.Request.Method) ||
                    !IsTargetWebIndexPath(context.Request.Path))
                {
                    await nextMiddleware();
                    return;
                }

                var originalAcceptEncoding = context.Request.Headers.AcceptEncoding;
                context.Request.Headers.Remove("Accept-Encoding");

                var originalBody = context.Response.Body;
                await using var buffer = new MemoryStream();
                context.Response.Body = buffer;

                try
                {
                    await nextMiddleware();
                }
                finally
                {
                    context.Request.Headers.AcceptEncoding = originalAcceptEncoding;
                    context.Response.Body = originalBody;
                }

                if (context.Response.HasStarted)
                {
                    return;
                }

                buffer.Position = 0;
                var contentType = context.Response.ContentType ?? string.Empty;
                var isHtml = context.Response.StatusCode == StatusCodes.Status200OK &&
                             buffer.Length > 0 &&
                             contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase) &&
                             string.IsNullOrEmpty(context.Response.Headers.ContentEncoding);

                if (!isHtml)
                {
                    await buffer.CopyToAsync(originalBody);
                    return;
                }

                byte[]? injectedBytes = null;
                try
                {
                    using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    var html = await reader.ReadToEndAsync();
                    var injected = InjectClientScript(html, context.Request.PathBase.Value ?? string.Empty);
                    injectedBytes = Encoding.UTF8.GetBytes(injected);
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "B-Ray built-in web script injection skipped; returning original response.");
                }

                if (injectedBytes != null)
                {
                    context.Response.Headers.Remove("ETag");
                    context.Response.Headers.ContentLength = injectedBytes.Length;
                    await originalBody.WriteAsync(injectedBytes);
                }
                else
                {
                    buffer.Position = 0;
                    await buffer.CopyToAsync(originalBody);
                }
            });

            next(app);
        };
    }
}
