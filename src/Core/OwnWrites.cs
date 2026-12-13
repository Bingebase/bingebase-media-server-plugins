// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;

namespace Bingebase.MediaServers.Core
{
    /// <summary>
    /// The echo guard of two-way sync. When the plugin writes an item's played state (marks it
    /// played, moves its date, or on Undo marks it unplayed) the server raises its "user data saved"
    /// event with the same reason as a person's click (TogglePlayed), inline on the writer's thread
    /// before the write returns. Without this guard the plugin's own listener would send that write
    /// back to Bingebase as a new mark.
    ///
    /// The writer calls <see cref="Register"/> just before it writes, with the exact value it writes
    /// (played, play count, last played date), and <see cref="Forget"/> when the write threw or wrote
    /// nothing. The listener calls <see cref="TryConsume"/> first, for "toggle played" saves only, with
    /// the value the event carries: only the same user, the same item AND the same value is dropped, and
    /// only once. Both servers raise the plugin's own event inline, so its entry is used up before the
    /// write returns; a person's click a moment later (on the same item or another) finds nothing and
    /// is sent, even when it leaves the same value (marking an item played that already is changes
    /// nothing on either server).
    ///
    /// An entry does not expire while its write runs: a server can take long over one write (the
    /// test Emby server once held the first write of a run for 47 seconds, then raised its event inline as
    /// it returned). Once the write returned, the writer calls <see cref="Settle"/> and the entry expires
    /// a few seconds later, so a write whose event never came cannot linger. A write still running after
    /// <see cref="MaxInFlight"/> loses its entry (a bound, not a case seen). What can still be lost:
    /// only if a server ever raised the plugin's event late, a person's save of exactly that value on
    /// that item within those seconds would be taken for it.
    /// </summary>
    public sealed class OwnWrites
    {
        public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(10);

        /// <summary>The longest an entry waits for its write to return.</summary>
        public static readonly TimeSpan MaxInFlight = TimeSpan.FromMinutes(10);

        private readonly Dictionary<string, List<Pending>> _pending = new Dictionary<string, List<Pending>>(StringComparer.Ordinal);
        private readonly IClock _clock;
        private readonly TimeSpan _ttl;

        public OwnWrites(IClock? clock = null, TimeSpan? ttl = null)
        {
            _clock = clock ?? SystemClock.Instance;
            _ttl = ttl ?? DefaultTtl;
        }

        public int Count
        {
            get
            {
                lock (_pending)
                {
                    var n = 0;
                    foreach (var list in _pending.Values)
                    {
                        n += list.Count;
                    }

                    return n;
                }
            }
        }

        /// <summary>Just before the plugin writes <paramref name="written"/> to this user's item.</summary>
        public void Register(string serverUserId, string serverItemId, PlayedState written)
        {
            var key = Key(serverUserId, serverItemId);
            lock (_pending)
            {
                if (!_pending.TryGetValue(key, out var list))
                {
                    list = new List<Pending>(1);
                    _pending[key] = list;
                }

                list.Add(new Pending(written.Copy(), _clock.UtcNow + MaxInFlight));
                if (_pending.Count > 1000)
                {
                    Sweep();
                }
            }
        }

        /// <summary>
        /// True (and forgotten) when the plugin itself just wrote exactly <paramref name="seen"/> to this
        /// user's item. Any other value, item or user is a person's save: false.
        /// </summary>
        public bool TryConsume(string serverUserId, string serverItemId, PlayedState? seen)
        {
            if (seen == null)
            {
                return false;
            }

            var key = Key(serverUserId, serverItemId);
            var now = _clock.UtcNow;
            lock (_pending)
            {
                if (!_pending.TryGetValue(key, out var list))
                {
                    return false;
                }

                list.RemoveAll(p => p.Until < now);
                var index = list.FindIndex(p => PlayedState.Same(p.Written, seen));
                if (index >= 0)
                {
                    list.RemoveAt(index);
                }

                if (list.Count == 0)
                {
                    _pending.Remove(key);
                }

                return index >= 0;
            }
        }

        /// <summary>
        /// The write returned having written <paramref name="written"/>: its entry, if the event has not
        /// used it up yet, now expires after the short time to live.
        /// </summary>
        public void Settle(string serverUserId, string serverItemId, PlayedState written)
        {
            var key = Key(serverUserId, serverItemId);
            var until = _clock.UtcNow + _ttl;
            lock (_pending)
            {
                if (_pending.TryGetValue(key, out var list))
                {
                    var index = list.FindIndex(p => PlayedState.Same(p.Written, written) && p.Until > until);
                    if (index >= 0)
                    {
                        list[index] = new Pending(list[index].Written, until);
                    }
                }
            }
        }

        /// <summary>The write threw or wrote nothing: its entry goes.</summary>
        public void Forget(string serverUserId, string serverItemId, PlayedState written)
        {
            var key = Key(serverUserId, serverItemId);
            lock (_pending)
            {
                if (_pending.TryGetValue(key, out var list))
                {
                    var index = list.FindIndex(p => PlayedState.Same(p.Written, written));
                    if (index >= 0)
                    {
                        list.RemoveAt(index);
                    }

                    if (list.Count == 0)
                    {
                        _pending.Remove(key);
                    }
                }
            }
        }

        private void Sweep()
        {
            var now = _clock.UtcNow;
            var empty = new List<string>();
            foreach (var pair in _pending)
            {
                pair.Value.RemoveAll(p => p.Until < now);
                if (pair.Value.Count == 0)
                {
                    empty.Add(pair.Key);
                }
            }

            foreach (var key in empty)
            {
                _pending.Remove(key);
            }
        }

        private static string Key(string user, string item) => Ids.Normalize(user) + "|" + (item ?? string.Empty).Trim().ToLowerInvariant();

        private sealed class Pending
        {
            public Pending(PlayedState written, DateTime until)
            {
                Written = written;
                Until = until;
            }

            public PlayedState Written { get; }

            public DateTime Until { get; }
        }
    }
}
