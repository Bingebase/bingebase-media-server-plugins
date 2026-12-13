// Bingebase media server plugins. GPL-3.0-only.
using Xunit;

namespace Bingebase.MediaServers.Core.Tests;

public class ApiClientTests
{
    private static (BingebaseApiClient Api, FakeServer Server) With(int status, string? json, IDictionary<string, string>? headers = null)
    {
        var server = new FakeServer(_ => FakeServer.Reply(status, json, headers));
        return (Make.Api(server, new FakeClock(Make.Now)), server);
    }

    [Fact]
    public async Task Device_code_posts_server_and_user_and_reads_the_code()
    {
        var deviceCode = new string('x', 64);
        var (api, server) = With(200, "{\"device_code\":\"" + deviceCode + "\",\"user_code\":\"K7Q2ZD\",\"verification_url\":\"https://bingebase.com/activate\",\"expires_in\":900,\"interval\":5}");

        var (response, code) = await api.RequestDeviceCodeAsync(Make.UserId, "anna", default);

        Assert.True(response.IsSuccess);
        Assert.Equal("K7Q2ZD", code!.UserCode);
        Assert.Equal(TimeSpan.FromSeconds(900), code.ExpiresIn);
        Assert.Equal(TimeSpan.FromSeconds(5), code.Interval);
        var request = Assert.Single(server.All);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/v1/media_servers/jellyfin/device/code", request.Path);
        Assert.Null(request.Authorization);
        var body = request.Json;
        Assert.Equal("4a1b77c0e5f14f1c9d6f0e2b1a3c5d7e", JsonRead.Str(JsonRead.Obj(body, "server"), "id"));
        Assert.Equal("12.4.0", JsonRead.Str(JsonRead.Obj(body, "server"), "version"));
        Assert.Equal(Make.UserId, JsonRead.Str(JsonRead.Obj(body, "server_user"), "id"));
        Assert.Equal("anna", JsonRead.Str(JsonRead.Obj(body, "server_user"), "name"));
        Assert.Equal("1.0.0.0", JsonRead.Str(body, "plugin_version"));
        Assert.DoesNotContain(new string('x', 64), code.ToString());
    }

    [Theory]
    [InlineData("javascript:alert(1)", "https://bingebase.com/activate")]
    [InlineData("http://example.com/activate", "https://bingebase.com/activate")]
    [InlineData("/activate", "https://bingebase.com/activate")]
    [InlineData("https://bingebase.com/activate?x=\"a b\"", "https://bingebase.com/activate?x=%22a%20b%22")]
    [InlineData("http://127.0.0.1:3005/activate", "http://127.0.0.1:3005/activate")]
    public async Task The_verification_url_reaches_the_page_only_as_an_absolute_https_link(string sent, string shown)
    {
        var (api, _) = With(200, Json.Serialize(new Dictionary<string, object?> { ["device_code"] = "d", ["user_code"] = "K7Q2ZD", ["verification_url"] = sent, ["expires_in"] = 900, ["interval"] = 5 }));

        var (_, code) = await api.RequestDeviceCodeAsync(Make.UserId, "anna", default);

        Assert.Equal(shown, code!.VerificationUrl);
    }

    [Fact]
    public async Task Every_call_sends_the_contract_header_and_user_agent()
    {
        var (api, server) = With(200, "{}");

        await api.UnlinkAsync(Make.Token, default);

        var request = Assert.Single(server.All);
        Assert.Equal("1", request.Headers["X-Bingebase-Contract"]);
        Assert.Equal("Bingebase.Jellyfin/1.0.0.0 (Jellyfin 12.4.0; net10.0; linux-x64)", request.Headers["User-Agent"]);
    }

    [Theory]
    [InlineData("authorization_pending", ApiOutcome.AuthorizationPending)]
    [InlineData("access_denied", ApiOutcome.AccessDenied)]
    [InlineData("expired_token", ApiOutcome.ExpiredToken)]
    public async Task Device_token_poll_reads_each_waiting_answer(string error, ApiOutcome expected)
    {
        var (api, server) = With(400, "{\"error\":\"" + error + "\"}");

        var (response, token) = await api.PollDeviceTokenAsync("device-code-1", default);

        Assert.Equal(expected, response.Outcome);
        Assert.Null(token);
        Assert.Equal("/api/v1/media_servers/jellyfin/device/token", server.All[0].Path);
        Assert.Equal("device-code-1", JsonRead.Str(server.All[0].Json, "device_code"));
    }

    [Fact]
    public async Task Device_token_success_reads_token_link_and_account()
    {
        var (api, _) = With(200, "{\"access_token\":\"" + Make.Token + "\",\"token_type\":\"Bearer\",\"link_id\":182,\"account\":{\"display_name\":\"Anna\"}}");

        var (response, token) = await api.PollDeviceTokenAsync("dc", default);

        Assert.True(response.IsSuccess);
        Assert.Equal(Make.Token, token!.AccessToken);
        Assert.Equal(182, token.LinkId);
        Assert.Equal("Anna", token.AccountDisplayName);
        Assert.DoesNotContain("bbms_", token.ToString());
    }

    [Theory]
    [InlineData("link_revoked")]
    [InlineData("invalid_token")]
    public async Task A_401_is_unauthorized_with_its_code(string code)
    {
        var (api, server) = With(401, "{\"error\":\"" + code + "\"}");

        var (response, _) = await api.SendEventsAsync(Make.Token, new List<Dictionary<string, object?>>(), default);

        Assert.Equal(ApiOutcome.Unauthorized, response.Outcome);
        Assert.Equal(code, response.ErrorCode);
        Assert.Equal(RetryAction.Unlink, Wire.Decide(response.Outcome));
        Assert.Equal("Bearer " + Make.Token, server.All[0].Authorization);
    }

    [Theory]
    [InlineData("{\"error\":\"not_found\"}")]
    public async Task A_404_means_the_feature_is_off_and_backs_off_for_hours(string? body)
    {
        var (api, _) = With(404, body);

        var (response, _) = await api.HeartbeatAsync(Make.Token, new HeartbeatReport(), default);

        Assert.Equal(ApiOutcome.FeatureOff, response.Outcome);
        Assert.Equal(RetryAction.BackOffHours, Wire.Decide(response.Outcome));
    }

    [Fact]
    public async Task A_429_reads_Retry_After_seconds()
    {
        var (api, _) = With(429, "{\"error\":\"rate_limit_exceeded\",\"retry_after\":3600}", new Dictionary<string, string> { ["Retry-After"] = "120" });

        var response = await api.PostImportBatchAsync(Make.Token, "b1", null, false, new List<ItemDescriptor>(), default);

        Assert.Equal(ApiOutcome.RateLimited, response.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(120), response.RetryAfter);
        Assert.Equal(RetryAction.WaitRetryAfter, Wire.Decide(response.Outcome));
    }

    [Fact]
    public async Task A_429_without_the_header_reads_the_body()
    {
        var (api, _) = With(429, "{\"error\":\"rate_limit_exceeded\",\"retry_after\":45}");

        var response = await api.PostImportBatchAsync(Make.Token, "b1", null, false, new List<ItemDescriptor>(), default);

        Assert.Equal(TimeSpan.FromSeconds(45), response.RetryAfter);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    public async Task A_5xx_is_transient(int status)
    {
        var (api, _) = With(status, "<html>oops</html>");

        var (response, _) = await api.GetLinkAsync(Make.Token, default);

        Assert.Equal(ApiOutcome.ServerError, response.Outcome);
        Assert.True(response.IsTransient);
        Assert.Equal(RetryAction.Backoff, Wire.Decide(response.Outcome));
    }

    [Fact]
    public async Task A_dead_network_is_transient_and_the_token_is_not_in_the_detail()
    {
        var api = Make.Api(new DeadNetwork());

        var (response, _) = await api.SendEventsAsync(Make.Token, new List<Dictionary<string, object?>>(), default);

        Assert.Equal(ApiOutcome.NetworkError, response.Outcome);
        Assert.DoesNotContain(Make.Token, response.Describe());
    }

    [Theory]
    [InlineData(403, "<html>blocked</html>")]
    [InlineData(502, "<html>Bad gateway</html>")]
    [InlineData(522, "")]
    [InlineData(404, null)]
    [InlineData(404, "<html>Not Found</html>")]
    [InlineData(401, "<html>Unauthorized</html>")]
    [InlineData(422, "<html>nope</html>")]
    [InlineData(401, "{\"error\":\"something_new\"}")]
    [InlineData(404, "{\"error\":\"something_new\"}")]
    [InlineData(409, "{\"error\":\"something_new\"}")]
    [InlineData(400, "{\"error\":\"something_new\"}")]
    [InlineData(418, "{\"error\":\"teapot\"}")]
    [InlineData(405, null)]
    public async Task Any_other_status_or_a_non_contract_body_backs_off_and_keeps_the_token(int status, string? body)
    {
        var (api, _) = With(status, body);

        var (response, _) = await api.SendEventsAsync(Make.Token, new List<Dictionary<string, object?>>(), default);

        Assert.Equal(ApiOutcome.ServerError, response.Outcome);
        Assert.Equal(RetryAction.Backoff, Wire.Decide(response.Outcome));
    }

    [Fact]
    public async Task A_429_pauses_every_token_call_until_Retry_After_passes()
    {
        var server = new FakeServer(_ => FakeServer.Reply(429, "{\"error\":\"rate_limit_exceeded\",\"retry_after\":90}", new Dictionary<string, string> { ["Retry-After"] = "90" }));
        var clock = new FakeClock(Make.Now);
        var api = Make.Api(server, clock);

        var (first, _) = await api.SendEventsAsync(Make.Token, new List<Dictionary<string, object?>>(), default);
        clock.Advance(TimeSpan.FromSeconds(30));
        var (other, _) = await api.HeartbeatAsync("bbms_another_link_token_000000000000000000000", new HeartbeatReport(), default);

        Assert.Equal(ApiOutcome.RateLimited, first.Outcome);
        Assert.Equal(ApiOutcome.RateLimited, other.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(60), other.RetryAfter);
        Assert.Single(server.All);

        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Null(api.RateLimitedUntil);
        await api.HeartbeatAsync(Make.Token, new HeartbeatReport(), default);
        Assert.Equal(2, server.All.Count);
    }

    [Theory]
    [InlineData("server", true)]
    [InlineData(null, true)]
    [InlineData("link", false)]
    public async Task A_429_scope_decides_whether_every_link_waits(string? scope, bool everyLink)
    {
        var body = "{\"error\":\"rate_limit_exceeded\",\"retry_after\":90" + (scope == null ? string.Empty : ",\"scope\":\"" + scope + "\"") + "}";
        var calls = 0;
        var server = new FakeServer(_ => ++calls == 1
            ? FakeServer.Reply(429, body, new Dictionary<string, string> { ["Retry-After"] = "90" })
            : FakeServer.Reply(200, "{\"min_plugin_version\":\"1.0.0.0\",\"messages\":[]}"));
        var clock = new FakeClock(Make.Now);
        var api = Make.Api(server, clock);

        var (first, _) = await api.SendEventsAsync(Make.Token, new List<Dictionary<string, object?>>(), default);
        var (other, _) = await api.HeartbeatAsync("bbms_another_link_token_000000000000000000000", new HeartbeatReport(), default);

        Assert.Equal(ApiOutcome.RateLimited, first.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(90), first.RetryAfter);
        Assert.Equal(everyLink ? ApiOutcome.RateLimited : ApiOutcome.Success, other.Outcome);
        Assert.Equal(everyLink ? 1 : 2, server.All.Count);
        Assert.Equal(everyLink, api.RateLimitedUntil != null);
    }

    [Fact]
    public async Task A_server_scope_429_on_the_pairing_poll_pauses_every_link()
    {
        var calls = 0;
        var server = new FakeServer(_ => ++calls == 1
            ? FakeServer.Reply(429, "{\"error\":\"rate_limit_exceeded\",\"retry_after\":30,\"scope\":\"server\"}", new Dictionary<string, string> { ["Retry-After"] = "30" })
            : FakeServer.Reply(200, "{\"results\":[]}"));
        var api = Make.Api(server, new FakeClock(Make.Now));

        await api.PollDeviceTokenAsync("dc", default);
        var (events, _) = await api.SendEventsAsync(Make.Token, new List<Dictionary<string, object?>>(), default);

        Assert.Equal(ApiOutcome.RateLimited, events.Outcome);
        Assert.Single(server.All);
    }

    [Fact]
    public async Task An_ids_missing_answer_drops_the_event_and_logs_only_the_reason()
    {
        var (api, _) = With(200, "{\"results\":[{\"id\":\"0d6c9a7e-6a8b-4a3e-9c1f-1b6a2e4d5f70\",\"status\":\"invalid\",\"reason\":\"ids_missing\"}]}");

        var (response, results) = await api.SendEventsAsync(Make.Token, new List<Dictionary<string, object?>>(), default);

        Assert.Equal(RetryAction.Done, Wire.Decide(response.Outcome));
        var result = Assert.Single(results);
        Assert.Equal(Wire.StatusInvalid, result.Status);
        Assert.Equal("ids_missing", result.Reason);
    }

    [Fact]
    public async Task A_429_does_not_pause_the_pairing_poll()
    {
        var calls = 0;
        var server = new FakeServer(_ => ++calls == 1
            ? FakeServer.Reply(429, "{\"error\":\"rate_limit_exceeded\",\"retry_after\":90}")
            : FakeServer.Reply(400, "{\"error\":\"authorization_pending\"}"));
        var api = Make.Api(server, new FakeClock(Make.Now));

        await api.SendEventsAsync(Make.Token, new List<Dictionary<string, object?>>(), default);
        var (poll, _) = await api.PollDeviceTokenAsync("dc", default);

        Assert.Equal(ApiOutcome.AuthorizationPending, poll.Outcome);
    }

    [Fact]
    public async Task Unsupported_contract_stops_sending()
    {
        var (api, _) = With(400, "{\"error\":\"unsupported_contract\"}");

        var (response, _) = await api.SendEventsAsync(Make.Token, new List<Dictionary<string, object?>>(), default);

        Assert.Equal(ApiOutcome.UnsupportedContract, response.Outcome);
        Assert.Equal(RetryAction.StopUpdateRequired, Wire.Decide(response.Outcome));
    }

    [Theory]
    [InlineData(422, "{\"error\":\"invalid_request\",\"fields\":[\"events\"]}", ApiOutcome.Invalid)]
    [InlineData(422, "{\"error\":\"too_many_events\",\"max\":100}", ApiOutcome.Invalid)]
    [InlineData(400, "{\"error\":\"invalid_json\"}", ApiOutcome.Rejected)]
    public async Task Malformed_requests_are_dropped(int status, string body, ApiOutcome expected)
    {
        var (api, _) = With(status, body);

        var (response, _) = await api.SendEventsAsync(Make.Token, new List<Dictionary<string, object?>>(), default);

        Assert.Equal(expected, response.Outcome);
        Assert.Equal(RetryAction.Drop, Wire.Decide(response.Outcome));
    }

    [Theory]
    [InlineData("{\"error\":\"payload_too_large\",\"max_bytes\":524288}")]
    [InlineData("<html>413 Request Entity Too Large</html>")]
    public async Task A_413_asks_for_smaller_requests(string body)
    {
        var (api, _) = With(413, body);

        var (response, _) = await api.SendEventsAsync(Make.Token, new List<Dictionary<string, object?>>(), default);

        Assert.Equal(ApiOutcome.PayloadTooLarge, response.Outcome);
        Assert.Equal(RetryAction.Split, Wire.Decide(response.Outcome));
    }

    [Fact]
    public async Task The_link_limit_is_its_own_outcome()
    {
        var (api, _) = With(400, "{\"error\":\"link_limit\",\"max\":20}");

        var (response, _) = await api.PollDeviceTokenAsync("dc", default);

        Assert.Equal(ApiOutcome.LinkLimit, response.Outcome);
    }

    [Fact]
    public async Task Posted_bodies_carry_a_content_length()
    {
        var handler = new LengthProbe();
        var probing = Make.Api(handler);

        await probing.SendEventsAsync(Make.Token, new List<Dictionary<string, object?>> { new() { ["id"] = "e1" } }, default);

        Assert.True(handler.ContentLength > 0);
    }

    private sealed class LengthProbe : HttpMessageHandler
    {
        public long? ContentLength { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ContentLength = request.Content?.Headers.ContentLength;
            return Task.FromResult(FakeServer.Reply(200, "{\"results\":[]}"));
        }
    }

    [Theory]
    [InlineData("batch_conflict")]
    [InlineData("import_in_progress")]
    [InlineData("connection_paused")]
    public async Task Import_conflicts_carry_their_code(string code)
    {
        var (api, _) = With(409, "{\"error\":\"" + code + "\",\"batch_id\":\"other\"}");

        var response = await api.PostImportBatchAsync(Make.Token, "b1", "full|0", false, new List<ItemDescriptor>(), default);

        Assert.Equal(ApiOutcome.Conflict, response.Outcome);
        Assert.Equal(code, response.ErrorCode);
    }

    [Fact]
    public async Task Import_post_sends_batch_cursor_final_and_items()
    {
        var (api, server) = With(202, "{\"batch_id\":\"b1\",\"state\":\"queued\"}");
        var item = ItemMapper.Map(Make.Movie())!;

        var response = await api.PostImportBatchAsync(Make.Token, "b1", "full|500", true, new[] { item }, default);

        Assert.True(response.IsSuccess);
        var body = server.All[0].Json;
        Assert.Equal("/api/v1/media_servers/import", server.All[0].Path);
        Assert.Equal("b1", JsonRead.Str(body, "batch_id"));
        Assert.Equal("full|500", JsonRead.Str(body, "cursor"));
        Assert.True(JsonRead.Bool(body, "final"));
        Assert.Single(JsonRead.Arr(body, "items")!);
    }

    [Fact]
    public async Task Import_status_reads_state_counts_and_unmatched()
    {
        var (api, server) = With(200, """{"batch_id":"b 1","state":"done","done":true,"counts":{"received":500,"imported":471,"unmatched":9},"unmatched":[{"serverItemId":"x9","reason":"Movie not found: Nowhere (2019)"}]}""");

        var (response, status) = await api.GetImportBatchAsync(Make.Token, "b 1", default);

        Assert.True(response.IsSuccess);
        Assert.True(status!.Done);
        Assert.Equal(471, status.Counts["imported"]);
        Assert.Equal("Movie not found: Nowhere (2019)", Assert.Single(status.UnmatchedReasons));
        Assert.Equal(HttpMethod.Get, server.All[0].Method);
        Assert.Equal("/api/v1/media_servers/import/b%201", server.All[0].Path);
    }

    [Fact]
    public async Task Unknown_batch_is_its_own_outcome()
    {
        var (api, _) = With(404, "{\"error\":\"unknown_batch\"}");

        var (response, _) = await api.GetImportBatchAsync(Make.Token, "b1", default);

        Assert.Equal(ApiOutcome.UnknownBatch, response.Outcome);
    }

    [Fact]
    public async Task Events_post_and_per_event_results()
    {
        var (api, server) = With(200, """{"results":[{"id":"e1","status":"ok"},{"id":"e2","status":"ignored","reason":"watching_now_off"}]}""");

        var (response, results) = await api.SendEventsAsync(Make.Token, new List<Dictionary<string, object?>> { new() { ["id"] = "e1" }, new() { ["id"] = "e2" } }, default);

        Assert.True(response.IsSuccess);
        Assert.Equal(new[] { "ok", "ignored" }, results.Select(r => r.Status));
        Assert.Equal("watching_now_off", results[1].Reason);
        Assert.Equal("/api/v1/media_servers/events", server.All[0].Path);
    }

    [Fact]
    public async Task Events_refuse_more_than_100_per_request()
    {
        var (api, _) = With(200, "{}");
        var events = Enumerable.Range(0, 101).Select(_ => new Dictionary<string, object?>()).ToList();

        await Assert.ThrowsAsync<ArgumentException>(() => api.SendEventsAsync(Make.Token, events, default));
    }

    [Fact]
    public async Task Heartbeat_sends_report_and_reads_min_version_and_link()
    {
        var (api, server) = With(200, """{"min_plugin_version":"1.0.0.0","messages":["hello"],"server_time":"2026-12-11T20:15:05Z","link":{"id":182,"account":{"display_name":"Anna"},"paused":true,"watching_now":false,"scrobble_threshold":80,"last_error":null,"import":{}}}""");

        var (response, answer) = await api.HeartbeatAsync(Make.Token, new HeartbeatReport { OutboxDepth = 3, LinkedUserCount = 2, LibraryItemCount = 8400, LastPlaybackAtUtc = Make.Now, LastErrors = new[] { "e1" } }, default);

        Assert.True(response.IsSuccess);
        Assert.Equal("1.0.0.0", answer!.MinPluginVersion);
        Assert.True(answer.Link!.Paused);
        Assert.Equal("hello", Assert.Single(answer.Messages));
        var body = server.All[0].Json;
        Assert.Equal("/api/v1/media_servers/heartbeat", server.All[0].Path);
        Assert.Equal(3L, JsonRead.Long(body, "outbox_depth"));
        Assert.Equal(8400L, JsonRead.Long(body, "library_item_count"));
        Assert.Equal("2026-12-11T20:15:03.250Z", JsonRead.Str(body, "last_playback_at"));
        Assert.Equal("linux-x64", JsonRead.Str(body, "os"));
    }

    [Fact]
    public async Task Link_get_and_delete()
    {
        var (api, server) = With(200, """{"link":{"id":182,"account":{"display_name":"Anna"},"paused":false,"watching_now":true}}""");

        var (_, link) = await api.GetLinkAsync(Make.Token, default);
        var unlink = await api.UnlinkAsync(Make.Token, default);

        Assert.Equal(182, link!.Id);
        Assert.True(link.WatchingNow);
        Assert.True(unlink.IsSuccess);
        Assert.Equal(new[] { HttpMethod.Get, HttpMethod.Delete }, server.All.Select(r => r.Method));
        Assert.All(server.All, r => Assert.Equal("/api/v1/media_servers/link", r.Path));
    }

    [Fact]
    public async Task A_slow_server_times_out_as_a_network_error()
    {
        var slow = new SlowHandler();
        var api = new BingebaseApiClient(new HttpClient(slow), () => "https://bingebase.test", Make.Server(), null, TimeSpan.FromMilliseconds(50));

        var (response, _) = await api.GetLinkAsync(Make.Token, default);

        Assert.Equal(ApiOutcome.NetworkError, response.Outcome);
        Assert.Equal("timeout", response.Detail);
    }

    private sealed class SlowHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return FakeServer.Reply(200, "{}");
        }
    }
}
