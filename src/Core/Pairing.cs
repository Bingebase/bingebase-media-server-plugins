// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Bingebase.MediaServers.Core
{
    public enum PairingState
    {
        /// <summary>Nothing running for this user.</summary>
        Idle,

        /// <summary>A code is shown; polling until the person allows it at /activate.</summary>
        WaitingForApproval,

        Linked,

        /// <summary>The person pressed Cancel on the consent screen.</summary>
        Denied,

        /// <summary>The code ran out (or was used): offer a new one.</summary>
        Expired,

        /// <summary>The server has the feature off (404), asks for an update, or could not be reached.</summary>
        Failed,
    }

    /// <summary>What the plugin page shows for one server user while linking. No device code, no token.</summary>
    public sealed class PairingStatus
    {
        public PairingState State { get; set; }

        public string? UserCode { get; set; }

        public string? VerificationUrl { get; set; }

        public DateTime? ExpiresAtUtc { get; set; }

        public string? AccountDisplayName { get; set; }

        public string? Message { get; set; }
    }

    /// <summary>
    /// Device-code linking, one server user at a time (contract section 3). The admin presses Link
    /// next to a server user; the page shows the code; this class polls every "interval" seconds
    /// until a final answer or the code's expiry. The device code stays in memory only.
    /// On success it first sends DELETE /link with the user's OLD token, if any (best effort), then
    /// stores the new one.
    /// </summary>
    public sealed class PairingManager
    {
        public const string LinkLimitMessage = "This Bingebase account already links 20 server users. Unlink one first.";

        private readonly BingebaseApiClient _api;
        private readonly LinkStore _links;
        private readonly IClock _clock;
        private readonly ICoreLogger _log;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly Outbox? _outbox;
        private readonly ConcurrentDictionary<string, Session> _sessions = new ConcurrentDictionary<string, Session>(StringComparer.Ordinal);

        public PairingManager(BingebaseApiClient api, LinkStore links, IClock? clock = null, ICoreLogger? log = null, Func<TimeSpan, CancellationToken, Task>? delay = null, Outbox? outbox = null)
        {
            _outbox = outbox;
            _api = api;
            _links = links;
            _clock = clock ?? SystemClock.Instance;
            _log = new RedactingLogger(log ?? NullCoreLogger.Instance);
            _delay = delay ?? Task.Delay;
        }

        /// <summary>Raised after a user is linked (the host starts the first import).</summary>
        public event Action<string>? Linked;

        /// <summary>Asks for a code and starts polling in the background. Returns what to show.</summary>
        public async Task<PairingStatus> StartAsync(string serverUserId, string? serverUserName, CancellationToken cancellationToken)
        {
            var user = Ids.Normalize(serverUserId);
            Cancel(user);
            var (response, code) = await _api.RequestDeviceCodeAsync(user, serverUserName, cancellationToken).ConfigureAwait(false);
            if (code == null)
            {
                var failed = new PairingStatus { State = PairingState.Failed, Message = FailureMessage(response) };
                if (response.Outcome == ApiOutcome.UnsupportedContract)
                {
                    _links.SetUpdateRequired(Wire.ErrorUnsupportedContract);
                }

                _sessions[user] = new Session(failed, new CancellationTokenSource());
                _log.Warn("Bingebase: could not get a link code for server user " + user + ": " + response.Describe());
                return Copy(failed);
            }

            var status = new PairingStatus
            {
                State = PairingState.WaitingForApproval,
                UserCode = code.UserCode,
                VerificationUrl = code.VerificationUrl,
                ExpiresAtUtc = _clock.UtcNow + code.ExpiresIn,
            };
            var session = new Session(status, new CancellationTokenSource());
            _sessions[user] = session;
            session.Task = Task.Run(() => PollAsync(user, serverUserName, code, session));
            return Copy(status);
        }

        public PairingStatus GetStatus(string serverUserId)
        {
            var user = Ids.Normalize(serverUserId);
            if (_sessions.TryGetValue(user, out var session))
            {
                lock (session)
                {
                    return Copy(session.Status);
                }
            }

            var link = _links.Get(user);
            if (link != null && link.IsLinked)
            {
                return new PairingStatus { State = PairingState.Linked, AccountDisplayName = link.AccountDisplayName };
            }

            return new PairingStatus { State = PairingState.Idle };
        }

        /// <summary>Waits for the background poll of a user (tests, shutdown).</summary>
        public Task WaitAsync(string serverUserId)
        {
            return _sessions.TryGetValue(Ids.Normalize(serverUserId), out var session) && session.Task != null ? session.Task : Task.CompletedTask;
        }

        public void Cancel(string serverUserId)
        {
            if (_sessions.TryRemove(Ids.Normalize(serverUserId), out var session))
            {
                session.Cancellation.Cancel();
            }
        }

        /// <summary>Unlink from the plugin: DELETE /link (best effort), then forget the token locally.</summary>
        public async Task UnlinkAsync(string serverUserId, CancellationToken cancellationToken)
        {
            var user = Ids.Normalize(serverUserId);
            Cancel(user);
            var token = _links.TokenFor(user);
            if (token != null)
            {
                // Done on 200 or 401; else the token goes on the "to unlink" list and is retried.
                await RetireAsync(token, cancellationToken).ConfigureAwait(false);
            }

            _links.Remove(user);
            _log.Info("Bingebase: server user " + user + " unlinked");
        }

        private async Task PollAsync(string user, string? userName, DeviceCodeAnswer code, Session session)
        {
            var token = session.Cancellation.Token;
            var expiresAt = _clock.UtcNow + code.ExpiresIn;
            var wait = code.Interval;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await _delay(wait, token).ConfigureAwait(false);
                    wait = code.Interval;
                    if (_clock.UtcNow >= expiresAt)
                    {
                        Finish(session, PairingState.Expired, "The code expired. Press Link for a new one.");
                        return;
                    }

                    var (response, answer) = await _api.PollDeviceTokenAsync(code.DeviceCode, token).ConfigureAwait(false);
                    switch (response.Outcome)
                    {
                        case ApiOutcome.Success when answer != null:
                            await SwitchTokenAsync(user, userName, answer, token).ConfigureAwait(false);
                            lock (session)
                            {
                                session.Status.State = PairingState.Linked;
                                session.Status.AccountDisplayName = answer.AccountDisplayName;
                                session.Status.UserCode = null;
                                session.Status.Message = null;
                            }

                            Linked?.Invoke(user);
                            return;
                        case ApiOutcome.AuthorizationPending:
                            continue;
                        case ApiOutcome.AccessDenied:
                            Finish(session, PairingState.Denied, "Linking was cancelled.");
                            return;
                        case ApiOutcome.ExpiredToken:
                            Finish(session, PairingState.Expired, "The code expired. Press Link for a new one.");
                            return;
                        case ApiOutcome.RateLimited:
                            wait = response.RetryAfter ?? TimeSpan.FromSeconds(30);
                            continue;
                        case ApiOutcome.LinkLimit:
                            Finish(session, PairingState.Failed, LinkLimitMessage);
                            return;
                        case ApiOutcome.FeatureOff:
                        case ApiOutcome.UnsupportedContract:
                            if (response.Outcome == ApiOutcome.UnsupportedContract)
                            {
                                _links.SetUpdateRequired(Wire.ErrorUnsupportedContract);
                            }

                            Finish(session, PairingState.Failed, FailureMessage(response));
                            return;
                        default:
                            // Network trouble or a 5xx: keep polling until the code expires.
                            _log.Debug("Bingebase: link poll: " + response.Describe());
                            continue;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                _log.Error("Bingebase: linking failed", e);
                Finish(session, PairingState.Failed, "Linking failed. Try again.");
            }
        }

        /// <summary>
        /// The token answer (contract 3.4). A user linked before: its old token goes on the persisted
        /// "to unlink" list and is never used for events again, the new token is stored, then
        /// DELETE /link runs with the old token (200 or 401: done; else retried later by
        /// <see cref="RetryRetiredAsync"/>). The old token is never lost and never sent with an
        /// event, so this is the contract's "DELETE first, then store" without a window in which a
        /// send with the old token could be refused and wipe the queue.
        /// Unsent events of the old token stay (sent with the new one) only when the new link id
        /// equals the old one (the same account); for another account they are dropped.
        /// </summary>
        private async Task SwitchTokenAsync(string user, string? userName, DeviceTokenAnswer answer, CancellationToken cancellationToken)
        {
            var old = _links.TokenFor(user);
            if (old != null)
            {
                _links.AddRetired(old);
            }

            var previousLinkId = _links.SaveLink(user, userName, answer);
            if (old == null)
            {
                return;
            }

            if (previousLinkId != answer.LinkId && _outbox != null)
            {
                var dropped = _outbox.DropUser(user);
                if (dropped > 0)
                {
                    _log.Info("Bingebase: dropped " + dropped + " unsent events of server user " + user + ": they were for the previously linked account");
                }
            }

            await RetireAsync(old, cancellationToken).ConfigureAwait(false);
        }

        private async Task RetireAsync(string token, CancellationToken cancellationToken)
        {
            ApiResponse response;
            try
            {
                response = await _api.UnlinkAsync(token, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                response = new ApiResponse(ApiOutcome.NetworkError, 0, null, null, null, e.GetType().Name);
            }

            if (response.IsSuccess || response.Outcome == ApiOutcome.Unauthorized)
            {
                _links.RemoveRetired(token);
                return;
            }

            _links.AddRetired(token);
            var failures = 1;
            foreach (var r in _links.Retired())
            {
                if (r.Token == token)
                {
                    failures = r.Failures + 1;
                }
            }

            _links.DeferRetired(token, _clock.UtcNow + RetiredWait(response, failures), failures);
            _log.Info("Bingebase: the previous link will be removed later (" + response.Describe() + ")");
        }

        /// <summary>Retries DELETE /link for the old tokens that are due (the host calls this from its timer).</summary>
        public async Task<int> RetryRetiredAsync(CancellationToken cancellationToken)
        {
            var done = 0;
            foreach (var retired in _links.Retired())
            {
                if (retired.NextAttemptUtc > _clock.UtcNow)
                {
                    continue;
                }

                await RetireAsync(retired.Token, cancellationToken).ConfigureAwait(false);
                if (!_links.Retired().Any(r => r.Token == retired.Token))
                {
                    done++;
                }
            }

            return done;
        }

        private static TimeSpan RetiredWait(ApiResponse response, int failures)
        {
            switch (Wire.Decide(response.Outcome))
            {
                case RetryAction.WaitRetryAfter: return response.RetryAfter ?? TimeSpan.FromMinutes(1);
                case RetryAction.BackOffHours: return Wire.BackoffAfter(Wire.FeatureOffBackoff, failures);
                default: return Wire.BackoffAfter(Wire.TransientBackoff, failures);
            }
        }

        private static void Finish(Session session, PairingState state, string message)
        {
            lock (session)
            {
                session.Status.State = state;
                session.Status.Message = message;
                session.Status.UserCode = null;
            }
        }

        private static string FailureMessage(ApiResponse response)
        {
            switch (response.Outcome)
            {
                case ApiOutcome.FeatureOff: return "Bingebase does not offer this plugin to your account yet.";
                case ApiOutcome.UnsupportedContract: return "Update the Bingebase plugin.";
                case ApiOutcome.RateLimited: return "Too many link codes. Try again in a few minutes.";
                case ApiOutcome.LinkLimit: return LinkLimitMessage;
                default: return "Bingebase could not be reached. Try again.";
            }
        }

        private static PairingStatus Copy(PairingStatus s) => new PairingStatus
        {
            State = s.State,
            UserCode = s.UserCode,
            VerificationUrl = s.VerificationUrl,
            ExpiresAtUtc = s.ExpiresAtUtc,
            AccountDisplayName = s.AccountDisplayName,
            Message = s.Message,
        };

        private sealed class Session
        {
            public Session(PairingStatus status, CancellationTokenSource cancellation)
            {
                Status = status;
                Cancellation = cancellation;
            }

            public PairingStatus Status { get; }

            public CancellationTokenSource Cancellation { get; }

            public Task? Task { get; set; }
        }
    }
}
