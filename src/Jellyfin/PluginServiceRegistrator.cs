// Bingebase media server plugins. GPL-3.0-only.
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Bingebase.Jellyfin
{
    /// <summary>Registers the plugin's services with Jellyfin's container.</summary>
    public class PluginServiceRegistrator : IPluginServiceRegistrator
    {
        public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
        {
            serviceCollection.AddSingleton<BingebaseRuntime>();
            serviceCollection.AddHostedService<EventsHostedService>();
        }
    }
}
