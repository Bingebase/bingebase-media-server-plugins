// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Bingebase.MediaServers.Core
{
    /// <summary>
    /// The log lines that let an admin follow one play through the server log: captured, sent,
    /// waiting. They carry server ids, counts and UTC times only: never a title, a token or the
    /// Bingebase account's name. The host's logger adds the "Bingebase" source name.
    /// </summary>
    public static class LogLines
    {
        /// <summary>"captured stop movie item 12 for server user 0e9a... at 2026-12-11T18:43:37.000Z (95%)".</summary>
        public static string Captured(CapturedEvent captured, string serverUserId)
        {
            var text = "captured " + captured.Type + " " + captured.Item.MediaType + " item " + (captured.Item.ServerItemId ?? "?")
                + " for server user " + serverUserId + " at " + UtcTime.ToWire(captured.AtUtc);
            var percent = Percent(captured.PositionSeconds, captured.DurationSeconds);
            return percent == null ? text : text + " (" + percent.Value.ToString(CultureInfo.InvariantCulture) + "%)";
        }

        /// <summary>
        /// "sent 3 events for server user 0e9a...: 2 accepted, 1 duplicate, 0 ignored, 0 invalid".
        /// Each count names the server's reasons ("1 accepted (below_threshold)": taken, but no watch;
        /// "1 ignored (throttled)"). The server never answers
        /// "not found" per event (a title is matched later, in a job): that shows on the link status.
        /// </summary>
        public static string Sent(int sent, string serverUserId, IReadOnlyCollection<EventResult> results)
        {
            string Count(string status, string label)
            {
                var reasons = results.Where(r => r.Status == status && !string.IsNullOrEmpty(r.Reason))
                    .Select(r => r.Reason!).Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToList();
                return results.Count(r => r.Status == status).ToString(CultureInfo.InvariantCulture) + " " + label
                    + (reasons.Count > 0 ? " (" + string.Join(", ", reasons) + ")" : string.Empty);
            }

            return "sent " + sent + " " + Events(sent) + " for server user " + serverUserId + ": "
                + Count(Wire.StatusOk, "accepted") + ", "
                + Count(Wire.StatusDuplicate, "duplicate") + ", "
                + Count(Wire.StatusIgnored, "ignored") + ", "
                + Count(Wire.StatusInvalid, "invalid");
        }

        /// <summary>"4 events waiting (ServerError 503, next try in 2 min)".</summary>
        public static string Waiting(int waiting, string reason, TimeSpan nextTry)
        {
            return waiting + " " + Events(waiting) + " waiting (" + reason + ", next try in " + Duration(nextTry) + ")";
        }

        /// <summary>"heartbeat for server user 0e9a...: Success 200". Debug level only.</summary>
        public static string Heartbeat(string serverUserId, ApiResponse response)
        {
            return "heartbeat for server user " + serverUserId + ": " + Reason(response);
        }

        /// <summary>Why a request failed, without the server's free-text detail: outcome, HTTP status, error code.</summary>
        public static string Reason(ApiResponse response)
        {
            return response.Outcome + (response.StatusCode > 0 ? " " + response.StatusCode.ToString(CultureInfo.InvariantCulture) : string.Empty)
                + (response.ErrorCode != null ? " " + response.ErrorCode : string.Empty);
        }

        /// <summary>Whole percent watched, floored (94.9% is 94%), or null when the position or the runtime is unknown.</summary>
        public static int? Percent(long? positionSeconds, long? durationSeconds)
        {
            if (positionSeconds == null || durationSeconds == null || durationSeconds.Value <= 0 || positionSeconds.Value < 0)
            {
                return null;
            }

            return (int)Math.Min(100, positionSeconds.Value * 100 / durationSeconds.Value);
        }

        /// <summary>"45 s", "3 min", "2 h 5 min": rounded up to the second, the minute past 2 minutes.</summary>
        public static string Duration(TimeSpan span)
        {
            var seconds = (long)Math.Ceiling(Math.Max(0, span.TotalSeconds));
            if (seconds < 120)
            {
                return seconds + " s";
            }

            var minutes = (seconds + 59) / 60;
            if (minutes < 60)
            {
                return minutes + " min";
            }

            var hours = minutes / 60;
            var rest = minutes % 60;
            return hours + " h" + (rest > 0 ? " " + rest + " min" : string.Empty);
        }

        /// <summary>
        /// One line per two-way run, counts only (never a title):
        /// "two-way dry run for server user 0e9a...: 1200 watches read in 2 pages; would mark 40 movies and 300 episodes (352 items); 90 already played, 25 not in the library, 0 without ids".
        /// </summary>
        public static string TwoWayRun(string serverUserId, TwoWayRunResult result)
        {
            string name;
            switch (result.Kind)
            {
                case TwoWayRunKind.DryRun: name = "two-way dry run"; break;
                case TwoWayRunKind.Apply: name = "two-way first sync"; break;
                default: name = "two-way sync"; break;
            }

            var head = name + " for server user " + serverUserId + ": ";
            switch (result.Outcome)
            {
                case TwoWayRunOutcome.Blocked:
                    return head + (result.State ?? "blocked") + "; nothing applied";
                case TwoWayRunOutcome.Off:
                    return head + "not available for this account (404); nothing applied";
                case TwoWayRunOutcome.NotLinked:
                    return head + "not linked; stopped";
                case TwoWayRunOutcome.Cancelled:
                    return head + "cancelled after " + Counts(result, false);
                case TwoWayRunOutcome.Stopped:
                    return head + "stopped (" + (result.Problem ?? "?") + ") after " + Counts(result, false);
            }

            return head + Counts(result, result.Kind == TwoWayRunKind.DryRun) + (result.Kind == TwoWayRunKind.DryRun ? string.Empty : "; cursor saved") + Timing(result);
        }

        /// <summary>"; 41200 ms in all (90 ms finding the items by look-up, 40000 ms pausing between batches)".</summary>
        private static string Timing(TwoWayRunResult result)
        {
            if (result.Pages == 0)
            {
                return string.Empty;
            }

            return "; " + result.ElapsedMs.ToString(CultureInfo.InvariantCulture) + " ms in all ("
                + result.MatchMs.ToString(CultureInfo.InvariantCulture) + " ms finding the items"
                + (result.LookUps == 0 ? string.Empty : result.LookUps == result.Pages ? " by look-up" : " (" + result.LookUps.ToString(CultureInfo.InvariantCulture) + " pages by look-up)")
                + ", " + result.PausedMs.ToString(CultureInfo.InvariantCulture) + " ms pausing between batches)";
        }

        /// <summary>"two-way undo for server user 0e9a...: 40 items marked unplayed again, 2 left as they were, 0 failed".</summary>
        public static string TwoWayUndo(string serverUserId, TwoWayUndoResult result)
        {
            return "two-way undo for server user " + serverUserId + ": " + result.Unmarked + (result.Unmarked == 1 ? " item" : " items") + " marked unplayed again, "
                + result.Left + " left as they were, " + result.Failed + " failed" + (result.Cancelled ? " (cancelled)" : string.Empty)
                + (result.ScanTooLong ? " (stopped: the library scan did not finish; Undo stays offered)" : string.Empty);
        }

        /// <summary>"two-way: dropped the echo of an own write for server user 0e9a... item 12". Debug level.</summary>
        public static string OwnWriteEcho(string serverUserId, string itemId)
        {
            return "two-way: dropped the echo of an own write for server user " + serverUserId + " item " + itemId;
        }

        private static string Counts(TwoWayRunResult result, bool dry)
        {
            var c = result.Counts;
            return c.Read + " " + (c.Read == 1 ? "watch" : "watches") + " read in " + result.Pages + " " + (result.Pages == 1 ? "page" : "pages") + "; "
                + (dry ? "would mark " : "marked ") + c.Movies + " " + (c.Movies == 1 ? "movie" : "movies") + " and " + c.Episodes + " " + (c.Episodes == 1 ? "episode" : "episodes")
                + " (" + c.Items + " " + (c.Items == 1 ? "item" : "items") + "); " + c.AlreadyPlayed + " already played, " + c.NotInLibrary + " not in the library ("
                + c.NotInLibraryEpisodes + " " + (c.NotInLibraryEpisodes == 1 ? "episode" : "episodes") + ", " + c.SeriesMismatch + " under a series with other ids), "
                + c.Unusable + " without ids" + (dry ? string.Empty : ", " + c.DatesMoved + " " + (c.DatesMoved == 1 ? "date" : "dates") + " moved to a later watch, " + c.Failed + " failed");
        }

        private static string Events(int n) => n == 1 ? "event" : "events";
    }
}
