// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Bingebase.MediaServers.Core
{
    /// <summary>One page of a user's played movies and episodes, read by the host.</summary>
    public sealed class ImportPage
    {
        public ImportPage(IReadOnlyList<MediaItem> items, int read, bool isLast)
        {
            Items = items;
            Read = read;
            IsLast = isLast;
        }

        public IReadOnlyList<MediaItem> Items { get; }

        /// <summary>How many library items this page consumed (the cursor moves by this, sendable or not).</summary>
        public int Read { get; }

        public bool IsLast { get; }
    }

    /// <summary>The host's library: played movies and episodes of one user in a stable order.</summary>
    public interface IImportSource
    {
        /// <param name="savedSinceUtc">Null: the whole library (first import). Else only items whose user data changed after it (catch-up).</param>
        Task<ImportPage> ReadPlayedAsync(string serverUserId, DateTime? savedSinceUtc, int startIndex, int limit, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Optional, on an <see cref="IImportSource"/>: told when a user's import run completed (the server
    /// has every batch of it), so the source can keep what that run covered.
    /// </summary>
    public interface IImportRunEvents
    {
        void RunCompleted(string serverUserId);
    }

    public enum ImportOutcome
    {
        Completed,
        NotLinked,
        Paused,
        Stopped,
    }

    public sealed class ImportRunResult
    {
        public ImportOutcome Outcome { get; set; }

        public string? Reason { get; set; }

        public int BatchesSent { get; set; }

        public int ItemsSent { get; set; }

        public int ItemsNotSendable { get; set; }

        /// <summary>Played items exactly as two-way sync left them: their play came from Bingebase, not sent back.</summary>
        public int ItemsFromBingebase { get; set; }

        /// <summary>Items skipped because the server failed on each of them on its own (contract 7.2).</summary>
        public int ItemsFailed { get; set; }

        public long Imported { get; set; }

        /// <summary>Already counted on Bingebase (server count "skipped").</summary>
        public long Skipped { get; set; }

        public long Unmatched { get; set; }

        /// <summary>Refused by the server (count "invalid", such as ids_missing).</summary>
        public long Invalid { get; set; }

        /// <summary>Episodes that have not aired yet (count "unaired"): an import never marks one.</summary>
        public long Unaired { get; set; }
    }

    /// <summary>
    /// The library import (contract section 7): the full library on first link, then catch-up runs
    /// for items saved since the last completed run. Batches of at most 500, one in flight per
    /// link: post, poll its status every 5 seconds or slower until it is terminal, then the next. The cursor and the
    /// in-flight batch are saved before each send, so a restart resumes where it stopped.
    ///
    /// Cursor (our own, echoed by the server): "full|offset" or "since|time|offset".
    /// </summary>
    public sealed class ImportRunner
    {
        /// <summary>Catch-up reads items saved since the last run's start minus this overlap (resending is harmless).</summary>
        public static readonly TimeSpan CatchUpOverlap = TimeSpan.FromHours(1);

        private const int MaxTransientRetries = 4;
        /// <summary>How often a batch the server does not know (404 unknown_batch) is sent again under a new id.</summary>
        private const int MaxUnknownBatchResends = 2;

        private readonly BingebaseApiClient _api;
        private readonly LinkStore _links;
        private readonly Outbox? _outbox;
        private readonly IImportSource _source;
        private readonly IClock _clock;
        private readonly ICoreLogger _log;
        private readonly RecentErrors? _errors;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly int _batchSize;
        private readonly int _maxBodyBytes;
        private readonly Func<string, MediaItem, bool>? _fromBingebase;
        private readonly TimeSpan? _firstCatchUpWindow;

        public ImportRunner(
            BingebaseApiClient api,
            LinkStore links,
            IImportSource source,
            Outbox? outbox = null,
            IClock? clock = null,
            ICoreLogger? log = null,
            RecentErrors? errors = null,
            Func<TimeSpan, CancellationToken, Task>? delay = null,
            int batchSize = Wire.MaxImportItems,
            int maxBodyBytes = Wire.MaxImportBodyBytes,
            Func<string, MediaItem, bool>? fromBingebase = null,
            TimeSpan? firstCatchUpWindow = null)
        {
            _maxBodyBytes = maxBodyBytes;
            _firstCatchUpWindow = firstCatchUpWindow;
            _fromBingebase = fromBingebase;
            _api = api;
            _links = links;
            _source = source;
            _outbox = outbox;
            _clock = clock ?? SystemClock.Instance;
            _log = new RedactingLogger(log ?? NullCoreLogger.Instance);
            _errors = errors;
            _delay = delay ?? Task.Delay;
            _batchSize = Math.Max(1, Math.Min(batchSize, Wire.MaxImportItems));
        }

        public async Task<ImportRunResult> RunAsync(string serverUserId, CancellationToken cancellationToken)
        {
            var user = Ids.Normalize(serverUserId);
            var result = new ImportRunResult();
            var link = _links.Get(user);
            if (link == null || !link.IsLinked)
            {
                result.Outcome = ImportOutcome.NotLinked;
                return result;
            }

            if (_links.UpdateRequired != null)
            {
                return Stop(result, "update required");
            }

            if (link.PendingBatchId != null)
            {
                var resolved = await ResolvePendingAsync(user, link, result, cancellationToken).ConfigureAwait(false);
                if (resolved != null)
                {
                    return resolved;
                }

                link = _links.Get(user)!;
                if (link.RunStartedAtUtc == null)
                {
                    // The pending batch was the final one: that run is complete.
                    result.Outcome = ImportOutcome.Completed;
                    return result;
                }
            }

            var cursor = Cursor.Parse(link.ImportCursor);
            if (cursor == null || link.RunStartedAtUtc == null)
            {
                var since = link.FullImportDone && link.LastCompletedRunStartedAtUtc.HasValue
                    ? link.LastCompletedRunStartedAtUtc.Value - CatchUpOverlap
                    : (DateTime?)null;
                if (link.FullImportDone && since == null)
                {
                    since = _clock.UtcNow - TimeSpan.FromDays(1);
                }

                if (link.FullImportDone && !link.CatchUpWidened && _firstCatchUpWindow.HasValue)
                {
                    // Once, the first catch-up after an upgrade reads a wider window: it recovers what an
                    // earlier version's catch-up missed. Items the server has already are counted, not added.
                    var wide = _clock.UtcNow - _firstCatchUpWindow.Value;
                    if (since == null || wide < since.Value)
                    {
                        since = wide;
                    }
                }

                cursor = new Cursor(since, 0);
                var started = _clock.UtcNow;
                _links.Update(user, l =>
                {
                    l.RunStartedAtUtc = started;
                    l.ImportCursor = cursor.ToString();
                    // Set when the run starts: a restart resumes this run's cursor, which keeps the wide window.
                    l.CatchUpWidened = true;
                });
            }

            var size = _batchSize;
            var run = new RunState();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = await _source.ReadPlayedAsync(user, cursor.Since, cursor.Offset, size, cancellationToken).ConfigureAwait(false);
                var items = new List<ItemDescriptor>();
                foreach (var raw in page.Items)
                {
                    if (_fromBingebase != null && _fromBingebase(user, raw))
                    {
                        // Marked by two-way sync and untouched since: sending it would echo Bingebase's own watch back.
                        result.ItemsFromBingebase++;
                        continue;
                    }

                    var mapped = ItemMapper.Map(raw);
                    if (mapped == null)
                    {
                        result.ItemsNotSendable++;
                    }
                    else
                    {
                        items.Add(mapped);
                    }
                }

                var next = new Cursor(cursor.Since, cursor.Offset + Math.Max(page.Read, 0));
                var final = page.IsLast || page.Read <= 0;

                // A catch-up that found nothing sends nothing. The first import always ends with a
                // final batch (possibly empty), so the server records that it completed.
                var skip = items.Count == 0 && (!final || (cursor.Since.HasValue && result.BatchesSent == 0));
                if (skip)
                {
                    if (final)
                    {
                        CompleteRun(user);
                        result.Outcome = ImportOutcome.Completed;
                        return result;
                    }

                    _links.Update(user, l => l.ImportCursor = next.ToString());
                    cursor = next;
                    continue;
                }

                var batchId = Guid.NewGuid().ToString("D");
                if (Wire.BodyBytes(Wire.ImportRequest(batchId, next.ToString(), final, items)) > _maxBodyBytes)
                {
                    if (size > 1)
                    {
                        // Over the 2 MiB import limit: the same items again in smaller batches.
                        size = Math.Max(1, size / 2);
                        continue;
                    }

                    _log.Warn("Bingebase import: one item is over the server's size limit on its own; skipped");
                    _links.Update(user, l => l.ImportCursor = next.ToString());
                    cursor = next;
                    continue;
                }

                _links.Update(user, l =>
                {
                    l.PendingBatchId = batchId;
                    l.PendingCursor = next.ToString();
                    l.PendingFinal = final;
                });

                var (split, sent) = await SendBatchAsync(user, batchId, next.ToString(), final, items, result, run, cancellationToken).ConfigureAwait(false);
                if (sent != null)
                {
                    return sent;
                }

                if (split && items.Count > 1)
                {
                    // 413, or a batch that failed on the server again after its one resend: the same
                    // items again in batches of half the size, from the same cursor.
                    size = Math.Max(1, Math.Min(size, items.Count) / 2);
                    _links.Update(user, l =>
                    {
                        l.PendingBatchId = null;
                        l.PendingCursor = null;
                        l.PendingFinal = false;
                    });
                    continue;
                }

                if (split)
                {
                    _log.Warn("Bingebase import: one item could not be imported on its own (" + (run.LastSplitReason ?? "413") + "); skipped");
                }

                result.BatchesSent++;
                result.ItemsSent += items.Count;
                CommitPending(user);
                if (final)
                {
                    result.Outcome = ImportOutcome.Completed;
                    _log.Info("Bingebase import for server user " + user + ": done, " + result.ItemsSent + " items in " + result.BatchesSent + " batches");
                    return result;
                }

                cursor = next;
            }
        }

        /// <summary>
        /// State of one run across its batches. Contract 7.2: a failed batch is sent again under a new
        /// batch_id once; when that fails too, its items go in halves, and every further failure halves
        /// again (no more resends), down to single items; a single item that fails is skipped.
        /// </summary>
        private sealed class RunState
        {
            public bool SplitOnFailure { get; set; }

            public string? LastSplitReason { get; set; }
        }

        /// <returns>(false, null) when the batch is done (or dropped as invalid); (true, null) when its items must go in smaller batches (413, or failed twice); else the run's result.</returns>
        private async Task<(bool Split, ImportRunResult? Stop)> SendBatchAsync(string user, string batchId, string cursor, bool final, IReadOnlyList<ItemDescriptor> items, ImportRunResult result, RunState run, CancellationToken cancellationToken)
        {
            var transient = 0;
            var unknownResends = 0;
            var resent = false;
            while (true)
            {
                var token = _links.TokenFor(user);
                if (token == null)
                {
                    result.Outcome = ImportOutcome.NotLinked;
                    return (false, result);
                }

                var response = await _api.PostImportBatchAsync(token, batchId, cursor, final, items, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccess)
                {
                    var (status, stop) = await WaitForBatchAsync(user, batchId, result, cancellationToken).ConfigureAwait(false);
                    if (stop != null)
                    {
                        return (false, stop);
                    }

                    if (status != null && status.Cancelled)
                    {
                        if (status.Reason == Wire.ErrorLinkRevoked)
                        {
                            if (_links.MarkUnauthorized(user, Wire.ErrorLinkRevoked, token))
                            {
                                _outbox?.DropUser(user);
                            }

                            result.Outcome = ImportOutcome.NotLinked;
                            result.Reason = Wire.ErrorLinkRevoked;
                            return (false, result);
                        }

                        // Paused on the website: the next run sends these items under a new batch id.
                        result.Outcome = ImportOutcome.Paused;
                        result.Reason = "paused on the website";
                        return (false, result);
                    }

                    if (status == null)
                    {
                        // unknown_batch: never taken or gone. The same items under a new batch id.
                        if (++unknownResends > MaxUnknownBatchResends)
                        {
                            return (false, Stop(result, "the server lost a batch"));
                        }

                        batchId = Renamed(user);
                        continue;
                    }

                    if (status.Done)
                    {
                        Count(result, status);
                        return (false, null);
                    }

                    // failed (retries_exhausted), or terminal in a state this plugin does not know.
                    _errors?.Add("import", "batch " + status.State + " (" + (status.Reason ?? "no reason") + ")");
                    if (!resent && !run.SplitOnFailure)
                    {
                        resent = true;
                        batchId = Renamed(user);
                        continue;
                    }

                    run.SplitOnFailure = true;
                    run.LastSplitReason = "the server could not process it";
                    if (items.Count == 1)
                    {
                        result.ItemsFailed++;
                    }

                    return (true, null);
                }

                if (response.Outcome == ApiOutcome.Conflict)
                {
                    switch (response.ErrorCode)
                    {
                        case Wire.ErrorImportInProgress:
                            var other = JsonRead.Str(response.Body, "batch_id");
                            if (other == null || other == batchId)
                            {
                                await _delay(Wire.ImportPollInterval, cancellationToken).ConfigureAwait(false);
                                continue;
                            }

                            var (_, stopOther) = await WaitForBatchAsync(user, other, result, cancellationToken).ConfigureAwait(false);
                            if (stopOther != null)
                            {
                                return (false, stopOther);
                            }

                            continue;
                        case Wire.ErrorBatchConflict:
                            batchId = Guid.NewGuid().ToString("D");
                            var fresh = batchId;
                            _links.Update(user, l => l.PendingBatchId = fresh);
                            continue;
                        case Wire.ErrorConnectionPaused:
                            result.Outcome = ImportOutcome.Paused;
                            result.Reason = "paused on the website";
                            return (false, result);
                        default:
                            return (false, Stop(result, "conflict " + (response.ErrorCode ?? "?")));
                    }
                }

                var stopped = await HandleFailureAsync(user, token, response, "import", () => ++transient, result, cancellationToken).ConfigureAwait(false);
                if (stopped == FailureStep.Retry)
                {
                    continue;
                }

                if (stopped == FailureStep.Drop)
                {
                    // 422: the batch is malformed in the server's eyes. Logged without titles; the run goes on past it.
                    _log.Warn("Bingebase import: the server refused a batch of " + items.Count + " items (" + (response.ErrorCode ?? "422") + "); skipped");
                    return (false, null);
                }

                if (stopped == FailureStep.Split)
                {
                    run.LastSplitReason = "413";
                    return (true, null);
                }

                return (false, result);
            }
        }

        private string Renamed(string user)
        {
            var batchId = Guid.NewGuid().ToString("D");
            _links.Update(user, l => l.PendingBatchId = batchId);
            return batchId;
        }

        /// <summary>Polls a batch until it is terminal. Returns (status, null) or (null, the run's result when it must stop).</summary>
        private async Task<(ImportBatchStatus? Status, ImportRunResult? Stop)> WaitForBatchAsync(string user, string batchId, ImportRunResult result, CancellationToken cancellationToken)
        {
            var transient = 0;
            while (true)
            {
                await _delay(Wire.ImportPollInterval, cancellationToken).ConfigureAwait(false);
                var token = _links.TokenFor(user);
                if (token == null)
                {
                    result.Outcome = ImportOutcome.NotLinked;
                    return (null, result);
                }

                var (response, status) = await _api.GetImportBatchAsync(token, batchId, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccess && status != null)
                {
                    if (status.IsTerminal)
                    {
                        return (status, null);
                    }

                    continue;
                }

                if (response.Outcome == ApiOutcome.UnknownBatch)
                {
                    return (null, null);
                }

                var step = await HandleFailureAsync(user, token, response, "import status", () => ++transient, result, cancellationToken).ConfigureAwait(false);
                if (step == FailureStep.Retry)
                {
                    continue;
                }

                return (null, step == FailureStep.Stop ? result : Stop(result, "batch status refused"));
            }
        }

        private enum FailureStep
        {
            Retry,
            Drop,
            Split,
            Stop,
        }

        private async Task<FailureStep> HandleFailureAsync(string user, string token, ApiResponse response, string area, Func<int> nextTransient, ImportRunResult result, CancellationToken cancellationToken)
        {
            _errors?.Add(area, response.Describe());
            switch (Wire.Decide(response.Outcome))
            {
                case RetryAction.Unlink:
                    if (_links.MarkUnauthorized(user, response.ErrorCode, token))
                    {
                        _outbox?.DropUser(user);
                    }

                    result.Outcome = ImportOutcome.NotLinked;
                    result.Reason = response.ErrorCode;
                    return FailureStep.Stop;
                case RetryAction.StopUpdateRequired:
                    _links.SetUpdateRequired(Wire.ErrorUnsupportedContract);
                    Stop(result, "update required");
                    return FailureStep.Stop;
                case RetryAction.BackOffHours:
                    Stop(result, "the feature is off on the server");
                    return FailureStep.Stop;
                case RetryAction.WaitRetryAfter:
                    var wait = response.RetryAfter ?? TimeSpan.FromSeconds(30);
                    if (wait > TimeSpan.FromMinutes(10))
                    {
                        Stop(result, "rate limited");
                        return FailureStep.Stop;
                    }

                    await _delay(wait, cancellationToken).ConfigureAwait(false);
                    return FailureStep.Retry;
                case RetryAction.Drop:
                    return FailureStep.Drop;
                case RetryAction.Split:
                    return FailureStep.Split;
                default:
                    var attempt = nextTransient();
                    if (attempt > MaxTransientRetries)
                    {
                        Stop(result, response.Describe());
                        return FailureStep.Stop;
                    }

                    await _delay(TimeSpan.FromSeconds(5 * attempt * attempt), cancellationToken).ConfigureAwait(false);
                    return FailureStep.Retry;
            }
        }

        /// <returns>Null to go on with the run; else the run's result.</returns>
        private async Task<ImportRunResult?> ResolvePendingAsync(string user, LinkRecord link, ImportRunResult result, CancellationToken cancellationToken)
        {
            var (status, stop) = await WaitForBatchAsync(user, link.PendingBatchId!, result, cancellationToken).ConfigureAwait(false);
            if (stop != null)
            {
                return stop;
            }

            if (status != null && status.Done)
            {
                Count(result, status);
                CommitPending(user);
            }
            else
            {
                // Never taken or not ours (unknown_batch), given up (failed) or stopped (cancelled): read the same page again.
                _links.Update(user, l =>
                {
                    l.PendingBatchId = null;
                    l.PendingCursor = null;
                    l.PendingFinal = false;
                });
            }

            return null;
        }

        private void CommitPending(string user)
        {
            var now = _clock.UtcNow;
            var final = false;
            _links.Update(user, l =>
            {
                final = l.PendingFinal;
                l.ImportCursor = l.PendingCursor ?? l.ImportCursor;
                l.PendingBatchId = null;
                l.PendingCursor = null;
                l.PendingFinal = false;
                l.LastImportAtUtc = now;
                if (final)
                {
                    l.FullImportDone = true;
                    l.LastCompletedRunStartedAtUtc = l.RunStartedAtUtc ?? now;
                    l.RunStartedAtUtc = null;
                    l.ImportCursor = null;
                }
            });
            if (final)
            {
                RunCompleted(user);
            }
        }

        private void CompleteRun(string user)
        {
            var now = _clock.UtcNow;
            _links.Update(user, l =>
            {
                l.FullImportDone = true;
                l.LastCompletedRunStartedAtUtc = l.RunStartedAtUtc ?? now;
                l.RunStartedAtUtc = null;
                l.ImportCursor = null;
            });
            RunCompleted(user);
        }

        private void RunCompleted(string user)
        {
            if (_source is IImportRunEvents events)
            {
                try
                {
                    events.RunCompleted(user);
                }
                catch (Exception e)
                {
                    _log.Error("Bingebase import: the library source failed after a completed run", e);
                }
            }
        }

        private static void Count(ImportRunResult result, ImportBatchStatus status)
        {
            result.Imported += status.Counts.TryGetValue("imported", out var imported) ? imported : 0;
            result.Unmatched += status.Counts.TryGetValue("unmatched", out var unmatched) ? unmatched : 0;
            result.Skipped += status.Counts.TryGetValue("skipped", out var skipped) ? skipped : 0;
            result.Invalid += status.Counts.TryGetValue("invalid", out var invalid) ? invalid : 0;
            result.Unaired += status.Counts.TryGetValue("unaired", out var unaired) ? unaired : 0;
        }

        private static ImportRunResult Stop(ImportRunResult result, string reason)
        {
            result.Outcome = ImportOutcome.Stopped;
            result.Reason = reason;
            return result;
        }

        /// <summary>The plugin's own resume point.</summary>
        internal sealed class Cursor
        {
            public Cursor(DateTime? since, int offset)
            {
                Since = since;
                Offset = offset;
            }

            public DateTime? Since { get; }

            public int Offset { get; }

            public static Cursor? Parse(string? text)
            {
                if (string.IsNullOrEmpty(text))
                {
                    return null;
                }

                var parts = text!.Split('|');
                if (parts.Length == 2 && parts[0] == "full" && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
                {
                    return new Cursor(null, offset);
                }

                if (parts.Length == 3 && parts[0] == "since" && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var sinceOffset))
                {
                    var since = UtcTime.ParseWire(parts[1]);
                    return since.HasValue ? new Cursor(since, sinceOffset) : null;
                }

                return null;
            }

            public override string ToString()
            {
                var offset = Offset.ToString(CultureInfo.InvariantCulture);
                return Since.HasValue ? "since|" + UtcTime.ToWire(Since.Value) + "|" + offset : "full|" + offset;
            }
        }
    }
}
