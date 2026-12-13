// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using Bingebase.Jellyfin.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Bingebase.Jellyfin
{
    /// <summary>The Bingebase plugin for Jellyfin: sends plays and marks to a linked Bingebase account.</summary>
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
    {
        public static readonly Guid PluginId = new Guid("8a6d2f1e-3c4b-4e7a-9b15-6f0d2c8e4a71");

        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
        }

        public static Plugin? Instance { get; private set; }

        public override string Name => "Bingebase";

        public override Guid Id => PluginId;

        public override string Description => "Adds your plays to your Bingebase account and shows what is playing right now.";

        public IEnumerable<PluginPageInfo> GetPages()
        {
            return new[]
            {
                new PluginPageInfo
                {
                    Name = "Bingebase",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
                },
            };
        }
    }
}
