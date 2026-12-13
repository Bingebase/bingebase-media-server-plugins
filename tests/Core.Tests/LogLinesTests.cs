// Bingebase media server plugins. GPL-3.0-only.
using System.Net;
using Xunit;

namespace Bingebase.MediaServers.Core.Tests;

/// <summary>The lines an admin reads to follow one play: captured, sent, waiting. No titles, no tokens, no account names.</summary>
public class LogLinesTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new(Make.Now);

    public void Dispose() => _dir.Dispose();

    private static PlaybackSnapshot Play(long position) => new()
    {
        ServerUserId = "AB12CD34-EF56-7890-1234-567890ABCDEF",
        Item = Make.Episode(),
        PositionTicks = position * 10_000_000,
        RuntimeTicks = 2700L * 10_000_000,
        PlaySessionId = "ps-1",
    };

    [Fact]
    public void A_captured_stop_names_type_media_item_user_UTC_time_and_percent()
    {
        var captured = new CapturedEvent(Wire.EventStop, ItemMapper.Map(Make.Movie())!, Make.Now) { PositionSeconds = 2565, DurationSeconds = 2700 };

        Assert.Equal(
            "captured stop movie item 5f2a for server user ab12cd34ef5678901234567890abcdef at 2026-12-11T20:15:03.250Z (95%)",
            LogLines.Captured(captured, Make.UserId));
    }

    [Fact]
    public void A_mark_has_no_percent()
    {
        var captured = new CapturedEvent(Wire.EventPlayed, ItemMapper.Map(Make.Episode())!, Make.Now);

        Assert.Equal(
            "captured played episode item a9f0 for server user ab12cd34ef5678901234567890abcdef at 2026-12-11T20:15:03.250Z",
            LogLines.Captured(captured, Make.UserId));
    }

    [Theory]
    [InlineData(2564L, 2700L, 94)]
    [InlineData(540L, 2700L, 20)]
    [InlineData(3000L, 2700L, 100)]
    [InlineData(0L, 2700L, 0)]
    public void Percent_is_floored_and_capped(long position, long duration, int expected)
    {
        Assert.Equal(expected, LogLines.Percent(position, duration));
    }

    [Fact]
    public void Percent_is_left_out_without_a_runtime()
    {
        Assert.Null(LogLines.Percent(600, null));
        Assert.Null(LogLines.Percent(600, 0));
        Assert.Null(LogLines.Percent(null, 2700));
    }

    [Fact]
    public void A_sent_line_counts_each_status_and_names_the_ignored_reasons()
    {
        var results = new[]
        {
            new EventResult("a", Wire.StatusOk, null),
            new EventResult("b", Wire.StatusOk, "below_threshold"),
            new EventResult("c", Wire.StatusDuplicate, "same_play"),
            new EventResult("d", Wire.StatusIgnored, "throttled"),
            new EventResult("e", Wire.StatusIgnored, "not_applied"),
            new EventResult("f", Wire.StatusIgnored, "throttled"),
            new EventResult("g", Wire.StatusInvalid, "at_missing"),
        };

        Assert.Equal(
            "sent 7 events for server user ab12: 2 accepted (below_threshold), 1 duplicate (same_play), 3 ignored (not_applied, throttled), 1 invalid (at_missing)",
            LogLines.Sent(7, "ab12", results));
        Assert.Equal(
            "sent 1 event for server user ab12: 1 accepted, 0 duplicate, 0 ignored, 0 invalid",
            LogLines.Sent(1, "ab12", new[] { new EventResult("a", Wire.StatusOk, null) }));
    }

    [Theory]
    [InlineData(0, "0 s")]
    [InlineData(45.2, "46 s")]
    [InlineData(119, "119 s")]
    [InlineData(120, "2 min")]
    [InlineData(3600, "1 h")]
    [InlineData(3600 + 5 * 60, "1 h 5 min")]
    [InlineData(12 * 3600, "12 h")]
    public void Waits_read_in_seconds_minutes_or_hours(double seconds, string expected)
    {
        Assert.Equal(expected, LogLines.Duration(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void A_waiting_line_says_how_many_why_and_when()
    {
        Assert.Equal("4 events waiting (ServerError 503, next try in 2 min)", LogLines.Waiting(4, "ServerError 503", TimeSpan.FromMinutes(2)));
        Assert.Equal("1 event waiting (RateLimited 429 rate_limited, next try in 1 h)", LogLines.Waiting(1, "RateLimited 429 rate_limited", TimeSpan.FromHours(1)));
    }

    [Fact]
    public void Capture_writes_one_info_line_per_event_and_progress_only_at_debug()
    {
        var log = new MemoryLogger();
        var outbox = new Outbox(_dir.Path, _clock);
        var links = Make.LinkedStore(_dir.Path, _clock);
        var capture = new EventCapture(outbox, links, null, _clock, log);

        capture.Start(Play(0));
        _clock.Advance(TimeSpan.FromSeconds(31));
        capture.Progress(Play(31));
        _clock.Advance(TimeSpan.FromMinutes(44));
        capture.Stop(Play(2565));

        var lines = log.Lines.ToList();
        Assert.Equal(3, lines.Count);
        Assert.StartsWith("INFO captured start episode item a9f0 for server user ab12cd34ef5678901234567890abcdef at 2026-12-11T20:15:03.250Z (0%)", lines[0]);
        Assert.StartsWith("DEBUG captured progress episode item a9f0", lines[1]);
        Assert.Equal("INFO captured stop episode item a9f0 for server user ab12cd34ef5678901234567890abcdef at 2026-12-11T20:59:34.250Z (95%)", lines[2]);
        Assert.DoesNotContain("Holston", log.Text);
        Assert.DoesNotContain("Silo", log.Text);
    }

    [Fact]
    public async Task Sending_writes_the_counts_and_a_failure_writes_what_waits_and_when()
    {
        var log = new MemoryLogger();
        var fail = true;
        var server = new FakeServer(r => fail ? FakeServer.Reply(503) : FakeServer.Reply(200, Make.EventsOk(r)));
        var outbox = new Outbox(_dir.Path, _clock);
        var links = Make.LinkedStore(_dir.Path, _clock);
        var sender = new OutboxSender(outbox, links, Make.Api(server, _clock), _clock, log, new RecentErrors(_clock));
        outbox.Add(Make.UserId, new CapturedEvent(Wire.EventStop, ItemMapper.Map(Make.Movie())!, _clock.UtcNow));
        outbox.Add(Make.UserId, new CapturedEvent(Wire.EventPlayed, ItemMapper.Map(Make.Episode())!, _clock.UtcNow));

        await sender.FlushAsync(false, default);
        fail = false;
        await sender.FlushAsync(true, default);

        Assert.Contains(log.Lines, l => l.StartsWith("WARN 2 events waiting (ServerError 503, next try in ", StringComparison.Ordinal));
        Assert.Contains("INFO sent 2 events for server user " + Make.UserId + ": 2 accepted, 0 duplicate, 0 ignored, 0 invalid", log.Lines);
        Assert.DoesNotContain(Make.Token, log.Text);
        Assert.DoesNotContain("Heat", log.Text);
        Assert.DoesNotContain("Anna", log.Text);
    }

    [Fact]
    public async Task A_request_of_progress_ticks_only_is_logged_at_debug()
    {
        var log = new MemoryLogger();
        var server = new FakeServer(r => FakeServer.Reply(200, Make.EventsOk(r)));
        var outbox = new Outbox(_dir.Path, _clock);
        var links = Make.LinkedStore(_dir.Path, _clock);
        var sender = new OutboxSender(outbox, links, Make.Api(server, _clock), _clock, log);
        outbox.Add(Make.UserId, new CapturedEvent(Wire.EventProgress, ItemMapper.Map(Make.Movie())!, _clock.UtcNow) { PositionSeconds = 60, DurationSeconds = 120 });

        await sender.FlushAsync(false, default);

        Assert.Equal(new[] { "DEBUG sent 1 event for server user " + Make.UserId + ": 1 accepted, 0 duplicate, 0 ignored, 0 invalid" }, log.Lines);
    }
}
