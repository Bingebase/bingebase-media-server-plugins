// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Bingebase.MediaServers.Core
{
    /// <summary>One captured event waiting to be sent.</summary>
    public sealed class OutboxEntry
    {
        /// <summary>The event's id (a UUID), resent unchanged.</summary>
        public string Id { get; set; } = string.Empty;

        /// <summary>Capture order. Events of one user are sent in this order.</summary>
        public long Seq { get; set; }

        public string ServerUserId { get; set; } = string.Empty;

        public string Type { get; set; } = string.Empty;

        /// <summary>When the event happened (its "at"); ages the entry.</summary>
        public DateTime CapturedAtUtc { get; set; }

        /// <summary>The event exactly as it is sent (<see cref="Wire.EventJson"/>), its time included.</summary>
        public Dictionary<string, object?> Payload { get; set; } = new Dictionary<string, object?>();

        public int Attempts { get; set; }
    }

    /// <summary>
    /// Events on disk until Bingebase takes them (outbox.json in the plugin's data folder). Every
    /// event is written here BEFORE it is sent, with the time it happened, so a play survives a
    /// network outage, a server error or a restart and is dated when it happened, not when it was
    /// delivered. Live events (start, progress, pause, resume) go after 10 minutes; stops and marks
    /// after 30 days; past <see cref="DefaultMaxEntries"/> (5000) the oldest go, live ones first.
    ///
    /// The file is replaced atomically. An unreadable file is set aside and the outbox starts
    /// empty: it never stops the plugin. All instances on one path share one state and one lock.
    /// </summary>
    public sealed class Outbox
    {
        public const string FileName = "outbox.json";
        public const int DefaultMaxEntries = 5000;

        private static readonly ConcurrentDictionary<string, State> States = new ConcurrentDictionary<string, State>(StringComparer.Ordinal);

        private readonly State _state;
        private readonly IClock _clock;
        private readonly ICoreLogger _log;
        private readonly int _maxEntries;

        public Outbox(string folder, IClock? clock = null, ICoreLogger? log = null, int maxEntries = DefaultMaxEntries)
        {
            _maxEntries = Math.Max(1, maxEntries);
            _clock = clock ?? SystemClock.Instance;
            _log = new RedactingLogger(log ?? NullCoreLogger.Instance);
            var path = Path.GetFullPath(Path.Combine(folder, FileName));
            _state = States.GetOrAdd(path, p => new State(p));
            lock (_state.Gate)
            {
                if (!_state.Loaded)
                {
                    Load();
                    _state.Loaded = true;
                }
            }
        }

        public string FilePath => _state.Path;

        /// <summary>Saves an event to disk. Returns only once it is written (or the write failed and was logged).</summary>
        public OutboxEntry Add(string serverUserId, CapturedEvent captured)
        {
            var entry = new OutboxEntry
            {
                Id = captured.Id,
                ServerUserId = Ids.Normalize(serverUserId),
                Type = captured.Type,
                CapturedAtUtc = UtcTime.AsUtc(captured.AtUtc),
                Payload = Wire.EventJson(captured),
            };
            lock (_state.Gate)
            {
                entry.Seq = ++_state.Seq;
                _state.Entries.Add(entry);
                PruneLocked(_clock.UtcNow);
                Save();
            }

            return entry;
        }

        public int Count(string? serverUserId = null)
        {
            lock (_state.Gate)
            {
                return serverUserId == null
                    ? _state.Entries.Count
                    : _state.Entries.Count(e => e.ServerUserId == Ids.Normalize(serverUserId));
            }
        }

        public IReadOnlyList<OutboxEntry> Snapshot()
        {
            lock (_state.Gate)
            {
                return _state.Entries.OrderBy(e => e.Seq).ToList();
            }
        }

        public IReadOnlyList<string> UsersWithEntries()
        {
            lock (_state.Gate)
            {
                return _state.Entries.Select(e => e.ServerUserId).Distinct().OrderBy(u => u, StringComparer.Ordinal).ToList();
            }
        }

        /// <summary>The first <paramref name="max"/> entries of a user in capture order.</summary>
        public IReadOnlyList<OutboxEntry> Head(string serverUserId, int max)
        {
            var id = Ids.Normalize(serverUserId);
            lock (_state.Gate)
            {
                return _state.Entries.Where(e => e.ServerUserId == id).OrderBy(e => e.Seq).Take(max).ToList();
            }
        }

        public void Remove(IEnumerable<string> ids)
        {
            var set = new HashSet<string>(ids, StringComparer.Ordinal);
            lock (_state.Gate)
            {
                if (_state.Entries.RemoveAll(e => set.Contains(e.Id)) > 0)
                {
                    Save();
                }
            }
        }

        /// <summary>Drops everything queued for a user (the link is gone). Returns how many.</summary>
        public int DropUser(string serverUserId)
        {
            var id = Ids.Normalize(serverUserId);
            lock (_state.Gate)
            {
                var removed = _state.Entries.RemoveAll(e => e.ServerUserId == id);
                _state.Backoff.Remove(id);
                if (removed > 0)
                {
                    Save();
                }

                return removed;
            }
        }

        public void CountAttempt(IEnumerable<string> ids)
        {
            var set = new HashSet<string>(ids, StringComparer.Ordinal);
            lock (_state.Gate)
            {
                foreach (var entry in _state.Entries.Where(e => set.Contains(e.Id)))
                {
                    entry.Attempts++;
                }

                Save();
            }
        }

        /// <summary>When the user's queue may be sent again (null: now) and how many failures in a row.</summary>
        public (DateTime? Until, int Failures) GetBackoff(string serverUserId)
        {
            lock (_state.Gate)
            {
                return _state.Backoff.TryGetValue(Ids.Normalize(serverUserId), out var b) ? (b.Until, b.Failures) : ((DateTime?)null, 0);
            }
        }

        public void SetBackoff(string serverUserId, DateTime untilUtc, int failures)
        {
            lock (_state.Gate)
            {
                _state.Backoff[Ids.Normalize(serverUserId)] = new BackoffState { Until = untilUtc, Failures = failures };
                Save();
            }
        }

        public void ClearBackoff(string serverUserId)
        {
            lock (_state.Gate)
            {
                if (_state.Backoff.Remove(Ids.Normalize(serverUserId)))
                {
                    Save();
                }
            }
        }

        /// <summary>Drops what is past its age and what is past the cap. Returns how many went.</summary>
        public int Prune()
        {
            lock (_state.Gate)
            {
                var removed = PruneLocked(_clock.UtcNow);
                if (removed > 0)
                {
                    Save();
                }

                return removed;
            }
        }

        private int PruneLocked(DateTime now)
        {
            var before = _state.Entries.Count;
            var expired = _state.Entries.RemoveAll(e =>
                now - e.CapturedAtUtc > (Wire.IsLiveType(e.Type) ? Wire.LiveEventMaxAge : Wire.DurableEventMaxAge));
            if (expired > 0)
            {
                _log.Info("Bingebase outbox: dropped " + expired + " events past their age (live 10 minutes, plays and marks 30 days)");
            }

            var over = _state.Entries.Count - _maxEntries;
            if (over > 0)
            {
                var victims = _state.Entries
                    .OrderBy(e => Wire.IsLiveType(e.Type) ? 0 : 1)
                    .ThenBy(e => e.Seq)
                    .Take(over)
                    .Select(e => e.Id)
                    .ToList();
                var set = new HashSet<string>(victims, StringComparer.Ordinal);
                _state.Entries.RemoveAll(e => set.Contains(e.Id));
                _log.Warn("Bingebase outbox full: dropped the " + over + " oldest events");
            }

            return before - _state.Entries.Count;
        }

        private void Load()
        {
            if (!File.Exists(_state.Path))
            {
                return;
            }

            try
            {
                var root = Json.Parse(File.ReadAllText(_state.Path)) as Dictionary<string, object?>
                    ?? throw new FormatException("outbox.json is not an object");
                var entries = JsonRead.Arr(root, "entries") ?? throw new FormatException("outbox.json has no entries list");
                _state.Seq = JsonRead.Long(root, "seq") ?? 0;
                foreach (var raw in entries)
                {
                    var map = raw as Dictionary<string, object?>;
                    var payload = JsonRead.Obj(map, "payload");
                    var id = JsonRead.Str(map, "id");
                    var captured = UtcTime.ParseWire(JsonRead.Str(map, "captured_at"));
                    if (map == null || payload == null || string.IsNullOrEmpty(id) || captured == null)
                    {
                        _log.Warn("Bingebase outbox: skipped an unreadable entry");
                        continue;
                    }

                    var seq = JsonRead.Long(map, "seq") ?? 0;
                    _state.Seq = Math.Max(_state.Seq, seq);
                    _state.Entries.Add(new OutboxEntry
                    {
                        Id = id!,
                        Seq = seq,
                        ServerUserId = JsonRead.Str(map, "server_user_id") ?? string.Empty,
                        Type = JsonRead.Str(map, "type") ?? string.Empty,
                        CapturedAtUtc = captured.Value,
                        Payload = payload,
                        Attempts = (int)(JsonRead.Long(map, "attempts") ?? 0),
                    });
                }

                var backoff = JsonRead.Obj(root, "backoff");
                if (backoff != null)
                {
                    foreach (var pair in backoff)
                    {
                        var b = pair.Value as Dictionary<string, object?>;
                        var until = UtcTime.ParseWire(JsonRead.Str(b, "until"));
                        if (until.HasValue)
                        {
                            _state.Backoff[pair.Key] = new BackoffState { Until = until.Value, Failures = (int)(JsonRead.Long(b, "failures") ?? 0) };
                        }
                    }
                }
            }
            catch (Exception e) when (e is FormatException || e is IOException || e is UnauthorizedAccessException || e is InvalidCastException)
            {
                _log.Error("Bingebase outbox: outbox.json could not be read; it was set aside and the outbox starts empty", e);
                _state.Entries.Clear();
                _state.Backoff.Clear();
                AtomicFile.SetAside(_state.Path, _clock.UtcNow);
            }
        }

        private void Save()
        {
            var list = new List<object?>();
            foreach (var e in _state.Entries.OrderBy(e => e.Seq))
            {
                list.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["id"] = e.Id,
                    ["seq"] = e.Seq,
                    ["server_user_id"] = e.ServerUserId,
                    ["type"] = e.Type,
                    ["captured_at"] = UtcTime.ToWire(e.CapturedAtUtc),
                    ["attempts"] = e.Attempts,
                    ["payload"] = e.Payload,
                });
            }

            var backoff = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var pair in _state.Backoff)
            {
                backoff[pair.Key] = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["until"] = UtcTime.ToWire(pair.Value.Until),
                    ["failures"] = pair.Value.Failures,
                };
            }

            var root = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["version"] = 1,
                ["seq"] = _state.Seq,
                ["entries"] = list,
                ["backoff"] = backoff,
            };
            try
            {
                AtomicFile.Write(_state.Path, Json.Serialize(root));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                _log.Error("Bingebase outbox: could not save outbox.json (kept in memory)", e);
            }
        }

        private sealed class BackoffState
        {
            public DateTime Until { get; set; }

            public int Failures { get; set; }
        }

        private sealed class State
        {
            public State(string path)
            {
                Path = path;
            }

            public string Path { get; }

            public object Gate { get; } = new object();

            public bool Loaded { get; set; }

            public long Seq { get; set; }

            public List<OutboxEntry> Entries { get; } = new List<OutboxEntry>();

            public Dictionary<string, BackoffState> Backoff { get; } = new Dictionary<string, BackoffState>(StringComparer.Ordinal);
        }
    }
}
