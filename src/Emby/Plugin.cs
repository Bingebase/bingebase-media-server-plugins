// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using Bingebase.Emby.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Bingebase.Emby
{
    /// <summary>
    /// The Bingebase plugin for Emby: sends plays and marks to a linked Bingebase account. It asks
    /// for no Emby Premiere registration (no IRequiresRegistration), so it runs on any Emby server.
    /// </summary>
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
    {
        public static readonly Guid PluginId = new Guid("5e2c9b47-1d8a-4f36-a0c4-7b93e1f2d658");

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
                    Name = "bingebase",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.bingebase.html",
                    IsMainConfigPage = true,
                },
                new PluginPageInfo
                {
                    Name = "bingebasejs",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.bingebase.js",
                },
            };
        }
    }
}
