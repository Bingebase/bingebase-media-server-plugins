// Bingebase media server plugins. GPL-3.0-only.
#pragma warning disable IDE1006 // The pages read camelCase names; both hosts serialize these as written.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace Bingebase.MediaServers.Core
{
    /// <summary>
    /// The "Two-way sync" block of one server user on the plugin page, words included, so the
    /// Jellyfin and the Emby page say the same. Times go out in UTC; the page shows them in the
    /// browser's own time.
    /// </summary>
    public sealed class TwoWayView
    {
        /// <summary>Apply or Undo waits while the server scans its libraries.</summary>
        public const string ScanWaitText = "Waiting for the library scan to finish.";

        /// <summary>False: the page shows nothing about two-way sync (the server answered off / 404, or it never said).</summary>
        public bool visible { get; set; }

        /// <summary>The switch can be used (linked, and the server offers two-way sync to the account).</summary>
        public bool switchShown { get; set; }

        public bool enabled { get; set; }

        /// <summary>ok, needs_pro, not_allowed or off.</summary>
        public string state { get; set; } = Wire.TwoWayOff;

        public string phase { get; set; } = TwoWayPhase.Off;

        /// <summary>needs_pro / not_allowed: one plain line, with the server's link when it gave one.</summary>
        public string? stateText { get; set; }

        public string? stateUrl { get; set; }

        public string? stateUrlText { get; set; }

        /// <summary>What is happening now (dry run, its result, applying, on).</summary>
        public string? statusText { get; set; }

        /// <summary>A few of the items the dry run would mark, by the library's own names.</summary>
        public string[] sample { get; set; } = Array.Empty<string>();

        public bool canApply { get; set; }

        public bool canCancel { get; set; }

        /// <summary>A run is going on: the page asks again every few seconds.</summary>
        public bool busy { get; set; }

        public string? lastSyncAt { get; set; }

        public string? lastSyncText { get; set; }

        public bool canUndo { get; set; }

        public string? undoUntil { get; set; }

        public string? undoText { get; set; }

        /// <summary>The result of Undo, once it ran.</summary>
        public string? undoResult { get; set; }

        public string? problem { get; set; }

        public const string SwitchLabel = "Mark Bingebase watches as played here";
        public const string SwitchHelp = "Items this user watched on Bingebase are marked played for them on this server, and leave Continue Watching. Bingebase never marks anything unplayed here; only \"Undo the first sync\" does, for its own marks. Plays still go to Bingebase as before.";
        public const string NeedsProText = "Two-way sync needs Bingebase PRO.";
        public const string NotAllowedText = "Allow it on Bingebase first.";

        public static TwoWayView Describe(TwoWayService service, LinkRecord? link, string serverUserId, DateTime nowUtc)
        {
            var user = Ids.Normalize(serverUserId);
            var rec = service.Store.Get(user);
            var view = new TwoWayView();
            var linked = link != null && link.IsLinked;
            var state = linked ? link!.TwoWay : Wire.TwoWayOff;
            var running = service.RunningKind(user);
            var undoAvailable = service.UndoAvailable(rec);

            view.state = state;
            view.enabled = rec.Enabled && linked;
            view.phase = rec.Phase;
            view.switchShown = linked && state != Wire.TwoWayOff;
            view.busy = running != null;

            if (undoAvailable && running != TwoWayRunKind.Undo)
            {
                view.canUndo = true;
                var until = service.UndoUntil(rec);
                view.undoUntil = until.HasValue ? UtcTime.ToWire(until.Value) : null;
                var n = service.UndoCount(rec);
                view.undoText = "Undo marks the " + Count(n, "item", "items") + " of the first sync unplayed again, unless they were played or changed since.";
            }
            else if (running == TwoWayRunKind.Undo)
            {
                view.undoText = service.IsWaitingForScan(serverUserId) ? ScanWaitText : "Undoing the first sync.";
            }
            else if (rec.UndoneAtUtc != null && rec.ReconcileRunId != null)
            {
                view.undoResult = "The first sync was undone: " + Count(rec.UndoUnmarked, "item", "items") + " marked unplayed again"
                    + (rec.UndoLeft > 0 ? ", " + Count(rec.UndoLeft, "item", "items") + (rec.UndoLeft == 1 ? " left as it was because it changed since." : " left as they were because they changed since.") : ".");
            }

            view.visible = view.switchShown || view.canUndo || running == TwoWayRunKind.Undo;
            if (!view.switchShown)
            {
                return view;
            }

            if (state == Wire.TwoWayNeedsPro)
            {
                view.stateText = NeedsProText;
                // The heartbeat's link first; GET /changes is the fallback. Without either the line shows without a link.
                view.stateUrl = link!.TwoWayUrl ?? rec.ProUrl;
                view.stateUrlText = view.stateUrl != null ? "About Bingebase PRO" : null;
            }
            else if (state == Wire.TwoWayNotAllowed)
            {
                view.stateText = NotAllowedText;
                view.stateUrl = link!.TwoWayUrl ?? rec.AllowUrl;
                view.stateUrlText = view.stateUrl != null ? "Open the setting on Bingebase" : null;
            }

            if (!view.enabled)
            {
                return view;
            }

            var blocked = state != Wire.TwoWayOk;
            switch (rec.Phase)
            {
                case TwoWayPhase.DryRun:
                    view.statusText = running == TwoWayRunKind.DryRun
                        ? "Comparing what this user watched on Bingebase with this library. Nothing is changed yet."
                        : blocked ? "The comparison with Bingebase starts once Bingebase allows it." : "The comparison with Bingebase starts shortly.";
                    view.canCancel = true;
                    break;
                case TwoWayPhase.AwaitingApply:
                    view.statusText = DryRunText(rec.DryRun ?? new TwoWayCounts());
                    view.sample = rec.DryRunSample.ToArray();
                    view.canApply = !blocked;
                    view.canCancel = true;
                    break;
                case TwoWayPhase.Applying:
                    var done = rec.Applied?.Titles ?? 0;
                    var total = rec.DryRun?.Titles ?? 0;
                    view.statusText = running == TwoWayRunKind.Apply && service.IsWaitingForScan(serverUserId)
                        ? ScanWaitText + " Marked played so far: " + done.ToString(CultureInfo.InvariantCulture) + "."
                        : running == TwoWayRunKind.Apply
                        ? "Marking items played: " + done.ToString(CultureInfo.InvariantCulture) + (total > 0 ? " of about " + total.ToString(CultureInfo.InvariantCulture) : string.Empty) + " so far."
                        : blocked
                            ? "Marked played so far: " + done.ToString(CultureInfo.InvariantCulture) + ". The rest waits until Bingebase allows it again."
                            : "Marking items played: " + done.ToString(CultureInfo.InvariantCulture) + " so far. It goes on by itself.";
                    break;
                case TwoWayPhase.Live:
                    view.statusText = blocked
                        ? "Paused. Nothing is marked here until Bingebase allows it again."
                        : "On. New watches on Bingebase are marked played here within a few minutes.";
                    break;
            }

            if (rec.LastSyncAtUtc != null && rec.LastSync != null)
            {
                view.lastSyncAt = UtcTime.ToWire(rec.LastSyncAtUtc.Value);
                view.lastSyncText = SyncText(rec.LastSync);
            }

            if (!string.IsNullOrEmpty(rec.Problem) && !blocked)
            {
                view.problem = "Two-way sync stopped for now (" + rec.Problem + "). It is tried again by itself.";
            }

            return view;
        }

        /// <summary>"12 items are watched on Bingebase but not marked here: 4 movies and 8 episodes. 3 watched titles are not in this library. Nothing changes until Apply."</summary>
        public static string DryRunText(TwoWayCounts c)
        {
            var notHere = NotHereText(c);
            if (c.Titles == 0)
            {
                return "Nothing to mark: everything watched on Bingebase that this library holds is already played here." + notHere
                    + " Press Apply to keep new watches in sync.";
            }

            return Count(c.Titles, "item is", "items are") + " watched on Bingebase but not marked here: "
                + Count(c.Movies, "movie", "movies") + " and " + Count(c.Episodes, "episode", "episodes") + "." + notHere
                + " Nothing changes until Apply is pressed.";
        }

        /// <summary>"3 marked played, 1 already played, 1 not in this library." or "nothing new."</summary>
        public static string SyncText(TwoWayCounts c)
        {
            var parts = new List<string>();
            if (c.Titles > 0)
            {
                parts.Add(c.Titles.ToString(CultureInfo.InvariantCulture) + " marked played");
            }

            if (c.AlreadyPlayed > 0)
            {
                parts.Add(c.AlreadyPlayed.ToString(CultureInfo.InvariantCulture) + " already played");
            }

            if (c.NotInLibrary > 0)
            {
                parts.Add(c.NotInLibrary.ToString(CultureInfo.InvariantCulture) + " not in this library"
                    + (c.NotInLibraryEpisodes > 0 ? " (" + Count(c.NotInLibraryEpisodes, "episode", "episodes") + ")" : string.Empty));
            }

            if (c.SeriesMismatch > 0)
            {
                parts.Add(Count(c.SeriesMismatch, "episode", "episodes") + " held here under a series with other ids");
            }

            if (c.DatesMoved > 0)
            {
                parts.Add(Count(c.DatesMoved, "date", "dates") + " moved to a later watch");
            }

            if (c.Failed > 0)
            {
                parts.Add(c.Failed.ToString(CultureInfo.InvariantCulture) + " could not be marked");
            }

            return parts.Count == 0 ? "nothing new." : string.Join(", ", parts) + ".";
        }

        /// <summary>
        /// " 25 watched titles are not in this library (20 of them episodes). 3 of those episodes are held
        /// here under a series whose ids differ from Bingebase's: check that series' TMDB or TVDB id."
        /// Counts only, never names.
        /// </summary>
        public static string NotHereText(TwoWayCounts c)
        {
            if (c.NotInLibrary <= 0)
            {
                return string.Empty;
            }

            var text = " " + Count(c.NotInLibrary, "watched title is", "watched titles are") + " not in this library";
            if (c.NotInLibraryEpisodes > 0)
            {
                text += c.NotInLibraryEpisodes == c.NotInLibrary
                    ? (c.NotInLibrary == 1 ? " (an episode)" : " (all episodes)")
                    : " (" + c.NotInLibraryEpisodes.ToString(CultureInfo.InvariantCulture) + " of them " + (c.NotInLibraryEpisodes == 1 ? "an episode" : "episodes") + ")";
            }

            text += ".";
            if (c.SeriesMismatch > 0)
            {
                text += " " + (c.SeriesMismatch == 1
                    ? "1 of those episodes is held here under a series whose ids differ from Bingebase's"
                    : c.SeriesMismatch.ToString(CultureInfo.InvariantCulture) + " of those episodes are held here under a series whose ids differ from Bingebase's")
                    + ": check that series' TMDB or TVDB id.";
            }

            return text;
        }

        private static string Count(long n, string one, string many) => n.ToString(CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many);
    }
}
