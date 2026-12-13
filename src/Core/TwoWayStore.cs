// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Bingebase.MediaServers.Core
{
    /// <summary>Where two-way sync stands for one server user.</summary>
    public static class TwoWayPhase
    {
        /// <summary>The plugin's switch is off (the default; linking never turns it on).</summary>
        public const string Off = "off";

        /// <summary>Switched on: the first reconcile runs as a dry run (pages the history, writes nothing).</summary>
        public const string DryRun = "dry_run";

        /// <summary>The dry run is done; its counts wait for Apply or Cancel.</summary>
        public const string AwaitingApply = "awaiting_apply";

        /// <summary>Apply pressed: the first reconcile writes, page by page, resumable.</summary>
        public const string Applying = "applying";

        /// <summary>The first reconcile is applied; new watches are applied as they come.</summary>
        public const string Live = "live";
    }

    /// <summary>Counts of one two-way run (dry run, apply, pull). Titles count once; items count every version.</summary>
    public sealed class TwoWayCounts
    {
        /// <summary>Watch rows read from Bingebase.</summary>
        public long Read { get; set; }

        /// <summary>Movies marked played (or, in a dry run, that would be).</summary>
        public long Movies { get; set; }

        public long Episodes { get; set; }

        /// <summary>Server items written (every version and duplicate of those titles).</summary>
        public long Items { get; set; }

        /// <summary>Titles already played here: left alone.</summary>
        public long AlreadyPlayed { get; set; }

        /// <summary>Titles the library does not hold (only counted, never named).</summary>
        public long NotInLibrary { get; set; }

        /// <summary>Of <see cref="NotInLibrary"/>: the episodes.</summary>
        public long NotInLibraryEpisodes { get; set; }

        /// <summary>
        /// Of the episodes not found: those whose own ids an episode of this library has, under a series
        /// whose ids do not match Bingebase's (a sign of a series identified differently here).
        /// </summary>
        public long SeriesMismatch { get; set; }

        /// <summary>Items the plugin had marked whose date it moved forward to a later watch (a rewatch).</summary>
        public long DatesMoved { get; set; }

        /// <summary>Rows without usable ids or of an unknown type.</summary>
        public long Unusable { get; set; }

        /// <summary>Writes the server refused (an exception): left as they were.</summary>
        public long Failed { get; set; }

        public long Titles => Movies + Episodes;

        public TwoWayCounts Copy() => (TwoWayCounts)MemberwiseClone();

        public void Add(TwoWayCounts other)
        {
            Read += other.Read;
            Movies += other.Movies;
            Episodes += other.Episodes;
            Items += other.Items;
            AlreadyPlayed += other.AlreadyPlayed;
            NotInLibrary += other.NotInLibrary;
            NotInLibraryEpisodes += other.NotInLibraryEpisodes;
            SeriesMismatch += other.SeriesMismatch;
            DatesMoved += other.DatesMoved;
            Unusable += other.Unusable;
            Failed += other.Failed;
        }

        internal Dictionary<string, object?> ToJson() => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["read"] = Read,
            ["movies"] = Movies,
            ["episodes"] = Episodes,
            ["items"] = Items,
            ["already_played"] = AlreadyPlayed,
            ["not_in_library"] = NotInLibrary,
            ["not_in_library_episodes"] = NotInLibraryEpisodes,
            ["series_mismatch"] = SeriesMismatch,
            ["dates_moved"] = DatesMoved,
            ["unusable"] = Unusable,
            ["failed"] = Failed,
        };

        internal static TwoWayCounts? FromJson(IDictionary<string, object?>? map)
        {
            if (map == null)
            {
                return null;
            }

            return new TwoWayCounts
            {
                Read = JsonRead.Long(map, "read") ?? 0,
                Movies = JsonRead.Long(map, "movies") ?? 0,
                Episodes = JsonRead.Long(map, "episodes") ?? 0,
                Items = JsonRead.Long(map, "items") ?? 0,
                AlreadyPlayed = JsonRead.Long(map, "already_played") ?? 0,
                NotInLibrary = JsonRead.Long(map, "not_in_library") ?? 0,
                NotInLibraryEpisodes = JsonRead.Long(map, "not_in_library_episodes") ?? 0,
                SeriesMismatch = JsonRead.Long(map, "series_mismatch") ?? 0,
                DatesMoved = JsonRead.Long(map, "dates_moved") ?? 0,
                Unusable = JsonRead.Long(map, "unusable") ?? 0,
                Failed = JsonRead.Long(map, "failed") ?? 0,
            };
        }
    }

    /// <summary>
    /// The plugin's own two-way settings for one server user: its switch (may the plugin write
    /// played state for this user: off by default, never turned on by linking), the cursor, and the
    /// first reconcile's state. Kept in twoway.json, apart from the tokens.
    /// </summary>
    public sealed class TwoWayRecord
    {
        public string ServerUserId { get; set; } = string.Empty;

        /// <summary>The Bingebase link this state belongs to; another link id starts over (switch off).</summary>
        public long? LinkId { get; set; }

        /// <summary>The plugin's switch for this server user.</summary>
        public bool Enabled { get; set; }

        public string Phase { get; set; } = TwoWayPhase.Off;

        /// <summary>The regular pull's cursor, stored only after a page is applied.</summary>
        public string? Cursor { get; set; }

        /// <summary>The first reconcile's cursor while it applies (resumes after a restart).</summary>
        public string? ApplyCursor { get; set; }

        /// <summary>The first reconcile's run id: its journal entries carry it (Undo).</summary>
        public string? ReconcileRunId { get; set; }

        public DateTime? ReconcileStartedAtUtc { get; set; }

        /// <summary>When the first reconcile finished applying.</summary>
        public DateTime? ReconciledAtUtc { get; set; }

        public TwoWayCounts? DryRun { get; set; }

        public DateTime? DryRunAtUtc { get; set; }

        /// <summary>A few names of what the dry run would mark, from the library's own items (never names of items not in the library).</summary>
        public List<string> DryRunSample { get; set; } = new List<string>();

        /// <summary>What the first reconcile has marked so far (all of it once applied).</summary>
        public TwoWayCounts? Applied { get; set; }

        public DateTime? LastSyncAtUtc { get; set; }

        /// <summary>The last regular pull that read anything (or the reconcile, when it finished).</summary>
        public TwoWayCounts? LastSync { get; set; }

        /// <summary>When the regular pull is due again (poll_after).</summary>
        public DateTime? NextPullAtUtc { get; set; }

        /// <summary>A failure's backoff: nothing is tried before this.</summary>
        public DateTime? RetryAtUtc { get; set; }

        public int Failures { get; set; }

        /// <summary>The last time a pull ran (a heartbeat after it makes the next pull due).</summary>
        public DateTime? LastPullAtUtc { get; set; }

        /// <summary>The page's links for needs_pro and not_allowed, from the last answer that carried them.</summary>
        public string? ProUrl { get; set; }

        public string? AllowUrl { get; set; }

        /// <summary>Why the last run stopped, in plain words for the page; null when it went through.</summary>
        public string? Problem { get; set; }

        public DateTime? UndoneAtUtc { get; set; }

        public long UndoUnmarked { get; set; }

        public long UndoLeft { get; set; }

        public TwoWayRecord Copy()
        {
            var copy = (TwoWayRecord)MemberwiseClone();
            copy.DryRun = DryRun?.Copy();
            copy.Applied = Applied?.Copy();
            copy.LastSync = LastSync?.Copy();
            copy.DryRunSample = new List<string>(DryRunSample);
            return copy;
        }

        /// <summary>Back to the defaults: switch off, no cursor, no reconcile. The journal (Undo) is kept apart.</summary>
        public void Reset(long? linkId)
        {
            LinkId = linkId;
            Enabled = false;
            Phase = TwoWayPhase.Off;
            Cursor = null;
            ApplyCursor = null;
            DryRun = null;
            DryRunAtUtc = null;
            DryRunSample = new List<string>();
            Applied = null;
            NextPullAtUtc = null;
            RetryAtUtc = null;
            Failures = 0;
            LastPullAtUtc = null;
            Problem = null;
        }

        public override string ToString() => "TwoWay(" + ServerUserId + ", " + Phase + (Enabled ? ", on" : ", off") + ")";
    }

    /// <summary>twoway.json: one <see cref="TwoWayRecord"/> per server user, written atomically like links.json.</summary>
    public sealed class TwoWayStore
    {
        public const string FileName = "twoway.json";

        private readonly string _path;
        private readonly IClock _clock;
        private readonly ICoreLogger _log;
        private readonly object _gate;
        private readonly Dictionary<string, TwoWayRecord> _records = new Dictionary<string, TwoWayRecord>(StringComparer.Ordinal);

        public TwoWayStore(string folder, IClock? clock = null, ICoreLogger? log = null)
        {
            _path = Path.Combine(folder, FileName);
            _clock = clock ?? SystemClock.Instance;
            _log = new RedactingLogger(log ?? NullCoreLogger.Instance);
            _gate = AtomicFile.LockFor(_path);
            lock (_gate)
            {
                Load();
            }
        }

        public string FilePath => _path;

        /// <summary>A copy of the user's record (defaults when there is none).</summary>
        public TwoWayRecord Get(string serverUserId)
        {
            var id = Ids.Normalize(serverUserId);
            lock (_gate)
            {
                return _records.TryGetValue(id, out var record) ? record.Copy() : new TwoWayRecord { ServerUserId = id };
            }
        }

        public IReadOnlyList<TwoWayRecord> All()
        {
            lock (_gate)
            {
                return _records.Values.Select(r => r.Copy()).ToList();
            }
        }

        /// <summary>Changes the user's record under the lock and saves it.</summary>
        public TwoWayRecord Update(string serverUserId, Action<TwoWayRecord> change)
        {
            var id = Ids.Normalize(serverUserId);
            lock (_gate)
            {
                if (!_records.TryGetValue(id, out var record))
                {
                    record = new TwoWayRecord { ServerUserId = id };
                    _records[id] = record;
                }

                change(record);
                Save();
                return record.Copy();
            }
        }

        private void Load()
        {
            if (!File.Exists(_path))
            {
                return;
            }

            try
            {
                var root = Json.Parse(File.ReadAllText(_path)) as Dictionary<string, object?>
                    ?? throw new FormatException("twoway.json is not an object");
                foreach (var raw in JsonRead.Arr(root, "users") ?? new List<object?>())
                {
                    var map = raw as Dictionary<string, object?>;
                    var id = Ids.Normalize(JsonRead.Str(map, "server_user_id"));
                    if (map == null || id.Length == 0)
                    {
                        continue;
                    }

                    var sample = new List<string>();
                    foreach (var name in JsonRead.Arr(map, "dry_run_sample") ?? new List<object?>())
                    {
                        if (name is string s)
                        {
                            sample.Add(s);
                        }
                    }

                    _records[id] = new TwoWayRecord
                    {
                        ServerUserId = id,
                        LinkId = JsonRead.Long(map, "link_id"),
                        Enabled = JsonRead.Bool(map, "enabled") ?? false,
                        Phase = JsonRead.Str(map, "phase") ?? TwoWayPhase.Off,
                        Cursor = JsonRead.Str(map, "cursor"),
                        ApplyCursor = JsonRead.Str(map, "apply_cursor"),
                        ReconcileRunId = JsonRead.Str(map, "reconcile_run_id"),
                        ReconcileStartedAtUtc = UtcTime.ParseWire(JsonRead.Str(map, "reconcile_started_at")),
                        ReconciledAtUtc = UtcTime.ParseWire(JsonRead.Str(map, "reconciled_at")),
                        DryRun = TwoWayCounts.FromJson(JsonRead.Obj(map, "dry_run")),
                        DryRunAtUtc = UtcTime.ParseWire(JsonRead.Str(map, "dry_run_at")),
                        DryRunSample = sample,
                        Applied = TwoWayCounts.FromJson(JsonRead.Obj(map, "applied")),
                        LastSyncAtUtc = UtcTime.ParseWire(JsonRead.Str(map, "last_sync_at")),
                        LastSync = TwoWayCounts.FromJson(JsonRead.Obj(map, "last_sync")),
                        NextPullAtUtc = UtcTime.ParseWire(JsonRead.Str(map, "next_pull_at")),
                        RetryAtUtc = UtcTime.ParseWire(JsonRead.Str(map, "retry_at")),
                        Failures = (int)(JsonRead.Long(map, "failures") ?? 0),
                        LastPullAtUtc = UtcTime.ParseWire(JsonRead.Str(map, "last_pull_at")),
                        ProUrl = JsonRead.Str(map, "pro_url"),
                        AllowUrl = JsonRead.Str(map, "allow_url"),
                        Problem = JsonRead.Str(map, "problem"),
                        UndoneAtUtc = UtcTime.ParseWire(JsonRead.Str(map, "undone_at")),
                        UndoUnmarked = JsonRead.Long(map, "undo_unmarked") ?? 0,
                        UndoLeft = JsonRead.Long(map, "undo_left") ?? 0,
                    };
                }
            }
            catch (Exception e) when (e is FormatException || e is IOException || e is UnauthorizedAccessException)
            {
                // Unreadable: every switch reads as off (the safe default); the file is kept aside.
                _log.Error("Bingebase: twoway.json could not be read; it was set aside and two-way sync is off for every user", e);
                _records.Clear();
                AtomicFile.SetAside(_path, _clock.UtcNow);
            }
        }

        private void Save()
        {
            var list = new List<object?>();
            foreach (var r in _records.Values.OrderBy(r => r.ServerUserId, StringComparer.Ordinal))
            {
                list.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["server_user_id"] = r.ServerUserId,
                    ["link_id"] = r.LinkId,
                    ["enabled"] = r.Enabled,
                    ["phase"] = r.Phase,
                    ["cursor"] = r.Cursor,
                    ["apply_cursor"] = r.ApplyCursor,
                    ["reconcile_run_id"] = r.ReconcileRunId,
                    ["reconcile_started_at"] = Time(r.ReconcileStartedAtUtc),
                    ["reconciled_at"] = Time(r.ReconciledAtUtc),
                    ["dry_run"] = r.DryRun?.ToJson(),
                    ["dry_run_at"] = Time(r.DryRunAtUtc),
                    ["dry_run_sample"] = r.DryRunSample.Select(s => (object?)s).ToList(),
                    ["applied"] = r.Applied?.ToJson(),
                    ["last_sync_at"] = Time(r.LastSyncAtUtc),
                    ["last_sync"] = r.LastSync?.ToJson(),
                    ["next_pull_at"] = Time(r.NextPullAtUtc),
                    ["retry_at"] = Time(r.RetryAtUtc),
                    ["failures"] = r.Failures,
                    ["last_pull_at"] = Time(r.LastPullAtUtc),
                    ["pro_url"] = r.ProUrl,
                    ["allow_url"] = r.AllowUrl,
                    ["problem"] = r.Problem,
                    ["undone_at"] = Time(r.UndoneAtUtc),
                    ["undo_unmarked"] = r.UndoUnmarked,
                    ["undo_left"] = r.UndoLeft,
                });
            }

            try
            {
                AtomicFile.Write(_path, Json.Serialize(new Dictionary<string, object?>(StringComparer.Ordinal) { ["version"] = 1, ["users"] = list }));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                _log.Error("Bingebase: could not save twoway.json", e);
            }
        }

        private static string? Time(DateTime? value) => value.HasValue ? UtcTime.ToWire(value.Value) : null;
    }
}
