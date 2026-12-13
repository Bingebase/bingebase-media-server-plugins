// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace Bingebase.MediaServers.Core
{
    /// <summary>
    /// EVERY wire detail of the Bingebase server contract lives in this file: paths, field names,
    /// error codes, limits, and the JSON each request sends and each answer carries. A contract
    /// change should be an edit here (and its tests), nowhere else.
    ///
    /// Contract: docs/integrations/media_server_plugins.md in the Bingebase Rails app
    /// (branch media-server-plugin-api-1211). Section numbers below refer to it.
    /// </summary>
    public static class Wire
    {
        // ---- Section 2: conventions --------------------------------------------------------------
        public const string DefaultBaseUrl = "https://bingebase.com";
        public const string ApiPrefix = "/api/v1/media_servers";

        /// <summary>Sent on every call; the contract version this plugin speaks.</summary>
        public const string ContractHeader = "X-Bingebase-Contract";
        public const string ContractVersion = "1";

        /// <summary>400 with this code: the server no longer speaks our contract. Stop sending, keep the queue, ask for an update.</summary>
        public const string ErrorUnsupportedContract = "unsupported_contract";

        /// <summary>Body size limits (checked by the server before it reads the body; over them: 413).</summary>
        public const int MaxImportBodyBytes = 2 * 1024 * 1024;
        public const int MaxBodyBytes = 512 * 1024;

        /// <summary>The UTF-8 size of a JSON body as this plugin sends it.</summary>
        public static int BodyBytes(Dictionary<string, object?> body) => System.Text.Encoding.UTF8.GetByteCount(Json.Serialize(body));

        /// <summary>Every time on the wire: UTC, milliseconds, Z.</summary>
        public const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

        /// <summary>Poll an import batch's status no more often than this.</summary>
        public static readonly TimeSpan ImportPollInterval = TimeSpan.FromSeconds(5);
        public const int MaxName = 100;
        public const int MaxTitle = 300;
        public const int MaxVersion = 40;
        public const int MaxId = 100;

        // ---- Section 3: pairing --------------------------------------------------------------------
        public static string DeviceCodePath(string kind) => ApiPrefix + "/" + kind + "/device/code";

        public static string DeviceTokenPath(string kind) => ApiPrefix + "/" + kind + "/device/token";

        public const string ErrorAuthorizationPending = "authorization_pending";
        public const string ErrorAccessDenied = "access_denied";
        public const string ErrorExpiredToken = "expired_token";
        public const string ErrorInvalidRequest = "invalid_request";

        /// <summary>Token poll: the account already holds the most links (20). Stop, ask to unlink one first.</summary>
        public const string ErrorLinkLimit = "link_limit";
        public const string ErrorPayloadTooLarge = "payload_too_large";
        public const string ErrorLengthRequired = "length_required";

        // ---- Section 4: the link token -----------------------------------------------------------
        public const string ErrorInvalidToken = "invalid_token";
        public const string ErrorLinkRevoked = "link_revoked";
        public const string ErrorNotFound = "not_found";
        public const string ErrorRateLimited = "rate_limit_exceeded";
        public const string ErrorInvalidJson = "invalid_json";

        // ---- Section 6: events ----------------------------------------------------------------------
        public const string EventsPath = ApiPrefix + "/events";
        public const int MaxEventsPerRequest = 100;

        public const string EventStart = "start";
        public const string EventProgress = "progress";
        public const string EventPause = "pause";
        public const string EventResume = "resume";
        public const string EventStop = "stop";
        public const string EventPlayed = "played";
        public const string EventUnplayed = "unplayed";
        public const string EventFavorite = "favorite";
        public const string EventUnfavorite = "unfavorite";

        /// <summary>Live types drive Watching now only and are stale after 10 minutes (section 6.2).</summary>
        public static bool IsLiveType(string type) =>
            type == EventStart || type == EventProgress || type == EventPause || type == EventResume;

        public static readonly TimeSpan LiveEventMaxAge = TimeSpan.FromMinutes(10);
        public static readonly TimeSpan DurableEventMaxAge = TimeSpan.FromDays(30);

        /// <summary>Send progress at most this often per play session (section 6.1).</summary>
        public static readonly TimeSpan ProgressMinInterval = TimeSpan.FromSeconds(30);

        public const string StatusOk = "ok";
        public const string StatusDuplicate = "duplicate";
        public const string StatusIgnored = "ignored";
        public const string StatusInvalid = "invalid";

        // ---- Section 7: import -----------------------------------------------------------------------
        public const string ImportPath = ApiPrefix + "/import";

        public static string ImportStatusPath(string batchId) => ImportPath + "/" + Uri.EscapeDataString(batchId);

        public const int MaxImportItems = 500;
        public const int MaxCursorLength = 500;
        public const string ErrorBatchConflict = "batch_conflict";
        public const string ErrorImportInProgress = "import_in_progress";
        public const string ErrorConnectionPaused = "connection_paused";
        public const string ErrorUnknownBatch = "unknown_batch";
        public const string ErrorTooManyItems = "too_many_items";
        public const string BatchQueued = "queued";
        public const string BatchRunning = "running";
        public const string BatchDone = "done";
        public const string BatchFailed = "failed";

        /// <summary>Stopped by the server: reason connection_paused or link_revoked.</summary>
        public const string BatchCancelled = "cancelled";

        // ---- Section 8: heartbeat, link ------------------------------------------------------------
        public const string HeartbeatPath = ApiPrefix + "/heartbeat";
        public const string LinkPath = ApiPrefix + "/link";
        public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(10);

        /// <summary>
        /// The hosts check for a due heartbeat on a timer (Jellyfin: every minute). A check that lands a moment
        /// short of the interval would push the heartbeat a whole tick late, past the contract's 10 minutes,
        /// so a heartbeat counts as due this much early. Sent every 9 to 10 minutes, never less often.
        /// </summary>
        public static readonly TimeSpan HeartbeatDueSlack = TimeSpan.FromMinutes(1);
        public const int MaxHeartbeatErrors = 10;

        /// <summary>
        /// A link the server sent for the plugin's page (verification_url): https only, as the absolute,
        /// escaped form (a quote or a space never reaches the page raw). Plain http is accepted only for
        /// localhost and 127.0.0.1, so a local development server still works; any other http link, and
        /// any other scheme, is dropped.
        /// </summary>
        public static string? SafeLinkUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url!.Trim(), UriKind.Absolute, out var uri))
            {
                return null;
            }

            if (uri.Scheme == Uri.UriSchemeHttps)
            {
                return uri.AbsoluteUri;
            }

            // Development only: a local Bingebase on plain http.
            var local = uri.IsLoopback && (uri.Host == "localhost" || uri.Host == "127.0.0.1");
            return uri.Scheme == Uri.UriSchemeHttp && local ? uri.AbsoluteUri : null;
        }

        // ---- Retry rules (sections 4, 6, 7, 9) -----------------------------------------------------

        /// <summary>Waits after the 1st, 2nd, ... transient failure in a row (5xx, timeout, network): 30 seconds doubling up to 30 minutes (section 9).</summary>
        public static readonly TimeSpan[] TransientBackoff =
        {
            TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4),
            TimeSpan.FromMinutes(8), TimeSpan.FromMinutes(16), TimeSpan.FromMinutes(30),
        };

        /// <summary>Waits while the server answers 404 not_found (the feature is off): 1 hour doubling up to 12 hours (section 9).</summary>
        public static readonly TimeSpan[] FeatureOffBackoff =
        {
            TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(4), TimeSpan.FromHours(8), TimeSpan.FromHours(12),
        };

        public static TimeSpan BackoffAfter(TimeSpan[] schedule, int failures)
        {
            var index = Math.Max(0, Math.Min(failures, schedule.Length) - 1);
            return schedule[index];
        }

        /// <summary>What the plugin does after an answer (the contract's retry rules in one place).</summary>
        public const string RateLimitScopeLink = "link";
        public const string RateLimitScopeServer = "server";

        /// <summary>
        /// Contract 9: a 429 with <c>scope: "server"</c> (a per-IP limit) pauses every link of this
        /// server; <c>"link"</c> only the link that got it. No scope: every link, for a call that
        /// carried a link token (an older server); a pairing call's 429 (the device code limit,
        /// shared with other device flows) pauses nothing else.
        /// </summary>
        public static bool PausesEveryLink(IDictionary<string, object?>? body, bool tokenCall)
        {
            var scope = JsonRead.Str(body, "scope");
            if (scope == RateLimitScopeServer)
            {
                return true;
            }

            if (scope == RateLimitScopeLink)
            {
                return false;
            }

            return tokenCall;
        }

        public static RetryAction Decide(ApiOutcome outcome)
        {
            switch (outcome)
            {
                case ApiOutcome.Success: return RetryAction.Done;
                case ApiOutcome.Unauthorized: return RetryAction.Unlink;
                case ApiOutcome.FeatureOff: return RetryAction.BackOffHours;
                case ApiOutcome.RateLimited: return RetryAction.WaitRetryAfter;
                case ApiOutcome.ServerError:
                case ApiOutcome.NetworkError: return RetryAction.Backoff;
                case ApiOutcome.UnsupportedContract: return RetryAction.StopUpdateRequired;
                case ApiOutcome.PayloadTooLarge: return RetryAction.Split;
                case ApiOutcome.Invalid:
                case ApiOutcome.Rejected: return RetryAction.Drop;
                default: return RetryAction.Backoff;
            }
        }

        // ---- Section 5: the item descriptor ------------------------------------------------------
        public const string MediaTypeMovie = "movie";
        public const string MediaTypeEpisode = "episode";

        /// <summary>User-Agent: "Bingebase.Jellyfin/1.0.0.0 (Jellyfin 12.4.0; net10.0; linux-x64)".</summary>
        public static string UserAgent(ServerIdentity server)
        {
            return server.PluginName + "/" + server.PluginVersion + " (" + server.ProductName + " " + server.ServerVersion
                + "; " + server.Runtime + "; " + server.OsArch + ")";
        }

        public static Dictionary<string, object?> ItemJson(ItemDescriptor item)
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["mediaType"] = item.MediaType,
            };
            Put(map, "title", item.Title);
            Put(map, "year", item.Year);
            if (item.UniqueIds.Count > 0)
            {
                map["uniqueIds"] = IdsJson(item.UniqueIds);
            }

            if (item.MediaType == MediaTypeEpisode)
            {
                Put(map, "tvShowTitle", item.TvShowTitle);
                if (item.ShowUniqueIds.Count > 0)
                {
                    map["showUniqueIds"] = IdsJson(item.ShowUniqueIds);
                }

                Put(map, "season", item.Season);
                Put(map, "episode", item.Episode);
                Put(map, "episodeEnd", item.EpisodeEnd);
            }

            Put(map, "serverItemId", item.ServerItemId);
            Put(map, "lastPlayedUtc", item.LastPlayedUtc);
            Put(map, "playCount", item.PlayCount);
            return map;
        }

        // ---- Requests ----------------------------------------------------------------------------

        public static Dictionary<string, object?> DeviceCodeRequest(ServerIdentity server, string serverUserId, string? serverUserName)
        {
            var serverMap = new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = server.ServerId };
            Put(serverMap, "name", Cut(server.ServerName, MaxName));
            Put(serverMap, "version", Cut(server.ServerVersion, MaxVersion));
            var userMap = new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = serverUserId };
            Put(userMap, "name", Cut(serverUserName, MaxName));
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["server"] = serverMap,
                ["plugin_version"] = server.PluginVersion,
                ["server_user"] = userMap,
            };
        }

        public static Dictionary<string, object?> DeviceTokenRequest(string deviceCode)
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal) { ["device_code"] = deviceCode };
        }

        /// <summary>One event as it is stored in the outbox and sent (section 6).</summary>
        public static Dictionary<string, object?> EventJson(CapturedEvent e)
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = e.Id,
                ["type"] = e.Type,
            };
            // "at" is required on stop and played (the real finish or mark time, resends included)
            // and sent on every type: it is fixed at capture and never recomputed.
            map["at"] = UtcTime.ToWire(e.AtUtc);

            map["item"] = ItemJson(e.Item);
            Put(map, "position_s", e.PositionSeconds);
            Put(map, "duration_s", e.DurationSeconds);
            Put(map, "is_paused", e.IsPaused);
            Put(map, "played_to_completion", e.PlayedToCompletion);
            Put(map, "play_session_id", Cut(e.PlaySessionId, MaxId));
            if (e.Device != null)
            {
                var device = new Dictionary<string, object?>(StringComparer.Ordinal);
                Put(device, "id", Cut(e.Device.Id, MaxName));
                Put(device, "name", Cut(e.Device.Name, MaxName));
                Put(device, "client", Cut(e.Device.Client, MaxName));
                if (device.Count > 0)
                {
                    map["device"] = device;
                }
            }

            return map;
        }

        public static Dictionary<string, object?> EventsRequest(IEnumerable<Dictionary<string, object?>> events)
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal) { ["events"] = new List<object?>(events) };
        }

        public static Dictionary<string, object?> ImportRequest(string batchId, string? cursor, bool final, IEnumerable<ItemDescriptor> items)
        {
            var list = new List<object?>();
            foreach (var item in items)
            {
                list.Add(ItemJson(item));
            }

            var map = new Dictionary<string, object?>(StringComparer.Ordinal) { ["batch_id"] = batchId };
            Put(map, "cursor", Cut(cursor, MaxCursorLength));
            map["final"] = final;
            map["items"] = list;
            return map;
        }

        public static Dictionary<string, object?> HeartbeatRequest(ServerIdentity server, HeartbeatReport report)
        {
            var serverMap = new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = server.ServerId };
            Put(serverMap, "name", Cut(server.ServerName, MaxName));
            Put(serverMap, "version", Cut(server.ServerVersion, MaxVersion));
            var map = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["server"] = serverMap,
                ["plugin_version"] = server.PluginVersion,
                ["os"] = server.OsArch,
                ["outbox_depth"] = report.OutboxDepth,
            };
            Put(map, "library_item_count", report.LibraryItemCount);
            map["linked_user_count"] = report.LinkedUserCount;
            Put(map, "last_playback_at", UtcTime.ToWireOrNull(report.LastPlaybackAtUtc));
            var errors = new List<object?>();
            foreach (var line in report.LastErrors)
            {
                if (errors.Count >= MaxHeartbeatErrors)
                {
                    break;
                }

                errors.Add(Cut(line, 500));
            }

            map["last_errors"] = errors;
            return map;
        }

        // ---- Answers -------------------------------------------------------------------------------

        public static DeviceCodeAnswer? ParseDeviceCode(IDictionary<string, object?>? body)
        {
            var deviceCode = JsonRead.Str(body, "device_code");
            var userCode = JsonRead.Str(body, "user_code");
            if (string.IsNullOrEmpty(deviceCode) || string.IsNullOrEmpty(userCode))
            {
                return null;
            }

            return new DeviceCodeAnswer(
                deviceCode!,
                userCode!,
                SafeLinkUrl(JsonRead.Str(body, "verification_url")) ?? DefaultBaseUrl + "/activate",
                TimeSpan.FromSeconds(Clamp(JsonRead.Long(body, "expires_in") ?? 900, 30, 3600)),
                TimeSpan.FromSeconds(Clamp(JsonRead.Long(body, "interval") ?? 5, 1, 60)));
        }

        public static DeviceTokenAnswer? ParseDeviceToken(IDictionary<string, object?>? body)
        {
            var token = JsonRead.Str(body, "access_token");
            var linkId = JsonRead.Long(body, "link_id");
            if (string.IsNullOrEmpty(token) || linkId == null)
            {
                return null;
            }

            return new DeviceTokenAnswer(token!, linkId.Value, JsonRead.Str(JsonRead.Obj(body, "account"), "display_name"));
        }

        public static List<EventResult> ParseEventResults(IDictionary<string, object?>? body)
        {
            var results = new List<EventResult>();
            var list = JsonRead.Arr(body, "results");
            if (list == null)
            {
                return results;
            }

            foreach (var raw in list)
            {
                var map = raw as Dictionary<string, object?>;
                results.Add(new EventResult(JsonRead.Str(map, "id"), JsonRead.Str(map, "status") ?? string.Empty, JsonRead.Str(map, "reason")));
            }

            return results;
        }

        public static ImportBatchStatus ParseImportStatus(IDictionary<string, object?>? body)
        {
            var counts = new Dictionary<string, long>(StringComparer.Ordinal);
            var countMap = JsonRead.Obj(body, "counts");
            if (countMap != null)
            {
                foreach (var pair in countMap)
                {
                    var value = JsonRead.Long(countMap, pair.Key);
                    if (value.HasValue)
                    {
                        counts[pair.Key] = value.Value;
                    }
                }
            }

            var unmatched = new List<string>();
            var unmatchedList = JsonRead.Arr(body, "unmatched");
            if (unmatchedList != null)
            {
                foreach (var raw in unmatchedList)
                {
                    var reason = JsonRead.Str(raw as Dictionary<string, object?>, "reason");
                    if (reason != null)
                    {
                        unmatched.Add(reason);
                    }
                }
            }

            var state = JsonRead.Str(body, "state") ?? string.Empty;
            return new ImportBatchStatus(
                JsonRead.Str(body, "batch_id") ?? string.Empty,
                state,
                JsonRead.Bool(body, "done") ?? state == BatchDone,
                counts,
                unmatched,
                JsonRead.Str(body, "reason"),
                JsonRead.Bool(body, "terminal"));
        }

        public static HeartbeatAnswer ParseHeartbeat(IDictionary<string, object?>? body)
        {
            var messages = new List<string>();
            var list = JsonRead.Arr(body, "messages");
            if (list != null)
            {
                foreach (var m in list)
                {
                    if (m is string s)
                    {
                        messages.Add(s);
                    }
                }
            }

            return new HeartbeatAnswer(JsonRead.Str(body, "min_plugin_version"), messages, ParseLink(JsonRead.Obj(body, "link")));
        }

        public static LinkStatus? ParseLink(IDictionary<string, object?>? link)
        {
            if (link == null)
            {
                return null;
            }

            return new LinkStatus(
                JsonRead.Long(link, "id"),
                JsonRead.Str(JsonRead.Obj(link, "account"), "display_name"),
                JsonRead.Bool(link, "paused") ?? false,
                JsonRead.Bool(link, "watching_now") ?? false,
                JsonRead.Long(link, "scrobble_threshold"),
                JsonRead.Str(link, "last_error"),
                JsonRead.Str(JsonRead.Obj(link, "import"), "completed_at"));
        }

        /// <summary>Retry-After in delay-seconds (the server's form) or an HTTP date; else the body's retry_after.</summary>
        public static TimeSpan? ParseRetryAfter(string? header, IDictionary<string, object?>? body, DateTime nowUtc)
        {
            if (!string.IsNullOrWhiteSpace(header))
            {
                if (long.TryParse(header!.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
                {
                    return TimeSpan.FromSeconds(seconds);
                }

                if (DateTimeOffset.TryParse(header, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
                {
                    var wait = date.UtcDateTime - nowUtc;
                    return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
                }
            }

            var fromBody = JsonRead.Long(body, "retry_after");
            return fromBody.HasValue && fromBody.Value >= 0 ? TimeSpan.FromSeconds(fromBody.Value) : (TimeSpan?)null;
        }

        private static Dictionary<string, object?> IdsJson(IDictionary<string, string> ids)
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var pair in ids)
            {
                map[pair.Key] = pair.Value;
            }

            return map;
        }

        private static void Put(Dictionary<string, object?> map, string key, object? value)
        {
            if (value != null)
            {
                map[key] = value;
            }
        }

        private static string? Cut(string? text, int max)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            return text!.Length > max ? text.Substring(0, max) : text;
        }

        private static long Clamp(long value, long min, long max) => value < min ? min : (value > max ? max : value);
    }

    public enum RetryAction
    {
        /// <summary>Taken: remove from the queue.</summary>
        Done,

        /// <summary>401: clear that user's token, keep nothing queued for them, show "link again".</summary>
        Unlink,

        /// <summary>404 (feature off): keep the queue, wait hours.</summary>
        BackOffHours,

        /// <summary>429: keep, wait Retry-After.</summary>
        WaitRetryAfter,

        /// <summary>5xx, network: keep, wait the growing backoff.</summary>
        Backoff,

        /// <summary>400 unsupported_contract: stop sending for everyone, keep the queue, show "update the plugin".</summary>
        StopUpdateRequired,

        /// <summary>422 and other 4xx: drop what was sent, log it without titles or tokens.</summary>
        Drop,

        /// <summary>413: send fewer events or items per request.</summary>
        Split,
    }

    /// <summary>Who is calling: the server and the plugin. Sent with pairing and heartbeats.</summary>
    public sealed class ServerIdentity
    {
        /// <summary>"jellyfin" or "emby": the {kind} in the device paths.</summary>
        public string Kind { get; set; } = "jellyfin";

        /// <summary>"Jellyfin" or "Emby", for the User-Agent.</summary>
        public string ProductName { get; set; } = "Jellyfin";

        public string ServerId { get; set; } = string.Empty;

        public string? ServerName { get; set; }

        public string ServerVersion { get; set; } = "0";

        public string PluginName { get; set; } = "Bingebase.Jellyfin";

        public string PluginVersion { get; set; } = "1.0.0.0";

        public string Runtime { get; set; } = "unknown";

        public string OsArch { get; set; } = "unknown";
    }

    public sealed class DeviceInfo
    {
        public string? Id { get; set; }

        public string? Name { get; set; }

        public string? Client { get; set; }
    }

    /// <summary>One event, captured once and then sent (and resent) unchanged.</summary>
    public sealed class CapturedEvent
    {
        public CapturedEvent(string type, ItemDescriptor item, DateTime atUtc)
        {
            Id = Guid.NewGuid().ToString("D");
            Type = type;
            Item = item;
            AtUtc = atUtc;
        }

        public string Id { get; set; }

        public string Type { get; }

        public ItemDescriptor Item { get; }

        /// <summary>When it happened (the finish time of a stop, the time of a mark).</summary>
        public DateTime AtUtc { get; }

        public long? PositionSeconds { get; set; }

        public long? DurationSeconds { get; set; }

        public bool? IsPaused { get; set; }

        public bool? PlayedToCompletion { get; set; }

        public string? PlaySessionId { get; set; }

        public DeviceInfo? Device { get; set; }
    }

    public sealed class HeartbeatReport
    {
        public int OutboxDepth { get; set; }

        public int? LibraryItemCount { get; set; }

        public int LinkedUserCount { get; set; }

        public DateTime? LastPlaybackAtUtc { get; set; }

        public IReadOnlyList<string> LastErrors { get; set; } = Array.Empty<string>();
    }

    public sealed class DeviceCodeAnswer
    {
        public DeviceCodeAnswer(string deviceCode, string userCode, string verificationUrl, TimeSpan expiresIn, TimeSpan interval)
        {
            DeviceCode = deviceCode;
            UserCode = userCode;
            VerificationUrl = verificationUrl;
            ExpiresIn = expiresIn;
            Interval = interval;
        }

        /// <summary>Kept in memory only, never logged.</summary>
        public string DeviceCode { get; }

        public string UserCode { get; }

        public string VerificationUrl { get; }

        public TimeSpan ExpiresIn { get; }

        public TimeSpan Interval { get; }

        public override string ToString() => "DeviceCodeAnswer(user_code " + UserCode + ")";
    }

    public sealed class DeviceTokenAnswer
    {
        public DeviceTokenAnswer(string accessToken, long linkId, string? accountDisplayName)
        {
            AccessToken = accessToken;
            LinkId = linkId;
            AccountDisplayName = accountDisplayName;
        }

        public string AccessToken { get; }

        public long LinkId { get; }

        public string? AccountDisplayName { get; }

        public override string ToString() => "DeviceTokenAnswer(link " + LinkId.ToString(CultureInfo.InvariantCulture) + ")";
    }

    public sealed class EventResult
    {
        public EventResult(string? id, string status, string? reason)
        {
            Id = id;
            Status = status;
            Reason = reason;
        }

        public string? Id { get; }

        public string Status { get; }

        public string? Reason { get; }
    }

    public sealed class ImportBatchStatus
    {
        public ImportBatchStatus(string batchId, string state, bool done, IReadOnlyDictionary<string, long> counts, IReadOnlyList<string> unmatchedReasons, string? reason = null, bool? terminal = null)
        {
            Reason = reason;
            _terminal = terminal;
            BatchId = batchId;
            State = state;
            Done = done;
            Counts = counts;
            UnmatchedReasons = unmatchedReasons;
        }

        public string BatchId { get; }

        public string State { get; }

        public bool Done { get; }

        public bool Failed => State == Wire.BatchFailed;

        public bool Cancelled => State == Wire.BatchCancelled;

        private readonly bool? _terminal;

        /// <summary>
        /// The batch will not change any more: the server's "terminal" flag, or (from a server that
        /// does not send it) the state done, failed or cancelled. Polling stops here, never on "done"
        /// alone. A terminal batch in a state this plugin does not know is handled like a failed one.
        /// </summary>
        public bool IsTerminal => _terminal ?? (Done || Failed || Cancelled);

        /// <summary>failed: retries_exhausted; cancelled: connection_paused or link_revoked.</summary>
        public string? Reason { get; }

        public IReadOnlyDictionary<string, long> Counts { get; }

        public IReadOnlyList<string> UnmatchedReasons { get; }
    }

    public sealed class HeartbeatAnswer
    {
        public HeartbeatAnswer(string? minPluginVersion, IReadOnlyList<string> messages, LinkStatus? link)
        {
            MinPluginVersion = minPluginVersion;
            Messages = messages;
            Link = link;
        }

        public string? MinPluginVersion { get; }

        public IReadOnlyList<string> Messages { get; }

        public LinkStatus? Link { get; }
    }

    public sealed class LinkStatus
    {
        public LinkStatus(long? id, string? accountDisplayName, bool paused, bool watchingNow, long? scrobbleThreshold, string? lastError, string? importCompletedAt)
        {
            Id = id;
            AccountDisplayName = accountDisplayName;
            Paused = paused;
            WatchingNow = watchingNow;
            ScrobbleThreshold = scrobbleThreshold;
            LastError = lastError;
            ImportCompletedAt = importCompletedAt;
        }

        public long? Id { get; }

        public string? AccountDisplayName { get; }

        public bool Paused { get; }

        public bool WatchingNow { get; }

        public long? ScrobbleThreshold { get; }

        public string? LastError { get; }

        public string? ImportCompletedAt { get; }
    }
}
