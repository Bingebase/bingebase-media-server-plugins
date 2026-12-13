// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Bingebase.MediaServers.Core
{
    /// <summary>A user's played state of one item, as the server keeps it.</summary>
    public sealed class PlayedState
    {
        public bool Played { get; set; }

        public int PlayCount { get; set; }

        public DateTime? LastPlayedUtc { get; set; }

        /// <summary>
        /// The resume position (ticks). Not part of <see cref="Same"/>: the echo guard and the journal
        /// compare played, count and date. A mark sets it to 0 (the item leaves Continue Watching, as a
        /// person's "mark played" does); Undo puts back the position the item had.
        /// </summary>
        public long PositionTicks { get; set; }

        public PlayedState Copy() => (PlayedState)MemberwiseClone();

        /// <summary>The same played flag, play count and last played date (to the second: servers keep dates at their own precision).</summary>
        public static bool Same(PlayedState? a, PlayedState? b)
        {
            if (a == null || b == null)
            {
                return a == null && b == null;
            }

            return a.Played == b.Played && a.PlayCount == b.PlayCount && SameSecond(a.LastPlayedUtc, b.LastPlayedUtc);
        }

        public static bool SameSecond(DateTime? a, DateTime? b)
        {
            if (a == null || b == null)
            {
                return a == null && b == null;
            }

            return Math.Abs((UtcTime.AsUtc(a.Value) - UtcTime.AsUtc(b.Value)).TotalSeconds) < 1;
        }

        /// <summary><see cref="Same"/> and the same resume position: what a compare-and-set write checks.</summary>
        public static bool SameWithPosition(PlayedState? a, PlayedState? b) => Same(a, b) && (a == null || a.PositionTicks == b!.PositionTicks);

        public override string ToString() => (Played ? "played" : "not played") + ", count " + PlayCount;
    }

    /// <summary>One write of two-way sync: what the item was before, what the plugin left.</summary>
    public sealed class JournalEntry
    {
        public const string KindReconcile = "reconcile";
        public const string KindPull = "pull";

        public string ServerUserId { get; set; } = string.Empty;

        public string ItemId { get; set; } = string.Empty;

        /// <summary>reconcile (the first sync: Undo can take it back) or pull.</summary>
        public string Kind { get; set; } = KindPull;

        public string? RunId { get; set; }

        public DateTime AtUtc { get; set; }

        public PlayedState Before { get; set; } = new PlayedState();

        /// <summary>The play count the plugin left.</summary>
        public int AfterPlayCount { get; set; }

        /// <summary>The last played date the plugin left.</summary>
        public DateTime? AfterLastPlayedUtc { get; set; }

        public bool Undone { get; set; }

        /// <summary>When Undo un-played the item (null when Undo left it alone, or before Undo).</summary>
        public DateTime? UndoneAtUtc { get; set; }

        /// <summary>What Undo writes back: the item unplayed, with the count and date it had before.</summary>
        public PlayedState UndoTarget => new PlayedState { Played = false, PlayCount = Before.PlayCount, LastPlayedUtc = Before.LastPlayedUtc, PositionTicks = Before.PositionTicks };

        /// <summary>The state the plugin left: played, its count and date, no resume position.</summary>
        public PlayedState After => new PlayedState { Played = true, PlayCount = AfterPlayCount, LastPlayedUtc = AfterLastPlayedUtc, PositionTicks = 0 };

        internal string Key => ServerUserId + "\n" + ItemId + "\n" + RunId + "\n" + AtUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);

        public JournalEntry Copy()
        {
            var copy = (JournalEntry)MemberwiseClone();
            copy.Before = Before.Copy();
            return copy;
        }
    }

    /// <summary>The journal could not be written before a batch of writes: the batch must not run.</summary>
    public sealed class JournalWriteException : Exception
    {
        public JournalWriteException(Exception inner)
            : base("twoway-journal.jsonl could not be written", inner)
        {
        }
    }

    /// <summary>
    /// twoway-journal.jsonl: every played mark the plugin wrote (user, item, the state before, the
    /// state it left, when). One JSON line per change, appended and flushed to disk: a new mark's
    /// line is on disk before the write happens (when it cannot be written, the batch does not run),
    /// and a save never rewrites the whole file. The file is rewritten (atomically) only to compact
    /// it: when entries older than 30 days go, and when superseded lines outnumber the live ones.
    /// At most <see cref="MaxEntries"/> entries (the oldest pull entries go first). Undo of the first
    /// sync reads it; nothing else un-plays anything.
    /// </summary>
    public sealed class TwoWayJournal
    {
        public const string FileName = "twoway-journal.jsonl";
        public static readonly TimeSpan Keep = TimeSpan.FromDays(30);

        /// <summary>
        /// How long after Undo un-played an item its "unplayed" event is still taken for Undo's own
        /// (the longest a write may run, plus the echo guard's time to live).
        /// </summary>
        public static readonly TimeSpan UndoEchoWindow = OwnWrites.MaxInFlight + OwnWrites.DefaultTtl;

        private readonly string _path;
        private readonly IClock _clock;
        private readonly ICoreLogger _log;
        private readonly object _gate;
        private readonly int _maxEntries;
        private readonly Dictionary<string, JournalEntry> _byKey = new Dictionary<string, JournalEntry>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<JournalEntry>> _byItem = new Dictionary<string, List<JournalEntry>>(StringComparer.Ordinal);
        private readonly HashSet<string> _undoInFlight = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _undoEchoTaken = new HashSet<string>(StringComparer.Ordinal);
        private long _lines;

        public TwoWayJournal(string folder, IClock? clock = null, ICoreLogger? log = null, int maxEntries = 100_000)
        {
            _path = Path.Combine(folder, FileName);
            _clock = clock ?? SystemClock.Instance;
            _log = new RedactingLogger(log ?? NullCoreLogger.Instance);
            _gate = AtomicFile.LockFor(_path);
            _maxEntries = Math.Max(1, maxEntries);
            lock (_gate)
            {
                Load();
                if (Prune() || NeedsCompaction())
                {
                    Compact();
                }
            }
        }

        public int MaxEntries => _maxEntries;

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _byKey.Count;
                }
            }
        }

        /// <summary>Lines in the file now (live entries plus superseded lines until the next compaction).</summary>
        public long LineCount
        {
            get
            {
                lock (_gate)
                {
                    return _lines;
                }
            }
        }

        public IReadOnlyList<JournalEntry> Snapshot()
        {
            lock (_gate)
            {
                return _byKey.Values.OrderBy(e => e.AtUtc).Select(e => e.Copy()).ToList();
            }
        }

        /// <summary>
        /// Adds entries before their writes, on disk before this returns. Throws
        /// <see cref="JournalWriteException"/> when they cannot be written (nothing is added then): the
        /// caller must not write.
        /// </summary>
        public void Append(IEnumerable<JournalEntry> entries)
        {
            lock (_gate)
            {
                var added = entries.Select(e => e.Copy()).ToList();
                if (added.Count == 0)
                {
                    return;
                }

                try
                {
                    WriteLines(added.Select(e => Line("put", e)));
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    _log.Error("Bingebase: could not write twoway-journal.jsonl; the writes of this batch were not made", e);
                    throw new JournalWriteException(e);
                }

                foreach (var entry in added)
                {
                    Put(entry);
                }

                if (_byKey.Count > _maxEntries)
                {
                    Prune();
                    Compact();
                }
            }
        }

        /// <summary>After the writes: the state each write really left, and the writes that did not happen (removed).</summary>
        public void Settle(IEnumerable<JournalEntry> written, IEnumerable<JournalEntry> notWritten)
        {
            lock (_gate)
            {
                var lines = new List<string>();
                foreach (var entry in written)
                {
                    if (_byKey.TryGetValue(entry.Key, out var stored))
                    {
                        stored.AfterPlayCount = entry.AfterPlayCount;
                        stored.AfterLastPlayedUtc = entry.AfterLastPlayedUtc;
                        lines.Add(Line("put", stored));
                    }
                }

                foreach (var entry in notWritten)
                {
                    if (_byKey.TryGetValue(entry.Key, out var stored))
                    {
                        Remove(stored);
                        lines.Add(Line("del", stored));
                    }
                }

                TryWriteLines(lines);
            }
        }

        /// <summary>The first sync's writes for a user that Undo has not taken back yet (within 30 days).</summary>
        public IReadOnlyList<JournalEntry> Undoable(string serverUserId, string? runId)
        {
            var user = Ids.Normalize(serverUserId);
            if (string.IsNullOrEmpty(runId))
            {
                return Array.Empty<JournalEntry>();
            }

            lock (_gate)
            {
                var since = _clock.UtcNow - Keep;
                return _byKey.Values
                    .Where(e => e.ServerUserId == user && e.Kind == JournalEntry.KindReconcile && e.RunId == runId && !e.Undone && e.AtUtc >= since)
                    .OrderBy(e => e.AtUtc)
                    .Select(e => e.Copy())
                    .ToList();
            }
        }

        /// <summary>The plugin's latest write to this user's item that Undo has not taken back (within 30 days); null when none.</summary>
        public JournalEntry? Latest(string serverUserId, string itemId)
        {
            var user = Ids.Normalize(serverUserId);
            lock (_gate)
            {
                if (!_byItem.TryGetValue(ItemKey(user, itemId), out var list))
                {
                    return null;
                }

                var since = _clock.UtcNow - Keep;
                JournalEntry? latest = null;
                foreach (var e in list)
                {
                    if (!e.Undone && e.AtUtc >= since && (latest == null || e.AtUtc >= latest.AtUtc))
                    {
                        latest = e;
                    }
                }

                return latest?.Copy();
            }
        }

        /// <summary>
        /// True once for an "unplayed" event that is Undo's own write coming back: Undo is un-playing
        /// the item now, or un-played it within <see cref="UndoEchoWindow"/>, and the event's state is
        /// exactly what Undo wrote. A second event of that state (a person marking the item played,
        /// then unplayed) is not taken.
        /// </summary>
        public bool TakeUndoEcho(string serverUserId, string itemId, PlayedState now)
        {
            var user = Ids.Normalize(serverUserId);
            lock (_gate)
            {
                if (now.Played || !_byItem.TryGetValue(ItemKey(user, itemId), out var list))
                {
                    return false;
                }

                var since = _clock.UtcNow - UndoEchoWindow;
                foreach (var e in list)
                {
                    var recent = _undoInFlight.Contains(e.Key) || (e.Undone && e.UndoneAtUtc.HasValue && e.UndoneAtUtc.Value >= since);
                    if (recent && !_undoEchoTaken.Contains(e.Key) && PlayedState.Same(now, e.UndoTarget))
                    {
                        _undoEchoTaken.Add(e.Key);
                        return true;
                    }
                }

                return false;
            }
        }

        /// <summary>
        /// True when the item is exactly as the plugin's latest write left it (played, count, date):
        /// the play the catch-up import would read there came from Bingebase, so it is not sent back.
        /// </summary>
        public bool IsAsLeft(string serverUserId, string itemId, PlayedState now)
        {
            var mine = Latest(serverUserId, itemId);
            return mine != null && PlayedState.Same(now, mine.After);
        }

        /// <summary>
        /// A later watch moved the date the plugin wrote forward: the entry's "after" follows, its
        /// "before" (what the item was before the plugin first touched it) never changes.
        /// </summary>
        public void MoveAfter(JournalEntry entry, PlayedState after)
        {
            lock (_gate)
            {
                if (_byKey.TryGetValue(entry.Key, out var stored))
                {
                    stored.AfterPlayCount = after.PlayCount;
                    stored.AfterLastPlayedUtc = after.LastPlayedUtc;
                    TryWriteLines(new[] { Line("put", stored) });
                }
            }
        }

        /// <summary>Undo is about to un-play this entry's item: its "unplayed" event is Undo's own from now on.</summary>
        public void UndoStarting(JournalEntry entry)
        {
            lock (_gate)
            {
                _undoInFlight.Add(entry.Key);
            }
        }

        /// <summary>Undo's write threw or wrote nothing: no event of it is to be expected.</summary>
        public void UndoNotWritten(JournalEntry entry)
        {
            lock (_gate)
            {
                _undoInFlight.Remove(entry.Key);
            }
        }

        /// <summary>
        /// Undo is done with these entries. Those it un-played (after <see cref="UndoStarting"/>, without
        /// <see cref="UndoNotWritten"/>) get the time, so a late "unplayed" event can still be told apart.
        /// </summary>
        public void MarkUndone(IEnumerable<JournalEntry> entries)
        {
            lock (_gate)
            {
                var lines = new List<string>();
                var now = _clock.UtcNow;
                foreach (var entry in entries)
                {
                    if (_byKey.TryGetValue(entry.Key, out var stored) && !stored.Undone)
                    {
                        stored.Undone = true;
                        if (_undoInFlight.Remove(entry.Key))
                        {
                            stored.UndoneAtUtc = now;
                        }

                        lines.Add(Line("put", stored));
                    }
                }

                TryWriteLines(lines);
            }
        }

        /// <summary>Drops what is older than 30 days (the host calls this now and then); compacts the file when something went.</summary>
        public void PruneNow()
        {
            lock (_gate)
            {
                if (Prune() || NeedsCompaction())
                {
                    Compact();
                }
            }
        }

        private static string ItemKey(string user, string itemId) => user + "\n" + itemId;

        private void Put(JournalEntry entry)
        {
            if (_byKey.TryGetValue(entry.Key, out var old))
            {
                Remove(old);
            }

            _byKey[entry.Key] = entry;
            var itemKey = ItemKey(entry.ServerUserId, entry.ItemId);
            if (!_byItem.TryGetValue(itemKey, out var list))
            {
                list = new List<JournalEntry>();
                _byItem[itemKey] = list;
            }

            list.Add(entry);
        }

        private void Remove(JournalEntry entry)
        {
            _byKey.Remove(entry.Key);
            var itemKey = ItemKey(entry.ServerUserId, entry.ItemId);
            if (_byItem.TryGetValue(itemKey, out var list))
            {
                list.Remove(entry);
                if (list.Count == 0)
                {
                    _byItem.Remove(itemKey);
                }
            }
        }

        private bool Prune()
        {
            var before = _byKey.Count;
            var since = _clock.UtcNow - Keep;
            foreach (var old in _byKey.Values.Where(e => e.AtUtc < since).ToList())
            {
                Remove(old);
            }

            if (_byKey.Count > _maxEntries)
            {
                // Pull entries are for the record only; the first sync's entries are what Undo needs.
                var over = _byKey.Count - _maxEntries;
                foreach (var e in _byKey.Values.Where(e => e.Kind != JournalEntry.KindReconcile).OrderBy(e => e.AtUtc).Take(over).ToList())
                {
                    Remove(e);
                }

                over = _byKey.Count - _maxEntries;
                if (over > 0)
                {
                    _log.Warn("Bingebase two-way: the journal is full; the " + over + " oldest entries were dropped and Undo cannot take those back");
                    foreach (var e in _byKey.Values.OrderBy(e => e.AtUtc).Take(over).ToList())
                    {
                        Remove(e);
                    }
                }
            }

            return _byKey.Count != before;
        }

        /// <summary>Superseded lines (settles, moves, Undo, removals) outnumber the live entries.</summary>
        private bool NeedsCompaction() => _lines > (2L * _byKey.Count) + 1000;

        private void Load()
        {
            if (!File.Exists(_path))
            {
                return;
            }

            try
            {
                var bad = 0;
                foreach (var line in File.ReadAllLines(_path))
                {
                    if (line.Length == 0)
                    {
                        continue;
                    }

                    _lines++;
                    var map = Json.TryParseObject(line);
                    var entry = map == null ? null : Read(map);
                    if (entry == null)
                    {
                        // A line cut short by a crash (only ever the last one): skipped.
                        bad++;
                        continue;
                    }

                    if (JsonRead.Str(map, "op") == "del")
                    {
                        if (_byKey.TryGetValue(entry.Key, out var stored))
                        {
                            Remove(stored);
                        }
                    }
                    else
                    {
                        Put(entry);
                    }
                }

                if (bad > 0)
                {
                    _log.Warn("Bingebase: twoway-journal.jsonl had " + bad + " unreadable line(s); they were skipped");
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                _log.Error("Bingebase: twoway-journal.jsonl could not be read; it was set aside (Undo cannot take back earlier writes)", e);
                _byKey.Clear();
                _byItem.Clear();
                _lines = 0;
                AtomicFile.SetAside(_path, _clock.UtcNow);
            }
        }

        private static JournalEntry? Read(Dictionary<string, object?> map)
        {
            var user = Ids.Normalize(JsonRead.Str(map, "u"));
            var item = JsonRead.Str(map, "i");
            var at = UtcTime.ParseWire(JsonRead.Str(map, "at"));
            if (user.Length == 0 || string.IsNullOrEmpty(item) || at == null)
            {
                return null;
            }

            return new JournalEntry
            {
                ServerUserId = user,
                ItemId = item!,
                Kind = JsonRead.Str(map, "k") ?? JournalEntry.KindPull,
                RunId = JsonRead.Str(map, "r"),
                AtUtc = at.Value,
                Before = new PlayedState
                {
                    Played = JsonRead.Bool(map, "bp") ?? false,
                    PlayCount = (int)(JsonRead.Long(map, "bc") ?? 0),
                    LastPlayedUtc = UtcTime.ParseWire(JsonRead.Str(map, "bd")),
                    PositionTicks = JsonRead.Long(map, "bpos") ?? 0,
                },
                AfterPlayCount = (int)(JsonRead.Long(map, "ac") ?? 0),
                AfterLastPlayedUtc = UtcTime.ParseWire(JsonRead.Str(map, "ad")),
                Undone = JsonRead.Bool(map, "x") ?? false,
                UndoneAtUtc = UtcTime.ParseWire(JsonRead.Str(map, "ua")),
            };
        }

        private static string Line(string op, JournalEntry e)
        {
            return Json.Serialize(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["op"] = op,
                ["u"] = e.ServerUserId,
                ["i"] = e.ItemId,
                ["k"] = e.Kind,
                ["r"] = e.RunId,
                ["at"] = UtcTime.ToWire(e.AtUtc),
                ["bp"] = e.Before.Played,
                ["bc"] = e.Before.PlayCount,
                ["bd"] = e.Before.LastPlayedUtc.HasValue ? UtcTime.ToWire(e.Before.LastPlayedUtc.Value) : null,
                ["bpos"] = e.Before.PositionTicks,
                ["ac"] = e.AfterPlayCount,
                ["ad"] = e.AfterLastPlayedUtc.HasValue ? UtcTime.ToWire(e.AfterLastPlayedUtc.Value) : null,
                ["x"] = e.Undone,
                ["ua"] = e.UndoneAtUtc.HasValue ? UtcTime.ToWire(e.UndoneAtUtc.Value) : null,
            });
        }

        /// <summary>Appends lines and flushes them to disk. Throws on failure.</summary>
        private void WriteLines(IEnumerable<string> lines)
        {
            var text = new StringBuilder();
            var count = 0;
            foreach (var line in lines)
            {
                text.Append(line).Append('\n');
                count++;
            }

            if (count == 0)
            {
                return;
            }

            var folder = Path.GetDirectoryName(Path.GetFullPath(_path));
            if (!string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
            }

            using (var stream = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
            {
                if (stream.Length > 0)
                {
                    // A last line cut short (a crash in the middle of an append) has no newline: the next
                    // line must not be glued to it, or both would be lost on the next load.
                    stream.Seek(-1, SeekOrigin.End);
                    if (stream.ReadByte() != '\n')
                    {
                        text.Insert(0, '\n');
                    }
                }

                stream.Seek(0, SeekOrigin.End);
                var bytes = new UTF8Encoding(false).GetBytes(text.ToString());
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }

            _lines += count;
        }

        /// <summary>After writes that already happened: a failure is logged (the entries stay in memory and are written at the next compaction).</summary>
        private void TryWriteLines(IReadOnlyCollection<string> lines)
        {
            try
            {
                WriteLines(lines);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                _log.Error("Bingebase: could not save twoway-journal.jsonl", e);
                return;
            }

            if (NeedsCompaction())
            {
                Compact();
            }
        }

        /// <summary>Rewrites the file with the live entries only (atomically).</summary>
        private void Compact()
        {
            var text = new StringBuilder();
            foreach (var entry in _byKey.Values.OrderBy(e => e.AtUtc))
            {
                text.Append(Line("put", entry)).Append('\n');
            }

            try
            {
                AtomicFile.Write(_path, text.ToString());
                _lines = _byKey.Count;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                _log.Error("Bingebase: could not save twoway-journal.jsonl", e);
            }
        }
    }
}
