// Bingebase media server plugins. GPL-3.0-only.
using Xunit;

namespace Bingebase.MediaServers.Core.Tests;

public class OutboxTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new(Make.Now);

    public void Dispose() => _dir.Dispose();

    private CapturedEvent Stop(DateTime? at = null, string title = "Heat")
        => new(Wire.EventStop, ItemMapper.Map(Make.Movie(title))!, at ?? _clock.UtcNow) { PositionSeconds = 6000, DurationSeconds = 6100, PlayedToCompletion = true, PlaySessionId = "ps1" };

    private CapturedEvent Live(string type = Wire.EventProgress)
        => new(type, ItemMapper.Map(Make.Movie())!, _clock.UtcNow);

    private static List<Dictionary<string, object?>> EntriesOnDisk(string path)
    {
        var root = (Dictionary<string, object?>)Json.Parse(File.ReadAllText(path))!;
        return JsonRead.Arr(root, "entries")!.Cast<Dictionary<string, object?>>().ToList();
    }

    [Fact]
    public void Event_ids_are_dashed_lower_case_uuids()
    {
        var stop = Stop();

        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", stop.Id);
        Assert.Equal(stop.Id, JsonRead.Str(Wire.EventJson(stop), "id"));
    }

    [Fact]
    public void An_event_is_on_disk_before_Add_returns()
    {
        var outbox = new Outbox(_dir.Path, _clock);
        var captured = Stop();

        outbox.Add(Make.UserId, captured);

        var onDisk = Assert.Single(EntriesOnDisk(outbox.FilePath));
        Assert.Equal(captured.Id, JsonRead.Str(onDisk, "id"));
        var payload = JsonRead.Obj(onDisk, "payload")!;
        Assert.Equal("stop", JsonRead.Str(payload, "type"));
        Assert.Equal("2026-12-11T20:15:03.250Z", JsonRead.Str(payload, "at"));
    }

    [Fact]
    public void A_saved_outbox_is_read_back_after_a_restart()
    {
        var folder = Path.Combine(_dir.Path, "restart");
        Directory.CreateDirectory(folder);
        var root = new Dictionary<string, object?>
        {
            ["version"] = 1,
            ["seq"] = 2,
            ["entries"] = new List<object?>
            {
                new Dictionary<string, object?> { ["id"] = "e2", ["seq"] = 2, ["server_user_id"] = Make.UserId, ["type"] = "stop", ["captured_at"] = "2026-12-11T20:00:00.000Z", ["payload"] = new Dictionary<string, object?> { ["id"] = "e2" } },
                new Dictionary<string, object?> { ["id"] = "e1", ["seq"] = 1, ["server_user_id"] = Make.UserId, ["type"] = "played", ["captured_at"] = "2026-12-11T19:00:00.000Z", ["payload"] = new Dictionary<string, object?> { ["id"] = "e1" } },
            },
        };
        File.WriteAllText(Path.Combine(folder, Outbox.FileName), Json.Serialize(root));

        var outbox = new Outbox(folder, _clock);

        Assert.Equal(new[] { "e1", "e2" }, outbox.Snapshot().Select(e => e.Id));
        var next = outbox.Add(Make.UserId, Stop());
        Assert.Equal(3, next.Seq);
    }

    [Fact]
    public void A_corrupt_file_is_set_aside_and_the_outbox_starts_empty()
    {
        var folder = Path.Combine(_dir.Path, "corrupt");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, Outbox.FileName), "{\"entries\": [ {\"id\": tru");
        var log = new MemoryLogger();

        var outbox = new Outbox(folder, _clock, log);

        Assert.Equal(0, outbox.Count());
        Assert.Contains(Directory.GetFiles(folder), f => Path.GetFileName(f).StartsWith("outbox.json.corrupt-", StringComparison.Ordinal));
        outbox.Add(Make.UserId, Stop());
        Assert.Single(EntriesOnDisk(outbox.FilePath));
        Assert.Contains("set aside", log.Text);
    }

    [Fact]
    public void Concurrent_writers_lose_nothing()
    {
        var first = new Outbox(_dir.Path, _clock);
        var second = new Outbox(_dir.Path, _clock);

        Parallel.For(0, 200, i => (i % 2 == 0 ? first : second).Add(Make.UserId, Stop(title: "Movie " + i)));

        Assert.Equal(200, first.Count());
        Assert.Equal(200, second.Count());
        var onDisk = EntriesOnDisk(first.FilePath);
        Assert.Equal(200, onDisk.Count);
        Assert.Equal(200, onDisk.Select(e => JsonRead.Long(e, "seq")).Distinct().Count());
    }

    [Fact]
    public void Live_events_go_after_10_minutes_plays_and_marks_after_30_days()
    {
        var outbox = new Outbox(_dir.Path, _clock);
        outbox.Add(Make.UserId, Live());
        outbox.Add(Make.UserId, Stop());
        outbox.Add(Make.UserId, new CapturedEvent(Wire.EventPlayed, ItemMapper.Map(Make.Movie())!, _clock.UtcNow));

        _clock.Advance(TimeSpan.FromMinutes(11));
        outbox.Prune();
        Assert.Equal(new[] { "stop", "played" }, outbox.Snapshot().Select(e => e.Type));

        _clock.Advance(TimeSpan.FromDays(29));
        outbox.Prune();
        Assert.Equal(2, outbox.Count());

        _clock.Advance(TimeSpan.FromDays(1.1));
        outbox.Prune();
        Assert.Equal(0, outbox.Count());
    }

    [Fact]
    public void Past_the_cap_the_oldest_go_live_events_first()
    {
        const int cap = 50;
        var outbox = new Outbox(_dir.Path, _clock, null, cap);
        var live = outbox.Add(Make.UserId, Live());
        var oldestStop = outbox.Add(Make.UserId, Stop());
        for (var i = 0; i < cap - 1; i++)
        {
            outbox.Add(Make.UserId, Stop());
        }

        Assert.Equal(cap, outbox.Count());
        var ids = outbox.Snapshot().Select(e => e.Id).ToHashSet();
        Assert.DoesNotContain(live.Id, ids);
        Assert.Contains(oldestStop.Id, ids);

        outbox.Add(Make.UserId, Stop());
        Assert.DoesNotContain(oldestStop.Id, outbox.Snapshot().Select(e => e.Id));
    }
}

public class OutboxSenderTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new(Make.Now);

    public void Dispose() => _dir.Dispose();

    private (Outbox Outbox, LinkStore Links, OutboxSender Sender, FakeServer Server, MemoryLogger Log) Setup(Func<SeenRequest, HttpResponseMessage> answer)
    {
        var log = new MemoryLogger();
        var server = new FakeServer(answer);
        var outbox = new Outbox(_dir.Path, _clock, log);
        var links = Make.LinkedStore(_dir.Path, _clock, log: log);
        var sender = new OutboxSender(outbox, links, Make.Api(server, _clock), _clock, log, new RecentErrors(_clock));
        return (outbox, links, sender, server, log);
    }

    private CapturedEvent Stop(string title = "Heat") => new(Wire.EventStop, ItemMapper.Map(Make.Movie(title))!, _clock.UtcNow) { PlayedToCompletion = true };

    [Fact]
    public async Task Sends_in_capture_order_and_empties_the_outbox()
    {
        var (outbox, _, sender, server, _) = Setup(r => FakeServer.Reply(200, Make.EventsOk(r)));
        var a = outbox.Add(Make.UserId, Stop("A"));
        _clock.Advance(TimeSpan.FromMinutes(1));
        var b = outbox.Add(Make.UserId, Stop("B"));
        var c = outbox.Add(Make.UserId, new CapturedEvent(Wire.EventPlayed, ItemMapper.Map(Make.Episode())!, _clock.UtcNow));

        var result = await sender.FlushAsync(false, default);

        Assert.Equal(3, result.Sent);
        Assert.Equal(0, outbox.Count());
        var sent = JsonRead.Arr(server.All.Single().Json, "events")!.Cast<Dictionary<string, object?>>().ToList();
        Assert.Equal(new[] { a.Id, b.Id, c.Id }, sent.Select(e => JsonRead.Str(e, "id")));
        Assert.All(sent, e => Assert.EndsWith("Z", JsonRead.Str(e, "at")));
    }

    [Fact]
    public async Task More_than_100_go_in_several_requests_in_order()
    {
        var (outbox, _, sender, server, _) = Setup(r => FakeServer.Reply(200, Make.EventsOk(r)));
        var ids = Enumerable.Range(0, 250).Select(i => (string?)outbox.Add(Make.UserId, Stop("M" + i)).Id).ToList();

        await sender.FlushAsync(false, default);

        Assert.Equal(new[] { 100, 100, 50 }, server.All.Select(r => JsonRead.Arr(r.Json, "events")!.Count));
        var sentIds = server.All.SelectMany(r => JsonRead.Arr(r.Json, "events")!.Cast<Dictionary<string, object?>>().Select(e => JsonRead.Str(e, "id"))).ToList();
        Assert.Equal(ids, sentIds);
    }

    [Fact]
    public async Task A_resend_keeps_the_id_and_the_original_finish_time()
    {
        var fail = true;
        var (outbox, _, sender, server, _) = Setup(r => fail ? FakeServer.Reply(503, null) : FakeServer.Reply(200, Make.EventsOk(r)));
        var captured = outbox.Add(Make.UserId, Stop());

        await sender.FlushAsync(false, default);
        Assert.Equal(1, outbox.Count());

        _clock.Advance(TimeSpan.FromHours(5));
        fail = false;
        await sender.FlushAsync(false, default);

        Assert.Equal(0, outbox.Count());
        var first = JsonRead.Arr(server.All[0].Json, "events")![0] as Dictionary<string, object?>;
        var second = JsonRead.Arr(server.All[1].Json, "events")![0] as Dictionary<string, object?>;
        Assert.Equal(captured.Id, JsonRead.Str(second, "id"));
        Assert.Equal(JsonRead.Str(first, "id"), JsonRead.Str(second, "id"));
        Assert.Equal("2026-12-11T20:15:03.250Z", JsonRead.Str(second, "at"));
    }

    [Fact]
    public async Task Transient_failures_follow_the_backoff_schedule()
    {
        var (outbox, _, sender, server, _) = Setup(_ => FakeServer.Reply(502, null));
        outbox.Add(Make.UserId, Stop());

        var waits = new List<TimeSpan>();
        for (var i = 0; i < 7; i++)
        {
            await sender.FlushAsync(false, default);
            var (until, _) = outbox.GetBackoff(Make.UserId);
            waits.Add(until!.Value - _clock.UtcNow);

            // Not due yet: nothing is sent.
            var before = server.All.Count;
            await sender.FlushAsync(false, default);
            Assert.Equal(before, server.All.Count);
            _clock.UtcNow = until.Value;
        }

        Assert.Equal(new[] { 30, 60, 120, 240, 480, 960, 1800 }, waits.Select(w => (int)w.TotalSeconds));
        Assert.Equal(1, outbox.Count());
        Assert.Equal(7, outbox.Snapshot()[0].Attempts);
    }

    [Fact]
    public async Task A_forced_flush_ignores_the_backoff()
    {
        var (outbox, _, sender, server, _) = Setup(_ => FakeServer.Reply(500, null));
        outbox.Add(Make.UserId, Stop());
        await sender.FlushAsync(false, default);

        await sender.FlushAsync(true, default);

        Assert.Equal(2, server.All.Count);
    }

    [Fact]
    public async Task A_401_clears_the_token_and_keeps_nothing_queued_for_that_user_only()
    {
        const string other = "ffff0000ffff0000ffff0000ffff0000";
        var (outbox, links, sender, _, log) = Setup(r => r.Authorization == "Bearer " + Make.Token
            ? FakeServer.Reply(401, "{\"error\":\"link_revoked\"}")
            : FakeServer.Reply(200, Make.EventsOk(r)));
        links.SaveLink(other, "ben", new DeviceTokenAnswer("bbms_otherToken", 9, "Ben"));
        outbox.Add(Make.UserId, Stop());
        outbox.Add(other, Stop());

        await sender.FlushAsync(false, default);

        Assert.Equal(0, outbox.Count());
        var link = links.Get(Make.UserId)!;
        Assert.False(link.IsLinked);
        Assert.Equal("link_revoked", link.Problem);
        Assert.True(links.Get(other)!.IsLinked);
        Assert.DoesNotContain(Make.Token, log.Text);
    }

    [Fact]
    public async Task A_404_backs_off_for_hours_and_keeps_the_queue()
    {
        var (outbox, links, sender, _, _) = Setup(_ => FakeServer.Reply(404, "{\"error\":\"not_found\"}"));
        outbox.Add(Make.UserId, Stop());

        await sender.FlushAsync(false, default);

        Assert.Equal(1, outbox.Count());
        Assert.True(links.Get(Make.UserId)!.IsLinked);
        Assert.Equal(TimeSpan.FromHours(1), outbox.GetBackoff(Make.UserId).Until - _clock.UtcNow);
        _clock.Advance(TimeSpan.FromHours(1));
        await sender.FlushAsync(false, default);
        Assert.Equal(TimeSpan.FromHours(2), outbox.GetBackoff(Make.UserId).Until - _clock.UtcNow);
        for (var i = 0; i < 5; i++)
        {
            _clock.UtcNow = outbox.GetBackoff(Make.UserId).Until!.Value;
            await sender.FlushAsync(false, default);
        }

        Assert.Equal(TimeSpan.FromHours(12), outbox.GetBackoff(Make.UserId).Until - _clock.UtcNow);
        Assert.Equal(1, outbox.Count());
    }

    [Fact]
    public async Task A_429_waits_Retry_After()
    {
        var (outbox, _, sender, _, _) = Setup(_ => FakeServer.Reply(429, "{\"error\":\"rate_limit_exceeded\",\"retry_after\":3600}", new Dictionary<string, string> { ["Retry-After"] = "3600" }));
        outbox.Add(Make.UserId, Stop());

        await sender.FlushAsync(false, default);

        Assert.Equal(1, outbox.Count());
        Assert.Equal(TimeSpan.FromHours(1), outbox.GetBackoff(Make.UserId).Until - _clock.UtcNow);
    }

    [Fact]
    public async Task A_422_drops_the_events_and_logs_without_titles_or_tokens()
    {
        var (outbox, _, sender, _, log) = Setup(_ => FakeServer.Reply(422, "{\"error\":\"invalid_request\",\"fields\":[\"events\"]}"));
        outbox.Add(Make.UserId, Stop("A Very Secret Title"));

        var result = await sender.FlushAsync(false, default);

        Assert.Equal(0, outbox.Count());
        Assert.Equal(1, result.Dropped);
        Assert.Contains("invalid_request", log.Text);
        Assert.DoesNotContain("A Very Secret Title", log.Text);
        Assert.DoesNotContain(Make.Token, log.Text);
    }

    [Fact]
    public async Task Unsupported_contract_stops_everything_and_keeps_the_queue()
    {
        var (outbox, links, sender, server, _) = Setup(_ => FakeServer.Reply(400, "{\"error\":\"unsupported_contract\"}"));
        outbox.Add(Make.UserId, Stop());

        await sender.FlushAsync(false, default);
        await sender.FlushAsync(true, default);

        Assert.Single(server.All);
        Assert.Equal(1, outbox.Count());
        Assert.Equal("unsupported_contract", links.UpdateRequired);
    }

    [Fact]
    public async Task Every_listed_result_counts_as_taken_and_unanswered_ones_wait()
    {
        var (outbox, _, sender, _, _) = Setup(r =>
        {
            var first = ((Dictionary<string, object?>)JsonRead.Arr(r.Json, "events")![0]!)["id"];
            return FakeServer.Reply(200, Json.Serialize(new Dictionary<string, object?> { ["results"] = new List<object?> { new Dictionary<string, object?> { ["id"] = first, ["status"] = "duplicate" } } }));
        });
        outbox.Add(Make.UserId, Stop("A"));
        var second = outbox.Add(Make.UserId, Stop("B"));

        await sender.FlushAsync(false, default);

        Assert.Equal(second.Id, Assert.Single(outbox.Snapshot()).Id);
    }

    [Fact]
    public async Task A_413_sends_the_same_events_in_smaller_requests()
    {
        var (outbox, _, sender, server, _) = Setup(r => JsonRead.Arr(r.Json, "events")!.Count > 30
            ? FakeServer.Reply(413, "{\"error\":\"payload_too_large\",\"max_bytes\":524288}")
            : FakeServer.Reply(200, Make.EventsOk(r)));
        for (var i = 0; i < 60; i++)
        {
            outbox.Add(Make.UserId, Stop("M" + i));
        }

        var result = await sender.FlushAsync(false, default);

        Assert.Equal(60, result.Sent);
        Assert.Equal(new[] { 60, 30, 30 }, server.All.Select(r => JsonRead.Arr(r.Json, "events")!.Count));
    }

    [Fact]
    public async Task Requests_are_sized_by_bytes_as_well_as_by_count()
    {
        var server = new FakeServer(r => FakeServer.Reply(200, Make.EventsOk(r)));
        var outbox = new Outbox(_dir.Path, _clock);
        var links = Make.LinkedStore(_dir.Path, _clock);
        var oneEvent = Wire.BodyBytes(Wire.EventsRequest(new[] { Wire.EventJson(Stop("M0")) }));
        var sender = new OutboxSender(outbox, links, Make.Api(server, _clock), _clock, null, null, null, oneEvent * 10);
        for (var i = 0; i < 40; i++)
        {
            outbox.Add(Make.UserId, Stop("M" + (i % 10)));
        }

        var result = await sender.FlushAsync(false, default);

        Assert.Equal(40, result.Sent);
        Assert.All(server.All, r => Assert.True(System.Text.Encoding.UTF8.GetByteCount(r.Body!) <= oneEvent * 10));
        Assert.True(server.All.Count >= 4);
    }

    [Fact]
    public void The_largest_possible_events_request_fits_the_512_KiB_limit()
    {
        var item = Make.Episode();
        item.Title = new string('t', 1000);
        item.SeriesTitle = new string('s', 1000);
        var events = Enumerable.Range(0, Wire.MaxEventsPerRequest).Select(_ => Wire.EventJson(new CapturedEvent(Wire.EventStop, ItemMapper.Map(item)!, _clock.UtcNow)
        {
            PlaySessionId = new string('p', 500),
            PositionSeconds = 1,
            DurationSeconds = 2,
            Device = new DeviceInfo { Id = new string('i', 500), Name = new string('n', 500), Client = new string('c', 500) },
        }));

        Assert.True(Wire.BodyBytes(Wire.EventsRequest(events)) < Wire.MaxBodyBytes);
    }

    [Fact]
    public async Task A_single_event_over_the_size_limit_is_dropped()
    {
        var (outbox, _, sender, _, _) = Setup(_ => FakeServer.Reply(413, null));
        outbox.Add(Make.UserId, Stop());
        outbox.Add(Make.UserId, Stop());

        var result = await sender.FlushAsync(false, default);

        Assert.Equal(2, result.Dropped);
        Assert.Equal(0, outbox.Count());
    }

    [Fact]
    public async Task An_invalid_result_such_as_at_missing_is_dropped_and_logged_without_the_title()
    {
        var (outbox, _, sender, _, log) = Setup(r =>
        {
            var id = ((Dictionary<string, object?>)JsonRead.Arr(r.Json, "events")![0]!)["id"];
            return FakeServer.Reply(200, Json.Serialize(new Dictionary<string, object?> { ["results"] = new List<object?> { new Dictionary<string, object?> { ["id"] = id, ["status"] = "invalid", ["reason"] = "at_missing" } } }));
        });
        outbox.Add(Make.UserId, Stop("A Private Title"));

        await sender.FlushAsync(false, default);

        Assert.Equal(0, outbox.Count());
        Assert.Contains("at_missing", log.Text);
        Assert.DoesNotContain("A Private Title", log.Text);
    }

    [Fact]
    public async Task Nothing_is_sent_for_a_user_who_is_not_linked()
    {
        var (outbox, _, sender, server, _) = Setup(r => FakeServer.Reply(200, Make.EventsOk(r)));
        outbox.Add("99990000999900009999000099990000", Stop());

        var result = await sender.FlushAsync(false, default);

        Assert.Empty(server.All);
        Assert.Equal(1, result.Dropped);
    }

    [Fact]
    public async Task Paused_sync_sends_nothing_and_keeps_everything()
    {
        var server = new FakeServer(r => FakeServer.Reply(200, Make.EventsOk(r)));
        var outbox = new Outbox(_dir.Path, _clock);
        var links = Make.LinkedStore(_dir.Path, _clock);
        var sender = new OutboxSender(outbox, links, Make.Api(server, _clock), _clock, null, null, () => true);
        outbox.Add(Make.UserId, Stop());

        await sender.FlushAsync(true, default);

        Assert.Empty(server.All);
        Assert.Equal(1, outbox.Count());
    }
}
