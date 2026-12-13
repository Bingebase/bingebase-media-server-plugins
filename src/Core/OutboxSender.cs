// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Bingebase.MediaServers.Core
{
    public sealed class FlushResult
    {
        public int Sent { get; set; }

        public int Dropped { get; set; }

        public int Deferred { get; set; }

        public bool Skipped { get; set; }
    }

    /// <summary>
    /// Sends the outbox, per server user, in capture order, at most 100 events per request, and
    /// applies the contract's retry rules (<see cref="Wire.Decide"/>). Only one flush runs at a
    /// time; a flush asked for meanwhile runs right after.
    /// </summary>
    public sealed class OutboxSender
    {
        private readonly Outbox _outbox;
        private readonly LinkStore _links;
        private readonly BingebaseApiClient _api;
        private readonly IClock _clock;
        private readonly ICoreLogger _log;
        private readonly RecentErrors? _errors;
        private readonly Func<bool> _syncPaused;
        private readonly SemaphoreSlim _single = new SemaphoreSlim(1, 1);
        private readonly int _maxBodyBytes;
        private int _again;

        public OutboxSender(Outbox outbox, LinkStore links, BingebaseApiClient api, IClock? clock = null, ICoreLogger? log = null, RecentErrors? errors = null, Func<bool>? syncPaused = null, int maxBodyBytes = Wire.MaxBodyBytes)
        {
            _maxBodyBytes = maxBodyBytes;
            _outbox = outbox;
            _links = links;
            _api = api;
            _clock = clock ?? SystemClock.Instance;
            _log = new RedactingLogger(log ?? NullCoreLogger.Instance);
            _errors = errors;
            _syncPaused = syncPaused ?? (() => false);
        }

        /// <summary>Starts a flush in the background (never on the caller's thread: playback events must not wait on the network).</summary>
        public void Kick()
        {
            Task.Run(async () =>
            {
                try
                {
                    await FlushAsync(false, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _log.Error("Bingebase outbox: flush failed", e);
                }
            });
        }

        /// <param name="force">Ignore the backoff waits (the scheduled task, a manual "send now").</param>
        public async Task<FlushResult> FlushAsync(bool force, CancellationToken cancellationToken)
        {
            if (!await _single.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                Interlocked.Exchange(ref _again, 1);
                return new FlushResult { Skipped = true };
            }

            try
            {
                var total = new FlushResult();
                do
                {
                    Interlocked.Exchange(ref _again, 0);
                    var pass = await FlushOnceAsync(force, cancellationToken).ConfigureAwait(false);
                    total.Sent += pass.Sent;
                    total.Dropped += pass.Dropped;
                    total.Deferred += pass.Deferred;
                }
                while (Interlocked.CompareExchange(ref _again, 0, 1) == 1);

                return total;
            }
            finally
            {
                _single.Release();
            }
        }

        private async Task<FlushResult> FlushOnceAsync(bool force, CancellationToken cancellationToken)
        {
            var result = new FlushResult();
            _outbox.Prune();
            if (_links.UpdateRequired != null || _syncPaused())
            {
                result.Deferred = _outbox.Count();
                return result;
            }

            foreach (var user in _outbox.UsersWithEntries())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var token = _links.TokenFor(user);
                if (token == null)
                {
                    var dropped = _outbox.DropUser(user);
                    result.Dropped += dropped;
                    _log.Info("Bingebase outbox: dropped " + dropped + " events of server user " + user + ": not linked");
                    continue;
                }

                var (until, _) = _outbox.GetBackoff(user);
                if (!force && until.HasValue && until.Value > _clock.UtcNow)
                {
                    result.Deferred += _outbox.Count(user);
                    continue;
                }

                var stop = await FlushUserAsync(user, token, result, cancellationToken).ConfigureAwait(false);
                if (stop)
                {
                    break;
                }
            }

            return result;
        }

        /// <returns>True when the whole flush must stop (update required).</returns>
        private async Task<bool> FlushUserAsync(string user, string token, FlushResult result, CancellationToken cancellationToken)
        {
            var size = Wire.MaxEventsPerRequest;
            while (true)
            {
                var head = _outbox.Head(user, size).ToList();
                if (head.Count == 0)
                {
                    return false;
                }

                // Fewer events when the body would pass the server's size limit (512 KiB).
                while (head.Count > 1 && Wire.BodyBytes(Wire.EventsRequest(head.Select(e => e.Payload))) > _maxBodyBytes)
                {
                    head = head.Take(head.Count / 2).ToList();
                }

                if (Wire.BodyBytes(Wire.EventsRequest(head.Select(e => e.Payload))) > _maxBodyBytes)
                {
                    _outbox.Remove(new[] { head[0].Id });
                    result.Dropped++;
                    _log.Warn("Bingebase: one event is over the server's size limit on its own; dropped");
                    continue;
                }

                var ids = head.Select(e => e.Id).ToList();
                var (response, results) = await _api.SendEventsAsync(token, head.Select(e => e.Payload).ToList(), cancellationToken).ConfigureAwait(false);
                var (_, failures) = _outbox.GetBackoff(user);
                switch (Wire.Decide(response.Outcome))
                {
                    case RetryAction.Done:
                        // Every listed result means "do not send again" (ok, duplicate, ignored, invalid).
                        var answered = new HashSet<string>(results.Where(r => r.Id != null).Select(r => r.Id!), StringComparer.OrdinalIgnoreCase);
                        var taken = ids.Where(answered.Contains).ToList();
                        foreach (var invalid in results.Where(r => r.Status == Wire.StatusInvalid))
                        {
                            _log.Warn("Bingebase: the server refused an event as invalid (" + (invalid.Reason ?? "no reason") + ")");
                        }

                        _outbox.Remove(taken);
                        _outbox.ClearBackoff(user);
                        result.Sent += taken.Count;
                        // Progress ticks stay at debug, like their capture lines.
                        if (head.All(e => JsonRead.Str(e.Payload, "type") == Wire.EventProgress))
                        {
                            _log.Debug(LogLines.Sent(ids.Count, user, results));
                        }
                        else
                        {
                            _log.Info(LogLines.Sent(ids.Count, user, results));
                        }
                        if (taken.Count < ids.Count)
                        {
                            // Results the server did not give (an older server, a cut answer): try those later.
                            _outbox.CountAttempt(ids.Except(taken));
                            Wait(user, "no result for " + (ids.Count - taken.Count) + " of them", Wire.BackoffAfter(Wire.TransientBackoff, 1), 1);
                            return false;
                        }

                        continue;

                    case RetryAction.Unlink:
                        if (_links.MarkUnauthorized(user, response.ErrorCode, token))
                        {
                            result.Dropped += _outbox.DropUser(user);
                        }

                        Record("events", response);
                        return false;

                    case RetryAction.StopUpdateRequired:
                        _links.SetUpdateRequired(Wire.ErrorUnsupportedContract);
                        Record("events", response);
                        return true;

                    case RetryAction.Drop:
                        // Malformed in the server's eyes: resending cannot help. Logged without titles or tokens.
                        _outbox.Remove(ids);
                        result.Dropped += ids.Count;
                        _log.Warn("Bingebase: the server refused " + ids.Count + " events (" + response.StatusCode + " " + (response.ErrorCode ?? "no code") + "); dropped");
                        Record("events", response);
                        continue;

                    case RetryAction.Split:
                        if (ids.Count > 1)
                        {
                            // 413: over the server's size limit. Same events, fewer per request.
                            size = Math.Max(1, ids.Count / 2);
                            continue;
                        }

                        _outbox.Remove(ids);
                        result.Dropped += 1;
                        _log.Warn("Bingebase: one event is over the server's size limit on its own (413); dropped");
                        Record("events", response);
                        continue;

                    case RetryAction.WaitRetryAfter:
                        _outbox.CountAttempt(ids);
                        Wait(user, LogLines.Reason(response), response.RetryAfter ?? TimeSpan.FromMinutes(1), failures);
                        result.Deferred += _outbox.Count(user);
                        return false;

                    case RetryAction.BackOffHours:
                        _errors?.Add("events", response.Describe());
                        Wait(user, LogLines.Reason(response), Wire.BackoffAfter(Wire.FeatureOffBackoff, failures + 1), failures + 1);
                        result.Deferred += _outbox.Count(user);
                        return false;

                    default:
                        _outbox.CountAttempt(ids);
                        _errors?.Add("events", response.Describe());
                        Wait(user, LogLines.Reason(response), Wire.BackoffAfter(Wire.TransientBackoff, failures + 1), failures + 1);
                        result.Deferred += _outbox.Count(user);
                        return false;
                }
            }
        }

        /// <summary>Keeps the user's events for a later try and says so in the log: how many wait, why, and when the next try is.</summary>
        private void Wait(string user, string reason, TimeSpan delay, int failures)
        {
            _outbox.SetBackoff(user, _clock.UtcNow + delay, failures);
            _log.Warn(LogLines.Waiting(_outbox.Count(user), reason, delay));
        }

        private void Record(string area, ApiResponse response)
        {
            var text = response.Describe();
            _errors?.Add(area, text);
            _log.Warn("Bingebase " + area + ": " + text);
        }
    }
}
