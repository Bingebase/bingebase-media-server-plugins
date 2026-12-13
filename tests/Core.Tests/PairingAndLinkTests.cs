// Bingebase media server plugins. GPL-3.0-only.
using Xunit;

namespace Bingebase.MediaServers.Core.Tests;

public class PairingTests : IDisposable
{
    private const string CodeJson = "{\"device_code\":\"DEVICECODE123\",\"user_code\":\"K7Q2ZD\",\"verification_url\":\"https://bingebase.com/activate\",\"expires_in\":900,\"interval\":5}";
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new(Make.Now);
    private readonly Delays _delays = new();

    public PairingTests() => _delays.Clock = _clock;

    public void Dispose() => _dir.Dispose();

    private (PairingManager Pairing, LinkStore Links, FakeServer Server) Setup(Queue<HttpResponseMessage> tokenAnswers, LinkStore? links = null)
    {
        var server = new FakeServer(r => r.Path.EndsWith("/device/code", StringComparison.Ordinal)
            ? FakeServer.Reply(200, CodeJson)
            : r.Path.EndsWith("/device/token", StringComparison.Ordinal)
                ? tokenAnswers.Dequeue()
                : FakeServer.Reply(200, "{\"unlinked\":true}"));
        links ??= new LinkStore(_dir.Path, null, _clock);
        return (new PairingManager(Make.Api(server, _clock), links, _clock, null, _delays.Delay), links, server);
    }

    private static HttpResponseMessage Pending() => FakeServer.Reply(400, "{\"error\":\"authorization_pending\"}");

    private static HttpResponseMessage Token(string token = Make.Token, long link = 182)
        => FakeServer.Reply(200, "{\"access_token\":\"" + token + "\",\"token_type\":\"Bearer\",\"link_id\":" + link + ",\"account\":{\"display_name\":\"Anna\"}}");

    [Fact]
    public async Task Pending_then_approved_stores_the_link()
    {
        var (pairing, links, server) = Setup(new Queue<HttpResponseMessage>(new[] { Pending(), Pending(), Token() }));
        string? linked = null;
        pairing.Linked += user => linked = user;

        var shown = await pairing.StartAsync(Make.UserId, "anna", default);
        await pairing.WaitAsync(Make.UserId);

        Assert.Equal(PairingState.WaitingForApproval, shown.State);
        Assert.Equal("K7Q2ZD", shown.UserCode);
        Assert.Equal(PairingState.Linked, pairing.GetStatus(Make.UserId).State);
        Assert.Equal("Anna", pairing.GetStatus(Make.UserId).AccountDisplayName);
        Assert.Equal(Make.Token, links.TokenFor(Make.UserId));
        Assert.Equal(182, links.Get(Make.UserId)!.LinkId);
        Assert.Equal(Make.UserId, linked);
        Assert.All(_delays.Seen, d => Assert.Equal(TimeSpan.FromSeconds(5), d));
        Assert.Equal(3, server.All.Count(r => r.Path.EndsWith("/device/token", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Cancel_on_the_consent_screen_stops_with_a_message()
    {
        var (pairing, links, _) = Setup(new Queue<HttpResponseMessage>(new[] { Pending(), FakeServer.Reply(400, "{\"error\":\"access_denied\"}") }));

        await pairing.StartAsync(Make.UserId, "anna", default);
        await pairing.WaitAsync(Make.UserId);

        var status = pairing.GetStatus(Make.UserId);
        Assert.Equal(PairingState.Denied, status.State);
        Assert.Equal("Linking was cancelled.", status.Message);
        Assert.Null(links.TokenFor(Make.UserId));
    }

    [Fact]
    public async Task An_expired_code_offers_a_new_one()
    {
        var (pairing, _, _) = Setup(new Queue<HttpResponseMessage>(new[] { FakeServer.Reply(400, "{\"error\":\"expired_token\"}") }));

        await pairing.StartAsync(Make.UserId, "anna", default);
        await pairing.WaitAsync(Make.UserId);

        Assert.Equal(PairingState.Expired, pairing.GetStatus(Make.UserId).State);
    }

    [Fact]
    public async Task Polling_stops_at_the_code_expiry()
    {
        var answers = new Queue<HttpResponseMessage>(Enumerable.Range(0, 400).Select(_ => Pending()));
        var (pairing, _, server) = Setup(answers);

        await pairing.StartAsync(Make.UserId, "anna", default);
        await pairing.WaitAsync(Make.UserId);

        Assert.Equal(PairingState.Expired, pairing.GetStatus(Make.UserId).State);
        Assert.InRange(server.All.Count(r => r.Path.EndsWith("/device/token", StringComparison.Ordinal)), 170, 181);
    }

    [Fact]
    public async Task A_429_while_polling_waits_Retry_After()
    {
        var limited = FakeServer.Reply(429, "{\"error\":\"rate_limit_exceeded\",\"retry_after\":60}", new Dictionary<string, string> { ["Retry-After"] = "60" });
        var (pairing, _, _) = Setup(new Queue<HttpResponseMessage>(new[] { limited, Token() }));

        await pairing.StartAsync(Make.UserId, "anna", default);
        await pairing.WaitAsync(Make.UserId);

        Assert.Equal(new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60) }, _delays.Seen.ToArray());
        Assert.Equal(PairingState.Linked, pairing.GetStatus(Make.UserId).State);
    }

    [Fact]
    public async Task The_feature_off_fails_at_once_with_a_message()
    {
        var server = new FakeServer(_ => FakeServer.Reply(404, "{\"error\":\"not_found\"}"));
        var pairing = new PairingManager(Make.Api(server, _clock), new LinkStore(_dir.Path, null, _clock), _clock, null, _delays.Delay);

        var status = await pairing.StartAsync(Make.UserId, "anna", default);

        Assert.Equal(PairingState.Failed, status.State);
        Assert.Contains("does not offer", status.Message);
    }

    [Fact]
    public async Task Linking_again_retires_the_old_token_first_then_stores_the_new_one()
    {
        var links = Make.LinkedStore(_dir.Path, _clock, token: "bbms_OLDTOKEN");
        var (pairing, _, server) = Setup(new Queue<HttpResponseMessage>(new[] { Token("bbms_NEWTOKEN", 182) }), links);

        await pairing.StartAsync(Make.UserId, "anna", default);
        await pairing.WaitAsync(Make.UserId);

        var calls = server.All;
        var delete = calls.Single(r => r.Method == HttpMethod.Delete);
        Assert.Equal("/api/v1/media_servers/link", delete.Path);
        Assert.Equal("Bearer bbms_OLDTOKEN", delete.Authorization);
        Assert.True(calls.IndexOf(delete) > calls.FindIndex(r => r.Path.EndsWith("/device/token", StringComparison.Ordinal)));
        Assert.Equal("bbms_NEWTOKEN", links.TokenFor(Make.UserId));
    }

    private Outbox QueueTwoStops()
    {
        var outbox = new Outbox(_dir.Path, _clock);
        foreach (var title in new[] { "Heat", "Ronin" })
        {
            outbox.Add(Make.UserId, new CapturedEvent(Wire.EventStop, ItemMapper.Map(Make.Movie(title))!, _clock.UtcNow) { PlayedToCompletion = true });
        }

        return outbox;
    }

    [Fact]
    public async Task Linking_again_to_the_same_account_keeps_the_unsent_events_for_the_new_token()
    {
        var links = Make.LinkedStore(_dir.Path, _clock, token: "bbms_OLDTOKEN", linkId: 182);
        var outbox = QueueTwoStops();
        var server = new FakeServer(r => r.Method == HttpMethod.Delete
            ? FakeServer.Reply(401, "{\"error\":\"invalid_token\"}")
            : r.Path.EndsWith("/device/code", StringComparison.Ordinal) ? FakeServer.Reply(200, CodeJson) : Token("bbms_NEWTOKEN", 182));
        var pairing = new PairingManager(Make.Api(server, _clock), links, _clock, null, _delays.Delay, outbox);

        await pairing.StartAsync(Make.UserId, "anna", default);
        await pairing.WaitAsync(Make.UserId);

        Assert.Equal("bbms_NEWTOKEN", links.TokenFor(Make.UserId));
        Assert.Equal(2, outbox.Count(Make.UserId));
        Assert.Empty(links.Retired());
    }

    [Fact]
    public async Task Linking_again_to_another_account_drops_the_unsent_events()
    {
        var links = Make.LinkedStore(_dir.Path, _clock, token: "bbms_OLDTOKEN", linkId: 182);
        var outbox = QueueTwoStops();
        var server = new FakeServer(r => r.Method == HttpMethod.Delete
            ? FakeServer.Reply(200, "{\"unlinked\":true}")
            : r.Path.EndsWith("/device/code", StringComparison.Ordinal) ? FakeServer.Reply(200, CodeJson) : Token("bbms_NEWTOKEN", 990));
        var pairing = new PairingManager(Make.Api(server, _clock), links, _clock, null, _delays.Delay, outbox);

        await pairing.StartAsync(Make.UserId, "anna", default);
        await pairing.WaitAsync(Make.UserId);

        Assert.Equal("bbms_NEWTOKEN", links.TokenFor(Make.UserId));
        Assert.Equal(990, links.Get(Make.UserId)!.LinkId);
        Assert.Equal(0, outbox.Count(Make.UserId));
        Assert.Contains(server.All, r => r.Method == HttpMethod.Delete && r.Authorization == "Bearer bbms_OLDTOKEN");
    }

    [Fact]
    public void A_401_for_a_token_a_relink_just_replaced_keeps_the_new_link()
    {
        var links = Make.LinkedStore(_dir.Path, _clock, token: "bbms_OLDTOKEN", linkId: 182);
        links.SaveLink(Make.UserId, "anna", new DeviceTokenAnswer("bbms_NEWTOKEN", 182, "Anna"));

        Assert.False(links.MarkUnauthorized(Make.UserId, Wire.ErrorInvalidToken, "bbms_OLDTOKEN"));
        Assert.Equal("bbms_NEWTOKEN", links.TokenFor(Make.UserId));
        Assert.True(links.MarkUnauthorized(Make.UserId, Wire.ErrorInvalidToken, "bbms_NEWTOKEN"));
        Assert.Null(links.TokenFor(Make.UserId));
    }

    [Fact]
    public async Task Linking_again_stores_the_new_token_even_when_the_old_delete_fails()
    {
        var links = Make.LinkedStore(_dir.Path, _clock, token: "bbms_OLDTOKEN");
        var server = new FakeServer(r => r.Method == HttpMethod.Delete
            ? FakeServer.Reply(503, null)
            : r.Path.EndsWith("/device/code", StringComparison.Ordinal) ? FakeServer.Reply(200, CodeJson) : Token("bbms_NEWTOKEN"));
        var pairing = new PairingManager(Make.Api(server, _clock), links, _clock, null, _delays.Delay);

        await pairing.StartAsync(Make.UserId, "anna", default);
        await pairing.WaitAsync(Make.UserId);

        Assert.Equal("bbms_NEWTOKEN", links.TokenFor(Make.UserId));
    }

    [Fact]
    public async Task The_link_limit_stops_with_a_message()
    {
        var (pairing, links, _) = Setup(new Queue<HttpResponseMessage>(new[] { FakeServer.Reply(400, "{\"error\":\"link_limit\",\"max\":20}") }));

        await pairing.StartAsync(Make.UserId, "anna", default);
        await pairing.WaitAsync(Make.UserId);

        var status = pairing.GetStatus(Make.UserId);
        Assert.Equal(PairingState.Failed, status.State);
        Assert.Equal(PairingManager.LinkLimitMessage, status.Message);
        Assert.Null(links.TokenFor(Make.UserId));
    }

    [Fact]
    public async Task An_old_token_whose_delete_failed_is_retried_until_200_or_401_and_never_used_again()
    {
        var links = Make.LinkedStore(_dir.Path, _clock, token: "bbms_OLDTOKEN");
        var deleteAnswers = new Queue<HttpResponseMessage>(new[] { FakeServer.Reply(503, null), FakeServer.Reply(500, null), FakeServer.Reply(401, "{\"error\":\"invalid_token\"}") });
        var server = new FakeServer(r => r.Method == HttpMethod.Delete
            ? deleteAnswers.Dequeue()
            : r.Path.EndsWith("/device/code", StringComparison.Ordinal) ? FakeServer.Reply(200, CodeJson) : Token("bbms_NEWTOKEN"));
        var pairing = new PairingManager(Make.Api(server, _clock), links, _clock, null, _delays.Delay);

        await pairing.StartAsync(Make.UserId, "anna", default);
        await pairing.WaitAsync(Make.UserId);

        Assert.Equal("bbms_NEWTOKEN", links.TokenFor(Make.UserId));
        var retired = Assert.Single(links.Retired());
        Assert.Equal("bbms_OLDTOKEN", retired.Token);
        Assert.Equal(0, await pairing.RetryRetiredAsync(default));

        _clock.UtcNow = retired.NextAttemptUtc;
        Assert.Equal(0, await pairing.RetryRetiredAsync(default));
        _clock.UtcNow = links.Retired()[0].NextAttemptUtc;
        Assert.Equal(1, await pairing.RetryRetiredAsync(default));

        Assert.Empty(links.Retired());
        Assert.Equal(3, server.All.Count(r => r.Method == HttpMethod.Delete && r.Authorization == "Bearer bbms_OLDTOKEN"));
        Assert.Empty(new LinkStore(_dir.Path, null, _clock).Retired());
    }

    [Fact]
    public async Task Unlink_calls_delete_and_forgets_the_link()
    {
        var links = Make.LinkedStore(_dir.Path, _clock);
        var (pairing, _, server) = Setup(new Queue<HttpResponseMessage>(), links);

        await pairing.UnlinkAsync(Make.UserId, default);

        var delete = Assert.Single(server.All);
        Assert.Equal(HttpMethod.Delete, delete.Method);
        Assert.Equal("Bearer " + Make.Token, delete.Authorization);
        Assert.Null(links.Get(Make.UserId));
    }

    [Fact]
    public async Task The_status_never_carries_the_device_code()
    {
        var (pairing, _, _) = Setup(new Queue<HttpResponseMessage>(Enumerable.Range(0, 400).Select(_ => Pending())));

        var status = await pairing.StartAsync(Make.UserId, "anna", default);
        pairing.Cancel(Make.UserId);

        Assert.DoesNotContain("DEVICECODE123", Json.Serialize(new Dictionary<string, object?> { ["c"] = status.UserCode, ["u"] = status.VerificationUrl, ["m"] = status.Message }));
    }
}

public class LinkStoreTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new(Make.Now);

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Links_survive_a_restart_and_the_file_is_restricted()
    {
        var restricted = new List<string>();
        var store = new LinkStore(_dir.Path, restricted.Add, _clock);
        store.SaveLink(Make.UserId, "anna", new DeviceTokenAnswer(Make.Token, 182, "Anna"));

        var again = new LinkStore(_dir.Path, null, _clock);

        Assert.Equal(Make.Token, again.TokenFor(Make.UserId));
        Assert.NotEmpty(restricted);
        Assert.All(restricted, p => Assert.EndsWith(".tmp", p));
        Assert.DoesNotContain(Make.Token, again.Get(Make.UserId)!.ToString());
    }

    [Fact]
    public void A_different_link_id_restarts_the_import()
    {
        var store = Make.LinkedStore(_dir.Path, _clock);
        store.Update(Make.UserId, l =>
        {
            l.FullImportDone = true;
            l.ImportCursor = "full|500";
        });

        store.SaveLink(Make.UserId, "anna", new DeviceTokenAnswer("bbms_x", 182, "Anna"));
        Assert.True(store.Get(Make.UserId)!.FullImportDone);

        store.SaveLink(Make.UserId, "anna", new DeviceTokenAnswer("bbms_y", 999, "Other"));
        Assert.False(store.Get(Make.UserId)!.FullImportDone);
        Assert.Null(store.Get(Make.UserId)!.ImportCursor);
    }

    [Fact]
    public void A_corrupt_links_file_is_set_aside()
    {
        File.WriteAllText(Path.Combine(_dir.Path, LinkStore.FileName), "not json");
        var log = new MemoryLogger();

        var store = new LinkStore(_dir.Path, null, _clock, log);

        Assert.Empty(store.All());
        Assert.Contains(Directory.GetFiles(_dir.Path), f => Path.GetFileName(f).StartsWith("links.json.corrupt-", StringComparison.Ordinal));
    }

    [Fact]
    public void A_401_drops_the_token_and_remembers_why()
    {
        var log = new MemoryLogger();
        var store = Make.LinkedStore(_dir.Path, _clock, log: log);

        store.MarkUnauthorized(Make.UserId, "link_revoked");

        Assert.False(store.Get(Make.UserId)!.IsLinked);
        Assert.Equal("link_revoked", store.Get(Make.UserId)!.Problem);
        Assert.DoesNotContain(Make.Token, log.Text);
        Assert.DoesNotContain(Make.Token, File.ReadAllText(store.FilePath));
    }
}
