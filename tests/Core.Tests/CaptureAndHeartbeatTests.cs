using System.Collections.Generic;
// Bingebase media server plugins. GPL-3.0-only.
using Xunit;

namespace Bingebase.MediaServers.Core.Tests;

public class EventCaptureTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new(Make.Now);

    public void Dispose() => _dir.Dispose();

    private (EventCapture Capture, Outbox Outbox, LinkStore Links) Setup(bool paused = false)
    {
        var outbox = new Outbox(_dir.Path, _clock);
        var links = Make.LinkedStore(_dir.Path, _clock);
        return (new EventCapture(outbox, links, null, _clock, null, () => paused), outbox, links);
    }

    private static PlaybackSnapshot Play(bool paused = false, long position = 600) => new()
    {
        ServerUserId = "AB12CD34-EF56-7890-1234-567890ABCDEF",
        Item = Make.Episode(),
        PositionTicks = position * 10_000_000,
        RuntimeTicks = 2700L * 10_000_000,
        IsPaused = paused,
        PlaySessionId = "ps-1",
        Device = new DeviceInfo { Id = "dev", Name = "Living room TV", Client = "Jellyfin Android TV" },
    };

    [Fact]
    public void Start_progress_and_stop_are_saved_with_positions_device_and_session()
    {
        var (capture, outbox, _) = Setup();

        capture.Start(Play());
        _clock.Advance(TimeSpan.FromSeconds(31));
        capture.Progress(Play(position: 631));
        // Within 10 minutes: older live events leave the outbox unsent (they describe the past).
        _clock.Advance(TimeSpan.FromMinutes(5));
        var stop = Play(position: 2580);
        stop.PlayedToCompletion = true;
        capture.Stop(stop);

        var entries = outbox.Snapshot();
        Assert.Equal(new[] { "start", "progress", "stop" }, entries.Select(e => e.Type));
        Assert.All(entries, e => Assert.Equal(Make.UserId, e.ServerUserId));
        var last = entries[2].Payload;
        Assert.Equal(2580L, last["position_s"]);
        Assert.Equal(2700L, last["duration_s"]);
        Assert.Equal(true, last["played_to_completion"]);
        Assert.Equal("ps-1", last["play_session_id"]);
        Assert.Equal("2026-12-11T20:20:34.250Z", last["at"]);
        Assert.Equal("Jellyfin Android TV", ((Dictionary<string, object?>)last["device"]!)["client"]);
    }

    [Fact]
    public void Progress_is_sent_at_most_every_30_seconds()
    {
        var (capture, outbox, _) = Setup();
        capture.Start(Play());

        for (var i = 0; i < 12; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(10));
            capture.Progress(Play());
        }

        Assert.Equal(new[] { "start", "progress", "progress", "progress", "progress" }, outbox.Snapshot().Select(e => e.Type));
    }

    [Fact]
    public void A_pause_change_is_sent_at_once_as_pause_or_resume()
    {
        var (capture, outbox, _) = Setup();
        capture.Start(Play());

        _clock.Advance(TimeSpan.FromSeconds(2));
        capture.Progress(Play(paused: true));
        _clock.Advance(TimeSpan.FromSeconds(2));
        capture.Progress(Play(paused: true));
        _clock.Advance(TimeSpan.FromSeconds(2));
        capture.Progress(Play(paused: false));

        Assert.Equal(new[] { "start", "pause", "resume" }, outbox.Snapshot().Select(e => e.Type));
    }

    [Fact]
    public void Every_stop_is_sent_even_a_short_one()
    {
        var (capture, outbox, _) = Setup();
        capture.Start(Play());

        capture.Stop(Play(position: 5));

        var stop = outbox.Snapshot().Last();
        Assert.Equal("stop", stop.Type);
        Assert.Equal(5L, stop.Payload["position_s"]);
    }

    [Fact]
    public void Marks_carry_their_time_and_last_played()
    {
        var (capture, outbox, _) = Setup();
        var item = Make.Movie();
        item.LastPlayed = new DateTime(2026, 12, 11, 19, 0, 0, DateTimeKind.Unspecified);

        capture.Mark(Make.UserId, item, Wire.EventPlayed);

        var mark = Assert.Single(outbox.Snapshot());
        Assert.Equal("played", mark.Type);
        Assert.Equal("2026-12-11T20:15:03.250Z", mark.Payload["at"]);
        Assert.Equal("2026-12-11T19:00:00.000Z", ((Dictionary<string, object?>)mark.Payload["item"]!)["lastPlayedUtc"]);
        Assert.False(mark.Payload.ContainsKey("position_s"));
    }

    [Fact]
    public void Nothing_is_captured_for_an_unlinked_user_while_paused_or_for_an_unknown_item()
    {
        var (capture, outbox, _) = Setup();
        capture.Start(new PlaybackSnapshot { ServerUserId = "ffff0000ffff0000ffff0000ffff0000", Item = Make.Movie() });
        capture.Start(new PlaybackSnapshot { ServerUserId = Make.UserId, Item = Make.Movie(" ", null) });
        Assert.Equal(0, outbox.Count());

        var (pausedCapture, pausedOutbox, _) = Setup(paused: true);
        pausedCapture.Stop(Play());
        Assert.Equal(0, pausedOutbox.Count());
    }

    [Fact]
    public void Mark_refuses_a_playback_type()
    {
        var (capture, _, _) = Setup();

        Assert.Throws<ArgumentException>(() => capture.Mark(Make.UserId, Make.Movie(), Wire.EventStop));
    }
}

public class HeartbeatTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new(Make.Now);

    public void Dispose() => _dir.Dispose();

    private static string Answer(string min, bool paused = false)
        => "{\"min_plugin_version\":\"" + min + "\",\"messages\":[],\"link\":{\"id\":182,\"paused\":" + (paused ? "true" : "false") + ",\"watching_now\":true,\"last_error\":\"Movie not found: X\"}}";

    [Fact]
    public async Task Sends_once_per_interval_and_reads_the_link_state()
    {
        var server = new FakeServer(_ => FakeServer.Reply(200, Answer("1.0.0.0", paused: true)));
        var links = Make.LinkedStore(_dir.Path, _clock);
        var outbox = new Outbox(_dir.Path, _clock);
        outbox.Add(Make.UserId, new CapturedEvent(Wire.EventStop, ItemMapper.Map(Make.Movie())!, _clock.UtcNow));
        var errors = new RecentErrors(_clock);
        errors.Add("events", "timeout with " + Make.Token);
        var heartbeat = new HeartbeatService(Make.Api(server, _clock), links, outbox, null, errors, _clock, null, () => 8400);

        Assert.Equal(1, await heartbeat.SendDueAsync(false, default));
        Assert.Equal(0, await heartbeat.SendDueAsync(false, default));
        _clock.Advance(Wire.HeartbeatInterval);
        Assert.Equal(1, await heartbeat.SendDueAsync(false, default));

        var body = server.All[0].Json;
        Assert.Equal(1L, JsonRead.Long(body, "outbox_depth"));
        Assert.Equal(1L, JsonRead.Long(body, "linked_user_count"));
        Assert.Equal(8400L, JsonRead.Long(body, "library_item_count"));
        Assert.DoesNotContain(Make.Token, server.All[0].Body);
        Assert.True(links.Get(Make.UserId)!.ServerPaused);
        Assert.Equal("Movie not found: X", links.Get(Make.UserId)!.LastError);
    }

    [Fact]
    public async Task A_one_minute_timer_never_leaves_more_than_ten_minutes_between_heartbeats()
    {
        // Each answer takes a second, so a tick exactly ten minutes on lands just short of the interval.
        var server = new FakeServer(_ =>
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            return FakeServer.Reply(200, Answer("1.0.0.0"));
        });
        var links = Make.LinkedStore(_dir.Path, _clock);
        var heartbeat = new HeartbeatService(Make.Api(server, _clock), links, new Outbox(_dir.Path, _clock), clock: _clock);
        var sentAt = new List<DateTime>();

        for (var tick = 0; tick < 45; tick++)
        {
            var tickAt = _clock.UtcNow;
            if (await heartbeat.SendDueAsync(false, default) == 1)
            {
                sentAt.Add(tickAt);
            }

            _clock.Advance(TimeSpan.FromMinutes(1) - (_clock.UtcNow - tickAt));
        }

        Assert.True(sentAt.Count >= 5);
        for (var i = 1; i < sentAt.Count; i++)
        {
            var gap = sentAt[i] - sentAt[i - 1];
            Assert.InRange(gap, TimeSpan.FromMinutes(9), Wire.HeartbeatInterval);
        }
    }

    [Fact]
    public async Task A_newer_min_plugin_version_stops_sending_until_an_update()
    {
        var server = new FakeServer(_ => FakeServer.Reply(200, Answer("2.0.0.0")));
        var links = Make.LinkedStore(_dir.Path, _clock);
        var heartbeat = new HeartbeatService(Make.Api(server, _clock), links, new Outbox(_dir.Path, _clock), clock: _clock);

        await heartbeat.SendDueAsync(true, default);

        Assert.StartsWith("min_plugin_version", links.UpdateRequired);
    }

    [Fact]
    public async Task A_401_on_the_heartbeat_unlinks()
    {
        var server = new FakeServer(_ => FakeServer.Reply(401, "{\"error\":\"invalid_token\"}"));
        var links = Make.LinkedStore(_dir.Path, _clock);
        var heartbeat = new HeartbeatService(Make.Api(server, _clock), links, new Outbox(_dir.Path, _clock), clock: _clock);

        await heartbeat.SendDueAsync(true, default);

        Assert.False(links.Get(Make.UserId)!.IsLinked);
        Assert.Equal("invalid_token", links.Get(Make.UserId)!.Problem);
    }

    [Fact]
    public async Task A_link_revoked_on_bingebase_removes_the_catch_ups_list_at_the_next_heartbeat()
    {
        var server = new FakeServer(_ => FakeServer.Reply(401, "{\"error\":\"link_revoked\"}"));
        var links = Make.LinkedStore(_dir.Path, _clock);
        var snapshots = new PlayedSnapshots(_dir.Path);
        links.LinkLost += snapshots.Forget; // as the Jellyfin runtime wires it
        snapshots.Hold(Make.UserId, new[] { "a" });
        snapshots.RunCompleted(Make.UserId);
        Assert.NotNull(snapshots.Known(Make.UserId));
        var heartbeat = new HeartbeatService(Make.Api(server, _clock), links, new Outbox(_dir.Path, _clock), clock: _clock);

        await heartbeat.SendDueAsync(true, default);

        Assert.Equal("link_revoked", links.Get(Make.UserId)!.Problem);
        Assert.Null(snapshots.Known(Make.UserId));
        Assert.Empty(Directory.GetFiles(_dir.Path, PlayedSnapshots.FilePrefix + "*"));
    }
}
