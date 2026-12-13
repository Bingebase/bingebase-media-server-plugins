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

        private static string Events(int n) => n == 1 ? "event" : "events";
    }
}
