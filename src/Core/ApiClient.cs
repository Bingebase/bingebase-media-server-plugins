// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Bingebase.MediaServers.Core
{
    /// <summary>How one call ended, as the plugin must act on it (contract sections 3, 4, 6 to 9).</summary>
    public enum ApiOutcome
    {
        /// <summary>2xx.</summary>
        Success,

        /// <summary>Device token poll: 400 authorization_pending. Poll again.</summary>
        AuthorizationPending,

        /// <summary>Device token poll: 400 access_denied. The person pressed Cancel.</summary>
        AccessDenied,

        /// <summary>Device token poll: 400 expired_token. Offer a new code.</summary>
        ExpiredToken,

        /// <summary>401 invalid_token or link_revoked: drop the token and that user's queue, ask to link again.</summary>
        Unauthorized,

        /// <summary>404 not_found: the feature is off on the server. Keep everything, back off for hours.</summary>
        FeatureOff,

        /// <summary>404 unknown_batch.</summary>
        UnknownBatch,

        /// <summary>429: wait Retry-After.</summary>
        RateLimited,

        /// <summary>409 (batch_conflict, import_in_progress, connection_paused): see ErrorCode.</summary>
        Conflict,

        /// <summary>400 unsupported_contract: stop sending, keep the queue, ask for a plugin update.</summary>
        UnsupportedContract,

        /// <summary>Token poll: 400 link_limit. The account already holds 20 links.</summary>
        LinkLimit,

        /// <summary>413: the body is over the server's size limit. Send fewer events or items.</summary>
        PayloadTooLarge,

        /// <summary>422: the request (or an item in it) is malformed. Drop it, log without titles or tokens.</summary>
        Invalid,

        /// <summary>Any other 4xx (400 invalid_json, ...): not worth resending.</summary>
        Rejected,

        /// <summary>5xx: resend later with the same ids.</summary>
        ServerError,

        /// <summary>No answer (network, timeout, TLS, a non-JSON answer from a proxy). Resend later.</summary>
        NetworkError,
    }

    public sealed class ApiResponse
    {
        public ApiResponse(ApiOutcome outcome, int statusCode, string? errorCode, TimeSpan? retryAfter, Dictionary<string, object?>? body, string? detail = null)
        {
            Outcome = outcome;
            StatusCode = statusCode;
            ErrorCode = errorCode;
            RetryAfter = retryAfter;
            Body = body;
            Detail = detail;
        }

        public ApiOutcome Outcome { get; }

        public int StatusCode { get; }

        public string? ErrorCode { get; }

        public TimeSpan? RetryAfter { get; }

        public Dictionary<string, object?>? Body { get; }

        /// <summary>For logs: never contains a token (exception messages are redacted by the logger too).</summary>
        public string? Detail { get; }

        public bool IsSuccess => Outcome == ApiOutcome.Success;

        /// <summary>Worth resending the same request later.</summary>
        public bool IsTransient => Outcome == ApiOutcome.ServerError || Outcome == ApiOutcome.NetworkError || Outcome == ApiOutcome.RateLimited;

        public string Describe()
        {
            var text = Outcome + (StatusCode > 0 ? " " + StatusCode : string.Empty) + (ErrorCode != null ? " " + ErrorCode : string.Empty);
            return Detail != null ? text + " (" + Detail + ")" : text;
        }
    }

    /// <summary>
    /// The Bingebase plugin API (contract: docs/integrations/media_server_plugins.md). One method per
    /// endpoint; every answer is classified into an <see cref="ApiOutcome"/>. The token goes only
    /// in the Authorization header and never into a log line or an exception text.
    /// </summary>
    public sealed class BingebaseApiClient
    {
        private readonly HttpClient _http;
        private readonly Func<string> _baseUrl;
        private readonly ServerIdentity _server;
        private readonly IClock _clock;
        private readonly TimeSpan _timeout;
        private long _rateLimitedUntilTicks;

        public BingebaseApiClient(HttpClient http, Func<string> baseUrl, ServerIdentity server, IClock? clock = null, TimeSpan? timeout = null)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _baseUrl = baseUrl ?? throw new ArgumentNullException(nameof(baseUrl));
            _server = server ?? throw new ArgumentNullException(nameof(server));
            _clock = clock ?? SystemClock.Instance;
            _timeout = timeout ?? TimeSpan.FromSeconds(30);
        }

        public ServerIdentity Server => _server;

        /// <summary>
        /// Set by a 429 whose limit holds for this whole server's address (contract 9 and 10):
        /// <c>scope: "server"</c>, or a token call's 429 without a scope (an older server). Until
        /// then every token call waits without touching the network. A <c>scope: "link"</c> 429
        /// leaves the other links alone: only the caller backs off. Null when not paused.
        /// </summary>
        public DateTime? RateLimitedUntil
        {
            get
            {
                var ticks = Interlocked.Read(ref _rateLimitedUntilTicks);
                return ticks > _clock.UtcNow.Ticks ? new DateTime(ticks, DateTimeKind.Utc) : (DateTime?)null;
            }
        }

        // ---- Section 3: pairing ---------------------------------------------------------------------

        public async Task<(ApiResponse Response, DeviceCodeAnswer? Code)> RequestDeviceCodeAsync(string serverUserId, string? serverUserName, CancellationToken cancellationToken)
        {
            var response = await SendAsync(HttpMethod.Post, Wire.DeviceCodePath(_server.Kind), null, Wire.DeviceCodeRequest(_server, serverUserId, serverUserName), cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccess)
            {
                return (response, null);
            }

            var code = Wire.ParseDeviceCode(response.Body);
            return code == null ? (Malformed(response), null) : (response, code);
        }

        public async Task<(ApiResponse Response, DeviceTokenAnswer? Token)> PollDeviceTokenAsync(string deviceCode, CancellationToken cancellationToken)
        {
            var response = await SendAsync(HttpMethod.Post, Wire.DeviceTokenPath(_server.Kind), null, Wire.DeviceTokenRequest(deviceCode), cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccess)
            {
                return (response, null);
            }

            var token = Wire.ParseDeviceToken(response.Body);
            return token == null ? (Malformed(response), null) : (response, token);
        }

        // ---- Section 6: events ------------------------------------------------------------------------

        public async Task<(ApiResponse Response, List<EventResult> Results)> SendEventsAsync(string token, IReadOnlyList<Dictionary<string, object?>> events, CancellationToken cancellationToken)
        {
            if (events.Count > Wire.MaxEventsPerRequest)
            {
                throw new ArgumentException("At most " + Wire.MaxEventsPerRequest + " events per request", nameof(events));
            }

            var response = await SendAsync(HttpMethod.Post, Wire.EventsPath, token, Wire.EventsRequest(events), cancellationToken).ConfigureAwait(false);
            return (response, response.IsSuccess ? Wire.ParseEventResults(response.Body) : new List<EventResult>());
        }

        // ---- Section 7: import ------------------------------------------------------------------------

        public Task<ApiResponse> PostImportBatchAsync(string token, string batchId, string? cursor, bool final, IReadOnlyList<ItemDescriptor> items, CancellationToken cancellationToken)
        {
            if (items.Count > Wire.MaxImportItems)
            {
                throw new ArgumentException("At most " + Wire.MaxImportItems + " items per batch", nameof(items));
            }

            return SendAsync(HttpMethod.Post, Wire.ImportPath, token, Wire.ImportRequest(batchId, cursor, final, items), cancellationToken);
        }

        public async Task<(ApiResponse Response, ImportBatchStatus? Status)> GetImportBatchAsync(string token, string batchId, CancellationToken cancellationToken)
        {
            var response = await SendAsync(HttpMethod.Get, Wire.ImportStatusPath(batchId), token, null, cancellationToken).ConfigureAwait(false);
            return (response, response.IsSuccess ? Wire.ParseImportStatus(response.Body) : null);
        }

        // ---- Section 8: heartbeat, link -------------------------------------------------------------

        public async Task<(ApiResponse Response, HeartbeatAnswer? Answer)> HeartbeatAsync(string token, HeartbeatReport report, CancellationToken cancellationToken)
        {
            var response = await SendAsync(HttpMethod.Post, Wire.HeartbeatPath, token, Wire.HeartbeatRequest(_server, report), cancellationToken).ConfigureAwait(false);
            return (response, response.IsSuccess ? Wire.ParseHeartbeat(response.Body) : null);
        }

        public async Task<(ApiResponse Response, LinkStatus? Link)> GetLinkAsync(string token, CancellationToken cancellationToken)
        {
            var response = await SendAsync(HttpMethod.Get, Wire.LinkPath, token, null, cancellationToken).ConfigureAwait(false);
            return (response, response.IsSuccess ? Wire.ParseLink(JsonRead.Obj(response.Body, "link")) : null);
        }

        // ---- Section 8a: changes (two-way sync) -------------------------------------------------------

        /// <summary>
        /// GET /changes. A 200 carries a state (ok, needs_pro, not_allowed); a 404 means two-way
        /// sync does not exist for the account (FeatureOff); 401, 429 and the rest as everywhere.
        /// </summary>
        public async Task<(ApiResponse Response, ChangesAnswer? Answer)> GetChangesAsync(string token, string? cursor, int limit, CancellationToken cancellationToken)
        {
            var response = await SendAsync(HttpMethod.Get, Wire.ChangesQuery(cursor, limit), token, null, cancellationToken).ConfigureAwait(false);
            return (response, response.IsSuccess ? Wire.ParseChanges(response.Body) : null);
        }

        public Task<ApiResponse> UnlinkAsync(string token, CancellationToken cancellationToken)
        {
            return SendAsync(HttpMethod.Delete, Wire.LinkPath, token, null, cancellationToken);
        }

        // ---- Transport ----------------------------------------------------------------------------------

        private async Task<ApiResponse> SendAsync(HttpMethod method, string path, string? token, Dictionary<string, object?>? body, CancellationToken cancellationToken)
        {
            if (token != null && RateLimitedUntil is DateTime until)
            {
                return new ApiResponse(ApiOutcome.RateLimited, 429, Wire.ErrorRateLimited, until - _clock.UtcNow, null, "waiting for the rate limit");
            }

            var answer = await TransportAsync(method, path, token, body, cancellationToken).ConfigureAwait(false);
            if (answer.Outcome == ApiOutcome.RateLimited && Wire.PausesEveryLink(answer.Body, token != null))
            {
                var end = (_clock.UtcNow + (answer.RetryAfter ?? TimeSpan.FromSeconds(60))).Ticks;
                long seen;
                while ((seen = Interlocked.Read(ref _rateLimitedUntilTicks)) < end
                    && Interlocked.CompareExchange(ref _rateLimitedUntilTicks, end, seen) != seen)
                {
                }
            }

            return answer;
        }

        private async Task<ApiResponse> TransportAsync(HttpMethod method, string path, string? token, Dictionary<string, object?>? body, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(method, _baseUrl().TrimEnd('/') + path);
            request.Headers.TryAddWithoutValidation("User-Agent", Wire.UserAgent(_server));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.TryAddWithoutValidation(Wire.ContractHeader, Wire.ContractVersion);
            if (token != null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            if (body != null)
            {
                request.Content = new StringContent(Json.Serialize(body), Encoding.UTF8, "application/json");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_timeout);
            HttpResponseMessage response;
            string text;
            try
            {
                response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
                text = response.Content == null ? string.Empty : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new ApiResponse(ApiOutcome.NetworkError, 0, null, null, null, "timeout");
            }
            catch (HttpRequestException e)
            {
                return new ApiResponse(ApiOutcome.NetworkError, 0, null, null, null, Redaction.Redact(e.Message));
            }

            using (response)
            {
                return Classify(response, text);
            }
        }

        private ApiResponse Classify(HttpResponseMessage response, string text)
        {
            var status = (int)response.StatusCode;
            var json = Json.TryParseObject(text);
            var error = JsonRead.Str(json, "error");

            if (status >= 200 && status < 300)
            {
                return new ApiResponse(ApiOutcome.Success, status, null, null, json ?? new Dictionary<string, object?>());
            }

            if (status == 429)
            {
                var header = response.Headers.TryGetValues("Retry-After", out var values) ? values.FirstOrDefault() : null;
                var wait = Wire.ParseRetryAfter(header, json, _clock.UtcNow) ?? TimeSpan.FromSeconds(60);
                return new ApiResponse(ApiOutcome.RateLimited, status, error ?? Wire.ErrorRateLimited, wait, json);
            }

            // 413 always means "too large", whoever says it (the server, or nginx's own limit page):
            // splitting is bounded, retrying the same size is not.
            if (status == 413)
            {
                return new ApiResponse(ApiOutcome.PayloadTooLarge, status, error ?? Wire.ErrorPayloadTooLarge, null, json);
            }

            // Contract 9: only the answers in its table are acted on. A 5xx, any other status, or a
            // body that is not this contract's JSON (a Cloudflare or proxy page: 403, 502, 52x, an
            // HTML 404 or 401) is handled like a 5xx: back off, keep the queue, never clear a token.
            ApiResponse Unknown() => new ApiResponse(ApiOutcome.ServerError, status, error, null, json,
                error == null ? "answer without a Bingebase error code" : null);

            if (status >= 500 || error == null)
            {
                return Unknown();
            }

            switch (status)
            {
                case 400:
                    switch (error)
                    {
                        case Wire.ErrorAuthorizationPending: return new ApiResponse(ApiOutcome.AuthorizationPending, status, error, null, json);
                        case Wire.ErrorAccessDenied: return new ApiResponse(ApiOutcome.AccessDenied, status, error, null, json);
                        case Wire.ErrorExpiredToken: return new ApiResponse(ApiOutcome.ExpiredToken, status, error, null, json);
                        case Wire.ErrorUnsupportedContract: return new ApiResponse(ApiOutcome.UnsupportedContract, status, error, null, json);
                        case Wire.ErrorLinkLimit: return new ApiResponse(ApiOutcome.LinkLimit, status, error, null, json);
                        case Wire.ErrorInvalidJson: return new ApiResponse(ApiOutcome.Rejected, status, error, null, json);
                        default: return Unknown();
                    }

                case 401:
                    return error == Wire.ErrorInvalidToken || error == Wire.ErrorLinkRevoked
                        ? new ApiResponse(ApiOutcome.Unauthorized, status, error, null, json)
                        : Unknown();
                case 404:
                    switch (error)
                    {
                        case Wire.ErrorUnknownBatch: return new ApiResponse(ApiOutcome.UnknownBatch, status, error, null, json);
                        case Wire.ErrorNotFound: return new ApiResponse(ApiOutcome.FeatureOff, status, error, null, json);
                        default: return Unknown();
                    }

                case 409:
                    switch (error)
                    {
                        case Wire.ErrorImportInProgress:
                        case Wire.ErrorBatchConflict:
                        case Wire.ErrorConnectionPaused:
                            return new ApiResponse(ApiOutcome.Conflict, status, error, null, json);
                        default:
                            return Unknown();
                    }

                case 411:
                    return error == Wire.ErrorLengthRequired ? new ApiResponse(ApiOutcome.Rejected, status, error, null, json) : Unknown();
                case 422:
                    // Any code: the request is malformed in the server's eyes; a resend fails the same way.
                    return new ApiResponse(ApiOutcome.Invalid, status, error, null, json);
                default:
                    return Unknown();
            }
        }

        private static ApiResponse Malformed(ApiResponse response)
        {
            return new ApiResponse(ApiOutcome.NetworkError, response.StatusCode, null, null, response.Body, "unexpected answer shape");
        }
    }
}
