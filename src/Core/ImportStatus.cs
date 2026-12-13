// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Bingebase.MediaServers.Core
{
    /// <summary>How one import or catch-up run ended, kept on the link for the plugin page.</summary>
    public sealed class ImportSummary
    {
        public const string OutcomeCompleted = "completed";
        public const string OutcomeStopped = "stopped";
        public const string OutcomePaused = "paused";

        public string Outcome { get; set; } = OutcomeCompleted;

        public string? Reason { get; set; }

        /// <summary>A watch was added on Bingebase.</summary>
        public long Imported { get; set; }

        /// <summary>Already counted on Bingebase.</summary>
        public long Skipped { get; set; }

        /// <summary>Bingebase could not find the title.</summary>
        public long Unmatched { get; set; }

        /// <summary>Left out for having no ids: not identified by the media server, or refused by Bingebase.</summary>
        public long NoIds { get; set; }

        /// <summary>Episodes that have not aired yet.</summary>
        public long Unaired { get; set; }

        /// <summary>Items Bingebase failed on, one by one, after every retry.</summary>
        public long Failed { get; set; }

        public DateTime FinishedAtUtc { get; set; }

        public static ImportSummary? From(ImportRunResult result, DateTime nowUtc)
        {
            string outcome;
            switch (result.Outcome)
            {
                case ImportOutcome.Completed:
                    outcome = OutcomeCompleted;
                    break;
                case ImportOutcome.Paused:
                    outcome = OutcomePaused;
                    break;
                case ImportOutcome.Stopped:
                    outcome = OutcomeStopped;
                    break;
                default:
                    // Not linked (or the link was revoked during the run): the page says so from the link itself.
                    return null;
            }

            return new ImportSummary
            {
                Outcome = outcome,
                Reason = result.Reason,
                Imported = result.Imported,
                Skipped = result.Skipped,
                Unmatched = result.Unmatched,
                NoIds = result.ItemsNotSendable + result.Invalid,
                Unaired = result.Unaired,
                Failed = result.ItemsFailed,
                FinishedAtUtc = nowUtc,
            };
        }

        public ImportSummary Copy() => (ImportSummary)MemberwiseClone();

        internal Dictionary<string, object?> ToJson()
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["outcome"] = Outcome,
                ["reason"] = Reason,
                ["imported"] = Imported,
                ["skipped"] = Skipped,
                ["unmatched"] = Unmatched,
                ["no_ids"] = NoIds,
                ["unaired"] = Unaired,
                ["failed"] = Failed,
                ["finished_at"] = UtcTime.ToWire(FinishedAtUtc),
            };
        }

        internal static ImportSummary? FromJson(IDictionary<string, object?>? map)
        {
            if (map == null)
            {
                return null;
            }

            return new ImportSummary
            {
                Outcome = JsonRead.Str(map, "outcome") ?? OutcomeCompleted,
                Reason = JsonRead.Str(map, "reason"),
                Imported = JsonRead.Long(map, "imported") ?? 0,
                Skipped = JsonRead.Long(map, "skipped") ?? 0,
                Unmatched = JsonRead.Long(map, "unmatched") ?? 0,
                NoIds = JsonRead.Long(map, "no_ids") ?? 0,
                Unaired = JsonRead.Long(map, "unaired") ?? 0,
                Failed = JsonRead.Long(map, "failed") ?? 0,
                FinishedAtUtc = UtcTime.ParseWire(JsonRead.Str(map, "finished_at")) ?? DateTime.MinValue,
            };
        }
    }

    /// <summary>
    /// Runs imports for the host: one run per user at a time, in the background or from the scheduled
    /// task, and knows which runs are in flight (the page polls while one is). Plays still in the
    /// outbox go first: a queued stop then reaches Bingebase as the live play it was, instead of
    /// being covered by the import's watch of the same title and then skipped as a duplicate.
    /// </summary>
    public sealed class ImportCoordinator
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _starting = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Func<string, CancellationToken, Task<ImportRunResult>> _run;
        private readonly Func<CancellationToken, Task> _flush;
        private readonly LinkStore _links;
        private readonly IClock _clock;
        private readonly ICoreLogger _log;
        private readonly Func<bool> _isPaused;
        // When this coordinator was made, at the server's start: a run begun after it (a link made
        // since) was not cut off by a restart.
        private readonly DateTime _createdAtUtc;
        private int _resumed;

        /// <param name="fromBingebase">Two-way sync's check (<see cref="TwoWayService.IsOwnImportItem"/>): items it says came from Bingebase are not sent.</param>
        public ImportCoordinator(BingebaseApiClient api, LinkStore links, IImportSource source, Outbox outbox, OutboxSender sender, IClock? clock = null, ICoreLogger? log = null, RecentErrors? errors = null, Func<bool>? isPaused = null, Func<string, MediaItem, bool>? fromBingebase = null, TimeSpan? firstCatchUpWindow = null)
            : this(
                (user, ct) => new ImportRunner(api, links, source, outbox, clock, log, errors, fromBingebase: fromBingebase, firstCatchUpWindow: firstCatchUpWindow).RunAsync(user, ct),
                ct => sender.FlushAsync(true, ct),
                links,
                clock,
                log,
                isPaused)
        {
        }

        /// <summary>For tests: any run and flush.</summary>
        public ImportCoordinator(Func<string, CancellationToken, Task<ImportRunResult>> run, Func<CancellationToken, Task> flush, LinkStore links, IClock? clock = null, ICoreLogger? log = null, Func<bool>? isPaused = null)
        {
            _run = run;
            _flush = flush;
            _links = links;
            _clock = clock ?? SystemClock.Instance;
            _log = new RedactingLogger(log ?? NullCoreLogger.Instance);
            _isPaused = isPaused ?? (() => false);
            _createdAtUtc = _clock.UtcNow;
        }

        /// <summary>True from <see cref="Start"/> (or a scheduled run) until the run has ended.</summary>
        public bool IsRunning(string serverUserId)
        {
            var user = Ids.Normalize(serverUserId);
            lock (_starting)
            {
                if (_starting.ContainsKey(user))
                {
                    return true;
                }
            }

            return _gates.TryGetValue(user, out var gate) && gate.CurrentCount == 0;
        }

        /// <summary>Starts the import of one user in the background (send waiting plays first).</summary>
        public Task Start(string serverUserId)
        {
            var user = Ids.Normalize(serverUserId);
            lock (_starting)
            {
                _starting[user] = _starting.TryGetValue(user, out var n) ? n + 1 : 1;
            }

            return Task.Run(async () =>
            {
                try
                {
                    await _flush(CancellationToken.None).ConfigureAwait(false);
                    await RunAsync(user, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _log.Error("Bingebase import failed", e);
                }
                finally
                {
                    Done(user);
                }
            });
        }

        /// <summary>
        /// Once, after the server has started: starts the import in the background for every linked user
        /// whose run a restart cut off (a batch sent and not yet confirmed, or a run begun and not ended,
        /// before this start). A run begun since the start (a user linked in the meantime, whose first
        /// import is going) was not cut off: it is neither resumed nor reported.
        /// The scheduled catch-up would otherwise pick it up only at its next start (6 hours by default).
        /// The one-run-per-user guard holds: a run already going is not started twice. Later calls, and a
        /// call while sync is paused, start nothing (the scheduled catch-up then resumes the run).
        /// </summary>
        /// <returns>The users started.</returns>
        public IReadOnlyList<string> ResumeUnfinishedOnce()
        {
            if (Interlocked.Exchange(ref _resumed, 1) == 1 || _isPaused())
            {
                return Array.Empty<string>();
            }

            var users = new List<string>();
            foreach (var link in _links.Linked())
            {
                var unfinished = link.PendingBatchId != null || link.RunStartedAtUtc != null;
                if (unfinished && !(link.RunStartedAtUtc > _createdAtUtc))
                {
                    users.Add(link.ServerUserId);
                }
            }

            if (users.Count > 0)
            {
                _log.Info("Bingebase: the catch-up of " + users.Count + (users.Count == 1 ? " linked user" : " linked users") + " was cut off by a restart; it goes on now");
            }

            foreach (var user in users)
            {
                Start(user);
            }

            return users;
        }

        /// <summary>Runs one user's import now unless one is already running (then null).</summary>
        public async Task<ImportRunResult?> RunAsync(string serverUserId, CancellationToken cancellationToken)
        {
            if (_isPaused())
            {
                return null;
            }

            var user = Ids.Normalize(serverUserId);
            var gate = _gates.GetOrAdd(user, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            try
            {
                var result = await _run(user, cancellationToken).ConfigureAwait(false);
                var summary = ImportSummary.From(result, _clock.UtcNow);
                if (summary != null)
                {
                    _links.Update(user, l => l.LastImport = summary);
                }

                _log.Info("Bingebase import for server user " + user + ": " + result.Outcome
                    + (result.Reason != null ? " (" + result.Reason + ")" : string.Empty)
                    + ", " + result.ItemsSent + " items sent, " + result.Imported + " imported, " + result.Skipped + " already counted, "
                    + result.Unmatched + " not matched, " + (result.ItemsNotSendable + result.Invalid) + " without ids, " + result.ItemsFailed + " failed on the server"
                    + (result.ItemsFromBingebase > 0 ? ", " + result.ItemsFromBingebase + " marked by two-way sync not sent back" : string.Empty));
                return result;
            }
            finally
            {
                gate.Release();
            }
        }

        private void Done(string user)
        {
            lock (_starting)
            {
                if (_starting.TryGetValue(user, out var n) && n > 1)
                {
                    _starting[user] = n - 1;
                }
                else
                {
                    _starting.Remove(user);
                }
            }
        }
    }

    /// <summary>The one line the plugin page shows for a server user, in plain words.</summary>
    public static class LinkSummary
    {
        public static string Describe(LinkRecord? link, PairingStatus? pairing, bool importRunning, int waiting)
        {
            if (link == null || !link.IsLinked)
            {
                return DescribeNotLinked(link, pairing);
            }

            var text = "Linked to " + (string.IsNullOrEmpty(link.AccountDisplayName) ? "a Bingebase account" : link.AccountDisplayName) + ".";
            if (link.ServerPaused)
            {
                text += " Sending is paused on Bingebase: resume it there.";
            }
            else if (importRunning)
            {
                text += " Importing played items now.";
            }
            else if (link.LastImport != null)
            {
                text += " " + DescribeImport(link.LastImport);
            }
            else if (!link.FullImportDone)
            {
                text += " The import of played items starts shortly.";
            }

            if (waiting > 0)
            {
                text += " " + Count(waiting, "play", "plays") + " waiting to send.";
            }

            return text;
        }

        public static string DescribeImport(ImportSummary summary)
        {
            switch (summary.Outcome)
            {
                case ImportSummary.OutcomePaused:
                    return "The import is paused on Bingebase: resume it there and it continues.";
                case ImportSummary.OutcomeStopped:
                    return "The last import stopped" + (string.IsNullOrEmpty(summary.Reason) ? string.Empty : " (" + summary.Reason + ")")
                        + ". It is tried again within 6 hours, or press Send plays now.";
            }

            var parts = new List<string>();
            if (summary.Unmatched > 0)
            {
                parts.Add(summary.Unmatched.ToString(CultureInfo.InvariantCulture) + " not matched");
            }

            if (summary.NoIds > 0)
            {
                parts.Add(summary.NoIds.ToString(CultureInfo.InvariantCulture) + " skipped for having no ids (identify them in the library)");
            }

            if (summary.Skipped > 0)
            {
                parts.Add(summary.Skipped.ToString(CultureInfo.InvariantCulture) + " already on Bingebase");
            }

            if (summary.Unaired > 0)
            {
                parts.Add(summary.Unaired.ToString(CultureInfo.InvariantCulture) + " not aired yet");
            }

            if (summary.Failed > 0)
            {
                parts.Add(summary.Failed.ToString(CultureInfo.InvariantCulture) + " failed on Bingebase (press Send plays now to try again)");
            }

            if (summary.Imported == 0 && parts.Count == 0)
            {
                return "No played items to import.";
            }

            if (summary.Imported == 0)
            {
                // "Imported 0 plays, 2 already on Bingebase" reads like a failure; say what happened instead.
                return "No new plays to import: " + string.Join(", ", parts) + ".";
            }

            var text = "Imported " + Count(summary.Imported, "play", "plays");
            if (parts.Count > 0)
            {
                text += ", " + string.Join(", ", parts);
            }

            return text + ".";
        }

        private static string DescribeNotLinked(LinkRecord? link, PairingStatus? pairing)
        {
            switch (pairing?.State)
            {
                case PairingState.WaitingForApproval:
                    return "Not linked yet: enter the code below at Bingebase and allow it.";
                case PairingState.Denied:
                    return "Linking was declined on Bingebase. Press Link to try again.";
                case PairingState.Expired:
                    return "The code ran out before it was used. Press Link for a new one.";
                case PairingState.Failed:
                    return string.IsNullOrEmpty(pairing.Message) ? "Linking failed. Press Link to try again." : pairing.Message!;
            }

            if (link?.Problem == Wire.ErrorLinkRevoked)
            {
                return "Unlinked on Bingebase. Press Link to link again.";
            }

            if (!string.IsNullOrEmpty(link?.Problem))
            {
                return "Bingebase no longer accepts this link. Press Link to link again.";
            }

            return "Not linked.";
        }

        private static string Count(long n, string one, string many) => n.ToString(CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many);
    }
}
