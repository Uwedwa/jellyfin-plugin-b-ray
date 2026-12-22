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
            AllowAutoRedirect = false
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
