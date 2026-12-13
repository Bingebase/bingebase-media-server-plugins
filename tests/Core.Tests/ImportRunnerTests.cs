// Bingebase media server plugins. GPL-3.0-only.
using Xunit;

namespace Bingebase.MediaServers.Core.Tests;

/// <summary>A library of N played movies, read page by page; can fail once at a given offset.</summary>
public sealed class FakeLibrary : IImportSource
{
    private readonly List<MediaItem> _items;

    public FakeLibrary(int count, int unsendableEvery = 0)
    {
        _items = Enumerable.Range(0, count).Select(i => unsendableEvery > 0 && i % unsendableEvery == 0
            ? new MediaItem { Kind = MediaKind.Movie, Title = "Severance.S01E01.WEB-DLRip", ServerItemId = "s" + i }
            : new MediaItem { Kind = MediaKind.Movie, Title = "Movie " + i, Year = 2000, ProviderIds = new Dictionary<string, string?> { ["Tmdb"] = (1000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture) }, ServerItemId = "s" + i, PlayCount = 1, LastPlayed = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(i) }).ToList();
    }

    public List<(DateTime? Since, int Start, int Limit)> Reads { get; } = new();

    public int? CrashAtOffset { get; set; }

    public List<MediaItem>? SinceItems { get; set; }

    public Task<ImportPage> ReadPlayedAsync(string serverUserId, DateTime? savedSinceUtc, int startIndex, int limit, CancellationToken cancellationToken)
    {
        Reads.Add((savedSinceUtc, startIndex, limit));
        if (CrashAtOffset == startIndex)
        {
            CrashAtOffset = null;
            throw new IOException("server stopped");
        }

        var source = savedSinceUtc.HasValue ? SinceItems ?? new List<MediaItem>() : _items;
        var page = source.Skip(startIndex).Take(limit).ToList();
        return Task.FromResult(new ImportPage(page, page.Count, startIndex + page.Count >= source.Count));
    }
}

/// <summary>A fake Bingebase import endpoint: batches are queued, then done on the second status read.</summary>
public sealed class FakeImportServer
{
    public Dictionary<string, int> StatusReads { get; } = new();

    public List<(string BatchId, string? Cursor, bool Final, int Items)> Posts { get; } = new();

    public Queue<HttpResponseMessage> PostOverrides { get; } = new();

    public Queue<HttpResponseMessage> StatusOverrides { get; } = new();

    /// <summary>Batches holding this server item id end "failed" (retries_exhausted).</summary>
    public string? FailItem { get; set; }

    public Dictionary<string, List<string>> BatchItems { get; } = new();

    public HttpResponseMessage Answer(SeenRequest request)
    {
        if (request.Method == HttpMethod.Post)
        {
            if (PostOverrides.Count > 0)
            {
                return PostOverrides.Dequeue();
            }

            var body = request.Json;
            var id = JsonRead.Str(body, "batch_id")!;
            Posts.Add((id, JsonRead.Str(body, "cursor"), JsonRead.Bool(body, "final") ?? false, JsonRead.Arr(body, "items")!.Count));
            BatchItems[id] = JsonRead.Arr(body, "items")!.Cast<Dictionary<string, object?>>().Select(i => JsonRead.Str(i, "serverItemId")!).ToList();
            return FakeServer.Reply(202, "{\"batch_id\":\"" + id + "\",\"state\":\"queued\"}");
        }

        if (StatusOverrides.Count > 0)
        {
            return StatusOverrides.Dequeue();
        }

        var batch = Uri.UnescapeDataString(request.Path.Substring("/api/v1/media_servers/import/".Length));
        StatusReads[batch] = StatusReads.TryGetValue(batch, out var n) ? n + 1 : 1;
        var state = StatusReads[batch] >= 2 ? "done" : "running";
        if (state == "done" && FailItem != null && BatchItems.TryGetValue(batch, out var held) && held.Contains(FailItem))
        {
            return FakeServer.Reply(200, "{\"batch_id\":\"" + batch + "\",\"state\":\"failed\",\"terminal\":true,\"done\":false,\"reason\":\"retries_exhausted\"}");
        }

        return FakeServer.Reply(200, "{\"batch_id\":\"" + batch + "\",\"state\":\"" + state + "\",\"terminal\":" + (state == "done" ? "true" : "false") + ",\"done\":" + (state == "done" ? "true" : "false") + ",\"counts\":{\"received\":1,\"imported\":1,\"unmatched\":0}}");
    }
}

public class ImportRunnerTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new(Make.Now);
    private readonly Delays _delays = new();
    private readonly FakeImportServer _import = new();

    public ImportRunnerTests() => _delays.Clock = _clock;

    public void Dispose() => _dir.Dispose();

    private (ImportRunner Runner, LinkStore Links, FakeServer Server) Setup(IImportSource library, LinkStore? links = null)
    {
        var server = new FakeServer(_import.Answer);
        links ??= Make.LinkedStore(_dir.Path, _clock);
        var runner = new ImportRunner(Make.Api(server, _clock), links, library, new Outbox(_dir.Path, _clock), _clock, null, null, _delays.Delay);
        return (runner, links, server);
    }

    [Fact]
    public async Task A_first_import_goes_in_batches_of_500_with_the_last_one_final()
    {
        var library = new FakeLibrary(1200);
        var (runner, links, _) = Setup(library);

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Equal(new[] { 500, 500, 200 }, _import.Posts.Select(p => p.Items));
        Assert.Equal(new[] { false, false, true }, _import.Posts.Select(p => p.Final));
        Assert.Equal(new[] { "full|500", "full|1000", "full|1200" }, _import.Posts.Select(p => p.Cursor));
        Assert.Equal(3, _import.Posts.Select(p => p.BatchId).Distinct().Count());
        var link = links.Get(Make.UserId)!;
        Assert.True(link.FullImportDone);
        Assert.Null(link.PendingBatchId);
        Assert.Null(link.ImportCursor);
    }

    [Fact]
    public async Task One_batch_in_flight_polled_every_5_seconds_or_slower()
    {
        var (runner, _, server) = Setup(new FakeLibrary(1000));

        await runner.RunAsync(Make.UserId, default);

        Assert.All(_delays.Seen, d => Assert.True(d >= TimeSpan.FromSeconds(5)));
        // Each batch is posted only after the previous one reads done.
        var methods = server.All.Select(r => r.Method == HttpMethod.Post ? "P" : "G").ToList();
        Assert.Equal("PGGPGG", string.Concat(methods));
    }

    [Fact]
    public async Task Items_with_no_provider_ids_are_left_out_but_the_cursor_moves_past_them()
    {
        var (runner, _, _) = Setup(new FakeLibrary(10, unsendableEvery: 5));

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(8, Assert.Single(_import.Posts).Items);
        Assert.Equal(2, result.ItemsNotSendable);
        Assert.Equal("full|10", _import.Posts[0].Cursor);
    }

    [Fact]
    public async Task A_crash_mid_run_resumes_from_the_saved_cursor()
    {
        var library = new FakeLibrary(1200) { CrashAtOffset = 1000 };
        var (runner, links, _) = Setup(library);

        await Assert.ThrowsAsync<IOException>(() => runner.RunAsync(Make.UserId, default));
        Assert.Equal("full|1000", links.Get(Make.UserId)!.ImportCursor);

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Equal(new[] { 0, 500, 1000, 1000 }, library.Reads.Select(r => r.Start));
        Assert.Equal(new[] { 500, 500, 200 }, _import.Posts.Select(p => p.Items));
    }

    [Fact]
    public async Task A_batch_sent_before_a_restart_is_checked_and_not_sent_again()
    {
        var library = new FakeLibrary(700);
        var links = Make.LinkedStore(_dir.Path, _clock);
        links.Update(Make.UserId, l =>
        {
            l.RunStartedAtUtc = _clock.UtcNow;
            l.ImportCursor = "full|0";
            l.PendingBatchId = "sent-before-restart";
            l.PendingCursor = "full|500";
        });
        var (runner, _, _) = Setup(library, links);

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.True(_import.StatusReads.ContainsKey("sent-before-restart"));
        Assert.Equal(500, Assert.Single(library.Reads).Start);
        Assert.Equal(200, Assert.Single(_import.Posts).Items);
    }

    [Fact]
    public async Task A_pending_batch_the_server_never_saw_is_read_again()
    {
        var library = new FakeLibrary(300);
        var links = Make.LinkedStore(_dir.Path, _clock);
        links.Update(Make.UserId, l =>
        {
            l.RunStartedAtUtc = _clock.UtcNow;
            l.ImportCursor = "full|0";
            l.PendingBatchId = "lost";
            l.PendingCursor = "full|300";
            l.PendingFinal = true;
        });
        _import.StatusOverrides.Enqueue(FakeServer.Reply(404, "{\"error\":\"unknown_batch\"}"));
        var (runner, _, _) = Setup(library, links);

        await runner.RunAsync(Make.UserId, default);

        Assert.Equal(0, Assert.Single(library.Reads).Start);
        Assert.Equal(300, Assert.Single(_import.Posts).Items);
    }

    [Fact]
    public async Task Import_in_progress_waits_for_the_other_batch()
    {
        _import.PostOverrides.Enqueue(FakeServer.Reply(409, "{\"error\":\"import_in_progress\",\"batch_id\":\"older\"}"));
        var (runner, _, _) = Setup(new FakeLibrary(10));

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.True(_import.StatusReads["older"] >= 2);
        Assert.Single(_import.Posts);
    }

    [Fact]
    public async Task A_batch_conflict_resends_under_a_new_id()
    {
        _import.PostOverrides.Enqueue(FakeServer.Reply(409, "{\"error\":\"batch_conflict\",\"batch_id\":\"x\"}"));
        var (runner, _, server) = Setup(new FakeLibrary(10));

        await runner.RunAsync(Make.UserId, default);

        var posted = server.All.Where(r => r.Method == HttpMethod.Post).Select(r => JsonRead.Str(r.Json, "batch_id")).ToList();
        Assert.Equal(2, posted.Count);
        Assert.NotEqual(posted[0], posted[1]);
    }

    [Fact]
    public async Task A_failed_batch_is_sent_again_under_a_new_id()
    {
        var (runner, _, server) = Setup(new FakeLibrary(10));
        _import.StatusOverrides.Enqueue(FakeServer.Reply(200, "{\"batch_id\":\"b\",\"state\":\"failed\",\"done\":false}"));

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Equal(2, _import.Posts.Count);
        Assert.NotEqual(_import.Posts[0].BatchId, _import.Posts[1].BatchId);
    }

    [Fact]
    public async Task A_batch_the_server_does_not_know_after_posting_is_sent_again_under_a_new_id()
    {
        _import.StatusOverrides.Enqueue(FakeServer.Reply(404, "{\"error\":\"unknown_batch\"}"));
        var (runner, _, _) = Setup(new FakeLibrary(10));

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Equal(2, _import.Posts.Count);
        Assert.NotEqual(_import.Posts[0].BatchId, _import.Posts[1].BatchId);
    }

    [Fact]
    public async Task A_batch_cancelled_by_a_pause_stops_the_run_and_is_sent_again_next_time()
    {
        _import.StatusOverrides.Enqueue(FakeServer.Reply(200, "{\"batch_id\":\"b\",\"state\":\"cancelled\",\"reason\":\"connection_paused\",\"done\":false}"));
        var library = new FakeLibrary(10);
        var (runner, links, _) = Setup(library);

        var paused = await runner.RunAsync(Make.UserId, default);
        Assert.Equal(ImportOutcome.Paused, paused.Outcome);
        Assert.NotNull(links.Get(Make.UserId)!.PendingBatchId);

        _import.StatusOverrides.Enqueue(FakeServer.Reply(200, "{\"batch_id\":\"b\",\"state\":\"cancelled\",\"reason\":\"connection_paused\",\"done\":false}"));
        var resumed = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, resumed.Outcome);
        Assert.Equal(2, _import.Posts.Count);
        Assert.NotEqual(_import.Posts[0].BatchId, _import.Posts[1].BatchId);
    }

    [Fact]
    public async Task A_batch_cancelled_by_a_revoked_link_unlinks()
    {
        _import.StatusOverrides.Enqueue(FakeServer.Reply(200, "{\"batch_id\":\"b\",\"state\":\"cancelled\",\"reason\":\"link_revoked\",\"done\":false}"));
        var (runner, links, _) = Setup(new FakeLibrary(10));

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.NotLinked, result.Outcome);
        Assert.Equal("link_revoked", links.Get(Make.UserId)!.Problem);
    }

    [Fact]
    public async Task A_failed_batch_is_resent_once_then_halved_down_to_the_single_item_that_fails()
    {
        _import.FailItem = "s2";
        var library = new FakeLibrary(4);
        var (runner, _, _) = Setup(library);

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        // 4 failed, the same 4 under a new id failed, halves: [s0,s1] done, [s2,s3] failed, singles: [s2] failed (skipped), [s3] done.
        Assert.Equal(new[] { 4, 4, 2, 2, 1, 1 }, _import.Posts.Select(p => p.Items));
        Assert.NotEqual(_import.Posts[0].BatchId, _import.Posts[1].BatchId);
        Assert.Equal(_import.BatchItems[_import.Posts[0].BatchId], _import.BatchItems[_import.Posts[1].BatchId]);
        Assert.Equal(new[] { "s2" }, _import.BatchItems[_import.Posts[4].BatchId]);
        Assert.Equal(new[] { "s3" }, _import.BatchItems[_import.Posts[5].BatchId]);
        Assert.Equal(1, result.ItemsFailed);
        Assert.True(_import.Posts.Last().Final);
    }

    [Fact]
    public async Task A_terminal_batch_in_an_unknown_state_stops_the_polling_and_is_never_waited_on_as_done()
    {
        _import.StatusOverrides.Enqueue(FakeServer.Reply(200, "{\"state\":\"running\",\"terminal\":false,\"done\":false}"));
        _import.StatusOverrides.Enqueue(FakeServer.Reply(200, "{\"state\":\"archived\",\"terminal\":true,\"done\":false}"));
        var library = new FakeLibrary(3);
        var (runner, _, server) = Setup(library);

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        // The unknown terminal state is handled like a failed batch: the same items once more under a new id.
        Assert.Equal(new[] { 3, 3 }, _import.Posts.Select(p => p.Items));
        Assert.Equal(2 + 2, server.All.Count(r => r.Method == HttpMethod.Get));
    }

    [Theory]
    [InlineData("{\"state\":\"failed\",\"terminal\":true,\"done\":false}", true, false)]
    [InlineData("{\"state\":\"cancelled\",\"terminal\":true,\"done\":false,\"reason\":\"connection_paused\"}", true, false)]
    [InlineData("{\"state\":\"done\",\"terminal\":true,\"done\":true}", true, true)]
    [InlineData("{\"state\":\"running\",\"terminal\":false,\"done\":false}", false, false)]
    [InlineData("{\"state\":\"failed\",\"done\":false}", true, false)]
    [InlineData("{\"state\":\"queued\"}", false, false)]
    public void Terminal_comes_from_the_flag_or_from_the_state(string json, bool terminal, bool done)
    {
        var status = Wire.ParseImportStatus((Dictionary<string, object?>)Json.Parse(json)!);

        Assert.Equal(terminal, status.IsTerminal);
        Assert.Equal(done, status.Done);
    }

    [Fact]
    public async Task A_413_sends_the_page_again_in_smaller_batches()
    {
        _import.PostOverrides.Enqueue(FakeServer.Reply(413, "{\"error\":\"payload_too_large\",\"max_bytes\":2097152}"));
        var library = new FakeLibrary(600);
        var (runner, _, _) = Setup(library);

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Equal(new[] { 250, 250, 100 }, _import.Posts.Select(p => p.Items));
        Assert.Equal(new[] { 0, 0, 250, 500 }, library.Reads.Select(r => r.Start));
    }

    [Fact]
    public async Task Import_batches_are_sized_by_bytes_as_well_as_by_500_items()
    {
        var library = new FakeLibrary(100);
        var server = new FakeServer(_import.Answer);
        var links = Make.LinkedStore(_dir.Path, _clock);
        var runner = new ImportRunner(Make.Api(server, _clock), links, library, null, _clock, null, null, _delays.Delay, Wire.MaxImportItems, 4000);

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Equal(100, _import.Posts.Sum(p => p.Items));
        Assert.All(server.All.Where(r => r.Method == HttpMethod.Post), r => Assert.True(System.Text.Encoding.UTF8.GetByteCount(r.Body!) <= 4000));
        Assert.True(_import.Posts.Last().Final);
    }

    [Fact]
    public async Task A_paused_connection_stops_the_run_and_keeps_the_cursor()
    {
        _import.PostOverrides.Enqueue(FakeServer.Reply(409, "{\"error\":\"connection_paused\"}"));
        var (runner, links, _) = Setup(new FakeLibrary(10));

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Paused, result.Outcome);
        Assert.Equal("full|0", links.Get(Make.UserId)!.ImportCursor);
    }

    [Fact]
    public async Task A_401_unlinks_and_stops()
    {
        _import.PostOverrides.Enqueue(FakeServer.Reply(401, "{\"error\":\"link_revoked\"}"));
        var (runner, links, _) = Setup(new FakeLibrary(10));

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.NotLinked, result.Outcome);
        Assert.False(links.Get(Make.UserId)!.IsLinked);
    }

    [Fact]
    public async Task A_429_waits_and_retries()
    {
        _import.PostOverrides.Enqueue(FakeServer.Reply(429, "{\"error\":\"rate_limit_exceeded\",\"retry_after\":2}", new Dictionary<string, string> { ["Retry-After"] = "2" }));
        var (runner, _, _) = Setup(new FakeLibrary(10));

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Contains(TimeSpan.FromSeconds(2), _delays.Seen);
    }

    [Fact]
    public async Task Server_errors_retry_a_few_times_then_stop_with_the_cursor_kept()
    {
        for (var i = 0; i < 10; i++)
        {
            _import.PostOverrides.Enqueue(FakeServer.Reply(500, null));
        }

        var (runner, links, _) = Setup(new FakeLibrary(10));

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Stopped, result.Outcome);
        Assert.Equal(5, 10 - _import.PostOverrides.Count);
        Assert.Equal("full|0", links.Get(Make.UserId)!.ImportCursor);
    }

    [Fact]
    public async Task A_422_skips_that_batch()
    {
        _import.PostOverrides.Enqueue(FakeServer.Reply(422, "{\"error\":\"invalid_request\",\"fields\":[\"items\"]}"));
        var (runner, _, _) = Setup(new FakeLibrary(600));

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Equal(100, Assert.Single(_import.Posts).Items);
    }

    [Fact]
    public async Task Catch_up_reads_items_saved_since_the_last_run_with_an_overlap()
    {
        var library = new FakeLibrary(3) { SinceItems = new List<MediaItem> { Make.Movie() } };
        var (runner, links, _) = Setup(library);
        await runner.RunAsync(Make.UserId, default);
        var firstRunStart = links.Get(Make.UserId)!.LastCompletedRunStartedAtUtc!.Value;
        _clock.Advance(TimeSpan.FromHours(6));

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Equal(firstRunStart - ImportRunner.CatchUpOverlap, library.Reads.Last().Since);
        Assert.StartsWith("since|", _import.Posts.Last().Cursor);
        Assert.True(_import.Posts.Last().Final);
    }

    [Fact]
    public async Task A_catch_up_with_nothing_new_sends_nothing()
    {
        var library = new FakeLibrary(3);
        var (runner, _, _) = Setup(library);
        await runner.RunAsync(Make.UserId, default);
        var posts = _import.Posts.Count;

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Equal(posts, _import.Posts.Count);
    }

    [Fact]
    public async Task An_empty_library_still_ends_the_first_import_with_a_final_batch()
    {
        var (runner, links, _) = Setup(new FakeLibrary(0));

        await runner.RunAsync(Make.UserId, default);

        var post = Assert.Single(_import.Posts);
        Assert.True(post.Final);
        Assert.Equal(0, post.Items);
        Assert.True(links.Get(Make.UserId)!.FullImportDone);
    }

    [Fact]
    public async Task Nothing_runs_for_a_user_who_is_not_linked()
    {
        var (runner, _, server) = Setup(new FakeLibrary(10), new LinkStore(_dir.Path, null, _clock));

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.NotLinked, result.Outcome);
        Assert.Empty(server.All);
    }

    [Fact]
    public async Task Import_items_carry_play_count_and_last_played_in_utc()
    {
        var (runner, _, server) = Setup(new FakeLibrary(1));

        await runner.RunAsync(Make.UserId, default);

        var item = (Dictionary<string, object?>)JsonRead.Arr(server.All.First(r => r.Method == HttpMethod.Post).Json, "items")![0]!;
        Assert.Equal(1L, item["playCount"]);
        Assert.Equal("2025-01-01T00:00:00.000Z", item["lastPlayedUtc"]);
    }
}
