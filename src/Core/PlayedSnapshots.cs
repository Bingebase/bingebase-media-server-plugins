// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Bingebase.MediaServers.Core
{
    /// <summary>
    /// The catch-up's safety net for a server that cannot tell when a user's played state last
    /// changed (Jellyfin: its "saved since" filter matches the item's metadata, and a "mark played"
    /// sent without a date keeps the item's old last played date). It keeps, per user, the ids that
    /// were played when the last import run completed. The next catch-up sends what was played since
    /// the window start (by date) and, on top, what became played since that run whatever its date.
    ///
    /// The live event (the person's click) stays the main path; this only covers what it missed.
    /// It does not see an item that was unmarked and marked again between two runs without a date
    /// (it was played at both runs).
    ///
    /// A file per user, "catchup-played-{user}.txt", one item id per line, written whole (atomic)
    /// only when a run completed, so a run that stops is read again in full by the next one.
    /// </summary>
    public sealed class PlayedSnapshots
    {
        public const string FilePrefix = "catchup-played-";

        private readonly string _folder;
        private readonly ICoreLogger _log;
        private readonly ConcurrentDictionary<string, string[]> _held = new ConcurrentDictionary<string, string[]>(StringComparer.Ordinal);

        public PlayedSnapshots(string folder, ICoreLogger? log = null)
        {
            _folder = folder;
            _log = log ?? NullCoreLogger.Instance;
        }

        /// <summary>The played ids kept when the user's last run completed; null when none is kept.</summary>
        public HashSet<string>? Known(string serverUserId)
        {
            var path = PathFor(serverUserId);
            try
            {
                if (!File.Exists(path))
                {
                    return null;
                }

                return new HashSet<string>(
                    File.ReadAllLines(path, Encoding.UTF8).Select(l => l.Trim()).Where(l => l.Length > 0),
                    StringComparer.Ordinal);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                _log.Warn("Bingebase import: the catch-up's list of played items could not be read (" + e.GetType().Name + "); this catch-up goes by date only");
                return null;
            }
        }

        /// <summary>Whether this run's played ids are already held (in memory, until the run completes).</summary>
        public bool IsHeld(string serverUserId) => _held.ContainsKey(Ids.Normalize(serverUserId));

        /// <summary>The played ids as the running import read them: kept only when the run completes.</summary>
        public void Hold(string serverUserId, IEnumerable<string> playedNow)
        {
            _held[Ids.Normalize(serverUserId)] = playedNow.Distinct(StringComparer.Ordinal).OrderBy(i => i, StringComparer.Ordinal).ToArray();
        }

        /// <summary>The run completed: the held ids become the known ones. Nothing held: nothing changes.</summary>
        public void RunCompleted(string serverUserId)
        {
            if (!_held.TryRemove(Ids.Normalize(serverUserId), out var ids))
            {
                return;
            }

            try
            {
                AtomicFile.Write(PathFor(serverUserId), ids.Length == 0 ? string.Empty : string.Join("\n", ids) + "\n");
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                _log.Warn("Bingebase import: the catch-up's list of played items could not be saved (" + e.GetType().Name + ")");
            }
        }

        /// <summary>
        /// This run's list was read again in the middle of the run (a restart): what the run sends may
        /// differ from what it read, so its played ids are not kept; the next run compares with the
        /// list kept before.
        /// </summary>
        public void Release(string serverUserId) => _held.TryRemove(Ids.Normalize(serverUserId), out _);

        /// <summary>Unlinked: the list goes (a new link starts with a full import).</summary>
        public void Forget(string serverUserId)
        {
            _held.TryRemove(Ids.Normalize(serverUserId), out _);
            try
            {
                File.Delete(PathFor(serverUserId));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                _log.Warn("Bingebase import: the catch-up's list of played items could not be removed (" + e.GetType().Name + ")");
            }
        }

        /// <summary>
        /// The catch-up's items, in order: those played since the window start (newest first, as read),
        /// then those played now that were not played when the last run completed (whatever their
        /// date), in id order. Without a known list, only the first part.
        /// </summary>
        public static List<string> CatchUpList(IEnumerable<string> playedSinceNewestFirst, IEnumerable<string> playedNow, ICollection<string>? known)
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in playedSinceNewestFirst)
            {
                if (seen.Add(id))
                {
                    list.Add(id);
                }
            }

            if (known != null)
            {
                foreach (var id in playedNow.Where(i => !known.Contains(i)).OrderBy(i => i, StringComparer.Ordinal))
                {
                    if (seen.Add(id))
                    {
                        list.Add(id);
                    }
                }
            }

            return list;
        }

        /// <summary>Server user ids are GUIDs; anything else in the name is dropped, so the file stays in the folder.</summary>
        private string PathFor(string serverUserId)
        {
            var name = new string(Ids.Normalize(serverUserId).Where(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z')).ToArray());
            return Path.Combine(_folder, FilePrefix + name + ".txt");
        }
    }

    /// <summary>
    /// The catch-up's list for each running import of a host that uses <see cref="PlayedSnapshots"/>:
    /// built on the run's first page, then served page by page.
    /// - A resumed run finds its list again when the window start is the same to the millisecond (the
    ///   saved cursor keeps milliseconds, the clock has ticks).
    /// - A list built again in the middle of a run (a restart: start above 0) may not line up with
    ///   the offset any more, so that run's played ids are not kept; the next run compares with the
    ///   list kept before and finds what this one may have skipped.
    /// </summary>
    public sealed class CatchUpRuns
    {
        private readonly PlayedSnapshots _snapshots;
        private readonly ConcurrentDictionary<string, Run> _runs = new ConcurrentDictionary<string, Run>(StringComparer.Ordinal);
        private int _builds;

        public CatchUpRuns(PlayedSnapshots snapshots) => _snapshots = snapshots;

        /// <summary>How many lists were built (tests).</summary>
        public int Builds => _builds;

        /// <summary>One page of the catch-up's list: item ids, and whether it is the last page.</summary>
        /// <param name="playedSince">The ids played at or after the window start, newest first.</param>
        /// <param name="playedNow">The ids of every played item now.</param>
        public (IReadOnlyList<string> Ids, bool IsLast) Page(string serverUserId, DateTime since, int startIndex, int limit, Func<DateTime, IReadOnlyList<string>> playedSince, Func<IReadOnlyCollection<string>> playedNow)
        {
            var user = Ids.Normalize(serverUserId);
            var start = ToMilliseconds(since);
            if (!_runs.TryGetValue(user, out var run) || run.Since != start)
            {
                Interlocked.Increment(ref _builds);
                var now = playedNow();
                run = new Run(start, PlayedSnapshots.CatchUpList(playedSince(since), now, _snapshots.Known(user)));
                if (startIndex <= 0)
                {
                    _snapshots.Hold(user, now);
                }
                else
                {
                    _snapshots.Release(user);
                }

                _runs[user] = run;
            }

            var from = Math.Max(startIndex, 0);
            var ids = run.Ids.Skip(from).Take(limit).ToList();
            return (ids, from + ids.Count >= run.Ids.Count);
        }

        /// <summary>A page of the first import: its played ids are held when it starts, not when it resumes.</summary>
        public void FullImportPage(string serverUserId, int startIndex, Func<IReadOnlyCollection<string>> playedNow)
        {
            var user = Ids.Normalize(serverUserId);
            if (startIndex <= 0)
            {
                _snapshots.Hold(user, playedNow());
            }
        }

        /// <summary>The run completed: its played ids (when held) become the kept list.</summary>
        public void RunCompleted(string serverUserId)
        {
            var user = Ids.Normalize(serverUserId);
            _runs.TryRemove(user, out _);
            _snapshots.RunCompleted(user);
        }

        /// <summary>
        /// Walks played items newest first (date played) and keeps the ids played at or after
        /// <paramref name="since"/>. An item without a played date is skipped; the walk stops at the
        /// first real date older than the window, or at the end, whatever the server does with empty
        /// dates in its sort.
        /// </summary>
        /// <param name="readNewestFirst">(start, count): one page of (id, last played) in that order.</param>
        public static List<string> PlayedSince(Func<int, int, IReadOnlyList<KeyValuePair<string, DateTime?>>> readNewestFirst, DateTime since, int pageSize, CancellationToken cancellationToken = default)
        {
            var ids = new List<string>();
            for (var start = 0; ; start += pageSize)
            {
                var page = readNewestFirst(start, pageSize);
                foreach (var pair in page)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (pair.Value == null)
                    {
                        continue;
                    }

                    if (UtcTime.AsUtc(pair.Value.Value) < since)
                    {
                        return ids;
                    }

                    ids.Add(pair.Key);
                }

                if (page.Count < pageSize)
                {
                    return ids;
                }
            }
        }

        private static long ToMilliseconds(DateTime value) => value.Ticks / TimeSpan.TicksPerMillisecond;

        private sealed class Run
        {
            public Run(long since, List<string> ids)
            {
                Since = since;
                Ids = ids;
            }

            public long Since { get; }

            public List<string> Ids { get; }
        }
    }
}
