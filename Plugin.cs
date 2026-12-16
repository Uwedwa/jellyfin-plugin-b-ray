using System;
using System.Collections.Generic;
using Jellyfin.Plugin.XRay.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.XRay;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public override string Name => "B-Ray";

    public override Guid Id => Guid.Parse("7f4e9a2b-3c1d-4e8a-9b5c-1a2b3c4d5e6f");

    public override string Description => "Prime Video style pause screen with server-side face recognition and Shazam music identification.";

    public static Plugin? Instance { get; private set; }

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = "B-Ray",
                EmbeddedResourcePath = $"{GetType().Namespace}.Configuration.configPage.html",
                EnableInMainMenu = true,
                MenuSection = "plugins",
                MenuIcon = "visibility"
            }
        };
    }
}
