// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Bingebase.MediaServers.Core
{
    /// <summary>
    /// The heartbeat (contract section 8.1): about every 10 minutes per link and once at start. It
    /// reports the server, the plugin, the outbox depth and the last errors, and reads back the
    /// link's state (paused on the website, min_plugin_version).
    /// </summary>
    public sealed class HeartbeatService
    {
        private readonly BingebaseApiClient _api;
        private readonly LinkStore _links;
        private readonly Outbox _outbox;
        private readonly EventCapture? _capture;
        private readonly RecentErrors? _errors;
        private readonly IClock _clock;
        private readonly ICoreLogger _log;
        private readonly Func<int?>? _libraryItemCount;

        public HeartbeatService(BingebaseApiClient api, LinkStore links, Outbox outbox, EventCapture? capture = null, RecentErrors? errors = null, IClock? clock = null, ICoreLogger? log = null, Func<int?>? libraryItemCount = null)
        {
            _api = api;
            _links = links;
            _outbox = outbox;
            _capture = capture;
            _errors = errors;
            _clock = clock ?? SystemClock.Instance;
            _log = new RedactingLogger(log ?? NullCoreLogger.Instance);
            _libraryItemCount = libraryItemCount;
        }

        /// <summary>Sends a heartbeat for every link that is due (or all, with <paramref name="force"/>).</summary>
        public async Task<int> SendDueAsync(bool force, CancellationToken cancellationToken)
        {
            if (_links.UpdateRequired == Wire.ErrorUnsupportedContract)
            {
                return 0;
            }

            var sent = 0;
            var linked = _links.Linked();
            foreach (var link in linked)
            {
                var due = force || link.LastHeartbeatAtUtc == null || _clock.UtcNow - link.LastHeartbeatAtUtc.Value >= Wire.HeartbeatInterval - Wire.HeartbeatDueSlack;
                if (!due)
                {
                    continue;
                }

                if (await SendAsync(link, linked.Count, cancellationToken).ConfigureAwait(false))
                {
                    sent++;
                }
            }

            return sent;
        }

        private async Task<bool> SendAsync(LinkRecord link, int linkedCount, CancellationToken cancellationToken)
        {
            int? libraryCount = null;
            try
            {
                libraryCount = _libraryItemCount?.Invoke();
            }
            catch (Exception e)
            {
                _log.Debug("Bingebase heartbeat: library count failed: " + e.GetType().Name);
            }

            var report = new HeartbeatReport
            {
                OutboxDepth = _outbox.Count(link.ServerUserId),
                LibraryItemCount = libraryCount,
                LinkedUserCount = linkedCount,
                LastPlaybackAtUtc = _capture?.LastPlaybackAt(link.ServerUserId) ?? link.LastPlaybackAtUtc,
                LastErrors = _errors?.Snapshot() ?? (IReadOnlyList<string>)Array.Empty<string>(),
            };
            // The time the heartbeat went out, not when its answer came back: the interval runs from the send.
            var now = _clock.UtcNow;
            var (response, answer) = await _api.HeartbeatAsync(link.Token!, report, cancellationToken).ConfigureAwait(false);
            _log.Debug(LogLines.Heartbeat(link.ServerUserId, response));
            switch (Wire.Decide(response.Outcome))
            {
                case RetryAction.Done:
                    _links.Update(link.ServerUserId, l =>
                    {
                        l.LastHeartbeatAtUtc = now;
                        l.LastPlaybackAtUtc = report.LastPlaybackAtUtc ?? l.LastPlaybackAtUtc;
                        if (answer?.Link != null)
                        {
                            l.ServerPaused = answer.Link.Paused;
                            l.LastError = answer.Link.LastError;
                            l.AccountDisplayName = answer.Link.AccountDisplayName ?? l.AccountDisplayName;
                            l.TwoWay = answer.Link.TwoWay;
                            l.TwoWayUrl = answer.Link.TwoWayUrl;
                        }
                    });
                    if (answer != null)
                    {
                        CheckVersion(answer.MinPluginVersion);
                    }

                    return true;
                case RetryAction.Unlink:
                    if (_links.MarkUnauthorized(link.ServerUserId, response.ErrorCode, link.Token))
                    {
                        _outbox.DropUser(link.ServerUserId);
                    }

                    return false;
                case RetryAction.StopUpdateRequired:
                    _links.SetUpdateRequired(Wire.ErrorUnsupportedContract);
                    return false;
                default:
                    // Next try at the next interval (404, 429, 5xx, network): no tight loop.
                    _links.Update(link.ServerUserId, l => l.LastHeartbeatAtUtc = now);
                    _errors?.Add("heartbeat", response.Describe());
                    return false;
            }
        }

        private void CheckVersion(string? minimum)
        {
            if (string.IsNullOrEmpty(minimum) || !Version.TryParse(minimum, out var min) || !Version.TryParse(_api.Server.PluginVersion, out var mine))
            {
                return;
            }

            if (mine < min)
            {
                _links.SetUpdateRequired("min_plugin_version " + minimum);
                _log.Warn("Bingebase: this plugin (" + _api.Server.PluginVersion + ") is older than the server accepts (" + minimum + "); update the plugin");
            }
            else if (_links.UpdateRequired != null && _links.UpdateRequired.StartsWith("min_plugin_version", StringComparison.Ordinal))
            {
                _links.SetUpdateRequired(null);
            }
        }
    }
}
