// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Bingebase.MediaServers.Core
{
    /// <summary>
    /// What two-way sync needs from the media server; each host implements it on its own types.
    /// Every call runs on the plugin's background thread, never on the playback path.
    /// </summary>
    public interface ITwoWayHost
    {
        bool UserExists(string serverUserId);

        /// <summary>True while the server scans or refreshes its libraries: Apply and Undo wait meanwhile.</summary>
        bool IsLibraryScanRunning();

        /// <summary>
        /// Every movie and episode on the server (not virtual), in one pass, for every user: the index is
        /// shared, and what a user may see is checked per item (<see cref="GetPlayed"/>).
        /// </summary>
        IReadOnlyList<LibraryEntry> ReadLibrary(CancellationToken cancellationToken);

        /// <summary>
        /// The library items a few watches may stand for, found by provider id without reading the whole
        /// library: movies by their tmdb or imdb id, and every episode of a series whose ids match a
        /// watch's series ids. A superset is fine: the core matches them as it matches the full library.
        /// Null when the server cannot look items up this way (the core then reads the library).
        /// </summary>
        IReadOnlyList<LibraryEntry>? LookUp(IReadOnlyList<ChangeItem> items, CancellationToken cancellationToken);

        /// <summary>"Heat (1995)" or "Silo S01E02", for the dry run's short list only; null when the item is gone.</summary>
        string? Label(string itemId);

        /// <summary>
        /// The user's played state of an item; null when the user or the item is gone, or (with
        /// <paramref name="visibleOnly"/>) when the user cannot see the item: a library they have no
        /// access to, or a parental rating.
        /// </summary>
        PlayedState? GetPlayed(string serverUserId, string itemId, bool visibleOnly = true);

        /// <summary>
        /// Writes the user's played state of an item, only when it is still exactly
        /// <paramref name="expected"/> (played flag, count, date to the second, resume position): sets
        /// played, the play count, the last played date and the resume position to
        /// <paramref name="target"/>, nothing else. Saves with the server's "toggle played" reason, which raises its user-data event
        /// inline (the echo guard is registered with <paramref name="target"/> before this is called).
        /// The core decides the values: a mark keeps a count and date that exist and clears the resume
        /// position (the item leaves Continue Watching, as a person's mark does), a later watch moves
        /// only a date the plugin wrote, Undo puts back what the item was, its resume position included.
        /// </summary>
        /// <returns>The state the write left; null when nothing was written (gone, or changed meanwhile).</returns>
        PlayedState? Write(string serverUserId, string itemId, PlayedState expected, PlayedState target, bool visibleOnly = true);
    }

    public enum TwoWayRunKind
    {
        /// <summary>The first reconcile, without writing: counts only.</summary>
        DryRun,

        /// <summary>The first reconcile, writing (after Apply).</summary>
        Apply,

        /// <summary>The regular pull of new watches.</summary>
        Pull,

        Undo,
    }

    public enum TwoWayRunOutcome
    {
        /// <summary>Read to the end (more: false).</summary>
        Completed,

        /// <summary>needs_pro or not_allowed: nothing applied, the cursor kept.</summary>
        Blocked,

        /// <summary>404: two-way sync does not exist for the account. Quiet.</summary>
        Off,

        /// <summary>401: the link is gone.</summary>
        NotLinked,

        /// <summary>Network, 5xx, 429 over the wait, an unknown answer: tried again later.</summary>
        Stopped,

        Cancelled,
    }

    public sealed class TwoWayOptions
    {
        /// <summary>Items per page of the regular pull.</summary>
        public int PullPageSize { get; set; } = 500;

        /// <summary>Items per page of the first reconcile (a whole history: the largest page the server takes).</summary>
        public int ReconcilePageSize { get; set; } = Wire.MaxChangesLimit;

        /// <summary>Writes per small batch; the journal is saved before each batch.</summary>
        public int WriteBatch { get; set; } = 25;

        /// <summary>
        /// The shortest pause after each batch of writes (and between reconcile pages). The pause is as
        /// long as the batch took when that is longer, so a slow server spends at most half its time on
        /// the sync.
        /// </summary>
        public TimeSpan Pause { get; set; } = TimeSpan.FromMilliseconds(500);

        /// <summary>A 429 asking to wait longer than this ends the run (tried again later).</summary>
        public TimeSpan MaxRateLimitWait { get; set; } = TimeSpan.FromMinutes(2);

        /// <summary>How many 429 waits one run takes before it ends (tried again later).</summary>
        public int MaxRateLimitRetries { get; set; } = 3;

        /// <summary>While a library scan runs, how often Apply and Undo look whether it has ended.</summary>
        public TimeSpan ScanPoll { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// The longest Apply or Undo waits for one library scan. After that Apply stops (its cursor kept,
        /// tried again 15 minutes later) and Undo stops (what it put back stays put back; Undo stays
        /// offered for the rest).
        /// </summary>
        public TimeSpan ScanWaitMax { get; set; } = TimeSpan.FromHours(2);

        /// <summary>
        /// A pull page with at most this many watches looks its items up by provider id
        /// (<see cref="ITwoWayHost.LookUp"/>); a larger page, the dry run and Apply read the library once
        /// into the server's shared index.
        /// </summary>
        public int LookUpMax { get; set; } = 25;

        /// <summary>
        /// A new run reads the library again when the shared index is older than this, even if the
        /// host reported no change (a run already using an older index keeps it until it ends).
        /// </summary>
        public TimeSpan IndexMaxAge { get; set; } = TimeSpan.FromMinutes(30);

        /// <summary>How many library names the dry run keeps for the page.</summary>
        public int SampleSize { get; set; } = 12;

        /// <summary>Undo is offered this long after the first sync.</summary>
        public TimeSpan UndoWindow { get; set; } = TwoWayJournal.Keep;

        /// <summary>A heartbeat makes the next pull due, but pulls are never closer than this.</summary>
        public TimeSpan MinPullSpacing { get; set; } = TimeSpan.FromSeconds(60);
    }

    /// <summary>
    /// Two-way sync (contract 8a): the plugin pulls the Bingebase account's watches and marks the
    /// matching items played for the linked server user. Per server user:
    ///
    /// - the plugin's own switch (off by default; linking or re-linking always turns it off);
    /// - when switched on, the first reconcile runs as a dry run: it pages the whole history and only
    ///   counts what it would mark; Apply then writes, page by page, resumable after a restart;
    /// - after that, new watches are pulled every poll_after seconds and after each heartbeat;
    /// - played is a union: an item is marked only when it is not played, a play count that exists is
    ///   never changed, the date is set only when the item has none, the resume position is cleared;
    ///   a pull never un-plays anything; only Undo of the first sync does, and only for items exactly as
    ///   the plugin left them;
    /// - needs_pro / not_allowed / 404: nothing is applied, nothing else changes (scrobbling, marks,
    ///   import and linking go on as before).
    /// </summary>
    public sealed class TwoWayService : IDisposable
    {
        private readonly BingebaseApiClient _api;
        private readonly LinkStore _links;
        private readonly TwoWayStore _store;
        private readonly TwoWayJournal _journal;
        private readonly ITwoWayHost _host;
        private readonly Outbox? _outbox;
        private readonly IClock _clock;
        private readonly ICoreLogger _log;
        private readonly RecentErrors? _errors;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly Func<bool> _isPaused;
        private readonly TwoWayOptions _options;
        private readonly CancellationTokenSource _shutdown = new CancellationTokenSource();
        private readonly ConcurrentDictionary<string, Job> _jobs = new ConcurrentDictionary<string, Job>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, bool> _waitingForScan = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        private readonly object _indexGate = new object();
        private SharedIndex? _sharedIndex;
        private long _libraryGeneration;
        private int _lookUps;
        private DateTime _lastPruneUtc = DateTime.MinValue;

        public TwoWayService(
            BingebaseApiClient api,
            LinkStore links,
            TwoWayStore store,
            TwoWayJournal journal,
            ITwoWayHost host,
            OwnWrites? ownWrites = null,
            Outbox? outbox = null,
            IClock? clock = null,
            ICoreLogger? log = null,
            RecentErrors? errors = null,
            Func<TimeSpan, CancellationToken, Task>? delay = null,
            Func<bool>? isPaused = null,
            TwoWayOptions? options = null)
        {
            _api = api;
            _links = links;
            _store = store;
            _journal = journal;
            _host = host;
            OwnWrites = ownWrites ?? new OwnWrites(clock);
            _outbox = outbox;
            _clock = clock ?? SystemClock.Instance;
            _log = new RedactingLogger(log ?? NullCoreLogger.Instance);
            _errors = errors;
            _delay = delay ?? Task.Delay;
            _isPaused = isPaused ?? (() => false);
            _options = options ?? new TwoWayOptions();
        }

        /// <summary>The echo guard: the hosts' user-data listeners ask it first.</summary>
        public OwnWrites OwnWrites { get; }

        public TwoWayStore Store => _store;

        public TwoWayJournal Journal => _journal;

        /// <summary>How many times the server's whole library was read (tests, logs).</summary>
        public int LibraryReads => _libraryReads;

        private int _libraryReads;

        /// <summary>How many pull pages looked their items up by provider id instead (tests).</summary>
        public int LookUps => _lookUps;

        /// <summary>Whether the server's shared index is in memory (only while a run uses it).</summary>
        public bool HoldsIndex
        {
            get
            {
                lock (_indexGate)
                {
                    return _sharedIndex != null;
                }
            }
        }

        /// <summary>
        /// The host saw a movie, episode or series added, changed or removed: the next run that needs
        /// the shared index reads the library again (runs already using the older index keep it).
        /// </summary>
        public void LibraryChanged() => Interlocked.Increment(ref _libraryGeneration);

        /// <summary>
        /// For the catch-up and the first import: true when the item is exactly as two-way sync left it
        /// (played, count, date), so its play came from Bingebase and is not sent back as an import item.
        /// A person's later play changes the count or the date, and is sent as before.
        /// </summary>
        public bool IsOwnWrite(string serverUserId, string itemId, PlayedState now) => _journal.IsAsLeft(serverUserId, itemId, now);

        /// <summary>
        /// For the hosts' "toggle played" listener: true when the event is the plugin's own write coming
        /// back, so it is never sent to Bingebase as a mark. First the echo guard (the write is running
        /// or returned seconds ago); then the journal, for an event that comes later than that: "played"
        /// when the item is exactly as two-way sync left it, "unplayed" when Undo un-played it within
        /// the last minutes and it is exactly as Undo left it (taken once).
        /// </summary>
        public bool IsEcho(string serverUserId, string itemId, PlayedState? now)
        {
            if (now == null)
            {
                return false;
            }

            var guarded = OwnWrites.TryConsume(serverUserId, itemId, now);
            if (!now.Played)
            {
                // Taken even when the guard already matched: a person's later "unplayed" of the same state is a mark.
                var undo = _journal.TakeUndoEcho(serverUserId, itemId, now);
                return guarded || undo;
            }

            return guarded || _journal.IsAsLeft(serverUserId, itemId, now);
        }

        /// <summary><see cref="IsOwnWrite"/> for an item the import read (played, its count and date).</summary>
        public bool IsOwnImportItem(string serverUserId, MediaItem item)
        {
            if (string.IsNullOrEmpty(item.ServerItemId))
            {
                return false;
            }

            var now = new PlayedState { Played = true, PlayCount = item.PlayCount ?? 0, LastPlayedUtc = item.LastPlayed };
            return IsOwnWrite(serverUserId, item.ServerItemId!, now);
        }

        // ---- The page's actions -------------------------------------------------------------------

        /// <summary>The plugin's switch. On: the first reconcile starts as a dry run. Off: any run stops; nothing is un-played.</summary>
        public void SetEnabled(string serverUserId, bool on)
        {
            var user = Ids.Normalize(serverUserId);
            var link = _links.Get(user);
            if (on)
            {
                if (link == null || !link.IsLinked)
                {
                    return;
                }

                CancelJob(user, keepUndo: true);
                _store.Update(user, r =>
                {
                    if (r.LinkId != link.LinkId)
                    {
                        r.Reset(link.LinkId);
                    }

                    r.Enabled = true;
                    r.Phase = TwoWayPhase.DryRun;
                    r.Cursor = null;
                    r.ApplyCursor = null;
                    r.DryRun = null;
                    r.DryRunSample = new List<string>();
                    r.Problem = null;
                    r.RetryAtUtc = null;
                    r.Failures = 0;
                });
                _log.Info("Bingebase two-way: switched on for server user " + user + "; the first sync starts as a dry run");
                StartDue(user, force: true);
                return;
            }

            CancelJob(user, keepUndo: true);
            _store.Update(user, r =>
            {
                r.Enabled = false;
                r.Phase = TwoWayPhase.Off;
                r.Cursor = null;
                r.ApplyCursor = null;
                r.DryRun = null;
                r.DryRunSample = new List<string>();
                r.Problem = null;
            });
            _log.Info("Bingebase two-way: switched off for server user " + user + "; nothing already marked is changed");
        }

        /// <summary>Apply after the dry run: the first reconcile writes.</summary>
        public bool Apply(string serverUserId)
        {
            var user = Ids.Normalize(serverUserId);
            var runId = Guid.NewGuid().ToString("N");
            var now = _clock.UtcNow;
            var accepted = false;
            // The check and the change in one locked step: two Apply requests at once start one run.
            _store.Update(user, r =>
            {
                if (!r.Enabled || r.Phase != TwoWayPhase.AwaitingApply)
                {
                    return;
                }

                accepted = true;
                r.Phase = TwoWayPhase.Applying;
                r.ApplyCursor = null;
                r.ReconcileRunId = runId;
                r.ReconcileStartedAtUtc = now;
                r.ReconciledAtUtc = null;
                r.Applied = new TwoWayCounts();
                r.UndoneAtUtc = null;
                r.UndoUnmarked = 0;
                r.UndoLeft = 0;
                r.Problem = null;
                r.RetryAtUtc = null;
                r.Failures = 0;
            });
            if (!accepted)
            {
                return false;
            }

            CancelJob(user, keepUndo: true);
            _log.Info("Bingebase two-way: Apply pressed for server user " + user);
            StartDue(user, force: true);
            return true;
        }

        /// <summary>Cancel on the dry run: the switch goes off again, nothing was written.</summary>
        public void Cancel(string serverUserId) => SetEnabled(serverUserId, false);

        /// <summary>Undo the first sync: marks unplayed again what it marked, when still exactly as the plugin left it.</summary>
        public bool Undo(string serverUserId)
        {
            var user = Ids.Normalize(serverUserId);
            var rec = _store.Get(user);
            if (!UndoAvailable(rec))
            {
                return false;
            }

            var runId = rec.ReconcileRunId!;
            lock (_jobs)
            {
                if (RunningKind(user) == TwoWayRunKind.Undo)
                {
                    // A second Undo while the first runs: refused (the page shows 409 as nothing to do).
                    return false;
                }

                return StartJob(user, TwoWayRunKind.Undo, replace: true, ct => UndoAsync(user, runId, ct));
            }
        }

        /// <summary>A pairing finished (a new or a renewed link): the switch goes off, the state starts over. The journal stays.</summary>
        public void OnLinked(string serverUserId)
        {
            var user = Ids.Normalize(serverUserId);
            var link = _links.Get(user);
            CancelJob(user, keepUndo: true);
            _store.Update(user, r => r.Reset(link?.LinkId));
        }

        public void OnUnlinked(string serverUserId)
        {
            var user = Ids.Normalize(serverUserId);
            CancelJob(user, keepUndo: true);
            _store.Update(user, r => r.Reset(null));
        }

        // ---- Scheduling ------------------------------------------------------------------------------

        /// <summary>The host's minute timer (after the heartbeat): starts what is due, in the background.</summary>
        public void Tick()
        {
            if (_shutdown.IsCancellationRequested)
            {
                return;
            }

            if (_clock.UtcNow - _lastPruneUtc >= TimeSpan.FromHours(1))
            {
                // The journal keeps 30 days; older entries (and Undo with them) go.
                _lastPruneUtc = _clock.UtcNow;
                _journal.PruneNow();
            }

            foreach (var link in _links.Linked())
            {
                try
                {
                    StartDue(link.ServerUserId, force: false);
                }
                catch (Exception e)
                {
                    _log.Error("Bingebase two-way: could not start a run", e);
                }
            }
        }

        public bool IsRunning(string serverUserId) => RunningKind(serverUserId) != null;

        /// <summary>True while the user's Apply or Undo waits for a library scan to end (the page says so).</summary>
        public bool IsWaitingForScan(string serverUserId) => _waitingForScan.ContainsKey(Ids.Normalize(serverUserId));

        public TwoWayRunKind? RunningKind(string serverUserId)
        {
            return _jobs.TryGetValue(Ids.Normalize(serverUserId), out var job) && !job.Task.IsCompleted ? job.Kind : (TwoWayRunKind?)null;
        }

        /// <summary>Waits for the user's background run (tests, shutdown).</summary>
        public Task WaitAsync(string serverUserId)
        {
            return _jobs.TryGetValue(Ids.Normalize(serverUserId), out var job) ? job.Task.ContinueWith(_ => { }, TaskScheduler.Default) : Task.CompletedTask;
        }

        public void Dispose()
        {
            _shutdown.Cancel();
            foreach (var job in _jobs.Values)
            {
                job.Cancellation.Cancel();
            }
        }

        public bool UndoAvailable(TwoWayRecord rec)
        {
            if (string.IsNullOrEmpty(rec.ReconcileRunId) || rec.UndoneAtUtc != null || rec.ReconcileStartedAtUtc == null)
            {
                return false;
            }

            if (rec.Phase == TwoWayPhase.Applying && rec.Enabled)
            {
                return false;
            }

            if (_clock.UtcNow > rec.ReconcileStartedAtUtc.Value + _options.UndoWindow)
            {
                return false;
            }

            return _journal.Undoable(rec.ServerUserId, rec.ReconcileRunId).Count > 0;
        }

        /// <summary>Until when Undo is offered (null when it is not).</summary>
        public DateTime? UndoUntil(TwoWayRecord rec) => UndoAvailable(rec) ? rec.ReconcileStartedAtUtc + _options.UndoWindow : null;

        public int UndoCount(TwoWayRecord rec) => _journal.Undoable(rec.ServerUserId, rec.ReconcileRunId).Count;

        private void StartDue(string user, bool force)
        {
            if (_isPaused() || _links.UpdateRequired != null)
            {
                return;
            }

            var link = _links.Get(user);
            if (link == null || !link.IsLinked)
            {
                return;
            }

            var rec = _store.Get(user);
            if (rec.LinkId != link.LinkId && (rec.Enabled || rec.Phase != TwoWayPhase.Off || rec.LinkId != null))
            {
                // Another Bingebase link than the one the switch was turned on for: start over, switched off.
                _store.Update(user, r => r.Reset(link.LinkId));
                return;
            }

            if (rec.LinkId == null)
            {
                _store.Update(user, r => r.LinkId = link.LinkId);
            }

            if (IsRunning(user))
            {
                return;
            }

            var now = _clock.UtcNow;
            var state = link.TwoWay;
            if (state == Wire.TwoWayOff && !force)
            {
                return;
            }

            var heartbeatSinceLastAsk = link.LastHeartbeatAtUtc != null && (rec.LastPullAtUtc == null || link.LastHeartbeatAtUtc > rec.LastPullAtUtc);
            if ((state == Wire.TwoWayNeedsPro || state == Wire.TwoWayNotAllowed) && !force)
            {
                // Nothing to apply and no call to make: the heartbeat carries the state and its page link,
                // and says when it changes.
                return;
            }

            if (!rec.Enabled)
            {
                return;
            }

            if (!force && rec.RetryAtUtc != null && now < rec.RetryAtUtc)
            {
                return;
            }

            switch (rec.Phase)
            {
                case TwoWayPhase.DryRun:
                    StartJob(user, TwoWayRunKind.DryRun, replace: false, ct => RunAsync(user, TwoWayRunKind.DryRun, ct));
                    break;
                case TwoWayPhase.Applying:
                    StartJob(user, TwoWayRunKind.Apply, replace: false, ct => RunAsync(user, TwoWayRunKind.Apply, ct));
                    break;
                case TwoWayPhase.Live:
                    var due = force
                        || rec.NextPullAtUtc == null
                        || now >= rec.NextPullAtUtc
                        || (heartbeatSinceLastAsk && (rec.LastPullAtUtc == null || now - rec.LastPullAtUtc.Value >= _options.MinPullSpacing));
                    if (due)
                    {
                        StartJob(user, TwoWayRunKind.Pull, replace: false, ct => RunAsync(user, TwoWayRunKind.Pull, ct));
                    }

                    break;
            }
        }

        private bool StartJob(string user, TwoWayRunKind kind, bool replace, Func<CancellationToken, Task> work)
        {
            lock (_jobs)
            {
                Task previous = Task.CompletedTask;
                if (_jobs.TryGetValue(user, out var running) && !running.Task.IsCompleted)
                {
                    if (!replace)
                    {
                        return false;
                    }

                    running.Cancellation.Cancel();
                    previous = running.Task;
                }

                var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                var task = Task.Run(async () =>
                {
                    try
                    {
                        await previous.ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // The run it replaces ended its own way; its state is saved.
                    }

                    try
                    {
                        await work(cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception e)
                    {
                        _log.Error("Bingebase two-way: run failed for server user " + user, e);
                        _errors?.Add("two-way", e.GetType().Name);
                    }
                });
                _jobs[user] = new Job(kind, cts, task);
                return true;
            }
        }

        private void CancelJob(string user, bool keepUndo)
        {
            lock (_jobs)
            {
                if (_jobs.TryGetValue(user, out var job) && !job.Task.IsCompleted && !(keepUndo && job.Kind == TwoWayRunKind.Undo))
                {
                    job.Cancellation.Cancel();
                }
            }
        }

        // ---- One run ----------------------------------------------------------------------------------

        /// <summary>Runs one dry run, apply, pull or check for a user now (the scheduler calls it in the background; tests call it directly).</summary>
        public async Task<TwoWayRunResult> RunAsync(string serverUserId, TwoWayRunKind kind, CancellationToken cancellationToken)
        {
            var user = Ids.Normalize(serverUserId);
            var result = new TwoWayRunResult(kind);
            var rec = _store.Get(user);
            string? cursor;
            int pageSize;
            switch (kind)
            {
                case TwoWayRunKind.DryRun:
                    cursor = null;
                    pageSize = _options.ReconcilePageSize;
                    break;
                case TwoWayRunKind.Apply:
                    cursor = rec.ApplyCursor;
                    pageSize = _options.ReconcilePageSize;
                    break;
                case TwoWayRunKind.Pull:
                    cursor = rec.Cursor;
                    pageSize = _options.PullPageSize;
                    break;
                default:
                    throw new ArgumentException("Not a paging run: " + kind, nameof(kind));
            }

            var run = new RunState(kind == TwoWayRunKind.Apply ? rec.ReconcileRunId : Guid.NewGuid().ToString("N"), result);
            run.User = user;
            run.WorkStartedUtc = _clock.UtcNow;
            var askedAt = _clock.UtcNow;
            try
            {
                if (kind == TwoWayRunKind.Apply)
                {
                    // Apply does not start while the server scans its libraries.
                    await WaitForScanInRunAsync(run, cancellationToken).ConfigureAwait(false);
                    run.WorkStartedUtc = _clock.UtcNow;
                    askedAt = _clock.UtcNow;
                }

                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var token = _links.TokenFor(user);
                    if (token == null)
                    {
                        result.Outcome = TwoWayRunOutcome.NotLinked;
                        return Finish(user, result, rec);
                    }

                    var (response, answer) = await _api.GetChangesAsync(token, cursor, pageSize, cancellationToken).ConfigureAwait(false);
                    if (!response.IsSuccess || answer == null)
                    {
                        var retry = await HandleFailureAsync(user, token, response, result, run, cancellationToken).ConfigureAwait(false);
                        if (retry)
                        {
                            continue;
                        }

                        return Finish(user, result, rec);
                    }

                    result.PollAfter = answer.PollAfter;
                    if (answer.State != Wire.TwoWayOk)
                    {
                        if (answer.State == Wire.TwoWayNeedsPro || answer.State == Wire.TwoWayNotAllowed)
                        {
                            // Nothing applied, the cursor kept (it may be absent from this answer), nothing else changes.
                            _links.Update(user, l => l.TwoWay = answer.State);
                            // A fallback: the heartbeat normally says this first, with the page link.
                            _store.Update(user, r =>
                            {
                                r.ProUrl = answer.ProUrl ?? r.ProUrl;
                                r.AllowUrl = answer.AllowUrl ?? r.AllowUrl;
                                r.LastPullAtUtc = askedAt;
                                r.Problem = null;
                            });
                            result.Outcome = TwoWayRunOutcome.Blocked;
                            result.State = answer.State;
                            return Finish(user, result, rec);
                        }

                        result.Outcome = TwoWayRunOutcome.Stopped;
                        result.Problem = "Bingebase sent an answer this plugin does not know";
                        return Finish(user, result, rec);
                    }

                    _links.Update(user, l => l.TwoWay = Wire.TwoWayOk);
                    result.State = Wire.TwoWayOk;

                    var page = new TwoWayCounts { Read = answer.Items.Count + answer.Unusable, Unusable = answer.Unusable };
                    if (answer.Items.Count > 0)
                    {
                        if (!_host.UserExists(user))
                        {
                            result.Outcome = TwoWayRunOutcome.Stopped;
                            result.Problem = "this server user no longer exists";
                            return Finish(user, result, rec);
                        }

                        var index = await IndexForPageAsync(kind, run, answer.Items, cancellationToken).ConfigureAwait(false);
                        try
                        {
                            await ApplyPageAsync(user, kind, run, index, answer.Items, page, cancellationToken).ConfigureAwait(false);
                        }
                        catch (JournalWriteException)
                        {
                            // Nothing of the batch was written; the cursor stays before this page.
                            result.Counts.Add(page);
                            result.Outcome = TwoWayRunOutcome.Stopped;
                            result.Problem = "the plugin could not write its journal (check the disk and the folder's permissions)";
                            result.Transient = true;
                            return Finish(user, result, rec);
                        }
                    }

                    result.Pages++;
                    result.Counts.Add(page);
                    var next = answer.Cursor ?? cursor;
                    var pageCounts = page;
                    if (kind == TwoWayRunKind.Apply)
                    {
                        // The cursor moves only after the page is applied.
                        _store.Update(user, r =>
                        {
                            r.ApplyCursor = next;
                            r.Applied ??= new TwoWayCounts();
                            r.Applied.Add(pageCounts);
                        });
                    }
                    else if (kind == TwoWayRunKind.Pull)
                    {
                        _store.Update(user, r => r.Cursor = next);
                    }

                    var moved = next != cursor;
                    cursor = next;
                    if (answer.More && !moved)
                    {
                        // "more" with the same cursor would ask for the same page forever: the run ends here
                        // and the next one tries again later.
                        result.Outcome = TwoWayRunOutcome.Stopped;
                        result.Problem = "Bingebase sent the same page again";
                        result.Transient = true;
                        result.Cursor = cursor;
                        return Finish(user, result, rec);
                    }

                    if (!answer.More)
                    {
                        // more: false with the same cursor is normal: the server holds back watches younger than a minute.
                        result.Outcome = TwoWayRunOutcome.Completed;
                        result.Cursor = cursor;
                        result.Sample = run.Sample;
                        return Finish(user, result, rec);
                    }

                    if (kind != TwoWayRunKind.Pull)
                    {
                        await PauseAsync(run, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (ScanTooLongException)
            {
                // The applied pages stay applied and the cursor stays where they ended: the next run goes on from there.
                result.Outcome = TwoWayRunOutcome.Stopped;
                result.RetryAfter = TimeSpan.FromMinutes(15);
                result.Problem = "the library scan did not finish within " + (int)_options.ScanWaitMax.TotalMinutes + " minutes";
                return Finish(user, result, rec);
            }
            catch (OperationCanceledException)
            {
                result.Outcome = TwoWayRunOutcome.Cancelled;
                return Finish(user, result, rec);
            }
            finally
            {
                if (run.Shared != null)
                {
                    Release(run.Shared);
                }
            }
        }

        /// <summary>
        /// One page: find each watch's items, skip what is played (or already handled in this run),
        /// count; outside a dry run write in small batches, the journal saved before each batch.
        /// Rewatches: within a page the latest row of a title wins; across pages and runs, a later row
        /// moves forward a date the plugin wrote itself (never a date or count the item had before).
        /// </summary>
        private async Task ApplyPageAsync(string user, TwoWayRunKind kind, RunState run, LibraryIndex index, IReadOnlyList<ChangeItem> items, TwoWayCounts page, CancellationToken cancellationToken)
        {
            var dry = kind == TwoWayRunKind.DryRun;
            var pending = new List<PlannedWrite>();

            // One row per title in this page: the latest watch (rows come oldest first, but never rely on it).
            var rows = new List<(ChangeItem Item, IReadOnlyList<LibraryEntry> Matches, string Title)>();
            var byTitle = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var matches = index.Find(item);
                if (matches.Count == 0)
                {
                    if (run.Titles.Add("n|" + Signature(item)))
                    {
                        page.NotInLibrary++;
                        if (!item.IsMovie)
                        {
                            page.NotInLibraryEpisodes++;
                            if (index.HeldUnderAnotherSeries(item))
                            {
                                page.SeriesMismatch++;
                            }
                        }
                    }

                    continue;
                }

                var title = item.MediaType + "|" + string.Join(",", matches.Select(m => m.ItemId).OrderBy(i => i, StringComparer.Ordinal));
                if (byTitle.TryGetValue(title, out var at))
                {
                    if (Later(item.WatchedAtUtc, rows[at].Item.WatchedAtUtc))
                    {
                        rows[at] = (item, matches, title);
                    }

                    continue;
                }

                byTitle[title] = rows.Count;
                rows.Add((item, matches, title));
            }

            foreach (var (item, matches, title) in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var firstTime = run.Titles.Add(title);
                var date = item.WatchedAtUtc.HasValue && item.WatchedAtUtc.Value > _clock.UtcNow ? _clock.UtcNow : item.WatchedAtUtc;
                var marks = new List<PlannedWrite>();
                var moves = new List<PlannedWrite>();
                var present = false;
                foreach (var match in matches)
                {
                    if (dry && run.Handled.Contains(match.ItemId))
                    {
                        present = true;
                        continue;
                    }

                    // Null: the item is gone, or this user can no longer see it (library access changed
                    // after the index was read). Either way it is not this user's to mark.
                    var state = _host.GetPlayed(user, match.ItemId);
                    present |= state != null;
                    if (state == null || (!state.Played && run.Handled.Contains(match.ItemId)))
                    {
                        // Gone or hidden, or a mark this run already tried (it failed or the item changed): not again.
                        continue;
                    }

                    if (!state.Played)
                    {
                        // Played is a union: a count that exists is kept (0 becomes 1), a date that exists is kept.
                        // The resume position goes: the item leaves Continue Watching (Undo puts it back).
                        var target = new PlayedState { Played = true, PlayCount = Math.Max(state.PlayCount, 1), LastPlayedUtc = state.LastPlayedUtc ?? date, PositionTicks = 0 };
                        marks.Add(new PlannedWrite(match, state, target, item, title, null));
                        run.Handled.Add(match.ItemId);
                        continue;
                    }

                    if (dry || date == null)
                    {
                        continue;
                    }

                    // Played: only a date the plugin wrote itself (the item had none before) moves, and only forward,
                    // and only while the item is still exactly as the plugin left it.
                    var mine = _journal.Latest(user, match.ItemId);
                    if (mine != null
                        && mine.Before.LastPlayedUtc == null
                        && PlayedState.Same(state, mine.After)
                        && state.LastPlayedUtc != null
                        && date.Value - UtcTime.AsUtc(state.LastPlayedUtc.Value) >= TimeSpan.FromSeconds(1))
                    {
                        var target = new PlayedState { Played = true, PlayCount = state.PlayCount, LastPlayedUtc = date, PositionTicks = state.PositionTicks };
                        moves.Add(new PlannedWrite(match, state, target, item, title, mine));
                    }
                }

                if (!present)
                {
                    // Every copy the index named is gone or hidden from this user now: not in the library.
                    if (firstTime && run.Titles.Add("n|" + Signature(item)))
                    {
                        page.NotInLibrary++;
                        if (!item.IsMovie)
                        {
                            page.NotInLibraryEpisodes++;
                        }
                    }

                    continue;
                }

                if (marks.Count == 0 && moves.Count == 0)
                {
                    if (firstTime && !run.Marked.Contains(title))
                    {
                        page.AlreadyPlayed++;
                    }

                    continue;
                }

                if (dry)
                {
                    page.Items += marks.Count;
                    if (run.Marked.Add(title))
                    {
                        Count(page, item);
                        if (run.Sample.Count < _options.SampleSize)
                        {
                            // The name comes from the server only for the few items the page lists.
                            run.Sample.Add(_host.Label(marks[0].Entry.ItemId) ?? "?");
                        }
                    }

                    continue;
                }

                if (marks.Count == 0 && firstTime && !run.Marked.Contains(title))
                {
                    // Played here already (by the plugin, earlier): only its date moves.
                    page.AlreadyPlayed++;
                }

                pending.AddRange(marks);
                pending.AddRange(moves);
                if (pending.Count >= _options.WriteBatch)
                {
                    await WriteBatchAsync(user, kind, run, pending, page, cancellationToken).ConfigureAwait(false);
                    pending.Clear();
                }
            }

            if (pending.Count > 0)
            {
                await WriteBatchAsync(user, kind, run, pending, page, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task WriteBatchAsync(string user, TwoWayRunKind kind, RunState run, List<PlannedWrite> batch, TwoWayCounts page, CancellationToken cancellationToken)
        {
            run.WorkStartedUtc = _clock.UtcNow;
            var now = TruncateToMilliseconds(_clock.UtcNow);
            var entries = batch.Select(p => p.Moves != null ? null : new JournalEntry
            {
                ServerUserId = user,
                ItemId = p.Entry.ItemId,
                Kind = kind == TwoWayRunKind.Apply ? JournalEntry.KindReconcile : JournalEntry.KindPull,
                RunId = run.RunId,
                AtUtc = now,
                Before = p.State.Copy(),
                AfterPlayCount = p.Target.PlayCount,
                AfterLastPlayedUtc = p.Target.LastPlayedUtc,
            }).ToList();

            // Write-ahead: the journal knows every new mark before it happens.
            _journal.Append(entries.Where(e => e != null).Select(e => e!));
            var written = new List<JournalEntry>();
            var notWritten = new List<JournalEntry>();
            try
            {
                for (var i = 0; i < batch.Count; i++)
                {
                    var plan = batch[i];
                    var entry = entries[i];
                    if (cancellationToken.IsCancellationRequested)
                    {
                        if (entry != null)
                        {
                            notWritten.Add(entry);
                        }

                        continue;
                    }

                    OwnWrites.Register(user, plan.Entry.ItemId, plan.Target);
                    PlayedState? after;
                    try
                    {
                        after = _host.Write(user, plan.Entry.ItemId, plan.State, plan.Target);
                    }
                    catch (Exception e)
                    {
                        OwnWrites.Forget(user, plan.Entry.ItemId, plan.Target);
                        if (entry != null)
                        {
                            notWritten.Add(entry);
                        }

                        page.Failed++;
                        _log.Warn("Bingebase two-way: could not write item " + plan.Entry.ItemId + " for server user " + user + " (" + e.GetType().Name + ")");
                        continue;
                    }

                    OwnWrites.Settle(user, plan.Entry.ItemId, plan.Target);
                    if (after == null)
                    {
                        // Changed meanwhile (a person, or another copy sharing the user data): nothing written.
                        OwnWrites.Forget(user, plan.Entry.ItemId, plan.Target);
                        if (entry != null)
                        {
                            notWritten.Add(entry);
                        }

                        continue;
                    }

                    if (plan.Moves != null)
                    {
                        // The entry keeps what the item was before the plugin first touched it; only "after" follows.
                        _journal.MoveAfter(plan.Moves, after);
                        page.DatesMoved++;
                        continue;
                    }

                    entry!.AfterPlayCount = after.PlayCount;
                    entry.AfterLastPlayedUtc = after.LastPlayedUtc;
                    written.Add(entry);
                    page.Items++;
                    if (run.Marked.Add(plan.Title))
                    {
                        Count(page, plan.Item);
                    }
                }
            }
            finally
            {
                _journal.Settle(written, notWritten);
            }

            cancellationToken.ThrowIfCancellationRequested();
            await PauseAsync(run, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>The pause between batches, timed for the run's log line.</summary>
        private async Task PauseAsync(RunState run, CancellationToken cancellationToken)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await _delay(PauseAfter(run.WorkStartedUtc), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                run.Result.PausedMs += watch.ElapsedMilliseconds;
                run.WorkStartedUtc = _clock.UtcNow;
            }

            if (run.Result.Kind == TwoWayRunKind.Apply)
            {
                await WaitForScanInRunAsync(run, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Apply between batches (and before it starts): waits while a library scan runs. A scan changes
        /// items, so the index this run holds is let go and the next page reads the library again.
        /// </summary>
        private async Task WaitForScanInRunAsync(RunState run, CancellationToken cancellationToken)
        {
            var waited = await WaitForScanAsync(run.User, cancellationToken).ConfigureAwait(false);
            if (waited == ScanWait.TooLong)
            {
                throw new ScanTooLongException();
            }

            if (waited == ScanWait.Waited && run.Shared != null)
            {
                Release(run.Shared);
                run.Shared = null;
            }
        }

        private enum ScanWait
        {
            None,
            Waited,
            TooLong,
        }

        private sealed class ScanTooLongException : Exception
        {
        }

        /// <summary>Waits, cancellably, while the server scans its libraries, at most <see cref="TwoWayOptions.ScanWaitMax"/>.</summary>
        private async Task<ScanWait> WaitForScanAsync(string user, CancellationToken cancellationToken)
        {
            if (!ScanRunning())
            {
                return ScanWait.None;
            }

            _log.Info("Bingebase two-way: waiting for the library scan to finish (server user " + user + ")");
            _waitingForScan[user] = true;
            var started = _clock.UtcNow;
            try
            {
                while (ScanRunning())
                {
                    if (_clock.UtcNow - started >= _options.ScanWaitMax)
                    {
                        _log.Warn("Bingebase two-way: the library scan did not finish within " + (int)_options.ScanWaitMax.TotalMinutes + " minutes; stopped for now (server user " + user + ")");
                        return ScanWait.TooLong;
                    }

                    await _delay(_options.ScanPoll, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _waitingForScan.TryRemove(user, out _);
            }

            _log.Info("Bingebase two-way: the library scan finished after " + (long)(_clock.UtcNow - started).TotalSeconds + " s; going on (server user " + user + ")");
            return ScanWait.Waited;
        }

        private bool ScanRunning()
        {
            try
            {
                return _host.IsLibraryScanRunning();
            }
            catch (Exception e)
            {
                _log.Warn("Bingebase two-way: could not tell whether a library scan runs (" + e.GetType().Name + ")");
                return false;
            }
        }

        /// <summary>The pause after work that started at <paramref name="workStartedUtc"/>: as long as the work, at least <see cref="TwoWayOptions.Pause"/>.</summary>
        private TimeSpan PauseAfter(DateTime workStartedUtc)
        {
            var worked = _clock.UtcNow - workStartedUtc;
            return worked > _options.Pause ? worked : _options.Pause;
        }

        private async Task<bool> HandleFailureAsync(string user, string token, ApiResponse response, TwoWayRunResult result, RunState run, CancellationToken cancellationToken)
        {
            switch (response.Outcome)
            {
                case ApiOutcome.FeatureOff:
                    // 404: two-way sync does not exist for the account. Quiet: nothing to show, nothing to retry soon.
                    _links.Update(user, l => l.TwoWay = Wire.TwoWayOff);
                    result.Outcome = TwoWayRunOutcome.Off;
                    result.State = Wire.TwoWayOff;
                    return false;
                case ApiOutcome.Unauthorized:
                    if (_links.MarkUnauthorized(user, response.ErrorCode, token))
                    {
                        _outbox?.DropUser(user);
                    }

                    result.Outcome = TwoWayRunOutcome.NotLinked;
                    return false;
                case ApiOutcome.UnsupportedContract:
                    _links.SetUpdateRequired(Wire.ErrorUnsupportedContract);
                    result.Outcome = TwoWayRunOutcome.Stopped;
                    result.Problem = "update the Bingebase plugin";
                    return false;
                case ApiOutcome.RateLimited:
                    var wait = response.RetryAfter ?? TimeSpan.FromSeconds(60);
                    if (wait <= _options.MaxRateLimitWait && run.RateLimitWaits < _options.MaxRateLimitRetries)
                    {
                        run.RateLimitWaits++;
                        await _delay(wait, cancellationToken).ConfigureAwait(false);
                        return true;
                    }

                    result.Outcome = TwoWayRunOutcome.Stopped;
                    result.RetryAfter = wait;
                    result.Problem = "Bingebase asked to wait";
                    return false;
                default:
                    _errors?.Add("two-way", response.Describe());
                    result.Outcome = TwoWayRunOutcome.Stopped;
                    result.Problem = response.Outcome == ApiOutcome.Invalid || response.Outcome == ApiOutcome.Rejected
                        ? "Bingebase refused the request"
                        : "Bingebase could not be reached";
                    result.Transient = true;
                    return false;
            }
        }

        /// <summary>Saves where the run ended, and logs it (counts only).</summary>
        private TwoWayRunResult Finish(string user, TwoWayRunResult result, TwoWayRecord before)
        {
            result.ElapsedMs = result.Timer.ElapsedMilliseconds;
            var now = _clock.UtcNow;
            var kind = result.Kind;
            _store.Update(user, r =>
            {
                if (kind == TwoWayRunKind.Pull)
                {
                    r.LastPullAtUtc = now;
                }

                switch (result.Outcome)
                {
                    case TwoWayRunOutcome.Completed:
                        r.Failures = 0;
                        r.RetryAtUtc = null;
                        r.Problem = null;
                        if (kind == TwoWayRunKind.DryRun && r.Enabled && r.Phase == TwoWayPhase.DryRun)
                        {
                            r.Phase = TwoWayPhase.AwaitingApply;
                            r.DryRun = result.Counts.Copy();
                            r.DryRunAtUtc = now;
                            r.DryRunSample = new List<string>(result.Sample);
                        }
                        else if (kind == TwoWayRunKind.Apply && r.Enabled && r.Phase == TwoWayPhase.Applying)
                        {
                            r.Phase = TwoWayPhase.Live;
                            r.Cursor = result.Cursor ?? r.ApplyCursor;
                            r.ApplyCursor = null;
                            r.ReconciledAtUtc = now;
                            r.LastSync = r.Applied?.Copy() ?? result.Counts.Copy();
                            r.LastSyncAtUtc = now;
                            r.NextPullAtUtc = now + result.PollAfter;
                        }
                        else if (kind == TwoWayRunKind.Pull)
                        {
                            r.NextPullAtUtc = now + result.PollAfter;
                            if (result.Counts.Read > 0)
                            {
                                r.LastSync = result.Counts.Copy();
                                r.LastSyncAtUtc = now;
                            }
                        }

                        break;
                    case TwoWayRunOutcome.Blocked:
                    case TwoWayRunOutcome.Off:
                        r.Failures = 0;
                        r.RetryAtUtc = null;
                        r.NextPullAtUtc = now + result.PollAfter;
                        break;
                    case TwoWayRunOutcome.Stopped:
                        r.Failures++;
                        var wait = result.RetryAfter
                            ?? (result.Transient ? Wire.BackoffAfter(Wire.TransientBackoff, r.Failures) : TimeSpan.FromHours(1));
                        r.RetryAtUtc = now + wait;
                        r.Problem = result.Problem;
                        break;
                }
            });

            _log.Info(LogLines.TwoWayRun(user, result));
            return result;
        }

        // ---- Undo ---------------------------------------------------------------------------------------

        /// <summary>
        /// Takes back the first sync: each item it marked is put back as it was, but only when it is
        /// still exactly as the plugin left it (played, the same play count and date). Anything played or
        /// changed since is left alone. The only place the plugin un-plays anything.
        /// </summary>
        public async Task<TwoWayUndoResult> UndoAsync(string serverUserId, string runId, CancellationToken cancellationToken)
        {
            var user = Ids.Normalize(serverUserId);
            var result = new TwoWayUndoResult();
            var entries = _journal.Undoable(user, runId);
            var settled = new List<JournalEntry>();
            var batchStarted = _clock.UtcNow;
            try
            {
                // Undo does not start, and pauses between batches, while the server scans its libraries.
                if (await WaitForScanAsync(user, cancellationToken).ConfigureAwait(false) == ScanWait.TooLong)
                {
                    result.ScanTooLong = true;
                    entries = Array.Empty<JournalEntry>();
                }

                batchStarted = _clock.UtcNow;
                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // No visibility check: Undo only puts back the plugin's own write, and only while the
                    // item is exactly as the journal says the plugin left it, even if the user's library
                    // access changed since.
                    var now = _host.GetPlayed(user, entry.ItemId, visibleOnly: false);
                    if (now == null || !PlayedState.SameWithPosition(now, entry.After))
                    {
                        // Played again, unmarked, a new date or count, or started again (a resume position): left alone.
                        result.Left++;
                        settled.Add(entry);
                        continue;
                    }

                    // Back to exactly what the journal recorded first for this item.
                    var target = entry.UndoTarget;
                    OwnWrites.Register(user, entry.ItemId, target);
                    _journal.UndoStarting(entry);
                    PlayedState? after;
                    try
                    {
                        after = _host.Write(user, entry.ItemId, now, target, visibleOnly: false);
                    }
                    catch (Exception e)
                    {
                        OwnWrites.Forget(user, entry.ItemId, target);
                        _journal.UndoNotWritten(entry);
                        result.Failed++;
                        _log.Warn("Bingebase two-way: could not undo item " + entry.ItemId + " for server user " + user + " (" + e.GetType().Name + ")");
                        continue;
                    }

                    OwnWrites.Settle(user, entry.ItemId, target);
                    if (after == null)
                    {
                        OwnWrites.Forget(user, entry.ItemId, target);
                        _journal.UndoNotWritten(entry);
                        result.Left++;
                    }
                    else
                    {
                        result.Unmarked++;
                    }

                    settled.Add(entry);
                    if (settled.Count % _options.WriteBatch == 0)
                    {
                        _journal.MarkUndone(settled);
                        await _delay(PauseAfter(batchStarted), cancellationToken).ConfigureAwait(false);
                        if (await WaitForScanAsync(user, cancellationToken).ConfigureAwait(false) == ScanWait.TooLong)
                        {
                            result.ScanTooLong = true;
                            break;
                        }

                        batchStarted = _clock.UtcNow;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                result.Cancelled = true;
            }
            finally
            {
                _journal.MarkUndone(settled);
            }

            if (!result.Cancelled && !result.ScanTooLong)
            {
                var at = _clock.UtcNow;
                _store.Update(user, r =>
                {
                    r.UndoneAtUtc = at;
                    r.UndoUnmarked = result.Unmarked;
                    r.UndoLeft = result.Left + result.Failed;
                });
            }

            _log.Info(LogLines.TwoWayUndo(user, result));
            return result;
        }

        // ---- Helpers ------------------------------------------------------------------------------------

        private static void Count(TwoWayCounts page, ChangeItem item)
        {
            if (item.IsMovie)
            {
                page.Movies++;
            }
            else
            {
                page.Episodes++;
            }
        }

        private static string Signature(ChangeItem item)
        {
            var own = string.Join(",", item.UniqueIds.Select(p => p.Key + "=" + p.Value));
            if (item.IsMovie)
            {
                return "m|" + own;
            }

            return "e|" + string.Join(",", item.ShowUniqueIds.Select(p => p.Key + "=" + p.Value)) + "|" + item.Season + "x" + item.Episode;
        }

        /// <summary>True when <paramref name="a"/> is a later watch than <paramref name="b"/> (a row without a date is the earliest).</summary>
        private static bool Later(DateTime? a, DateTime? b) => a != null && (b == null || a.Value > b.Value);

        private static DateTime TruncateToMilliseconds(DateTime value) => new DateTime(value.Ticks - (value.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);

        /// <summary>
        /// The index a page is matched against. A pull page of a few watches looks its items up by
        /// provider id (no library read). A larger page, the dry run and Apply use the server's shared
        /// index: read when a run needs it, used by every run that starts meanwhile (what each user may
        /// see is checked per item), freed when the last of them ends. A run that starts after a library
        /// change, or when the index is older than <see cref="TwoWayOptions.IndexMaxAge"/>, gets a new
        /// one; runs using the older index keep theirs until they end.
        /// </summary>
        private async Task<LibraryIndex> IndexForPageAsync(TwoWayRunKind kind, RunState run, IReadOnlyList<ChangeItem> items, CancellationToken cancellationToken)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                return await FindIndexAsync(kind, run, items, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                run.Result.MatchMs += timer.ElapsedMilliseconds;
            }
        }

        private async Task<LibraryIndex> FindIndexAsync(TwoWayRunKind kind, RunState run, IReadOnlyList<ChangeItem> items, CancellationToken cancellationToken)
        {
            if (run.Shared != null)
            {
                return run.Shared.Index;
            }

            if (kind == TwoWayRunKind.Pull && items.Count <= _options.LookUpMax)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var candidates = _host.LookUp(items, cancellationToken);
                if (candidates != null)
                {
                    Interlocked.Increment(ref _lookUps);
                    run.Result.LookUps++;
                    _log.Debug("Bingebase two-way: " + items.Count + " watches looked up by id: " + candidates.Count + " library items in " + watch.ElapsedMilliseconds + " ms");
                    return new LibraryIndex(candidates);
                }
            }

            run.Shared = await AcquireAsync(cancellationToken).ConfigureAwait(false);
            return run.Shared.Index;
        }

        /// <summary>
        /// Joins the current shared index, or reads a new one when there is none or it is stale. The
        /// read runs outside the lock with the reading run's token; a run that waits for it can be
        /// cancelled on its own, and when the reading run is cancelled or fails a waiting run reads.
        /// </summary>
        private async Task<SharedIndex> AcquireAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SharedIndex entry;
                var read = false;
                lock (_indexGate)
                {
                    var generation = Interlocked.Read(ref _libraryGeneration);
                    var now = _clock.UtcNow;
                    var current = _sharedIndex;
                    if (current == null
                        || current.Generation != generation
                        || now - current.StartedAtUtc >= _options.IndexMaxAge
                        || (current.Ready.Task.IsCompleted && current.Ready.Task.Status != TaskStatus.RanToCompletion))
                    {
                        // The generation is taken before the read: a change during the read makes the next run read again.
                        current = new SharedIndex(generation, now);
                        _sharedIndex = current;
                        read = true;
                    }

                    entry = current;
                    entry.Users++;
                }

                if (read)
                {
                    try
                    {
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        var index = new LibraryIndex(_host.ReadLibrary(cancellationToken));
                        Interlocked.Increment(ref _libraryReads);
                        _log.Info("Bingebase two-way: read the server's library for matching: " + index.Movies + " movies and " + index.Episodes + " episodes in " + watch.ElapsedMilliseconds + " ms");
                        entry.Ready.TrySetResult(index);
                        return entry;
                    }
                    catch (Exception e)
                    {
                        if (e is OperationCanceledException)
                        {
                            entry.Ready.TrySetCanceled();
                        }
                        else
                        {
                            entry.Ready.TrySetException(e);
                        }

                        Release(entry);
                        throw;
                    }
                }

                try
                {
                    await WaitAsync(entry.Ready.Task, cancellationToken).ConfigureAwait(false);
                    return entry;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Release(entry);
                    throw;
                }
                catch (Exception)
                {
                    // The run reading it was cancelled or failed: read it here (next loop).
                    Release(entry);
                }
            }
        }

        private static async Task WaitAsync(Task task, CancellationToken cancellationToken)
        {
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
            {
                if (await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false) != task)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
            }

            await task.ConfigureAwait(false);
        }

        private void Release(SharedIndex entry)
        {
            lock (_indexGate)
            {
                entry.Users--;
                if (entry.Users <= 0 && ReferenceEquals(_sharedIndex, entry))
                {
                    _sharedIndex = null;
                }
            }
        }

        private sealed class SharedIndex
        {
            public SharedIndex(long generation, DateTime startedAtUtc)
            {
                Generation = generation;
                StartedAtUtc = startedAtUtc;
            }

            public long Generation { get; }

            public DateTime StartedAtUtc { get; }

            /// <summary>Runs using it; changed under the service's index lock only.</summary>
            public int Users { get; set; }

            public TaskCompletionSource<LibraryIndex> Ready { get; } = new TaskCompletionSource<LibraryIndex>(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>Only after <see cref="Ready"/> completed.</summary>
            public LibraryIndex Index => Ready.Task.Result;
        }

        private sealed class Job
        {
            public Job(TwoWayRunKind kind, CancellationTokenSource cancellation, Task task)
            {
                Kind = kind;
                Cancellation = cancellation;
                Task = task;
            }

            public TwoWayRunKind Kind { get; }

            public CancellationTokenSource Cancellation { get; }

            public Task Task { get; }
        }

        private sealed class RunState
        {
            public RunState(string? runId, TwoWayRunResult result)
            {
                RunId = runId;
                Result = result;
            }

            public TwoWayRunResult Result { get; }

            public string User { get; set; } = string.Empty;

            public string? RunId { get; }

            /// <summary>The server's shared index, once this run took it (released when the run ends).</summary>
            public SharedIndex? Shared { get; set; }

            public int RateLimitWaits { get; set; }

            /// <summary>When the work before the next pause started (the batch, or the reconcile page).</summary>
            public DateTime WorkStartedUtc { get; set; }

            /// <summary>Items marked (or, in a dry run, that would be) in this run: in a dry run a rewatch row never counts twice.</summary>
            public HashSet<string> Handled { get; } = new HashSet<string>(StringComparer.Ordinal);

            /// <summary>Titles seen in this run (rewatches count once).</summary>
            public HashSet<string> Titles { get; } = new HashSet<string>(StringComparer.Ordinal);

            /// <summary>Titles marked (or that would be) in this run.</summary>
            public HashSet<string> Marked { get; } = new HashSet<string>(StringComparer.Ordinal);

            public List<string> Sample { get; } = new List<string>();
        }

        private sealed class PlannedWrite
        {
            public PlannedWrite(LibraryEntry entry, PlayedState state, PlayedState target, ChangeItem item, string title, JournalEntry? moves)
            {
                Entry = entry;
                State = state;
                Target = target;
                Item = item;
                Title = title;
                Moves = moves;
            }

            public LibraryEntry Entry { get; }

            /// <summary>The state read just before (the write happens only while it still is).</summary>
            public PlayedState State { get; }

            public PlayedState Target { get; }

            /// <summary>A date move: the journal entry of the plugin's earlier mark. Null for a new mark.</summary>
            public JournalEntry? Moves { get; }

            public ChangeItem Item { get; }

            public string Title { get; }
        }
    }

    public sealed class TwoWayRunResult
    {
        public TwoWayRunResult(TwoWayRunKind kind)
        {
            Kind = kind;
        }

        public TwoWayRunKind Kind { get; }

        public TwoWayRunOutcome Outcome { get; set; } = TwoWayRunOutcome.Completed;

        /// <summary>The state the server answered (ok, needs_pro, not_allowed, off); null when no answer came.</summary>
        public string? State { get; set; }

        public TwoWayCounts Counts { get; } = new TwoWayCounts();

        public int Pages { get; set; }

        public string? Cursor { get; set; }

        public TimeSpan PollAfter { get; set; } = Wire.DefaultPollAfter;

        public TimeSpan? RetryAfter { get; set; }

        public bool Transient { get; set; }

        public string? Problem { get; set; }

        public IReadOnlyList<string> Sample { get; set; } = Array.Empty<string>();

        /// <summary>How long the run took, start to end (log line).</summary>
        public long ElapsedMs { get; set; }

        internal System.Diagnostics.Stopwatch Timer { get; } = System.Diagnostics.Stopwatch.StartNew();

        /// <summary>Of that, finding the library items: look-ups, or reading (or waiting for) the shared index.</summary>
        public long MatchMs { get; set; }

        /// <summary>Of that, the pauses between batches and pages.</summary>
        public long PausedMs { get; set; }

        /// <summary>Pages matched by a look-up rather than the shared index.</summary>
        public int LookUps { get; set; }
    }

    public sealed class TwoWayUndoResult
    {
        public long Unmarked { get; set; }

        /// <summary>Played or changed since the first sync (or gone): left as they are.</summary>
        public long Left { get; set; }

        public long Failed { get; set; }

        public bool Cancelled { get; set; }

        /// <summary>Stopped because a library scan did not end within <see cref="TwoWayOptions.ScanWaitMax"/>.</summary>
        public bool ScanTooLong { get; set; }
    }
}
