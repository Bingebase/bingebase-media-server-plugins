// Bingebase media server plugins. GPL-3.0-only.
using System;

namespace Bingebase.MediaServers.Core
{
    /// <summary>
    /// Which Bingebase server the plugin talks to. Default https://bingebase.com. For development:
    /// the plugin configuration's advanced "server URL" field, else the environment variable
    /// BINGEBASE_SERVER_URL (read only when set). Plain http is accepted only for a loopback host,
    /// so a link token never crosses a network unencrypted.
    /// </summary>
    public static class ServerUrl
    {
        public const string EnvironmentVariable = "BINGEBASE_SERVER_URL";

        public static string Resolve(string? configured, Func<string, string?>? readEnvironment = null, ICoreLogger? log = null)
        {
            var env = readEnvironment ?? Environment.GetEnvironmentVariable;
            foreach (var candidate in new[] { configured, env(EnvironmentVariable) })
            {
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    continue;
                }

                var normalized = Normalize(candidate!);
                if (normalized != null)
                {
                    return normalized;
                }

                log?.Warn("Ignoring the Bingebase server URL override (not https, or http on a non-local host)");
            }

            return Wire.DefaultBaseUrl;
        }

        /// <summary>The URL without a trailing slash, or null when it is not acceptable.</summary>
        public static string? Normalize(string url)
        {
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            {
                return null;
            }

            if (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            {
                return uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath.TrimEnd('/');
            }

            return null;
        }
    }
}
