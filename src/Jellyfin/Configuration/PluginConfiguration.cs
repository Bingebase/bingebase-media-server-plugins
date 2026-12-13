// Bingebase media server plugins. GPL-3.0-only.
using MediaBrowser.Model.Plugins;

namespace Bingebase.Jellyfin.Configuration
{
    /// <summary>
    /// Settings any server admin can read (Jellyfin serves this file over its API), so no tokens
    /// here: links live in links.json in the plugin's data folder.
    /// </summary>
    public class PluginConfiguration : BasePluginConfiguration
    {
        /// <summary>Stop capturing and sending (the outbox keeps what it has).</summary>
        public bool PauseSync { get; set; }

        /// <summary>
        /// Advanced, for development: another Bingebase server (https, or http on localhost).
        /// Empty: the BINGEBASE_SERVER_URL environment variable when set, else https://bingebase.com.
        /// </summary>
        public string ServerUrl { get; set; } = string.Empty;
    }
}
