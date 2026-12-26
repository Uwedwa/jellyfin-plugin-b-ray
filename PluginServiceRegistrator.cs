using System;
using System.Linq;
using Jellyfin.Plugin.XRay.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.XRay;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHttpClient();
        serviceCollection.AddHttpClient("xray-portrait").ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, ct) =>
            {
                var host = context.DnsEndPoint.Host;
                System.Net.IPAddress[] addresses;
                if (System.Net.IPAddress.TryParse(host, out var literal))
                {
                    addresses = new[] { literal };
                }
                else
                {
                    addresses = await System.Net.Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
                }

                if (addresses.Length == 0 || addresses.Any(PortraitCache.IsBlockedIpAddress))
                {
                    throw new System.Net.Http.HttpRequestException($"Blocked unsafe portrait destination: {host}");
                }

                var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                try
                {
                    await socket.ConnectAsync(addresses[0], context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        });
        serviceCollection.AddSingleton<XRayLogService>();
        serviceCollection.AddSingleton<SidecarStore>(sp => new SidecarStore(
            sp.GetService<Microsoft.Extensions.Logging.ILogger<SidecarStore>>()));
        serviceCollection.AddSingleton<WorkerPool>(sp => new WorkerPool(
            sp.GetRequiredService<System.Net.Http.IHttpClientFactory>(),
            sp.GetRequiredService<XRayLogService>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<WorkerPool>>()));
        serviceCollection.AddSingleton<PortraitCache>(sp => new PortraitCache(
            sp.GetRequiredService<System.Net.Http.IHttpClientFactory>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<PortraitCache>>()));
        serviceCollection.AddSingleton<XRayService>();
        serviceCollection.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, BuiltInWebInjectionFilter>();
    }
}
