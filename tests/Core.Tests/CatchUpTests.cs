// Bingebase media server plugins. GPL-3.0-only.
using Xunit;

namespace Bingebase.MediaServers.Core.Tests;

/// <summary>
/// A library that works like the Jellyfin catch-up: by last played date since the window start,
/// newest first, then what became played since the last completed run (whatever its date).
/// </summary>
public sealed class SnapshotLibrary : IImportSource, IImportRunEvents
{
    private readonly CatchUpRuns _runs;

    public SnapshotLibrary(PlayedSnapshots snapshots) => _runs = new CatchUpRuns(snapshots);

    /// <summary>Item id, played, last played date.</summary>
    public Dictionary<string, (bool Played, DateTime? LastPlayed)> Items { get; } = new(StringComparer.Ordinal);

    public int Completed { get; private set; }

    public int Builds => _runs.Builds;

    /// <summary>The catch-up read (1 = its first page) at which the server stops.</summary>
    public int? CrashAtRead { get; set; }

    private int _catchUpReads;

    public Task<ImportPage> ReadPlayedAsync(string serverUserId, DateTime? savedSinceUtc, int startIndex, int limit, CancellationToken cancellationToken)
    {
        if (savedSinceUtc != null && ++_catchUpReads == CrashAtRead)
        {
            CrashAtRead = null;
            throw new IOException("server stopped");
        }

        List<string> Played() => Items.Where(p => p.Value.Played).Select(p => p.Key).ToList();
        if (savedSinceUtc == null)
        {
            _runs.FullImportPage(serverUserId, startIndex, Played);
            var all = Played().OrderBy(i => i, StringComparer.Ordinal).ToList();
            var full = all.Skip(startIndex).Take(limit).Select(Item).ToList();
            return Task.FromResult(new ImportPage(full, full.Count, startIndex + full.Count >= all.Count));
        }

        var (ids, isLast) = _runs.Page(
            serverUserId,
            savedSinceUtc.Value,
            startIndex,
            limit,
            since => CatchUpRuns.PlayedSince((from, count) => NewestFirst().Skip(from).Take(count).ToList(), since, 2),
            Played);
        var page = ids.Where(i => Items[i].Played).Select(Item).ToList();
        return Task.FromResult(new ImportPage(page, ids.Count, isLast));
    }

    public void RunCompleted(string serverUserId)
    {
        Completed++;
        _runs.RunCompleted(serverUserId);
    }

    private IEnumerable<KeyValuePair<string, DateTime?>> NewestFirst() => Items
        .Where(p => p.Value.Played)
        .OrderByDescending(p => p.Value.LastPlayed ?? DateTime.MaxValue) // a server may sort empty dates first
        .ThenBy(p => p.Key, StringComparer.Ordinal)
        .Select(p => new KeyValuePair<string, DateTime?>(p.Key, p.Value.LastPlayed));

    private MediaItem Item(string id)
    {
        var tmdb = (5000 + int.Parse(id.Substring(1), System.Globalization.CultureInfo.InvariantCulture)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new MediaItem { Kind = MediaKind.Movie, Title = "Movie " + id, Year = 2000, ProviderIds = new Dictionary<string, string?> { ["Tmdb"] = tmdb }, ServerItemId = id, PlayCount = 1, LastPlayed = Items[id].LastPlayed };
    }
}

public class CatchUpTests : IDisposable
{
    private static readonly DateTime LongAgo = new(2020, 5, 1, 20, 0, 0, DateTimeKind.Utc);

    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new(Make.Now);
    private readonly Delays _delays = new();
    private readonly FakeImportServer _import = new();

    public CatchUpTests() => _delays.Clock = _clock;

    public void Dispose() => _dir.Dispose();

    private ImportRunner Runner(IImportSource library, LinkStore links, TimeSpan? firstCatchUpWindow = null, int batchSize = Wire.MaxImportItems)
    {
        var server = new FakeServer(_import.Answer);
        return new ImportRunner(Make.Api(server, _clock), links, library, new Outbox(_dir.Path, _clock), _clock, null, null, _delays.Delay, batchSize, firstCatchUpWindow: firstCatchUpWindow);
    }

    private List<string> SentIn(int post) => _import.BatchItems[_import.Posts[post].BatchId];

    [Fact]
    public void The_list_is_what_was_played_since_then_what_became_played_whatever_its_date()
    {
        var list = PlayedSnapshots.CatchUpList(new[] { "m9", "m3" }, new[] { "m1", "m3", "m7", "m9", "m8" }, new HashSet<string> { "m1", "m3" });
        Assert.Equal(new[] { "m9", "m3", "m7", "m8" }, list); // by date first; then m7 and m8 (new since the last run), once each

        // Nothing kept yet (the first catch-up after an upgrade): by date only.
        Assert.Equal(new[] { "m9" }, PlayedSnapshots.CatchUpList(new[] { "m9" }, new[] { "m1", "m9" }, null));
    }

    [Fact]
    public void Held_ids_are_kept_only_when_the_run_completes_and_survive_a_restart()
    {
        var snapshots = new PlayedSnapshots(_dir.Path);
        Assert.Null(snapshots.Known(Make.UserId));
        snapshots.RunCompleted(Make.UserId); // nothing held: nothing written
        Assert.Null(snapshots.Known(Make.UserId));

        snapshots.Hold(Make.UserId, new[] { "b", "a", "b" });
        Assert.Null(snapshots.Known(Make.UserId)); // a run that stops keeps the old list

        snapshots.RunCompleted(Make.UserId);
        Assert.Equal(new[] { "a", "b" }, new PlayedSnapshots(_dir.Path).Known(Make.UserId)!.OrderBy(i => i));
        Assert.True(File.Exists(Path.Combine(_dir.Path, PlayedSnapshots.FilePrefix + Make.UserId + ".txt")));

        snapshots.Forget(Make.UserId);
        Assert.Null(snapshots.Known(Make.UserId));
    }

    [Fact]
    public void A_user_id_never_leaves_the_folder()
    {
        var snapshots = new PlayedSnapshots(_dir.Path);
        snapshots.Hold("../../etc/x", new[] { "a" });
        snapshots.RunCompleted("../../etc/x");
        Assert.Single(Directory.GetFiles(_dir.Path, PlayedSnapshots.FilePrefix + "*"));
        Assert.Equal(PlayedSnapshots.FilePrefix + "etcx.txt", Path.GetFileName(Directory.GetFiles(_dir.Path, PlayedSnapshots.FilePrefix + "*")[0]));
    }

    [Fact]
    public async Task A_mark_without_a_date_on_an_item_played_long_ago_is_sent_by_the_next_catch_up()
    {
        var snapshots = new PlayedSnapshots(_dir.Path);
        var library = new SnapshotLibrary(snapshots);
        library.Items["m1"] = (true, LongAgo);
        library.Items["m2"] = (true, LongAgo.AddDays(1));
        library.Items["m3"] = (false, LongAgo); // started long ago, never finished
        var links = Make.LinkedStore(_dir.Path, _clock);
        var runner = Runner(library, links);

        await runner.RunAsync(Make.UserId, default); // the first import
        Assert.Equal(1, library.Completed);
        Assert.Equal(new[] { "m1", "m2" }, snapshots.Known(Make.UserId)!.OrderBy(i => i));

        // A person marks m3 played from a client that sends no date: Jellyfin keeps its 2020 date.
        library.Items["m3"] = (true, LongAgo);
        // And plays m4 today.
        _clock.Advance(TimeSpan.FromHours(6));
        library.Items["m4"] = (true, _clock.UtcNow);
        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Equal(new[] { "m4", "m3" }, SentIn(1)); // by date first, then the undated mark
        Assert.Equal(new[] { "m1", "m2", "m3", "m4" }, snapshots.Known(Make.UserId)!.OrderBy(i => i));

        // The next catch-up sends m4 again (it falls in the one-hour overlap; the server counts it, adds
        // nothing) and not m3.
        _clock.Advance(TimeSpan.FromHours(6));
        await runner.RunAsync(Make.UserId, default);
        Assert.Equal(new[] { "m4" }, SentIn(2));
        Assert.Equal(3, library.Completed);
    }

    [Fact]
    public async Task A_catch_up_cut_by_a_restart_keeps_the_old_list_and_resumes_where_it_stopped()
    {
        var snapshots = new PlayedSnapshots(_dir.Path);
        var library = new SnapshotLibrary(snapshots);
        library.Items["m1"] = (true, LongAgo);
        library.Items["m2"] = (false, LongAgo);
        library.Items["m3"] = (false, LongAgo);
        var links = Make.LinkedStore(_dir.Path, _clock);
        await Runner(library, links, batchSize: 1).RunAsync(Make.UserId, default);

        library.Items["m2"] = (true, LongAgo);
        library.Items["m3"] = (true, LongAgo);
        _clock.Advance(TimeSpan.FromHours(6));
        library.CrashAtRead = 2; // the server stops while the catch-up reads its second page
        await Assert.ThrowsAsync<IOException>(() => Runner(library, links, batchSize: 1).RunAsync(Make.UserId, default));
        Assert.Equal(new[] { "m2" }, SentIn(_import.Posts.Count - 1));
        Assert.Equal(new[] { "m1" }, new PlayedSnapshots(_dir.Path).Known(Make.UserId)!); // not completed: the list did not move

        // After the restart (nothing in memory) the list is built again from the kept one and the run resumes.
        var restarted = new SnapshotLibrary(new PlayedSnapshots(_dir.Path));
        foreach (var pair in library.Items)
        {
            restarted.Items[pair.Key] = pair.Value;
        }

        var again = await Runner(restarted, links, batchSize: 1).RunAsync(Make.UserId, default);
        Assert.Equal(ImportOutcome.Completed, again.Outcome);
        Assert.Equal(new[] { "m3" }, SentIn(_import.Posts.Count - 1));
        // The list was built again mid-run: its played ids are not kept (see the next test); the next
        // catch-up sends m2 and m3 once more, which the server counts and does not add.
        Assert.Equal(new[] { "m1" }, new PlayedSnapshots(_dir.Path).Known(Make.UserId)!);
    }

    [Fact]
    public async Task The_first_catch_up_after_an_upgrade_reads_a_wider_window_once()
    {
        var library = new FakeLibrary(3) { SinceItems = new List<MediaItem> { Make.Movie() } };
        var links = Make.LinkedStore(_dir.Path, _clock);
        // A link as version 1.0 left it: first import done, no flag.
        var lastRun = _clock.UtcNow - TimeSpan.FromHours(6);
        links.Update(Make.UserId, l =>
        {
            l.FullImportDone = true;
            l.LastCompletedRunStartedAtUtc = lastRun;
        });
        var runner = Runner(library, links, TimeSpan.FromDays(30));

        var start = _clock.UtcNow;
        await runner.RunAsync(Make.UserId, default);
        Assert.Equal(start - TimeSpan.FromDays(30), library.Reads.Last().Since);
        Assert.True(links.Get(Make.UserId)!.CatchUpWidened);
        Assert.True(new LinkStore(_dir.Path, null, _clock).Get(Make.UserId)!.CatchUpWidened); // saved

        var secondStart = links.Get(Make.UserId)!.LastCompletedRunStartedAtUtc!.Value;
        _clock.Advance(TimeSpan.FromHours(6));
        await runner.RunAsync(Make.UserId, default);
        Assert.Equal(secondStart - ImportRunner.CatchUpOverlap, library.Reads.Last().Since); // back to normal
    }

    [Fact]
    public async Task A_new_link_never_takes_the_wider_window()
    {
        var library = new FakeLibrary(3) { SinceItems = new List<MediaItem> { Make.Movie() } };
        var links = Make.LinkedStore(_dir.Path, _clock);
        var runner = Runner(library, links, TimeSpan.FromDays(30));
        await runner.RunAsync(Make.UserId, default); // the first import
        var firstStart = links.Get(Make.UserId)!.LastCompletedRunStartedAtUtc!.Value;
        _clock.Advance(TimeSpan.FromHours(6));

        await runner.RunAsync(Make.UserId, default);

        Assert.Equal(firstStart - ImportRunner.CatchUpOverlap, library.Reads.Last().Since);
    }

    [Fact]
    public void A_resumed_run_finds_its_list_again_at_millisecond_precision()
    {
        var runs = new CatchUpRuns(new PlayedSnapshots(_dir.Path));
        var since = new DateTime(2026, 12, 12, 3, 7, 14, DateTimeKind.Utc).AddTicks(381234); // the clock: ticks
        IReadOnlyList<string> Dated(DateTime _) => new[] { "m1", "m2", "m3" };
        IReadOnlyCollection<string> Now() => new[] { "m1", "m2", "m3" };

        runs.Page(Make.UserId, since, 0, 1, Dated, Now);
        var resumed = DateTime.Parse("2026-12-12T03:07:14.038Z", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal); // the saved cursor: milliseconds
        var (ids, _) = runs.Page(Make.UserId, resumed, 1, 1, Dated, Now);

        Assert.Equal(1, runs.Builds);
        Assert.Equal(new[] { "m2" }, ids);
    }

    [Fact]
    public void The_date_walk_skips_items_without_a_date_and_stops_only_at_a_real_older_date()
    {
        var since = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var rows = new List<KeyValuePair<string, DateTime?>>
        {
            new("n1", null), // a server that sorts empty dates first
            new("n2", null),
            new("a", since.AddDays(5)),
            new("b", since),
            new("n3", null),
            new("c", since.AddSeconds(-1)), // the first real date before the window: the walk ends here
            new("d", since.AddDays(9)), // never reached
        };
        var reads = 0;
        var ids = CatchUpRuns.PlayedSince((from, count) => { reads++; return rows.Skip(from).Take(count).ToList(); }, since, 2);

        Assert.Equal(new[] { "a", "b" }, ids);
        Assert.Equal(3, reads); // pages of 2: n1 n2, a b, n3 c
    }

    [Fact]
    public async Task A_list_built_again_after_a_restart_is_not_kept_so_an_item_it_skipped_comes_next_time()
    {
        var snapshots = new PlayedSnapshots(_dir.Path);
        var library = new SnapshotLibrary(snapshots);
        library.Items["m1"] = (true, LongAgo);
        library.Items["m2"] = (false, LongAgo);
        library.Items["m3"] = (false, LongAgo);
        library.Items["m0"] = (false, LongAgo);
        var links = Make.LinkedStore(_dir.Path, _clock);
        await Runner(library, links, batchSize: 1).RunAsync(Make.UserId, default);

        // Marked without a date: m2 and m3. The catch-up's list is [m2, m3]; it stops after m2.
        library.Items["m2"] = (true, LongAgo);
        library.Items["m3"] = (true, LongAgo);
        _clock.Advance(TimeSpan.FromHours(6));
        library.CrashAtRead = 2;
        await Assert.ThrowsAsync<IOException>(() => Runner(library, links, batchSize: 1).RunAsync(Make.UserId, default));

        // Before the restart, m0 is marked too. The new list is [m0, m2, m3]: from offset 1 it sends
        // m2 and m3 and never m0.
        library.Items["m0"] = (true, LongAgo);
        var restarted = new SnapshotLibrary(new PlayedSnapshots(_dir.Path));
        foreach (var pair in library.Items)
        {
            restarted.Items[pair.Key] = pair.Value;
        }

        var resumed = await Runner(restarted, links, batchSize: 1).RunAsync(Make.UserId, default);
        Assert.Equal(ImportOutcome.Completed, resumed.Outcome);
        Assert.DoesNotContain(_import.Posts.Skip(1).SelectMany(p => _import.BatchItems[p.BatchId]), id => id == "m0");
        Assert.Equal(new[] { "m1" }, new PlayedSnapshots(_dir.Path).Known(Make.UserId)!); // that run's list was not kept

        // So the next catch-up still sees m0 as new, and sends it.
        _clock.Advance(TimeSpan.FromHours(6));
        var posts = _import.Posts.Count;
        await Runner(restarted, links, batchSize: 1).RunAsync(Make.UserId, default);
        Assert.Contains("m0", _import.Posts.Skip(posts).SelectMany(p => _import.BatchItems[p.BatchId]));
        Assert.Equal(new[] { "m0", "m1", "m2", "m3" }, new PlayedSnapshots(_dir.Path).Known(Make.UserId)!.OrderBy(i => i));
    }
}
