// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Bingebase.MediaServers.Core
{
    /// <summary>One server user's link to a Bingebase account, and where its import stands.</summary>
    public sealed class LinkRecord
    {
        /// <summary>The server user's id, lower case without dashes.</summary>
        public string ServerUserId { get; set; } = string.Empty;

        public string? ServerUserName { get; set; }

        /// <summary>The link token ("bbms_..."). Null when not linked. Never logged, never sent to the plugin page.</summary>
        public string? Token { get; set; }

        public long? LinkId { get; set; }

        public string? AccountDisplayName { get; set; }

        public DateTime? PairedAtUtc { get; set; }

        /// <summary>Why the link stopped (invalid_token, link_revoked): the page shows "link again".</summary>
        public string? Problem { get; set; }

        /// <summary>The last import cursor the server confirmed done.</summary>
        public string? ImportCursor { get; set; }

        /// <summary>A batch sent but not yet seen done (survives a restart).</summary>
        public string? PendingBatchId { get; set; }

        /// <summary>The cursor the pending batch ends at.</summary>
        public string? PendingCursor { get; set; }

        public bool PendingFinal { get; set; }

        /// <summary>When the running import run started (its items are those saved before it).</summary>
        public DateTime? RunStartedAtUtc { get; set; }

        /// <summary>Start time of the last completed run: the next catch-up reads items saved after it.</summary>
        public DateTime? LastCompletedRunStartedAtUtc { get; set; }

        public bool FullImportDone { get; set; }

        /// <summary>
        /// The one wider catch-up window was used (or not needed: a run started after this version was
        /// installed). See <see cref="ImportRunner"/>'s first catch-up window.
        /// </summary>
        public bool CatchUpWidened { get; set; }

        public DateTime? LastImportAtUtc { get; set; }

        public DateTime? LastPlaybackAtUtc { get; set; }

        public DateTime? LastHeartbeatAtUtc { get; set; }

        /// <summary>The user paused the connection on the website (from the last heartbeat).</summary>
        public bool ServerPaused { get; set; }

        public string? LastError { get; set; }

        /// <summary>
        /// Two-way sync for this link as the server last said it (heartbeat, GET /link, GET /changes):
        /// ok, needs_pro, not_allowed or off. Off until the server says otherwise (a missing key is off).
        /// </summary>
        public string TwoWay { get; set; } = Wire.TwoWayOff;

        /// <summary>The page link the heartbeat sent with a blocked state (PRO, or where to allow it). Null when none.</summary>
        public string? TwoWayUrl { get; set; }

        /// <summary>How the last import or catch-up run ended, for the plugin page. Null before the first run.</summary>
        public ImportSummary? LastImport { get; set; }

        public bool IsLinked => !string.IsNullOrEmpty(Token);

        public LinkRecord Copy()
        {
            var copy = (LinkRecord)MemberwiseClone();
            copy.LastImport = LastImport?.Copy();
            return copy;
        }

        public override string ToString() => "Link(" + ServerUserId + (IsLinked ? ", linked" : ", not linked") + ")";
    }

    /// <summary>
    /// An old token whose DELETE /link did not get through yet (contract 3.4): retried with backoff
    /// until it answers 200 or 401, never used to send anything again.
    /// </summary>
    public sealed class RetiredToken
    {
        public string Token { get; set; } = string.Empty;

        public DateTime NextAttemptUtc { get; set; }

        public int Failures { get; set; }

        public override string ToString() => "RetiredToken(" + Failures + " failures)";
    }

    /// <summary>
    /// The links of this server's users, in links.json in the plugin's data folder, NOT in the
    /// plugin configuration XML (any server admin can read that over the API). The file is written
    /// atomically and owner-only (0600) where the platform allows: the host passes the call that
    /// restricts a file.
    /// </summary>
    public sealed class LinkStore
    {
        public const string FileName = "links.json";

        private readonly string _path;
        private readonly Action<string>? _restrict;
        private readonly IClock _clock;
        private readonly ICoreLogger _log;
        private readonly object _gate;
        private Dictionary<string, LinkRecord> _links = new Dictionary<string, LinkRecord>(StringComparer.Ordinal);
        private string? _updateRequired;
        private List<RetiredToken> _retired = new List<RetiredToken>();

        public LinkStore(string folder, Action<string>? restrictPermissions, IClock? clock = null, ICoreLogger? log = null)
        {
            _path = Path.Combine(folder, FileName);
            _restrict = restrictPermissions;
            _clock = clock ?? SystemClock.Instance;
            _log = new RedactingLogger(log ?? NullCoreLogger.Instance);
            _gate = AtomicFile.LockFor(_path);
            lock (_gate)
            {
                Load();
            }
        }

        public string FilePath => _path;

        /// <summary>
        /// Set when the server asks for a newer plugin (min_plugin_version, unsupported_contract):
        /// nothing is sent, the queue is kept. In memory only: installing an update restarts the
        /// server, and the new plugin starts clean.
        /// </summary>
        public string? UpdateRequired
        {
            get
            {
                lock (_gate)
                {
                    return _updateRequired;
                }
            }
        }

        public void SetUpdateRequired(string? reason)
        {
            lock (_gate)
            {
                if (_updateRequired == reason)
                {
                    return;
                }

                _updateRequired = reason;
            }
        }

        /// <summary>Puts an old token on the "to unlink" list (due at once).</summary>
        public void AddRetired(string token)
        {
            lock (_gate)
            {
                if (_retired.Exists(r => r.Token == token))
                {
                    return;
                }

                _retired.Add(new RetiredToken { Token = token, NextAttemptUtc = _clock.UtcNow });
                Save();
            }
        }

        public IReadOnlyList<RetiredToken> Retired()
        {
            lock (_gate)
            {
                return _retired.Select(r => new RetiredToken { Token = r.Token, NextAttemptUtc = r.NextAttemptUtc, Failures = r.Failures }).ToList();
            }
        }

        public void RemoveRetired(string token)
        {
            lock (_gate)
            {
                if (_retired.RemoveAll(r => r.Token == token) > 0)
                {
                    Save();
                }
            }
        }

        public void DeferRetired(string token, DateTime untilUtc, int failures)
        {
            lock (_gate)
            {
                var entry = _retired.Find(r => r.Token == token);
                if (entry != null)
                {
                    entry.NextAttemptUtc = untilUtc;
                    entry.Failures = failures;
                    Save();
                }
            }
        }

        public LinkRecord? Get(string serverUserId)
        {
            lock (_gate)
            {
                return _links.TryGetValue(Ids.Normalize(serverUserId), out var link) ? link.Copy() : null;
            }
        }

        public IReadOnlyList<LinkRecord> All()
        {
            lock (_gate)
            {
                return _links.Values.Select(l => l.Copy()).ToList();
            }
        }

        public IReadOnlyList<LinkRecord> Linked()
        {
            lock (_gate)
            {
                return _links.Values.Where(l => l.IsLinked).Select(l => l.Copy()).ToList();
            }
        }

        public string? TokenFor(string serverUserId) => Get(serverUserId)?.Token;

        /// <summary>
        /// Stores a new link for a server user, replacing any older token (the caller has already
        /// sent DELETE /link with the old one). A different Bingebase link id starts the import
        /// from the beginning.
        /// </summary>
        /// <returns>The link id this server user had before (null when none).</returns>
        public long? SaveLink(string serverUserId, string? serverUserName, DeviceTokenAnswer answer)
        {
            var id = Ids.Normalize(serverUserId);
            long? previous;
            lock (_gate)
            {
                if (!_links.TryGetValue(id, out var link))
                {
                    link = new LinkRecord { ServerUserId = id };
                    _links[id] = link;
                }

                previous = link.LinkId;
                if (link.LinkId != answer.LinkId)
                {
                    ResetImport(link);
                }

                link.ServerUserName = serverUserName ?? link.ServerUserName;
                link.Token = answer.AccessToken;
                link.LinkId = answer.LinkId;
                link.AccountDisplayName = answer.AccountDisplayName;
                link.PairedAtUtc = _clock.UtcNow;
                link.Problem = null;
                link.LastError = null;
                // The server switches two-way sync off after every pairing; the next heartbeat (due at once) says where it stands.
                link.TwoWay = Wire.TwoWayOff;
                link.TwoWayUrl = null;
                link.LastHeartbeatAtUtc = null;
                Save();
            }

            _log.Info("Bingebase: server user " + id + " linked (link " + answer.LinkId + ")");
            return previous;
        }

        /// <summary>
        /// A link stopped on the server side (revoked, or its token no longer valid), whichever call
        /// learned it: the heartbeat, a send, an import or a pull. Raised after the change is saved.
        /// </summary>
        public event Action<string>? LinkLost;

        /// <summary>
        /// 401 from the server: the token is dead. Drop it and remember why. With
        /// <paramref name="tokenUsed"/>: only when that is still this user's token (a 401 for a token a
        /// re-link has just replaced says nothing about the new one).
        /// </summary>
        /// <returns>True when the link was marked (the caller then drops the user's queue).</returns>
        public bool MarkUnauthorized(string serverUserId, string? errorCode, string? tokenUsed = null)
        {
            var id = Ids.Normalize(serverUserId);
            lock (_gate)
            {
                if (!_links.TryGetValue(id, out var link) || !link.IsLinked)
                {
                    return false;
                }

                if (tokenUsed != null && !string.Equals(link.Token, tokenUsed, StringComparison.Ordinal))
                {
                    return false;
                }

                link.Token = null;
                link.Problem = errorCode ?? Wire.ErrorInvalidToken;
                Save();
            }

            _log.Warn("Bingebase: server user " + id + " is no longer linked (" + (errorCode ?? Wire.ErrorInvalidToken) + "); link again from the plugin page");
            try
            {
                LinkLost?.Invoke(id);
            }
            catch (Exception e)
            {
                _log.Error("Bingebase: cleaning up after a lost link failed", e);
            }

            return true;
        }

        /// <summary>Unlinked from this plugin: forget the link and its import state.</summary>
        public void Remove(string serverUserId)
        {
            lock (_gate)
            {
                if (_links.Remove(Ids.Normalize(serverUserId)))
                {
                    Save();
                }
            }
        }

        /// <summary>Changes a link's record under the lock and saves it. No-op for an unknown user.</summary>
        public void Update(string serverUserId, Action<LinkRecord> change)
        {
            lock (_gate)
            {
                if (_links.TryGetValue(Ids.Normalize(serverUserId), out var link))
                {
                    change(link);
                    Save();
                }
            }
        }

        private static void ResetImport(LinkRecord link)
        {
            link.ImportCursor = null;
            link.PendingBatchId = null;
            link.PendingCursor = null;
            link.PendingFinal = false;
            link.RunStartedAtUtc = null;
            link.LastCompletedRunStartedAtUtc = null;
            link.FullImportDone = false;
            link.CatchUpWidened = false;
            link.LastImportAtUtc = null;
            link.LastImport = null;
        }

        private void Load()
        {
            if (!File.Exists(_path))
            {
                return;
            }

            try
            {
                var root = Json.Parse(File.ReadAllText(_path)) as Dictionary<string, object?>
                    ?? throw new FormatException("links.json is not an object");
                foreach (var raw in JsonRead.Arr(root, "retired_tokens") ?? new List<object?>())
                {
                    var map = raw as Dictionary<string, object?>;
                    var token = JsonRead.Str(map, "token");
                    if (!string.IsNullOrEmpty(token))
                    {
                        _retired.Add(new RetiredToken
                        {
                            Token = token!,
                            NextAttemptUtc = UtcTime.ParseWire(JsonRead.Str(map, "next_attempt_at")) ?? _clock.UtcNow,
                            Failures = (int)(JsonRead.Long(map, "failures") ?? 0),
                        });
                    }
                }

                foreach (var raw in JsonRead.Arr(root, "links") ?? new List<object?>())
                {
                    var map = raw as Dictionary<string, object?>;
                    var id = Ids.Normalize(JsonRead.Str(map, "server_user_id"));
                    if (map == null || id.Length == 0)
                    {
                        continue;
                    }

                    _links[id] = new LinkRecord
                    {
                        ServerUserId = id,
                        ServerUserName = JsonRead.Str(map, "server_user_name"),
                        Token = JsonRead.Str(map, "token"),
                        LinkId = JsonRead.Long(map, "link_id"),
                        AccountDisplayName = JsonRead.Str(map, "account_display_name"),
                        PairedAtUtc = UtcTime.ParseWire(JsonRead.Str(map, "paired_at")),
                        Problem = JsonRead.Str(map, "problem"),
                        ImportCursor = JsonRead.Str(map, "import_cursor"),
                        PendingBatchId = JsonRead.Str(map, "pending_batch_id"),
                        PendingCursor = JsonRead.Str(map, "pending_cursor"),
                        PendingFinal = JsonRead.Bool(map, "pending_final") ?? false,
                        RunStartedAtUtc = UtcTime.ParseWire(JsonRead.Str(map, "run_started_at")),
                        LastCompletedRunStartedAtUtc = UtcTime.ParseWire(JsonRead.Str(map, "last_completed_run_started_at")),
                        FullImportDone = JsonRead.Bool(map, "full_import_done") ?? false,
                        CatchUpWidened = JsonRead.Bool(map, "catch_up_widened") ?? false,
                        LastImportAtUtc = UtcTime.ParseWire(JsonRead.Str(map, "last_import_at")),
                        LastPlaybackAtUtc = UtcTime.ParseWire(JsonRead.Str(map, "last_playback_at")),
                        LastHeartbeatAtUtc = UtcTime.ParseWire(JsonRead.Str(map, "last_heartbeat_at")),
                        ServerPaused = JsonRead.Bool(map, "server_paused") ?? false,
                        LastError = JsonRead.Str(map, "last_error"),
                        TwoWay = Wire.TwoWayState(JsonRead.Str(map, "two_way")),
                        TwoWayUrl = JsonRead.Str(map, "two_way_url"),
                        LastImport = ImportSummary.FromJson(JsonRead.Obj(map, "last_import"))
                    };
                }
            }
            catch (Exception e) when (e is FormatException || e is IOException || e is UnauthorizedAccessException)
            {
                _log.Error("Bingebase: links.json could not be read; it was set aside and every user must link again", e);
                _links.Clear();
                _retired.Clear();
                AtomicFile.SetAside(_path, _clock.UtcNow);
            }
        }

        private void Save()
        {
            var list = new List<object?>();
            foreach (var link in _links.Values.OrderBy(l => l.ServerUserId, StringComparer.Ordinal))
            {
                list.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["server_user_id"] = link.ServerUserId,
                    ["server_user_name"] = link.ServerUserName,
                    ["token"] = link.Token,
                    ["link_id"] = link.LinkId,
                    ["account_display_name"] = link.AccountDisplayName,
                    ["paired_at"] = Time(link.PairedAtUtc),
                    ["problem"] = link.Problem,
                    ["import_cursor"] = link.ImportCursor,
                    ["pending_batch_id"] = link.PendingBatchId,
                    ["pending_cursor"] = link.PendingCursor,
                    ["pending_final"] = link.PendingFinal,
                    ["run_started_at"] = Time(link.RunStartedAtUtc),
                    ["last_completed_run_started_at"] = Time(link.LastCompletedRunStartedAtUtc),
                    ["full_import_done"] = link.FullImportDone,
                    ["catch_up_widened"] = link.CatchUpWidened,
                    ["last_import_at"] = Time(link.LastImportAtUtc),
                    ["last_playback_at"] = Time(link.LastPlaybackAtUtc),
                    ["last_heartbeat_at"] = Time(link.LastHeartbeatAtUtc),
                    ["server_paused"] = link.ServerPaused,
                    ["last_error"] = link.LastError,
                    ["two_way"] = link.TwoWay,
                    ["two_way_url"] = link.TwoWayUrl,
                    ["last_import"] = link.LastImport?.ToJson(),
                });
            }

            var root = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["version"] = 1,
                ["links"] = list,
                ["retired_tokens"] = _retired.Select(r => (object?)new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["token"] = r.Token,
                    ["next_attempt_at"] = UtcTime.ToWire(r.NextAttemptUtc),
                    ["failures"] = r.Failures,
                }).ToList(),
            };
            try
            {
                AtomicFile.Write(_path, Json.Serialize(root), _restrict);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                _log.Error("Bingebase: could not save links.json", e);
            }
        }

        private static string? Time(DateTime? value) => value.HasValue ? UtcTime.ToWire(value.Value) : null;
    }
}
