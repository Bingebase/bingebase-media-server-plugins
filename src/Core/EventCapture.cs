// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Concurrent;

namespace Bingebase.MediaServers.Core
{
    /// <summary>One playback callback from the host, already reduced to plain values.</summary>
    public sealed class PlaybackSnapshot
    {
        public string ServerUserId { get; set; } = string.Empty;

        public MediaItem Item { get; set; } = new MediaItem();

        public long? PositionTicks { get; set; }

        public long? RuntimeTicks { get; set; }

        public bool IsPaused { get; set; }

        /// <summary>Stop only: the server's own verdict.</summary>
        public bool? PlayedToCompletion { get; set; }

        public string? PlaySessionId { get; set; }

        public DeviceInfo? Device { get; set; }
    }

    /// <summary>
    /// Turns the host's playback and user-data callbacks into events and saves each to the outbox
    /// before anything is sent. The server decides what counts as watched: every stop is sent, no
    /// threshold here. Progress is sent at most every 30 seconds per play unless the pause state
    /// changed (then pause / resume at once). Nothing is captured for a server user who is not
    /// linked, while sync is paused, or for an item the media server has not identified (no provider ids, see ItemMapper).
    /// </summary>
    public sealed class EventCapture
    {
        private const long TicksPerSecond = 10_000_000;

        private readonly Outbox _outbox;
        private readonly LinkStore _links;
        private readonly Action _afterAdd;
        private readonly IClock _clock;
        private readonly ICoreLogger _log;
        private readonly Func<bool> _syncPaused;
        private readonly ConcurrentDictionary<string, SessionState> _sessions = new ConcurrentDictionary<string, SessionState>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, DateTime> _lastPlayback = new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);

        public EventCapture(Outbox outbox, LinkStore links, Action? afterAdd = null, IClock? clock = null, ICoreLogger? log = null, Func<bool>? syncPaused = null)
        {
            _outbox = outbox;
            _links = links;
            _afterAdd = afterAdd ?? (() => { });
            _clock = clock ?? SystemClock.Instance;
            _log = new RedactingLogger(log ?? NullCoreLogger.Instance);
            _syncPaused = syncPaused ?? (() => false);
        }

        /// <summary>The last playback this plugin saw for a user (heartbeat "last_playback_at").</summary>
        public DateTime? LastPlaybackAt(string serverUserId)
        {
            return _lastPlayback.TryGetValue(Ids.Normalize(serverUserId), out var at) ? at : (DateTime?)null;
        }

        public CapturedEvent? Start(PlaybackSnapshot snapshot)
        {
            var key = SessionKey(snapshot);
            var captured = Capture(Wire.EventStart, snapshot);
            if (captured != null)
            {
                _sessions[key] = new SessionState { LastSentUtc = captured.AtUtc, Paused = snapshot.IsPaused };
            }

            return captured;
        }

        public CapturedEvent? Progress(PlaybackSnapshot snapshot)
        {
            var key = SessionKey(snapshot);
            var now = _clock.UtcNow;
            if (!_sessions.TryGetValue(key, out var state))
            {
                // Progress for a play we did not see start (the plugin was installed mid-play): treat it as the start.
                return Start(snapshot);
            }

            string type;
            if (snapshot.IsPaused != state.Paused)
            {
                type = snapshot.IsPaused ? Wire.EventPause : Wire.EventResume;
            }
            else if (now - state.LastSentUtc >= Wire.ProgressMinInterval)
            {
                type = Wire.EventProgress;
            }
            else
            {
                return null;
            }

            var captured = Capture(type, snapshot);
            if (captured != null)
            {
                state.LastSentUtc = captured.AtUtc;
                state.Paused = snapshot.IsPaused;
            }

            return captured;
        }

        /// <summary>Every stop is captured, with its finish time; the server applies the threshold.</summary>
        public CapturedEvent? Stop(PlaybackSnapshot snapshot)
        {
            _sessions.TryRemove(SessionKey(snapshot), out _);
            return Capture(Wire.EventStop, snapshot);
        }

        /// <summary>
        /// A manual change of a user's data. Only "toggle played" and favourite changes are marks;
        /// the host must not call this for its own import saves or the saves playback causes.
        /// </summary>
        public CapturedEvent? Mark(string serverUserId, MediaItem item, string type)
        {
            if (type != Wire.EventPlayed && type != Wire.EventUnplayed && type != Wire.EventFavorite && type != Wire.EventUnfavorite)
            {
                throw new ArgumentException("Not a mark type: " + type, nameof(type));
            }

            return Capture(type, new PlaybackSnapshot { ServerUserId = serverUserId, Item = item });
        }

        private CapturedEvent? Capture(string type, PlaybackSnapshot snapshot)
        {
            if (_syncPaused() || _links.UpdateRequired != null)
            {
                return null;
            }

            var user = Ids.Normalize(snapshot.ServerUserId);
            var link = _links.Get(user);
            if (link == null || !link.IsLinked)
            {
                return null;
            }

            var descriptor = ItemMapper.Map(snapshot.Item);
            if (descriptor == null)
            {
                _log.Debug("Bingebase: not sending " + type + " for item " + (snapshot.Item.ServerItemId ?? "?") + ": " + ItemMapper.WhyNotSendable(snapshot.Item));
                return null;
            }

            var now = _clock.UtcNow;
            var captured = new CapturedEvent(type, descriptor, now);
            if (type != Wire.EventPlayed && type != Wire.EventUnplayed && type != Wire.EventFavorite && type != Wire.EventUnfavorite)
            {
                captured.PositionSeconds = Seconds(snapshot.PositionTicks);
                captured.DurationSeconds = Seconds(snapshot.RuntimeTicks);
                captured.PlaySessionId = snapshot.PlaySessionId;
                captured.Device = snapshot.Device;
                _lastPlayback[user] = now;
            }

            if (type == Wire.EventProgress || type == Wire.EventPause || type == Wire.EventResume || type == Wire.EventStart)
            {
                captured.IsPaused = snapshot.IsPaused;
            }

            if (type == Wire.EventStop)
            {
                captured.PlayedToCompletion = snapshot.PlayedToCompletion;
            }

            _outbox.Add(user, captured);
            if (type == Wire.EventProgress)
            {
                _log.Debug(LogLines.Captured(captured, user));
            }
            else
            {
                _log.Info(LogLines.Captured(captured, user));
            }

            _afterAdd();
            return captured;
        }

        private static long? Seconds(long? ticks)
        {
            if (ticks == null || ticks.Value < 0)
            {
                return null;
            }

            var seconds = ticks.Value / TicksPerSecond;
            return seconds > 864000 ? (long?)null : seconds;
        }

        private static string SessionKey(PlaybackSnapshot s)
        {
            var play = !string.IsNullOrEmpty(s.PlaySessionId) ? s.PlaySessionId : (s.Device?.Id ?? "?") + "/" + (s.Item.ServerItemId ?? "?");
            return Ids.Normalize(s.ServerUserId) + "|" + play;
        }

        private sealed class SessionState
        {
            public DateTime LastSentUtc { get; set; }

            public bool Paused { get; set; }
        }
    }
}
