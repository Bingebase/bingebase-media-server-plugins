// Bingebase media server plugins. GPL-3.0-only.
using System.Collections.Generic;
using Xunit;

namespace Bingebase.MediaServers.Core.Tests;

/// <summary>A media server for two-way sync: one library, each user's played state, the save event raised inline.</summary>
public sealed class FakeTwoWayHost : ITwoWayHost
{
    public List<LibraryEntry> Library { get; } = new();

    /// <summary>The played state per user, then per item.</summary>
    public Dictionary<string, Dictionary<string, PlayedState>> Users { get; } = new(StringComparer.Ordinal);

    /// <summary>The main test user's played state (<see cref="Make.UserId"/>).</summary>
    public Dictionary<string, PlayedState> States => For(Make.UserId);

    public Dictionary<string, PlayedState> For(string serverUserId)
    {
        if (!Users.TryGetValue(serverUserId, out var states))
        {
            states = new Dictionary<string, PlayedState>(StringComparer.Ordinal);
            Users[serverUserId] = states;
        }

        return states;
    }

    /// <summary>Called inside each write, as the servers raise UserDataSaved on the writer's thread.</summary>
    public Action<string, string, PlayedState>? Saved { get; set; }

    public HashSet<string> Failing { get; } = new(StringComparer.Ordinal);

    public List<string> Writes { get; } = new();

    /// <summary>Every write as "user/item".</summary>
    public List<string> Writers { get; } = new();

    public List<string> Restores { get; } = new();

    /// <summary>Played items whose date the plugin moved forward.</summary>
    public List<string> Moves { get; } = new();

    public int LibraryReads { get; private set; }

    public bool UserGone { get; set; }

    /// <summary>Asked before each check: true while the "server" scans its libraries.</summary>
    public Func<bool> Scanning { get; set; } = () => false;

    public int ScanChecks { get; private set; }

    public bool IsLibraryScanRunning()
    {
        ScanChecks++;
        return Scanning();
    }

    /// <summary>Items a user cannot see (library access), per user: like the hosts' visibility check.</summary>
    public Dictionary<string, HashSet<string>> Hidden { get; } = new(StringComparer.Ordinal);

    private bool IsHidden(string serverUserId, string itemId) => Hidden.TryGetValue(serverUserId, out var hidden) && hidden.Contains(itemId);

    /// <summary>False: the server cannot look items up by provider id (the core reads the library).</summary>
    public bool CanLookUp { get; set; } = true;

    public int LookUpCalls { get; private set; }

    public bool UserExists(string serverUserId) => !UserGone;

    /// <summary>The whole server, for every user (what each may see is checked per item).</summary>
    /// <summary>Runs at the start of each library read (tests block or cancel a read with it).</summary>
    public Action<int, CancellationToken>? BeforeRead { get; set; }

    public IReadOnlyList<LibraryEntry> ReadLibrary(CancellationToken cancellationToken)
    {
        LibraryReads++;
        BeforeRead?.Invoke(LibraryReads, cancellationToken);
        return Library.ToList();
    }

    /// <summary>Like the hosts: movies by tmdb or imdb, every episode of a series with a matching id.</summary>
    public IReadOnlyList<LibraryEntry>? LookUp(IReadOnlyList<ChangeItem> items, CancellationToken cancellationToken)
    {
        if (!CanLookUp)
        {
            return null;
        }

        LookUpCalls++;
        static bool Shares(IDictionary<string, string?>? have, IDictionary<string, string> wanted) =>
            ItemMapper.NormalizeIds(have).Any(p => wanted.TryGetValue(p.Key, out var v) && v == p.Value);
        return Library.Where(e => items.Any(i => i.IsMovie
            ? e.Kind == MediaKind.Movie && Shares(e.ProviderIds, i.UniqueIds)
            : e.Kind == MediaKind.Episode && Shares(e.SeriesProviderIds, i.ShowUniqueIds))).ToList();
    }

    public string? Label(string itemId) => Library.FirstOrDefault(e => e.ItemId == itemId)?.Label;

    public PlayedState? GetPlayed(string serverUserId, string itemId, bool visibleOnly = true)
    {
        if (visibleOnly && IsHidden(serverUserId, itemId))
        {
            return null;
        }

        if (For(serverUserId).TryGetValue(itemId, out var state))
        {
            return state.Copy();
        }

        return Library.Any(e => e.ItemId == itemId) ? new PlayedState() : null;
    }

    /// <summary>Like the hosts: writes only while the item is still as the core read it; raises the save event inline.</summary>
    public PlayedState? Write(string serverUserId, string itemId, PlayedState expected, PlayedState target, bool visibleOnly = true)
    {
        if (Failing.Contains(itemId))
        {
            throw new InvalidOperationException("save failed");
        }

        var state = GetPlayed(serverUserId, itemId, visibleOnly);
        if (state == null || !PlayedState.SameWithPosition(state, expected))
        {
            return null;
        }

        For(serverUserId)[itemId] = target.Copy();
        if (target.Played && !state.Played)
        {
            Writes.Add(itemId);
        }
        else if (target.Played)
        {
            Moves.Add(itemId);
        }
        else
        {
            Restores.Add(itemId);
        }

        Writers.Add(serverUserId + "/" + itemId);
        Saved?.Invoke(serverUserId, itemId, target.Copy());
        return target.Copy();
    }

    /// <summary>A person marks the item played in a client: the server counts the play and dates it now.</summary>
    public PlayedState PersonMarksPlayed(string serverUserId, string itemId, DateTime nowUtc)
    {
        var state = GetPlayed(serverUserId, itemId) ?? new PlayedState();
        state.Played = true;
        state.PlayCount++;
        state.LastPlayedUtc = nowUtc;
        state.PositionTicks = 0;
        For(serverUserId)[itemId] = state;
        return state.Copy();
    }

    public LibraryEntry AddMovie(string id, string name, string? tmdb, string? imdb = null)
    {
        var ids = new Dictionary<string, string?>();
        if (tmdb != null)
        {
            ids["Tmdb"] = tmdb;
        }

        if (imdb != null)
        {
            ids["Imdb"] = imdb;
        }

        var entry = new LibraryEntry { Kind = MediaKind.Movie, ItemId = id, Name = name, Year = 2000, ProviderIds = ids };
        Library.Add(entry);
        return entry;
    }

    public LibraryEntry AddEpisode(string id, string seriesId, string seriesName, Dictionary<string, string?> seriesIds, int season, int episode, Dictionary<string, string?>? own = null, int? end = null)
    {
        var entry = new LibraryEntry
        {
            Kind = MediaKind.Episode,
            ItemId = id,
            Name = "Episode " + episode,
            SeriesId = seriesId,
            SeriesName = seriesName,
            SeriesProviderIds = seriesIds,
            SeasonNumber = season,
            EpisodeNumber = episode,
            EpisodeNumberEnd = end,
            ProviderIds = own,
        };
        Library.Add(entry);
        return entry;
    }
}

/// <summary>Builds GET /changes answers.</summary>
public static class Changes
{
    public static Dictionary<string, object?> Movie(string? tmdb, string? imdb = null, string at = "2025-03-01T20:00:00Z")
    {
        var ids = new Dictionary<string, object?>();
        if (tmdb != null)
        {
            ids["tmdb"] = tmdb;
        }

        if (imdb != null)
        {
            ids["imdb"] = imdb;
        }

        return new Dictionary<string, object?> { ["mediaType"] = "movie", ["uniqueIds"] = ids, ["watchedAtUtc"] = at };
    }

    public static Dictionary<string, object?> Episode(Dictionary<string, object?> show, int season, int episode, Dictionary<string, object?>? own = null, string at = "2026-03-01T20:00:00Z")
    {
        return new Dictionary<string, object?>
        {
            ["mediaType"] = "episode",
            ["showUniqueIds"] = show,
            ["uniqueIds"] = own ?? new Dictionary<string, object?>(),
            ["season"] = (long)season,
            ["episode"] = (long)episode,
            ["watchedAtUtc"] = at,
        };
    }

    public static string Ok(string? cursor, bool more, params Dictionary<string, object?>[] items)
    {
        return Json.Serialize(new Dictionary<string, object?>
        {
            ["state"] = "ok",
            ["items"] = items.Cast<object?>().ToList(),
            ["cursor"] = cursor,
            ["more"] = more,
            ["poll_after"] = 300,
        });
    }

    public static string Blocked(string state, string? url = null)
    {
        var body = new Dictionary<string, object?> { ["state"] = state, ["items"] = new List<object?>(), ["more"] = false, ["poll_after"] = 300 };
        if (url != null)
        {
            body[state == "needs_pro" ? "pro_url" : "allow_url"] = url;
        }

        return Json.Serialize(body);
    }

    /// <summary>A server that answers by the request's cursor ("" for none).</summary>
    public static FakeServer ByCursor(Dictionary<string, Func<HttpResponseMessage>> pages)
    {
        return new FakeServer(request =>
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.Query);
            var cursor = query["cursor"] ?? string.Empty;
            return pages.TryGetValue(cursor, out var answer) ? answer() : FakeServer.Reply(500, "{}");
        });
    }
}

public class ChangesWireTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new(Make.Now);

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void The_query_sends_an_integer_limit_and_an_escaped_cursor()
    {
        Assert.Equal("/api/v1/media_servers/changes?limit=500", Wire.ChangesQuery(null, 500));
        Assert.Equal("/api/v1/media_servers/changes?cursor=w1%2B2%20x&limit=1000", Wire.ChangesQuery("w1+2 x", 5000));
        Assert.Equal("/api/v1/media_servers/changes?limit=1", Wire.ChangesQuery("", 0));
    }

    [Fact]
    public async Task An_ok_page_is_read_without_titles_and_with_ids_of_any_form()
    {
        var body = "{\"state\":\"ok\",\"items\":["
            + "{\"mediaType\":\"movie\",\"uniqueIds\":{\"tmdb\":949,\"imdb\":\"tt0113277\"},\"watchedAtUtc\":\"2025-03-01T21:00:00+01:00\"},"
            + "{\"mediaType\":\"episode\",\"showUniqueIds\":{\"tmdb\":\"125988\",\"tvdb\":403245},\"uniqueIds\":{\"tmdb\":\"991002\"},\"season\":1,\"episode\":2,\"watchedAtUtc\":\"2026-03-01T20:00:00Z\"},"
            + "{\"mediaType\":\"movie\",\"uniqueIds\":{\"tvdb\":\"1\"}},"
            + "{\"mediaType\":\"episode\",\"showUniqueIds\":{},\"season\":1,\"episode\":1},"
            + "{\"mediaType\":\"song\"}"
            + "],\"cursor\":\"w146799301\",\"more\":true,\"poll_after\":5}";
        var server = new FakeServer(_ => FakeServer.Reply(200, body));
        var api = Make.Api(server, _clock);

        var (response, answer) = await api.GetChangesAsync(Make.Token, "w1", 500, default);

        Assert.True(response.IsSuccess);
        var request = Assert.Single(server.All);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/api/v1/media_servers/changes", request.Path);
        Assert.Equal("?cursor=w1&limit=500", request.Query);
        Assert.Equal("2", request.Headers["X-Bingebase-Contract"]);
        Assert.Equal("Bearer " + Make.Token, request.Authorization);
        Assert.Equal("ok", answer!.State);
        Assert.Equal(2, answer.Items.Count);
        Assert.Equal(3, answer.Unusable);
        Assert.Equal("949", answer.Items[0].UniqueIds["tmdb"]);
        Assert.Equal(new DateTime(2025, 3, 1, 20, 0, 0, DateTimeKind.Utc), answer.Items[0].WatchedAtUtc);
        Assert.Equal("403245", answer.Items[1].ShowUniqueIds["tvdb"]);
        Assert.Equal(1, answer.Items[1].Season);
        Assert.Equal("w146799301", answer.Cursor);
        Assert.True(answer.More);
        Assert.Equal(Wire.MinPollAfter, answer.PollAfter);
    }

    [Fact]
    public async Task Needs_pro_may_come_without_a_cursor_and_carries_its_link()
    {
        var server = new FakeServer(_ => FakeServer.Reply(200, Changes.Blocked("needs_pro", "https://bingebase.test/pro")));
        var (_, answer) = await Make.Api(server, _clock).GetChangesAsync(Make.Token, null, 500, default);

        Assert.Equal("needs_pro", answer!.State);
        Assert.Null(answer.Cursor);
        Assert.Empty(answer.Items);
        Assert.Equal("https://bingebase.test/pro", answer.ProUrl);
    }

    [Fact]
    public void Links_that_are_not_http_are_never_shown()
    {
        var answer = Wire.ParseChanges(new Dictionary<string, object?> { ["state"] = "not_allowed", ["allow_url"] = "javascript:alert(1)" });
        Assert.Null(answer.AllowUrl);
    }

    [Fact]
    public async Task A_404_means_two_way_sync_does_not_exist_for_the_account()
    {
        var server = new FakeServer(_ => FakeServer.Reply(404, "{\"error\":\"not_found\"}"));
        var (response, answer) = await Make.Api(server, _clock).GetChangesAsync(Make.Token, null, 500, default);

        Assert.Equal(ApiOutcome.FeatureOff, response.Outcome);
        Assert.Null(answer);
    }

    [Theory]
    [InlineData(null, "off")]
    [InlineData("ok", "ok")]
    [InlineData("needs_pro", "needs_pro")]
    [InlineData("not_allowed", "not_allowed")]
    [InlineData("later", "off")]
    public void The_link_status_reads_two_way_and_a_missing_key_is_off(string? value, string expected)
    {
        var link = new Dictionary<string, object?> { ["id"] = 182L };
        if (value != null)
        {
            link["two_way"] = value;
        }

        Assert.Equal(expected, Wire.ParseLink(link)!.TwoWay);
    }

    [Fact]
    public async Task The_heartbeat_keeps_the_two_way_state_on_the_link()
    {
        var server = new FakeServer(_ => FakeServer.Reply(200, "{\"min_plugin_version\":\"1.0.0.0\",\"messages\":[],\"link\":{\"id\":182,\"two_way\":\"not_allowed\"}}"));
        var links = Make.LinkedStore(_dir.Path, _clock);
        Assert.Equal("off", links.Get(Make.UserId)!.TwoWay);

        await new HeartbeatService(Make.Api(server, _clock), links, new Outbox(_dir.Path, _clock), clock: _clock).SendDueAsync(false, default);

        Assert.Equal("not_allowed", links.Get(Make.UserId)!.TwoWay);
        Assert.Equal("not_allowed", new LinkStore(_dir.Path, null, _clock).Get(Make.UserId)!.TwoWay);
    }

    [Fact]
    public async Task The_heartbeat_carries_the_blocked_states_link()
    {
        var body = "{\"min_plugin_version\":\"1.0.0.0\",\"messages\":[],\"link\":{\"id\":182,\"two_way\":\"needs_pro\",\"two_way_pro_url\":\"https://bingebase.test/pro\"}}";
        var server = new FakeServer(_ => FakeServer.Reply(200, body));
        var links = Make.LinkedStore(_dir.Path, _clock);

        await new HeartbeatService(Make.Api(server, _clock), links, new Outbox(_dir.Path, _clock), clock: _clock).SendDueAsync(false, default);

        Assert.Equal("https://bingebase.test/pro", new LinkStore(_dir.Path, null, _clock).Get(Make.UserId)!.TwoWayUrl);
    }

    [Theory]
    [InlineData("needs_pro", "two_way_pro_url", "https://b.test/pro", "https://b.test/pro")]
    [InlineData("not_allowed", "two_way_allow_url", "https://b.test/allow", "https://b.test/allow")]
    [InlineData("not_allowed", "two_way_pro_url", "https://b.test/pro", null)]
    [InlineData("ok", "two_way_pro_url", "https://b.test/pro", null)]
    [InlineData("needs_pro", "two_way_pro_url", "javascript:alert(1)", null)]
    [InlineData("needs_pro", null, null, null)]
    public void The_link_answer_reads_the_link_that_belongs_to_its_state(string state, string? key, string? url, string? expected)
    {
        var link = new Dictionary<string, object?> { ["id"] = 182L, ["two_way"] = state };
        if (key != null)
        {
            link[key] = url;
        }

        Assert.Equal(expected, Wire.ParseLink(link)!.TwoWayUrl);
    }

    [Theory]
    [InlineData("2026-12-11T20:15:03Z", "2026-12-11T20:15:03.000Z")]
    [InlineData("2026-12-11T21:15:03.5+01:00", "2026-12-11T20:15:03.500Z")]
    [InlineData("2026-12-11T20:15:03", null)]
    [InlineData("2026-12-11", null)]
    [InlineData("1765484103", null)]
    public void Watch_times_need_an_offset(string text, string? expected)
    {
        var parsed = Wire.ParseOffsetTime(text);
        Assert.Equal(expected, parsed.HasValue ? UtcTime.ToWire(parsed.Value) : null);
    }
}

public class LibraryIndexTests
{
    private static readonly Dictionary<string, string?> Silo = new() { ["Tmdb"] = "125988", ["Tvdb"] = "403245" };

    private static ChangeItem Item(Dictionary<string, object?> json) => Wire.ParseChangeItem(json)!;

    [Fact]
    public void A_movie_id_and_a_tv_id_with_the_same_number_never_meet()
    {
        var host = new FakeTwoWayHost();
        host.AddMovie("m1", "Number Movie", "1396");
        host.AddEpisode("e1", "s1", "Breaking Bad", new() { ["Tmdb"] = "1396" }, 1, 1);
        var index = new LibraryIndex(host.Library);

        Assert.Equal(new[] { "m1" }, index.Find(Item(Changes.Movie("1396"))).Select(e => e.ItemId));
        Assert.Equal(new[] { "e1" }, index.Find(Item(Changes.Episode(new() { ["tmdb"] = "1396" }, 1, 1))).Select(e => e.ItemId));
        Assert.Empty(index.Find(Item(Changes.Movie("949"))));
    }

    [Fact]
    public void Every_version_and_duplicate_is_found_by_tmdb_or_imdb()
    {
        var host = new FakeTwoWayHost();
        host.AddMovie("4k", "Heat", "949");
        host.AddMovie("1080p", "Heat", "949", "tt0113277");
        host.AddMovie("imdb-only", "Heat", null, "tt0113277");
        host.AddMovie("other", "Heat (1986)", "1234");
        var index = new LibraryIndex(host.Library);

        var found = index.Find(Item(Changes.Movie("949", "tt0113277"))).Select(e => e.ItemId).OrderBy(x => x);
        Assert.Equal(new[] { "1080p", "4k", "imdb-only" }, found);
    }

    [Fact]
    public void An_item_with_another_id_for_the_same_provider_is_never_a_match()
    {
        var host = new FakeTwoWayHost();
        host.AddMovie("wrong", "Heat", "5555", "tt0113277");
        var index = new LibraryIndex(host.Library);

        Assert.Empty(index.Find(Item(Changes.Movie("949", "tt0113277"))));
    }

    [Fact]
    public void An_episode_is_found_by_its_series_then_its_own_ids_else_its_numbers()
    {
        var host = new FakeTwoWayHost();
        // Another ordering: the episode's own tmdb id sits at S02E05 in this library.
        host.AddEpisode("by-id", "s1", "Silo", Silo, 2, 5, new() { ["Tmdb"] = "991002" });
        host.AddEpisode("by-number", "s1", "Silo", Silo, 1, 2);
        var index = new LibraryIndex(host.Library);

        var show = new Dictionary<string, object?> { ["tvdb"] = "403245" };
        Assert.Equal(new[] { "by-id" }, index.Find(Item(Changes.Episode(show, 1, 2, new() { ["tmdb"] = "991002" }))).Select(e => e.ItemId));
        Assert.Equal(new[] { "by-number" }, index.Find(Item(Changes.Episode(show, 1, 2, new() { ["tmdb"] = "111" }))).Select(e => e.ItemId));
        Assert.Equal(new[] { "by-number" }, index.Find(Item(Changes.Episode(show, 1, 2))).Select(e => e.ItemId));
    }

    [Fact]
    public void An_episode_of_a_series_the_library_does_not_hold_is_not_found_even_by_its_own_ids()
    {
        var host = new FakeTwoWayHost();
        host.AddEpisode("e1", "s1", "Silo", Silo, 1, 2, new() { ["Tmdb"] = "991002" });
        var index = new LibraryIndex(host.Library);

        Assert.Empty(index.Find(Item(Changes.Episode(new() { ["tmdb"] = "999999" }, 1, 2, new() { ["tmdb"] = "991002" }))));
    }

    [Fact]
    public void Duplicate_series_are_each_searched_on_their_own()
    {
        var host = new FakeTwoWayHost();
        host.AddEpisode("a", "s1", "Silo", Silo, 1, 2, new() { ["Tmdb"] = "991002" });
        host.AddEpisode("b", "s2", "Silo", new() { ["Imdb"] = "tt14688458", ["Tmdb"] = "125988" }, 1, 2);
        var index = new LibraryIndex(host.Library);

        var found = index.Find(Item(Changes.Episode(new() { ["tmdb"] = "125988", ["imdb"] = "tt14688458" }, 1, 2, new() { ["tmdb"] = "991002" })));
        Assert.Equal(new[] { "a", "b" }, found.Select(e => e.ItemId).OrderBy(x => x));
    }

    [Fact]
    public void A_multi_episode_file_is_found_by_its_first_episode()
    {
        var host = new FakeTwoWayHost();
        host.AddEpisode("e4-5", "s1", "Breaking Bad", new() { ["Tvdb"] = "81189" }, 1, 4, end: 5);
        var index = new LibraryIndex(host.Library);
        var show = new Dictionary<string, object?> { ["tvdb"] = "81189" };

        Assert.Single(index.Find(Item(Changes.Episode(show, 1, 4))));
        Assert.Empty(index.Find(Item(Changes.Episode(show, 1, 5))));
    }

    [Fact]
    public void Item_ids_come_back_exactly_as_the_host_gave_them()
    {
        var host = new FakeTwoWayHost();
        host.AddMovie("7ed2416e64b41a3d46395fccca7ef38c", "Jellyfin id", "949"); // a GUID, "N" form
        host.AddMovie("7ED2416E64B41A3D46395FCCCA7EF38C", "Upper case", "949"); // kept as text
        host.AddMovie("13", "Emby id", "949");
        host.AddMovie("0013", "Leading zeros", "949"); // kept as text
        host.AddMovie("library://x/1", "Any text", "949");
        var index = new LibraryIndex(host.Library);

        Assert.Equal(
            new[] { "7ed2416e64b41a3d46395fccca7ef38c", "7ED2416E64B41A3D46395FCCCA7EF38C", "13", "0013", "library://x/1" },
            index.Find(Item(Changes.Movie("949"))).Select(e => e.ItemId));
    }

    [Fact]
    public void An_imdb_id_matches_only_the_same_digits()
    {
        var host = new FakeTwoWayHost();
        host.AddMovie("a", "Heat", null, "tt0113277");
        host.AddMovie("b", "Other", null, "tt00113277"); // the same number, other digits: another id
        var index = new LibraryIndex(host.Library);

        Assert.Equal(new[] { "a" }, index.Find(Item(Changes.Movie(null, "tt0113277"))).Select(e => e.ItemId));
    }

    [Fact]
    public void Items_the_server_did_not_identify_are_left_out()
    {
        var host = new FakeTwoWayHost();
        host.AddMovie("file", "Severance.S01E01.WEB-DLRip", null);
        host.AddEpisode("loose", "s9", "Loose", new(), 1, 1);
        var index = new LibraryIndex(host.Library);

        Assert.Equal(0, index.Movies);
        Assert.Equal(0, index.Episodes);
    }
}

public class OwnWritesTests
{
    private static PlayedState Written(int count = 1, int day = 1) => new() { Played = true, PlayCount = count, LastPlayedUtc = new DateTime(2025, 3, day, 20, 0, 0, DateTimeKind.Utc) };

    [Fact]
    public void An_own_write_is_dropped_once_only_with_its_value_and_only_within_its_expiry()
    {
        var clock = new FakeClock(Make.Now);
        var guard = new OwnWrites(clock);

        guard.Register("AB12CD34-EF56-7890-1234-567890ABCDEF", "12", Written());
        Assert.True(guard.TryConsume(Make.UserId, "12", Written()));
        Assert.False(guard.TryConsume(Make.UserId, "12", Written()));

        guard.Register(Make.UserId, "13", Written());
        guard.Settle(Make.UserId, "13", Written());
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.False(guard.TryConsume(Make.UserId, "13", Written()));

        guard.Register(Make.UserId, "14", Written());
        guard.Forget(Make.UserId, "14", Written());
        Assert.False(guard.TryConsume(Make.UserId, "14", Written()));
        Assert.False(guard.TryConsume("another-user", "12", Written()));
        Assert.False(guard.TryConsume(Make.UserId, "12", null));
    }

    [Fact]
    public void An_entry_waits_for_a_slow_write_and_expires_only_after_the_write_returned()
    {
        var clock = new FakeClock(Make.Now);
        var guard = new OwnWrites(clock);

        // The server holds the write 47 seconds, then raises its event as the write returns.
        guard.Register(Make.UserId, "slow", Written());
        clock.Advance(TimeSpan.FromSeconds(47));
        Assert.True(guard.TryConsume(Make.UserId, "slow", Written()));

        // A write that returned without its event: gone after the short time to live.
        guard.Register(Make.UserId, "quiet", Written());
        clock.Advance(TimeSpan.FromSeconds(47));
        guard.Settle(Make.UserId, "quiet", Written());
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal(1, guard.Count);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(guard.TryConsume(Make.UserId, "quiet", Written()));

        // A write that never returns loses its entry after the bound.
        guard.Register(Make.UserId, "stuck", Written());
        clock.Advance(OwnWrites.MaxInFlight + TimeSpan.FromSeconds(1));
        Assert.False(guard.TryConsume(Make.UserId, "stuck", Written()));
    }

    [Fact]
    public void A_person_marking_the_same_item_or_another_inside_the_window_is_never_dropped()
    {
        var clock = new FakeClock(Make.Now);
        var guard = new OwnWrites(clock);
        guard.Register(Make.UserId, "A", Written());

        // The person marks A again a second later: the server counts the play and dates it now.
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(guard.TryConsume(Make.UserId, "A", new PlayedState { Played = true, PlayCount = 2, LastPlayedUtc = clock.UtcNow }));
        // ... or marks A unplayed, or marks B.
        Assert.False(guard.TryConsume(Make.UserId, "A", new PlayedState { Played = false, PlayCount = 0 }));
        Assert.False(guard.TryConsume(Make.UserId, "B", Written()));
        // The plugin's own save of A still arrives and is still dropped.
        Assert.True(guard.TryConsume(Make.UserId, "A", Written()));
        // A date kept to the server's precision still matches.
        guard.Register(Make.UserId, "C", Written());
        var stored = Written();
        stored.LastPlayedUtc = stored.LastPlayedUtc!.Value.AddTicks(4321);
        Assert.True(guard.TryConsume(Make.UserId, "C", stored));
    }
}

public class TwoWaySyncTests : IDisposable
{
    private static readonly Dictionary<string, object?> SiloShow = new() { ["tmdb"] = "125988", ["tvdb"] = "403245" };
    private static readonly Dictionary<string, string?> SiloIds = new() { ["Tmdb"] = "125988", ["Tvdb"] = "403245" };

    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new(Make.Now);
    private readonly Delays _delays = new();
    private readonly MemoryLogger _log = new();
    private readonly FakeTwoWayHost _host = new();
    private LinkStore _links = null!;

    public TwoWaySyncTests()
    {
        _delays.Clock = null;
        _links = Make.LinkedStore(_dir.Path, _clock, log: _log);
        _links.Update(Make.UserId, l => l.TwoWay = Wire.TwoWayOk);
    }

    public void Dispose() => _dir.Dispose();

    private TwoWayService Service(FakeServer server, Func<bool>? paused = null, TwoWayOptions? options = null)
    {
        return new TwoWayService(
            Make.Api(server, _clock),
            _links,
            new TwoWayStore(_dir.Path, _clock, _log),
            new TwoWayJournal(_dir.Path, _clock, _log),
            _host,
            new OwnWrites(_clock),
            new Outbox(_dir.Path, _clock),
            _clock,
            _log,
            null,
            _delays.Delay,
            paused,
            options ?? new TwoWayOptions { WriteBatch = 2 });
    }

    /// <summary>A small library: two versions of Heat, Inception (played), Silo S01E01-E02.</summary>
    private void Library()
    {
        _host.AddMovie("heat-4k", "Heat", "949");
        _host.AddMovie("heat-hd", "Heat", "949", "tt0113277");
        _host.AddMovie("inception", "Inception", "27205");
        _host.States["inception"] = new PlayedState { Played = true, PlayCount = 3, LastPlayedUtc = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        _host.AddEpisode("silo-1", "silo", "Silo", SiloIds, 1, 1);
        _host.AddEpisode("silo-2", "silo", "Silo", SiloIds, 1, 2, new() { ["Tmdb"] = "991002" });
    }

    private static Dictionary<string, Func<HttpResponseMessage>> History() => new()
    {
        [""] = () => FakeServer.Reply(200, Changes.Ok("c1", true,
            Changes.Movie("949", at: "2025-03-01T20:00:00Z"),
            Changes.Movie("27205"),
            Changes.Movie("603"))),
        ["c1"] = () => FakeServer.Reply(200, Changes.Ok("c2", false,
            Changes.Episode(SiloShow, 1, 1, at: "2026-01-01T20:00:00Z"),
            Changes.Episode(SiloShow, 1, 2, new() { ["tmdb"] = "991002" }),
            Changes.Movie("949", at: "2025-06-01T20:00:00Z"),
            Changes.Episode(new() { ["tmdb"] = "1" }, 1, 1))),
    };

    private void Enable(TwoWayService service, string phase = TwoWayPhase.DryRun)
    {
        service.Store.Update(Make.UserId, r =>
        {
            r.LinkId = 182;
            r.Enabled = true;
            r.Phase = phase;
            r.ReconcileRunId = "run-1";
            r.ReconcileStartedAtUtc = _clock.UtcNow;
        });
    }

    [Fact]
    public async Task The_dry_run_counts_what_it_would_mark_and_writes_nothing()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service);

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.DryRun, default);

        Assert.Equal(TwoWayRunOutcome.Completed, result.Outcome);
        Assert.Empty(_host.Writes);
        Assert.Equal(0, service.Journal.Count);
        Assert.Equal(1, _host.LibraryReads);
        var c = result.Counts;
        Assert.Equal(7, c.Read);
        Assert.Equal(1, c.Movies); // Heat once, though watched twice and held in two versions
        Assert.Equal(2, c.Episodes);
        Assert.Equal(4, c.Items);
        Assert.Equal(1, c.AlreadyPlayed); // Inception
        Assert.Equal(2, c.NotInLibrary); // The Matrix, an unknown series
        var rec = service.Store.Get(Make.UserId);
        Assert.Equal(TwoWayPhase.AwaitingApply, rec.Phase);
        Assert.Null(rec.Cursor);
        Assert.Equal(3, rec.DryRun!.Titles);
        // Names come from the library's own items; nothing is named for what the library lacks.
        Assert.Equal(new[] { "Heat (2000)", "Silo S01E01", "Silo S01E02" }, rec.DryRunSample);
        Assert.Contains("would mark 1 movie and 2 episodes (4 items); 1 already played, 2 not in the library", _log.Text);
        Assert.DoesNotContain("Heat", _log.Text);
    }

    [Fact]
    public async Task Apply_marks_every_version_leaves_played_items_alone_and_sets_the_watch_date()
    {
        Library();
        _host.States["silo-1"] = new PlayedState { Played = false, PlayCount = 2, LastPlayedUtc = new DateTime(2023, 5, 5, 0, 0, 0, DateTimeKind.Utc) };
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);

        Assert.Equal(TwoWayRunOutcome.Completed, result.Outcome);
        Assert.Equal(new[] { "heat-4k", "heat-hd", "silo-1", "silo-2" }, _host.Writes.OrderBy(x => x));
        // Heat was watched on 1 March and again on 1 June: the item ends with the last watch's date.
        Assert.Equal(new DateTime(2025, 6, 1, 20, 0, 0, DateTimeKind.Utc), _host.States["heat-4k"].LastPlayedUtc);
        Assert.Equal(new DateTime(2025, 6, 1, 20, 0, 0, DateTimeKind.Utc), _host.States["heat-hd"].LastPlayedUtc);
        Assert.Equal(new[] { "heat-4k", "heat-hd" }, _host.Moves.OrderBy(x => x));
        Assert.Equal(2, result.Counts.DatesMoved);
        Assert.Equal(1, _host.States["heat-4k"].PlayCount);
        Assert.Equal(2, _host.States["silo-1"].PlayCount); // a count that exists is kept
        Assert.Equal(new DateTime(2023, 5, 5, 0, 0, 0, DateTimeKind.Utc), _host.States["silo-1"].LastPlayedUtc); // a date that exists is kept
        Assert.Equal(3, _host.States["inception"].PlayCount); // played: untouched
        var rec = service.Store.Get(Make.UserId);
        Assert.Equal(TwoWayPhase.Live, rec.Phase);
        Assert.Equal("c2", rec.Cursor);
        Assert.Null(rec.ApplyCursor);
        Assert.NotNull(rec.ReconciledAtUtc);
        Assert.Equal(3, rec.Applied!.Titles);
        var journal = service.Journal.Snapshot();
        Assert.Equal(4, journal.Count);
        Assert.All(journal, e => Assert.Equal(JournalEntry.KindReconcile, e.Kind));
        var silo = journal.Single(e => e.ItemId == "silo-1");
        Assert.Equal(2, silo.Before.PlayCount);
        Assert.False(silo.Before.Played);
        Assert.Equal(2, silo.AfterPlayCount);
        var heat = journal.Single(e => e.ItemId == "heat-4k");
        Assert.Null(heat.Before.LastPlayedUtc); // what Undo puts back
        Assert.Equal(new DateTime(2025, 6, 1, 20, 0, 0, DateTimeKind.Utc), heat.AfterLastPlayedUtc);
    }

    [Fact]
    public async Task The_latest_row_of_a_page_wins_whatever_its_order()
    {
        Library();
        var server = new FakeServer(_ => FakeServer.Reply(200, Changes.Ok("c1", false,
            Changes.Movie("949", at: "2025-09-01T20:00:00Z"),
            Changes.Movie("949", at: "2025-01-01T20:00:00Z"))));
        var service = Service(server);
        Enable(service, TwoWayPhase.Live);

        await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);

        Assert.Equal(new DateTime(2025, 9, 1, 20, 0, 0, DateTimeKind.Utc), _host.States["heat-4k"].LastPlayedUtc);
        Assert.Empty(_host.Moves);
    }

    [Fact]
    public async Task A_later_pull_moves_only_a_date_the_plugin_wrote_and_never_a_count()
    {
        Library();
        // silo-1 had a date before the plugin touched it; silo-2 had none.
        _host.States["silo-1"] = new PlayedState { Played = false, PlayCount = 2, LastPlayedUtc = new DateTime(2023, 5, 5, 0, 0, 0, DateTimeKind.Utc) };
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);
        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);
        // Since then a person played Heat HD (count 2); Inception was played here before the plugin existed.
        _host.PersonMarksPlayed(Make.UserId, "heat-hd", new DateTime(2025, 7, 1, 0, 0, 0, DateTimeKind.Utc));
        var later = new FakeServer(_ => FakeServer.Reply(200, Changes.Ok("c3", false,
            Changes.Movie("949", at: "2026-06-01T20:00:00Z"),
            Changes.Movie("27205", at: "2026-06-01T20:00:00Z"),
            Changes.Episode(SiloShow, 1, 1, at: "2026-06-01T20:00:00Z"),
            Changes.Episode(SiloShow, 1, 2, new() { ["tmdb"] = "991002" }, at: "2026-06-01T20:00:00Z"),
            Changes.Episode(SiloShow, 1, 2, new() { ["tmdb"] = "991002" }, at: "2024-01-01T20:00:00Z"))));
        _host.Moves.Clear();

        var result = await Service(later).RunAsync(Make.UserId, TwoWayRunKind.Pull, default);

        var feb = new DateTime(2026, 6, 1, 20, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new[] { "heat-4k", "silo-2" }, _host.Moves.OrderBy(x => x));
        Assert.Equal(feb, _host.States["heat-4k"].LastPlayedUtc);
        Assert.Equal(1, _host.States["heat-4k"].PlayCount);
        Assert.Equal(feb, _host.States["silo-2"].LastPlayedUtc);
        Assert.Equal(2, _host.States["heat-hd"].PlayCount); // changed by a person: left
        Assert.Equal(new DateTime(2025, 7, 1, 0, 0, 0, DateTimeKind.Utc), _host.States["heat-hd"].LastPlayedUtc);
        Assert.Equal(new DateTime(2023, 5, 5, 0, 0, 0, DateTimeKind.Utc), _host.States["silo-1"].LastPlayedUtc); // its own date: never moved
        Assert.Equal(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), _host.States["inception"].LastPlayedUtc); // never the plugin's
        Assert.Equal(2, result.Counts.DatesMoved);
        Assert.Contains("2 dates moved to a later watch", _log.Text);

        // Undo still puts back exactly what the journal recorded first (after a restart: read from disk).
        var again = Service(later);
        var rec = again.Store.Get(Make.UserId);
        var undo = await again.UndoAsync(Make.UserId, rec.ReconcileRunId!, default);
        Assert.Equal(new[] { "heat-4k", "silo-1", "silo-2" }, _host.Restores.OrderBy(x => x));
        Assert.Equal(1, undo.Left);
        Assert.False(_host.States["heat-4k"].Played);
        Assert.Null(_host.States["heat-4k"].LastPlayedUtc);
        Assert.Equal(2, _host.States["silo-1"].PlayCount);
        Assert.Equal(new DateTime(2023, 5, 5, 0, 0, 0, DateTimeKind.Utc), _host.States["silo-1"].LastPlayedUtc);
        Assert.False(_host.States["silo-1"].Played);
    }

    [Fact]
    public async Task Episodes_held_under_a_series_with_other_ids_are_counted_never_matched()
    {
        // This library's Silo carries a TVDB id Bingebase does not know; its episode has the same own TMDB id.
        _host.AddEpisode("odd", "s9", "Silo", new() { ["Tvdb"] = "1" }, 1, 2, new() { ["Tmdb"] = "991002" });
        var server = new FakeServer(_ => FakeServer.Reply(200, Changes.Ok("c1", false,
            Changes.Episode(SiloShow, 1, 2, new() { ["tmdb"] = "991002" }),
            Changes.Episode(SiloShow, 1, 3),
            Changes.Movie("603"))));
        var service = Service(server);
        Enable(service);

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.DryRun, default);

        Assert.Equal(3, result.Counts.NotInLibrary);
        Assert.Equal(2, result.Counts.NotInLibraryEpisodes);
        Assert.Equal(1, result.Counts.SeriesMismatch);
        Assert.Empty(_host.Writes);
        var text = TwoWayView.DryRunText(service.Store.Get(Make.UserId).DryRun!);
        Assert.Equal("Nothing to mark: everything watched on Bingebase that this library holds is already played here. 3 watched titles are not in this library (2 of them episodes). 1 of those episodes is held here under a series whose ids differ from Bingebase's: check that series' TMDB or TVDB id. Press Apply to keep new watches in sync.", text);
        Assert.Equal("3 not in this library (2 episodes), 1 episode held here under a series with other ids.", TwoWayView.SyncText(result.Counts));
        Assert.Contains("3 not in the library (2 episodes, 1 under a series with other ids)", _log.Text);
    }

    [Fact]
    public async Task The_echo_of_a_write_the_server_held_for_a_minute_is_still_dropped()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);
        var echoes = new List<bool>();
        _host.Saved = (user, item, state) =>
        {
            _clock.Advance(TimeSpan.FromMinutes(1)); // the write takes a minute; the event comes as it returns
            echoes.Add(service.OwnWrites.TryConsume(user, item, state));
        };

        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);

        Assert.NotEmpty(echoes);
        Assert.All(echoes, Assert.True);
        Assert.Equal(0, service.OwnWrites.Count);
    }

    [Fact]
    public async Task A_played_echo_a_minute_after_the_write_returned_is_dropped_by_the_journal()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);
        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);
        var written = _host.States["heat-hd"].Copy();

        _clock.Advance(TimeSpan.FromSeconds(60)); // the echo guard's entry is long gone
        Assert.False(service.OwnWrites.TryConsume(Make.UserId, "heat-hd", written));

        Assert.True(service.IsEcho(Make.UserId, "heat-hd", written));
        // A person's mark of the same item (the server counts the play and dates it now) is a mark.
        Assert.False(service.IsEcho(Make.UserId, "heat-hd", new PlayedState { Played = true, PlayCount = written.PlayCount + 1, LastPlayedUtc = _clock.UtcNow }));
        // ... and so is an item the plugin never wrote.
        Assert.False(service.IsEcho(Make.UserId, "inception", _host.States["inception"]));
    }

    [Fact]
    public async Task An_undo_echo_a_minute_after_the_write_returned_is_dropped_once_and_never_for_an_item_undo_left_alone()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);
        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);
        _host.States["heat-4k"].PlayCount = 2; // watched again since: Undo leaves it
        var rec = service.Store.Get(Make.UserId);
        await service.UndoAsync(Make.UserId, rec.ReconcileRunId!, default);
        var unplayed = new PlayedState { Played = false, PlayCount = 0 };

        _clock.Advance(TimeSpan.FromSeconds(60));
        Assert.False(service.OwnWrites.TryConsume(Make.UserId, "heat-hd", unplayed));

        Assert.True(service.IsEcho(Make.UserId, "heat-hd", unplayed));
        // The person then marks it played and unplayed again: that "unplayed" is a mark.
        Assert.False(service.IsEcho(Make.UserId, "heat-hd", unplayed));
        // Undo left Heat 4K alone: a person's "unplayed" of it is a mark, whatever its state.
        Assert.False(service.IsEcho(Make.UserId, "heat-4k", unplayed));
        // Past the window, Undo's write no longer explains an "unplayed".
        _clock.Advance(TwoWayJournal.UndoEchoWindow);
        Assert.False(service.IsEcho(Make.UserId, "silo-2", unplayed));
    }

    [Fact]
    public async Task An_undo_echo_the_guard_dropped_leaves_a_later_unplayed_of_that_item_to_be_sent()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);
        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);
        var echoes = new List<bool>();
        _host.Saved = (user, item, state) => echoes.Add(service.IsEcho(user, item, state));
        var rec = service.Store.Get(Make.UserId);

        await service.UndoAsync(Make.UserId, rec.ReconcileRunId!, default);

        Assert.NotEmpty(echoes);
        Assert.All(echoes, Assert.True);
        _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.False(service.IsEcho(Make.UserId, "heat-hd", new PlayedState { Played = false, PlayCount = 0 }));
    }

    [Fact]
    public async Task The_pause_after_a_batch_is_as_long_as_the_batch_took_and_never_under_half_a_second()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);
        _host.Saved = (_, _, _) => _clock.Advance(TimeSpan.FromSeconds(1.5)); // a slow server: 1.5 s a write

        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);

        Assert.Contains(TimeSpan.FromSeconds(3), _delays.Seen); // a batch of two writes
        Assert.DoesNotContain(_delays.Seen, d => d < TimeSpan.FromMilliseconds(500));

        _delays.Seen.Clear();
        _host.Saved = null;
        Library();
        var quick = Service(Changes.ByCursor(History()));
        Enable(quick, TwoWayPhase.Applying);
        await quick.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);
        Assert.NotEmpty(_delays.Seen);
        Assert.All(_delays.Seen, d => Assert.Equal(TimeSpan.FromMilliseconds(500), d));
    }

    [Fact]
    public async Task Apply_waits_for_a_library_scan_before_it_starts_and_the_page_says_so()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.AwaitingApply);
        var checks = 0;
        string? said = null;
        int writesDuringScan = -1;
        _host.Scanning = () =>
        {
            checks++;
            if (checks == 2)
            {
                said = TwoWayView.Describe(service, _links.Get(Make.UserId), Make.UserId, _clock.UtcNow).statusText;
                writesDuringScan = _host.Writes.Count;
            }

            return checks <= 3; // the scan ends at the fourth look
        };

        Assert.True(service.Apply(Make.UserId));
        await service.WaitAsync(Make.UserId);

        Assert.Equal("Waiting for the library scan to finish. Marked played so far: 0.", said);
        Assert.Equal(0, writesDuringScan);
        Assert.Contains(TimeSpan.FromSeconds(10), _delays.Seen);
        Assert.Equal(TwoWayPhase.Live, service.Store.Get(Make.UserId).Phase);
        Assert.Equal(4, _host.Writes.Count);
        Assert.False(service.IsWaitingForScan(Make.UserId));
        Assert.Contains("waiting for the library scan to finish", _log.Text);
    }

    [Fact]
    public async Task A_scan_that_starts_during_apply_pauses_it_between_batches_and_the_next_page_reads_the_library_again()
    {
        Library();
        var service = Service(Changes.ByCursor(History()), options: new TwoWayOptions { WriteBatch = 2, ReconcilePageSize = 2 });
        Enable(service, TwoWayPhase.Applying);
        var scanLooks = 0;
        var writesAtScan = -1;
        _host.Scanning = () =>
        {
            if (_host.Writes.Count >= 2 && scanLooks < 3)
            {
                scanLooks++;
                writesAtScan = writesAtScan < 0 ? _host.Writes.Count : writesAtScan;
                return true;
            }

            return false;
        };
        var readsBefore = _host.LibraryReads;

        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);

        Assert.Equal(2, writesAtScan); // after the first batch, before the second
        Assert.Equal(4, _host.Writes.Count);
        Assert.Equal(TwoWayPhase.Live, service.Store.Get(Make.UserId).Phase);
        Assert.True(_host.LibraryReads - readsBefore >= 2); // read again after the scan
    }

    [Fact]
    public async Task A_scan_that_never_ends_stops_apply_for_now_with_its_cursor_kept_and_the_wait_can_be_cancelled()
    {
        Library();
        var service = Service(Changes.ByCursor(History()), options: new TwoWayOptions { WriteBatch = 2, ScanWaitMax = TimeSpan.FromMinutes(30) });
        Enable(service, TwoWayPhase.Applying);
        _delays.Clock = _clock; // the poll's waits take their time
        _host.Scanning = () => true;

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);

        Assert.Equal(TwoWayRunOutcome.Stopped, result.Outcome);
        Assert.Empty(_host.Writes);
        var rec = service.Store.Get(Make.UserId);
        Assert.Equal(TwoWayPhase.Applying, rec.Phase);
        Assert.Equal(_clock.UtcNow + TimeSpan.FromMinutes(15), rec.RetryAtUtc);
        Assert.Equal("Two-way sync stopped for now (the library scan did not finish within 30 minutes). It is tried again by itself.", TwoWayView.Describe(service, _links.Get(Make.UserId), Make.UserId, _clock.UtcNow).problem);
        Assert.False(service.IsWaitingForScan(Make.UserId));

        // Switched off (or unlinked, or shutdown) while it waits: the run ends at once.
        using var cancel = new CancellationTokenSource();
        _host.Scanning = () =>
        {
            cancel.Cancel();
            return true;
        };
        var cancelled = await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, cancel.Token);
        Assert.Equal(TwoWayRunOutcome.Cancelled, cancelled.Outcome);
        Assert.False(service.IsWaitingForScan(Make.UserId));
    }

    [Fact]
    public async Task Undo_waits_for_a_scan_and_stops_after_the_longest_wait_with_undo_still_offered()
    {
        Library();
        var service = Service(Changes.ByCursor(History()), options: new TwoWayOptions { WriteBatch = 2, ScanWaitMax = TimeSpan.FromMinutes(30) });
        Enable(service, TwoWayPhase.Applying);
        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);
        var rec = service.Store.Get(Make.UserId);
        _delays.Clock = _clock;

        // A scan that never ends: Undo puts back nothing and stays offered.
        _host.Scanning = () => true;
        var stopped = await service.UndoAsync(Make.UserId, rec.ReconcileRunId!, default);
        Assert.True(stopped.ScanTooLong);
        Assert.Equal(0, stopped.Unmarked);
        Assert.Empty(_host.Restores);
        Assert.True(service.UndoAvailable(service.Store.Get(Make.UserId)));
        Assert.Contains("Undo stays offered", _log.Text);

        // A scan that ends: Undo waits, then puts everything back.
        var looks = 0;
        string? said = null;
        _host.Scanning = () =>
        {
            looks++;
            if (looks == 2)
            {
                said = TwoWayView.Describe(service, _links.Get(Make.UserId), Make.UserId, _clock.UtcNow).undoText;
            }

            return looks <= 2;
        };
        Assert.True(service.Undo(Make.UserId));
        await service.WaitAsync(Make.UserId);
        Assert.Equal("Waiting for the library scan to finish.", said);
        Assert.Equal(4, _host.Restores.Count);
        Assert.False(service.UndoAvailable(service.Store.Get(Make.UserId)));
    }

    [Fact]
    public async Task The_echo_of_each_own_write_is_dropped_and_a_person_click_is_not()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);
        var echoes = new List<bool>();
        _host.Saved = (user, item, state) => echoes.Add(service.OwnWrites.TryConsume(user, item, state));

        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);

        Assert.Equal(6, echoes.Count); // 4 marks, then Heat's two versions moved to the later watch
        Assert.All(echoes, Assert.True);
        Assert.Equal(0, service.OwnWrites.Count);
    }

    [Fact]
    public async Task A_person_marking_an_item_while_the_plugin_writes_it_and_others_is_still_sent()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);
        var sent = new List<string>();
        _host.Saved = (user, item, state) =>
        {
            if (!service.OwnWrites.TryConsume(user, item, state))
            {
                sent.Add(item);
            }

            if (item == "heat-hd" && sent.Count == 0)
            {
                // Inside the window, on the writer's own thread: the person marks Heat 4K again (just written by
                // the plugin) and Inception (another item). Their saves reach the listener as the servers raise them.
                foreach (var person in new[] { "heat-4k", "inception" })
                {
                    var marked = _host.PersonMarksPlayed(user, person, _clock.UtcNow);
                    if (!service.OwnWrites.TryConsume(user, person, marked))
                    {
                        sent.Add(person);
                    }
                }
            }
        };

        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);

        Assert.Equal(new[] { "heat-4k", "inception" }, sent);
    }

    [Fact]
    public async Task A_write_that_throws_is_forgotten_by_the_guard_and_the_journal()
    {
        Library();
        _host.Failing.Add("heat-hd");
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);

        Assert.Equal(1, result.Counts.Failed);
        Assert.DoesNotContain(service.Journal.Snapshot(), e => e.ItemId == "heat-hd");
        Assert.False(service.OwnWrites.TryConsume(Make.UserId, "heat-hd", new PlayedState { Played = true, PlayCount = 1, LastPlayedUtc = new DateTime(2025, 3, 1, 20, 0, 0, DateTimeKind.Utc) }));
    }

    [Fact]
    public async Task The_cursor_is_stored_only_after_a_page_is_applied()
    {
        Library();
        var pages = History();
        pages["c1"] = () => FakeServer.Reply(503, "{}");
        var service = Service(Changes.ByCursor(pages));
        Enable(service, TwoWayPhase.Live);

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);

        Assert.Equal(TwoWayRunOutcome.Stopped, result.Outcome);
        var rec = service.Store.Get(Make.UserId);
        Assert.Equal("c1", rec.Cursor); // page 1 applied, page 2 not
        Assert.Equal(new[] { "heat-4k", "heat-hd" }, _host.Writes);
        Assert.Equal(_clock.UtcNow + TimeSpan.FromSeconds(30), rec.RetryAtUtc);
        Assert.Equal("Bingebase could not be reached", rec.Problem);
    }

    [Fact]
    public async Task A_run_cancelled_in_the_middle_of_a_page_keeps_the_old_cursor()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Live);
        using var cts = new CancellationTokenSource();
        _host.Saved = (_, item, _) =>
        {
            if (item == "heat-4k")
            {
                cts.Cancel();
            }
        };

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, cts.Token);

        Assert.Equal(TwoWayRunOutcome.Cancelled, result.Outcome);
        Assert.Null(service.Store.Get(Make.UserId).Cursor);
        Assert.Equal(new[] { "heat-4k" }, _host.Writes);
        Assert.Equal(new[] { "heat-4k" }, service.Journal.Snapshot().Select(e => e.ItemId));
    }

    [Fact]
    public async Task The_first_sync_resumes_after_a_restart_from_its_saved_cursor()
    {
        Library();
        var pages = History();
        var failSecond = true;
        var inner = pages["c1"];
        pages["c1"] = () => failSecond ? FakeServer.Reply(502, "{}") : inner();
        var server = Changes.ByCursor(pages);
        var service = Service(server);
        Enable(service, TwoWayPhase.Applying);
        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);
        Assert.Equal("c1", service.Store.Get(Make.UserId).ApplyCursor);

        // The server restarts: everything is read back from disk.
        failSecond = false;
        _links = new LinkStore(_dir.Path, null, _clock);
        var again = Service(server);
        var result = await again.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);

        Assert.Equal(TwoWayRunOutcome.Completed, result.Outcome);
        Assert.Equal("?cursor=c1&limit=1000", server.All.Last().Query);
        Assert.Equal(new[] { "heat-4k", "heat-hd", "silo-1", "silo-2" }, _host.Writes.OrderBy(x => x));
        var rec = again.Store.Get(Make.UserId);
        Assert.Equal(TwoWayPhase.Live, rec.Phase);
        Assert.Equal("c2", rec.Cursor);
        Assert.Equal(3, rec.Applied!.Titles);
    }

    [Theory]
    [InlineData("needs_pro")]
    [InlineData("not_allowed")]
    public async Task Needs_pro_and_not_allowed_apply_nothing_and_keep_the_cursor(string state)
    {
        Library();
        var server = new FakeServer(_ => FakeServer.Reply(200, Changes.Blocked(state, "https://bingebase.test/" + state)));
        var service = Service(server);
        Enable(service, TwoWayPhase.Live);
        service.Store.Update(Make.UserId, r => r.Cursor = "c9");

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);

        Assert.Equal(TwoWayRunOutcome.Blocked, result.Outcome);
        Assert.Empty(_host.Writes);
        Assert.Equal(0, _host.LibraryReads);
        var rec = service.Store.Get(Make.UserId);
        Assert.Equal("c9", rec.Cursor);
        Assert.Equal(TwoWayPhase.Live, rec.Phase);
        Assert.True(rec.Enabled);
        Assert.Equal(state, _links.Get(Make.UserId)!.TwoWay);
        Assert.True(_links.Get(Make.UserId)!.IsLinked);
        Assert.Equal("https://bingebase.test/" + state, state == "needs_pro" ? rec.ProUrl : rec.AllowUrl);
        Assert.Contains(state + "; nothing applied", _log.Text);
    }

    [Fact]
    public async Task A_404_turns_two_way_off_quietly_and_changes_nothing_else()
    {
        var server = new FakeServer(_ => FakeServer.Reply(404, "{\"error\":\"not_found\"}"));
        var service = Service(server);
        Enable(service, TwoWayPhase.Live);
        service.Store.Update(Make.UserId, r => r.Cursor = "c9");

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);

        Assert.Equal(TwoWayRunOutcome.Off, result.Outcome);
        Assert.Equal("off", _links.Get(Make.UserId)!.TwoWay);
        Assert.True(_links.Get(Make.UserId)!.IsLinked);
        var rec = service.Store.Get(Make.UserId);
        Assert.Equal("c9", rec.Cursor);
        Assert.Null(rec.Problem);
        Assert.False(TwoWayView.Describe(service, _links.Get(Make.UserId), Make.UserId, _clock.UtcNow).visible);
    }

    [Fact]
    public async Task A_401_unlinks_as_everywhere()
    {
        var server = new FakeServer(_ => FakeServer.Reply(401, "{\"error\":\"link_revoked\"}"));
        var service = Service(server);
        Enable(service, TwoWayPhase.Live);

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);

        Assert.Equal(TwoWayRunOutcome.NotLinked, result.Outcome);
        Assert.False(_links.Get(Make.UserId)!.IsLinked);
        Assert.Equal("link_revoked", _links.Get(Make.UserId)!.Problem);
    }

    [Fact]
    public async Task A_short_429_is_waited_out_and_a_long_one_ends_the_run()
    {
        Library();
        var calls = 0;
        var server = new FakeServer(_ => ++calls == 1
            ? FakeServer.Reply(429, "{\"error\":\"rate_limit_exceeded\",\"retry_after\":20,\"scope\":\"link\"}", new Dictionary<string, string> { ["Retry-After"] = "20" })
            : FakeServer.Reply(200, Changes.Ok("c1", false)));
        var service = Service(server);
        Enable(service, TwoWayPhase.Live);

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);
        Assert.Equal(TwoWayRunOutcome.Completed, result.Outcome);
        Assert.Contains(TimeSpan.FromSeconds(20), _delays.Seen);

        var slow = new FakeServer(_ => FakeServer.Reply(429, "{\"error\":\"rate_limit_exceeded\",\"retry_after\":900,\"scope\":\"link\"}"));
        var service2 = Service(slow);
        var stopped = await service2.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);
        Assert.Equal(TwoWayRunOutcome.Stopped, stopped.Outcome);
        Assert.Equal(_clock.UtcNow + TimeSpan.FromSeconds(900), service2.Store.Get(Make.UserId).RetryAtUtc);
    }

    [Fact]
    public async Task More_false_with_the_same_cursor_is_normal_and_sets_the_next_pull()
    {
        var server = new FakeServer(_ => FakeServer.Reply(200, Changes.Ok("c5", false)));
        var service = Service(server);
        Enable(service, TwoWayPhase.Live);
        service.Store.Update(Make.UserId, r => r.Cursor = "c5");

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);

        Assert.Equal(TwoWayRunOutcome.Completed, result.Outcome);
        var rec = service.Store.Get(Make.UserId);
        Assert.Equal("c5", rec.Cursor);
        Assert.Equal(0, rec.Failures);
        Assert.Equal(_clock.UtcNow + TimeSpan.FromSeconds(300), rec.NextPullAtUtc);
        Assert.Equal(0, _host.LibraryReads); // nothing new: the library is not read
    }

    [Fact]
    public async Task Undo_takes_back_only_what_is_still_as_the_plugin_left_it()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);
        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);
        // Since then: Heat 4K watched again (count 2), Silo S01E01's date changed, Heat HD and S01E02 untouched.
        _host.States["heat-4k"].PlayCount = 2;
        _host.States["silo-1"].LastPlayedUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var rec = service.Store.Get(Make.UserId);
        Assert.True(service.UndoAvailable(rec));
        var echoes = new List<bool>();
        _host.Saved = (user, item, state) => echoes.Add(service.OwnWrites.TryConsume(user, item, state));

        var result = await service.UndoAsync(Make.UserId, rec.ReconcileRunId!, default);

        Assert.Equal(2, result.Unmarked);
        Assert.Equal(2, result.Left);
        Assert.Equal(new[] { "heat-hd", "silo-2" }, _host.Restores.OrderBy(x => x));
        Assert.False(_host.States["heat-hd"].Played);
        Assert.Equal(0, _host.States["heat-hd"].PlayCount);
        Assert.Null(_host.States["heat-hd"].LastPlayedUtc);
        Assert.True(_host.States["heat-4k"].Played);
        Assert.True(_host.States["inception"].Played); // never touched by the sync: never touched by Undo
        Assert.All(echoes, Assert.True);
        rec = service.Store.Get(Make.UserId);
        Assert.NotNull(rec.UndoneAtUtc);
        Assert.False(service.UndoAvailable(rec));
        Assert.Contains("2 items marked unplayed again, 2 left as they were", _log.Text);
        Assert.EndsWith("2 items marked unplayed again, 2 items left as they were because they changed since.", TwoWayView.Describe(service, _links.Get(Make.UserId), Make.UserId, _clock.UtcNow).undoResult);
    }

    [Fact]
    public async Task Undo_is_offered_30_days_then_the_journal_is_pruned()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);
        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);
        var rec = service.Store.Get(Make.UserId);
        Assert.True(service.UndoAvailable(rec));
        Assert.Equal(_clock.UtcNow + TimeSpan.FromDays(30), service.UndoUntil(rec));

        _clock.Advance(TimeSpan.FromDays(31));

        Assert.False(service.UndoAvailable(rec));
        var journal = new TwoWayJournal(_dir.Path, _clock);
        Assert.Equal(0, journal.Count);
    }

    [Fact]
    public async Task Pull_writes_are_journaled_but_never_offered_for_undo()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Live);
        service.Store.Update(Make.UserId, r => r.ReconcileRunId = null);

        await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);

        Assert.All(service.Journal.Snapshot(), e => Assert.Equal(JournalEntry.KindPull, e.Kind));
        Assert.False(service.UndoAvailable(service.Store.Get(Make.UserId)));
        Assert.Equal(4, service.Store.Get(Make.UserId).LastSync!.Items);
    }

    [Fact]
    public void The_journal_is_bounded_and_drops_pull_entries_first()
    {
        var journal = new TwoWayJournal(_dir.Path, _clock, null, maxEntries: 3);
        JournalEntry E(string item, string kind) => new() { ServerUserId = Make.UserId, ItemId = item, Kind = kind, RunId = "r", AtUtc = _clock.UtcNow };

        journal.Append(new[] { E("p1", JournalEntry.KindPull), E("r1", JournalEntry.KindReconcile), E("r2", JournalEntry.KindReconcile) });
        _clock.Advance(TimeSpan.FromSeconds(1));
        journal.Append(new[] { E("r3", JournalEntry.KindReconcile) });

        Assert.Equal(new[] { "r1", "r2", "r3" }, new TwoWayJournal(_dir.Path, _clock).Snapshot().Select(e => e.ItemId));
    }

    [Fact]
    public async Task The_switch_starts_a_dry_run_and_only_apply_writes()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));

        service.SetEnabled(Make.UserId, true);
        await service.WaitAsync(Make.UserId);

        var rec = service.Store.Get(Make.UserId);
        Assert.Equal(TwoWayPhase.AwaitingApply, rec.Phase);
        Assert.Empty(_host.Writes);
        var view = TwoWayView.Describe(service, _links.Get(Make.UserId), Make.UserId, _clock.UtcNow);
        Assert.True(view.canApply);
        Assert.Equal("3 items are watched on Bingebase but not marked here: 1 movie and 2 episodes. 2 watched titles are not in this library (1 of them an episode). Nothing changes until Apply is pressed.", view.statusText);

        Assert.True(service.Apply(Make.UserId));
        await service.WaitAsync(Make.UserId);

        Assert.Equal(TwoWayPhase.Live, service.Store.Get(Make.UserId).Phase);
        Assert.Equal(4, _host.Writes.Count);
        view = TwoWayView.Describe(service, _links.Get(Make.UserId), Make.UserId, _clock.UtcNow);
        Assert.True(view.canUndo);
        Assert.Equal("3 marked played, 1 already played, 2 not in this library (1 episode), 2 dates moved to a later watch.", view.lastSyncText);
    }

    [Fact]
    public async Task After_the_first_sync_new_watches_are_pulled_when_due_and_after_a_heartbeat()
    {
        Library();
        var calls = 0;
        var server = new FakeServer(r =>
        {
            calls++;
            return FakeServer.Reply(200, r.Query.Contains("cursor=c2")
                ? Changes.Ok("c3", false, Changes.Movie("949"))
                : Changes.Ok("c2", false));
        });
        var service = Service(server);
        Enable(service, TwoWayPhase.Live);
        service.Store.Update(Make.UserId, r =>
        {
            r.Cursor = "c2";
            r.NextPullAtUtc = _clock.UtcNow + TimeSpan.FromMinutes(5);
            r.LastPullAtUtc = _clock.UtcNow;
        });
        _links.Update(Make.UserId, l => l.LastHeartbeatAtUtc = _clock.UtcNow - TimeSpan.FromMinutes(1));

        service.Tick();
        await service.WaitAsync(Make.UserId);
        Assert.Equal(0, calls); // not due yet

        _clock.Advance(TimeSpan.FromMinutes(2));
        _links.Update(Make.UserId, l => l.LastHeartbeatAtUtc = _clock.UtcNow);
        service.Tick();
        await service.WaitAsync(Make.UserId);
        Assert.Equal(1, calls); // the heartbeat made it due
        Assert.Equal(new[] { "heat-4k", "heat-hd" }, _host.Writes);
        Assert.Equal("c3", service.Store.Get(Make.UserId).Cursor);
    }

    [Fact]
    public void Linking_never_turns_it_on_and_a_new_pairing_turns_it_off()
    {
        var service = Service(new FakeServer(_ => FakeServer.Reply(500, "{}")));
        Assert.False(service.Store.Get(Make.UserId).Enabled);

        Enable(service, TwoWayPhase.Live);
        service.Store.Update(Make.UserId, r => r.Cursor = "c7");
        _links.SaveLink(Make.UserId, "anna", new DeviceTokenAnswer("bbms_other", 182, "Anna"));
        service.OnLinked(Make.UserId);

        var rec = service.Store.Get(Make.UserId);
        Assert.False(rec.Enabled);
        Assert.Equal(TwoWayPhase.Off, rec.Phase);
        Assert.Null(rec.Cursor);
        Assert.Equal("run-1", rec.ReconcileRunId); // Undo of an earlier first sync stays possible
    }

    [Fact]
    public void Another_bingebase_link_starts_over_switched_off()
    {
        var calls = 0;
        var service = Service(new FakeServer(_ => { calls++; return FakeServer.Reply(200, Changes.Ok("x", false)); }));
        Enable(service, TwoWayPhase.Live);
        _links.Update(Make.UserId, l => l.LinkId = 999);

        service.Tick();

        Assert.False(service.Store.Get(Make.UserId).Enabled);
        Assert.Equal(999, service.Store.Get(Make.UserId).LinkId);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Nothing_runs_while_sync_is_paused_or_two_way_is_not_offered()
    {
        var calls = 0;
        var server = new FakeServer(_ => { calls++; return FakeServer.Reply(200, Changes.Ok("x", false)); });
        var paused = Service(server, () => true);
        Enable(paused, TwoWayPhase.Live);
        paused.Tick();
        await paused.WaitAsync(Make.UserId);

        _links.Update(Make.UserId, l => l.TwoWay = Wire.TwoWayOff);
        var off = Service(server);
        off.Tick();
        await off.WaitAsync(Make.UserId);

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Switching_off_stops_a_run_and_un_plays_nothing()
    {
        Library();
        var gate = new TaskCompletionSource();
        var server = new FakeServer(_ =>
        {
            gate.Task.Wait(TimeSpan.FromSeconds(5));
            return FakeServer.Reply(200, Changes.Ok("c1", false, Changes.Movie("949")));
        });
        var service = Service(server);
        Enable(service, TwoWayPhase.Applying);
        service.Tick();
        Assert.True(service.IsRunning(Make.UserId));

        service.SetEnabled(Make.UserId, false);
        gate.SetResult();
        await service.WaitAsync(Make.UserId);

        var rec = service.Store.Get(Make.UserId);
        Assert.False(rec.Enabled);
        Assert.Equal(TwoWayPhase.Off, rec.Phase);
        Assert.Empty(_host.Restores);
    }

    [Fact]
    public async Task A_blocked_link_makes_no_changes_call_and_shows_the_heartbeats_link()
    {
        Library();
        _links.Update(Make.UserId, l =>
        {
            l.TwoWay = Wire.TwoWayNotAllowed;
            l.TwoWayUrl = "https://bingebase.test/allow";
            l.LastHeartbeatAtUtc = _clock.UtcNow;
        });
        var server = new FakeServer(_ => FakeServer.Reply(200, Changes.Blocked("not_allowed", "https://bingebase.test/allow")));
        var service = Service(server);
        Enable(service, TwoWayPhase.Live);

        service.Tick();
        await service.WaitAsync(Make.UserId);
        _clock.Advance(TimeSpan.FromHours(2));
        _links.Update(Make.UserId, l => l.LastHeartbeatAtUtc = _clock.UtcNow);
        service.Tick();
        await service.WaitAsync(Make.UserId);

        Assert.Empty(server.All);
        var view = TwoWayView.Describe(service, _links.Get(Make.UserId), Make.UserId, _clock.UtcNow);
        Assert.True(view.visible);
        Assert.Equal("Allow it on Bingebase first.", view.stateText);
        Assert.Equal("https://bingebase.test/allow", view.stateUrl);
        Assert.Empty(_host.Writes);
    }

    [Fact]
    public async Task A_blocked_answer_from_changes_without_a_link_shows_the_line_without_one()
    {
        var server = new FakeServer(_ => FakeServer.Reply(200, Changes.Blocked("needs_pro")));
        var service = Service(server);
        Enable(service, TwoWayPhase.Live);

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);

        Assert.Equal(TwoWayRunOutcome.Blocked, result.Outcome);
        var view = TwoWayView.Describe(service, _links.Get(Make.UserId), Make.UserId, _clock.UtcNow);
        Assert.Equal("Two-way sync needs Bingebase PRO.", view.stateText);
        Assert.Null(view.stateUrl);
        Assert.Null(view.stateUrlText);
    }

    [Fact]
    public void The_page_says_needs_pro_in_one_plain_line()
    {
        var service = Service(new FakeServer(_ => FakeServer.Reply(500, "{}")));
        _links.Update(Make.UserId, l => l.TwoWay = Wire.TwoWayNeedsPro);
        service.Store.Update(Make.UserId, r => r.ProUrl = "https://bingebase.test/pro");

        var view = TwoWayView.Describe(service, _links.Get(Make.UserId), Make.UserId, _clock.UtcNow);

        Assert.True(view.visible);
        Assert.True(view.switchShown);
        Assert.Equal("Two-way sync needs Bingebase PRO.", view.stateText);
        Assert.Equal("https://bingebase.test/pro", view.stateUrl);

        Enable(service, TwoWayPhase.Live);
        view = TwoWayView.Describe(service, _links.Get(Make.UserId), Make.UserId, _clock.UtcNow);
        Assert.Equal("Paused. Nothing is marked here until Bingebase allows it again.", view.statusText);
    }

    [Fact]
    public void The_page_words_have_no_first_person_and_no_long_dashes()
    {
        var texts = new List<string>
        {
            TwoWayView.SwitchLabel, TwoWayView.SwitchHelp, TwoWayView.NeedsProText, TwoWayView.NotAllowedText,
            TwoWayView.DryRunText(new TwoWayCounts { Movies = 1, Episodes = 2, NotInLibrary = 1 }),
            TwoWayView.DryRunText(new TwoWayCounts()),
            TwoWayView.SyncText(new TwoWayCounts { Movies = 1, AlreadyPlayed = 1, Failed = 1 }),
        };

        foreach (var text in texts)
        {
            Assert.DoesNotContain("—", text);
            Assert.DoesNotContain("–", text);
            foreach (var word in new[] { "I", "we", "We", "our", "Our", "my", "My", "me" })
            {
                Assert.DoesNotContain(" " + word + " ", " " + text + " ");
            }
        }

        Assert.Equal("1 item is watched on Bingebase but not marked here: 0 movies and 1 episode. Nothing changes until Apply is pressed.", TwoWayView.DryRunText(new TwoWayCounts { Episodes = 1 }));
    }

    [Fact]
    public void The_two_way_settings_survive_a_restart()
    {
        var store = new TwoWayStore(_dir.Path, _clock);
        store.Update(Make.UserId, r =>
        {
            r.LinkId = 182;
            r.Enabled = true;
            r.Phase = TwoWayPhase.Applying;
            r.ApplyCursor = "w9";
            r.DryRun = new TwoWayCounts { Movies = 3, NotInLibrary = 2 };
            r.DryRunSample = new List<string> { "Heat (1995)" };
        });

        var again = new TwoWayStore(_dir.Path, _clock).Get(Make.UserId);

        Assert.True(again.Enabled);
        Assert.Equal(TwoWayPhase.Applying, again.Phase);
        Assert.Equal("w9", again.ApplyCursor);
        Assert.Equal(3, again.DryRun!.Movies);
        Assert.Equal(new[] { "Heat (1995)" }, again.DryRunSample);
        Assert.False(new TwoWayStore(Path.Combine(_dir.Path, "empty"), _clock).Get(Make.UserId).Enabled);
    }

    [Fact]
    public async Task A_user_who_no_longer_exists_stops_the_run_without_writing()
    {
        _host.UserGone = true;
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Live);

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);

        Assert.Equal(TwoWayRunOutcome.Stopped, result.Outcome);
        Assert.Null(service.Store.Get(Make.UserId).Cursor);
    }
    // ---- Review fixes (second round) ----------------------------------------------------------------

    private const string Bert = "cd34ef56ab7890121234567890abcdef";
    private const string BertToken = "bbms_BertSecretTokenValue0123456789abcdefghijkl";
    private const string Admin = "0000aaaa1111bbbb2222cccc3333dddd";

    [Fact]
    public async Task Two_linked_users_on_one_server_each_get_only_their_own_watches_and_nobody_else_is_touched()
    {
        Library();
        _links.SaveLink(Bert, "bert", new DeviceTokenAnswer(BertToken, 183, "Bert"));
        _links.Update(Bert, l => l.TwoWay = Wire.TwoWayOk);
        var adminBefore = new PlayedState { Played = false, PlayCount = 0, PositionTicks = 777 };
        _host.For(Admin)["heat-4k"] = adminBefore.Copy();
        _host.For(Bert)["inception"] = new PlayedState(); // Bert has not seen Inception; Anna has (count 3)
        var server = new FakeServer(r => r.Authorization == "Bearer " + BertToken
            ? FakeServer.Reply(200, Changes.Ok("b1", false, Changes.Episode(SiloShow, 1, 1, at: "2026-02-02T20:00:00Z")))
            : FakeServer.Reply(200, Changes.Ok("a1", false, Changes.Movie("949"))));
        var service = Service(server);
        Enable(service, TwoWayPhase.Applying);
        service.Store.Update(Bert, r =>
        {
            r.LinkId = 183;
            r.Enabled = true;
            r.Phase = TwoWayPhase.Applying;
            r.ReconcileRunId = "run-bert";
            r.ReconcileStartedAtUtc = _clock.UtcNow;
        });

        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);
        await service.RunAsync(Bert, TwoWayRunKind.Apply, default);

        Assert.Equal(new[] { Make.UserId + "/heat-4k", Make.UserId + "/heat-hd", Bert + "/silo-1" }, _host.Writers.OrderBy(x => x, StringComparer.Ordinal));
        Assert.False(_host.GetPlayed(Bert, "heat-4k")!.Played); // Anna's watch never reaches Bert
        Assert.False(_host.GetPlayed(Make.UserId, "silo-1")!.Played); // nor Bert's Anna
        Assert.False(_host.GetPlayed(Bert, "inception")!.Played);
        Assert.True(PlayedState.SameWithPosition(adminBefore, _host.GetPlayed(Admin, "heat-4k"))); // the admin, not linked: untouched
        Assert.Single(_host.Users[Admin]);
        Assert.Equal(new[] { "silo-1" }, service.Journal.Undoable(Bert, "run-bert").Select(e => e.ItemId));
        Assert.Equal(new[] { "heat-4k", "heat-hd" }, service.Journal.Undoable(Make.UserId, "run-1").Select(e => e.ItemId).OrderBy(x => x));

        // Undo for one user takes back only that user's marks.
        await service.UndoAsync(Bert, "run-bert", default);
        Assert.False(_host.GetPlayed(Bert, "silo-1")!.Played);
        Assert.True(_host.GetPlayed(Make.UserId, "heat-4k")!.Played);
    }

    [Fact]
    public async Task A_journal_that_cannot_be_written_stops_the_batch_before_any_write()
    {
        Library();
        // A folder where the journal file should be: every append fails.
        var blocked = Path.Combine(_dir.Path, TwoWayJournal.FileName);
        Directory.CreateDirectory(blocked);
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);

        Assert.Equal(TwoWayRunOutcome.Stopped, result.Outcome);
        Assert.Empty(_host.Writers);
        Assert.Equal(0, service.Journal.Count);
        var rec = service.Store.Get(Make.UserId);
        Assert.Null(rec.ApplyCursor); // the page was not applied: it is read again
        Assert.Equal(TwoWayPhase.Applying, rec.Phase);
        Assert.Contains("journal", rec.Problem);
        Assert.NotNull(rec.RetryAtUtc);
        Assert.Contains("the writes of this batch were not made", _log.Text);

        Directory.Delete(blocked);
        var again = await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);
        Assert.Equal(TwoWayRunOutcome.Completed, again.Outcome);
        Assert.Equal(4, _host.Writes.Count);
        Assert.Equal(4, new TwoWayJournal(_dir.Path, _clock).Count);
    }

    [Fact]
    public async Task The_journal_appends_lines_instead_of_rewriting_and_skips_a_line_cut_short()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);
        var path = Path.Combine(_dir.Path, TwoWayJournal.FileName);

        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);

        var lines = File.ReadAllLines(path);
        Assert.Equal(service.Journal.LineCount, lines.Length);
        Assert.True(lines.Length > service.Journal.Count); // puts, then the settles and moves: appended, not rewritten
        Assert.All(lines, l => Assert.StartsWith("{\"op\":", l));
        File.AppendAllText(path, "{\"op\":\"put\",\"u\":\"ab12"); // a crash in the middle of a line
        var log = new MemoryLogger();
        var reloaded = new TwoWayJournal(_dir.Path, _clock, log);
        Assert.Equal(4, reloaded.Count);
        Assert.Equal(
            service.Journal.Snapshot().Select(e => e.ItemId + e.AfterLastPlayedUtc).OrderBy(x => x),
            reloaded.Snapshot().Select(e => e.ItemId + e.AfterLastPlayedUtc).OrderBy(x => x));
        Assert.Contains("1 unreadable line", log.Text);
    }

    [Fact]
    public async Task An_append_after_a_line_cut_short_starts_on_a_new_line_and_survives_a_reload()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);
        var path = Path.Combine(_dir.Path, TwoWayJournal.FileName);
        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);
        File.AppendAllText(path, "{\"op\":\"put\",\"u\":\"ab12"); // a crash in the middle of a line, no newline after it

        var reloaded = new TwoWayJournal(_dir.Path, _clock, new MemoryLogger());
        var copy = reloaded.Snapshot()[0];
        reloaded.Append(new[]
        {
            new JournalEntry
            {
                ServerUserId = copy.ServerUserId,
                ItemId = "ffff0000ffff0000ffff0000ffff0000",
                Kind = JournalEntry.KindPull,
                RunId = "after-the-crash",
                AtUtc = _clock.UtcNow,
                Before = new PlayedState(),
                AfterPlayCount = 1,
                AfterLastPlayedUtc = _clock.UtcNow,
            },
        });

        Assert.Contains("\"u\":\"ab12\n{\"op\":\"put\"", File.ReadAllText(path)); // the cut line, a newline, then the new line
        var log = new MemoryLogger();
        var again = new TwoWayJournal(_dir.Path, _clock, log);
        Assert.Equal(5, again.Count); // the four marks and the one appended after the cut line
        Assert.Contains(again.Snapshot(), e => e.RunId == "after-the-crash");
        Assert.Contains("1 unreadable line", log.Text); // only the cut line itself
    }

    [Fact]
    public async Task More_with_a_cursor_that_does_not_move_ends_the_run_instead_of_asking_forever()
    {
        Library();
        var server = new FakeServer(_ => FakeServer.Reply(200, Changes.Ok("c1", true, Changes.Movie("949"))));
        var service = Service(server);
        Enable(service, TwoWayPhase.Live);

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);

        // The first page moved the cursor (none to c1); the second came back with c1 again.
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(TwoWayRunOutcome.Stopped, result.Outcome);
        var rec = service.Store.Get(Make.UserId);
        Assert.Equal("c1", rec.Cursor);
        Assert.Equal("Bingebase sent the same page again", rec.Problem);
        Assert.NotNull(rec.RetryAtUtc);
        Assert.Equal(2, _host.Writes.Count); // the page itself was applied once
    }

    [Fact]
    public async Task Waits_for_429_are_capped_per_run()
    {
        var server = new FakeServer(_ => FakeServer.Reply(429, "{\"error\":\"rate_limit_exceeded\",\"retry_after\":20,\"scope\":\"link\"}", new Dictionary<string, string> { ["Retry-After"] = "20" }));
        var service = Service(server);
        Enable(service, TwoWayPhase.Live);

        var result = await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);

        Assert.Equal(TwoWayRunOutcome.Stopped, result.Outcome);
        Assert.Equal(4, server.Requests.Count); // the first try and 3 waits
        Assert.Equal(3, _delays.Seen.Count(d => d == TimeSpan.FromSeconds(20)));
        Assert.Equal(_clock.UtcNow + TimeSpan.FromSeconds(20), service.Store.Get(Make.UserId).RetryAtUtc);
    }

    [Fact]
    public async Task The_catch_up_import_never_sends_back_what_two_way_sync_marked()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);
        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);
        MediaItem Read(string id, string tmdb)
        {
            var state = _host.GetPlayed(Make.UserId, id)!;
            return new MediaItem { Kind = MediaKind.Movie, Title = id, Year = 2000, ServerItemId = id, ProviderIds = new Dictionary<string, string?> { ["Tmdb"] = tmdb }, PlayCount = state.PlayCount, LastPlayed = state.LastPlayedUtc };
        }

        // A person plays Inception (played before the sync) again meanwhile.
        _host.PersonMarksPlayed(Make.UserId, "inception", _clock.UtcNow);
        var source = new ListSource { Items = { Read("heat-4k", "949"), Read("heat-hd", "949"), Read("inception", "27205") } };
        var imports = new FakeImportServer();
        var runner = new ImportRunner(Make.Api(new FakeServer(imports.Answer), _clock), _links, source, null, _clock, _log, null, _delays.Delay, fromBingebase: service.IsOwnImportItem);

        var result = await runner.RunAsync(Make.UserId, default);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Equal(2, result.ItemsFromBingebase);
        Assert.Equal(new[] { "inception" }, imports.BatchItems.Values.SelectMany(v => v));

        // Later a person watches Heat 4K for real: its count and date change, and it goes to Bingebase.
        _host.PersonMarksPlayed(Make.UserId, "heat-4k", _clock.UtcNow);
        source.Items[0] = Read("heat-4k", "949");
        imports.BatchItems.Clear();
        _links.Update(Make.UserId, l =>
        {
            l.RunStartedAtUtc = null;
            l.ImportCursor = null;
        });
        var second = await runner.RunAsync(Make.UserId, default);
        Assert.Contains("heat-4k", imports.BatchItems.Values.SelectMany(v => v));
        Assert.DoesNotContain("heat-hd", imports.BatchItems.Values.SelectMany(v => v));
        Assert.Equal(1, second.ItemsFromBingebase);
    }

    [Fact]
    public async Task A_partly_watched_item_leaves_continue_watching_when_marked_and_undo_puts_its_position_back()
    {
        Library();
        _host.States["silo-1"] = new PlayedState { Played = false, PositionTicks = 12_000_000_000 };
        _host.States["silo-2"] = new PlayedState { Played = false, PositionTicks = 6_000_000_000 };
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);

        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);

        Assert.True(_host.States["silo-1"].Played);
        Assert.Equal(0, _host.States["silo-1"].PositionTicks);
        Assert.Equal(12_000_000_000, service.Journal.Latest(Make.UserId, "silo-1")!.Before.PositionTicks);
        // Started again after the sync (a resume position while played): not as the plugin left it.
        _host.States["silo-2"].PositionTicks = 3_000_000_000;

        var undo = await service.UndoAsync(Make.UserId, "run-1", default);

        Assert.False(_host.States["silo-1"].Played);
        Assert.Equal(12_000_000_000, _host.States["silo-1"].PositionTicks); // back in Continue Watching
        Assert.True(_host.States["silo-2"].Played);
        Assert.Equal(3_000_000_000, _host.States["silo-2"].PositionTicks);
        Assert.Equal(1, undo.Left);
        Assert.Equal(3, undo.Unmarked);
    }

    [Fact]
    public async Task A_small_pull_looks_its_items_up_and_never_reads_or_keeps_the_library()
    {
        Library();
        var server = new FakeServer(_ => FakeServer.Reply(200, Changes.Ok("c1", false, Changes.Movie("949"))));
        var service = Service(server);
        Enable(service, TwoWayPhase.Live);

        await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);

        Assert.Equal(1, service.LookUps);
        Assert.Equal(0, _host.LibraryReads);
        Assert.False(service.HoldsIndex);
        Assert.Equal(new[] { "heat-4k", "heat-hd" }, _host.Writes.OrderBy(x => x, StringComparer.Ordinal)); // the same matching: every version
    }

    [Fact]
    public async Task A_large_page_or_a_server_without_look_ups_reads_the_library_once_and_frees_it_when_the_run_ends()
    {
        Library();
        var server = new FakeServer(_ => FakeServer.Reply(200, Changes.Ok("c1", false, Changes.Movie("949"), Changes.Episode(SiloShow, 1, 1))));
        var service = Service(server, options: new TwoWayOptions { WriteBatch = 2, LookUpMax = 1 });
        Enable(service, TwoWayPhase.Live);

        await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);
        Assert.Equal(0, service.LookUps);
        Assert.Equal(1, _host.LibraryReads);
        Assert.False(service.HoldsIndex); // freed when the pull ended

        _host.CanLookUp = false;
        var small = new FakeServer(_ => FakeServer.Reply(200, Changes.Ok("c2", false, Changes.Movie("27205"))));
        var other = Service(small);
        Enable(other, TwoWayPhase.Live);
        await other.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);
        Assert.Equal(2, _host.LibraryReads);
        Assert.False(other.HoldsIndex);
    }

    [Fact]
    public async Task Runs_at_the_same_time_share_one_index_and_the_last_one_frees_it()
    {
        Library();
        _links.SaveLink(Bert, "bert", new DeviceTokenAnswer(BertToken, 183, "Bert"));
        var server = new FakeServer(r => r.Authorization == "Bearer " + BertToken
            ? FakeServer.Reply(200, Changes.Ok("b1", false, Changes.Episode(SiloShow, 1, 1)))
            : FakeServer.Reply(200, Changes.Ok("a1", false, Changes.Movie("949"))));
        var service = Service(server);
        Enable(service, TwoWayPhase.Applying);
        service.Store.Update(Bert, r =>
        {
            r.LinkId = 183;
            r.Enabled = true;
            r.Phase = TwoWayPhase.Applying;
            r.ReconcileRunId = "run-bert";
            r.ReconcileStartedAtUtc = _clock.UtcNow;
        });
        using var inside = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _host.Saved = (user, _, _) =>
        {
            if (user == Make.UserId && !inside.IsSet)
            {
                inside.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        };

        var anna = Task.Run(() => service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default));
        Assert.True(inside.Wait(TimeSpan.FromSeconds(10)));
        await service.RunAsync(Bert, TwoWayRunKind.Apply, default); // while Anna's run holds the index
        Assert.True(service.HoldsIndex); // Bert's run ended; Anna's still uses it
        release.Set();
        await anna;

        Assert.Equal(1, _host.LibraryReads);
        Assert.False(service.HoldsIndex);
        Assert.Contains(Bert + "/silo-1", _host.Writers);
        Assert.Contains(Make.UserId + "/heat-4k", _host.Writers);
    }

    private void BertApplying(TwoWayService service)
    {
        _links.SaveLink(Bert, "bert", new DeviceTokenAnswer(BertToken, 183, "Bert"));
        service.Store.Update(Bert, r =>
        {
            r.LinkId = 183;
            r.Enabled = true;
            r.Phase = TwoWayPhase.Applying;
            r.ReconcileRunId = "run-bert";
            r.ReconcileStartedAtUtc = _clock.UtcNow;
        });
    }

    /// <summary>Anna's Apply (Heat) and Bert's (Inception), from one fake Bingebase.</summary>
    private FakeServer AnnaAndBert() => new(r => r.Authorization == "Bearer " + BertToken
        ? FakeServer.Reply(200, Changes.Ok("b1", false, Changes.Movie("27205")))
        : FakeServer.Reply(200, Changes.Ok("a1", false, Changes.Movie("949"))));

    /// <summary>Holds Anna's run inside her first write (her run then holds the shared index).</summary>
    private (ManualResetEventSlim Inside, ManualResetEventSlim Release) HoldAnnaInWrite()
    {
        var inside = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        _host.Saved = (user, _, _) =>
        {
            if (user == Make.UserId && !inside.IsSet)
            {
                inside.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        };
        return (inside, release);
    }

    [Fact]
    public async Task A_run_after_a_library_change_reads_a_new_index_and_never_matches_an_item_by_its_old_ids()
    {
        Library();
        var service = Service(AnnaAndBert());
        Enable(service, TwoWayPhase.Applying);
        BertApplying(service);
        var (inside, release) = HoldAnnaInWrite();

        var anna = Task.Run(() => service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default));
        Assert.True(inside.Wait(TimeSpan.FromSeconds(10)));
        // While Anna's run holds the index, Inception is identified again as another film.
        _host.Library.Single(e => e.ItemId == "inception").ProviderIds = new Dictionary<string, string?> { ["Tmdb"] = "99999" };
        service.LibraryChanged();
        var bert = await service.RunAsync(Bert, TwoWayRunKind.Apply, default);
        release.Set();
        var annaResult = await anna;

        Assert.Equal(2, service.LibraryReads);
        Assert.Equal(1, bert.Counts.NotInLibrary);
        Assert.DoesNotContain(Bert + "/inception", _host.Writers);
        Assert.Equal(TwoWayRunOutcome.Completed, annaResult.Outcome); // the older run finished on its own index
        Assert.Contains(Make.UserId + "/heat-4k", _host.Writers);
        Assert.False(service.HoldsIndex);
        inside.Dispose();
        release.Dispose();
    }

    [Fact]
    public async Task A_run_reads_a_new_index_when_the_held_one_is_older_than_the_limit()
    {
        Library();
        var service = Service(AnnaAndBert(), options: new TwoWayOptions { WriteBatch = 2, IndexMaxAge = TimeSpan.FromMinutes(30) });
        Enable(service, TwoWayPhase.Applying);
        BertApplying(service);
        var (inside, release) = HoldAnnaInWrite();

        var anna = Task.Run(() => service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default));
        Assert.True(inside.Wait(TimeSpan.FromSeconds(10)));
        _clock.Advance(TimeSpan.FromMinutes(31));
        await service.RunAsync(Bert, TwoWayRunKind.Apply, default);
        release.Set();
        await anna;

        Assert.Equal(2, service.LibraryReads);
        Assert.Contains(Bert + "/inception", _host.Writers);
        inside.Dispose();
        release.Dispose();
    }

    [Fact]
    public async Task A_run_waiting_for_another_runs_library_read_can_be_cancelled_on_its_own()
    {
        Library();
        var service = Service(AnnaAndBert());
        Enable(service, TwoWayPhase.Applying);
        BertApplying(service);
        using var reading = new ManualResetEventSlim();
        using var finishRead = new ManualResetEventSlim();
        _host.BeforeRead = (n, _) =>
        {
            if (n == 1)
            {
                reading.Set();
                finishRead.Wait(TimeSpan.FromSeconds(10)); // a slow library, deaf to Bert's token
            }
        };

        var anna = Task.Run(() => service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default));
        Assert.True(reading.Wait(TimeSpan.FromSeconds(10)));
        using var cancel = new CancellationTokenSource();
        var bert = Task.Run(() => service.RunAsync(Bert, TwoWayRunKind.Apply, cancel.Token));
        await Task.Delay(100);
        cancel.Cancel();
        var bertResult = await bert.WaitAsync(TimeSpan.FromSeconds(5)); // while Anna's read still runs

        Assert.Equal(TwoWayRunOutcome.Cancelled, bertResult.Outcome);
        Assert.False(anna.IsCompleted);
        finishRead.Set();
        Assert.Equal(TwoWayRunOutcome.Completed, (await anna).Outcome);
        Assert.Equal(1, service.LibraryReads);
        Assert.False(service.HoldsIndex);
    }

    [Fact]
    public async Task When_the_reading_run_is_cancelled_a_waiting_run_reads_the_library_itself()
    {
        Library();
        var service = Service(AnnaAndBert());
        Enable(service, TwoWayPhase.Applying);
        BertApplying(service);
        using var reading = new ManualResetEventSlim();
        _host.BeforeRead = (n, token) =>
        {
            if (n == 1)
            {
                reading.Set();
                Task.Delay(TimeSpan.FromSeconds(10), token).GetAwaiter().GetResult(); // ends when Anna is cancelled
            }
        };

        using var cancelAnna = new CancellationTokenSource();
        var anna = Task.Run(() => service.RunAsync(Make.UserId, TwoWayRunKind.Apply, cancelAnna.Token));
        Assert.True(reading.Wait(TimeSpan.FromSeconds(10)));
        var bert = Task.Run(() => service.RunAsync(Bert, TwoWayRunKind.Apply, default));
        await Task.Delay(100);
        cancelAnna.Cancel();

        Assert.Equal(TwoWayRunOutcome.Cancelled, (await anna.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.Equal(TwoWayRunOutcome.Completed, (await bert.WaitAsync(TimeSpan.FromSeconds(5))).Outcome);
        Assert.Contains(Bert + "/inception", _host.Writers);
        Assert.Equal(1, service.LibraryReads);
        Assert.Equal(2, _host.LibraryReads);
        Assert.False(service.HoldsIndex);
    }

    [Fact]
    public void A_look_up_asks_for_every_casing_of_each_provider_name_in_one_set_per_kind()
    {
        var ids = LookUpIds.From(new[]
        {
            Wire.ParseChangeItem(Changes.Movie("949", "tt0113277"))!,
            Wire.ParseChangeItem(Changes.Movie("27205"))!,
            Wire.ParseChangeItem(Changes.Episode(SiloShow, 1, 1))!,
        });

        Assert.Equal(new[] { "27205", "949" }, ids.Movies["Tmdb"]);
        Assert.Equal(new[] { "27205", "949" }, ids.Movies["TMDB"]);
        Assert.Equal(new[] { "tt0113277" }, ids.Movies["imdb"]);
        Assert.Equal(new[] { "IMDB", "Imdb", "TMDB", "Tmdb", "imdb", "tmdb" }, ids.Movies.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.False(ids.Movies.ContainsKey("Tvdb")); // a movie is looked up by tmdb or imdb only
        Assert.True(ids.Series.Count > 0);
    }

    [Fact]
    public async Task An_item_a_user_cannot_see_is_never_marked_though_the_shared_index_holds_it()
    {
        Library();
        _links.SaveLink(Bert, "bert", new DeviceTokenAnswer(BertToken, 183, "Bert"));
        var server = new FakeServer(_ => FakeServer.Reply(200, Changes.Ok("c1", false, Changes.Movie("949"))));
        var service = Service(server);
        Enable(service, TwoWayPhase.Live);
        service.Store.Update(Bert, r =>
        {
            r.LinkId = 183;
            r.Enabled = true;
            r.Phase = TwoWayPhase.Live;
        });
        // Anna has no access to the library holding Heat; Bert has.
        _host.Hidden[Make.UserId] = new HashSet<string>(StringComparer.Ordinal) { "heat-4k", "heat-hd" };

        var anna = await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);
        await service.RunAsync(Bert, TwoWayRunKind.Pull, default);

        Assert.Equal(new[] { Bert + "/heat-4k", Bert + "/heat-hd" }, _host.Writers.OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(1, anna.Counts.NotInLibrary);
        Assert.Equal(0, anna.Counts.AlreadyPlayed);
    }

    [Fact]
    public async Task Undo_takes_back_its_own_mark_even_after_the_user_lost_access_to_the_item()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.Applying);
        await service.RunAsync(Make.UserId, TwoWayRunKind.Apply, default);
        Assert.True(_host.States["heat-4k"].Played);

        _host.Hidden[Make.UserId] = new HashSet<string>(StringComparer.Ordinal) { "heat-4k" };
        var undo = await service.UndoAsync(Make.UserId, "run-1", default);

        Assert.False(_host.States["heat-4k"].Played); // still exactly as the plugin left it: put back
        Assert.Equal(0, undo.Left);
    }

    [Fact]
    public async Task The_run_log_line_tells_the_time_spent_finding_items_and_pausing()
    {
        Library();
        var server = new FakeServer(_ => FakeServer.Reply(200, Changes.Ok("c1", false, Changes.Movie("949"))));
        var service = Service(server);
        Enable(service, TwoWayPhase.Live);

        await service.RunAsync(Make.UserId, TwoWayRunKind.Pull, default);

        Assert.Matches(@"cursor saved; \d+ ms in all \(\d+ ms finding the items by look-up, \d+ ms pausing between batches\)", _log.Text);
    }

    [Fact]
    public void The_undo_log_line_says_item_for_one()
    {
        Assert.EndsWith(": 1 item marked unplayed again, 0 left as they were, 0 failed", LogLines.TwoWayUndo("u", new TwoWayUndoResult { Unmarked = 1 }));
        Assert.EndsWith(": 2 items marked unplayed again, 0 left as they were, 0 failed", LogLines.TwoWayUndo("u", new TwoWayUndoResult { Unmarked = 2 }));
    }

    [Fact]
    public async Task A_second_apply_or_undo_is_refused_while_the_first_holds()
    {
        Library();
        var service = Service(Changes.ByCursor(History()));
        Enable(service, TwoWayPhase.AwaitingApply);

        Assert.True(service.Apply(Make.UserId));
        Assert.False(service.Apply(Make.UserId));
        await service.WaitAsync(Make.UserId);
        Assert.Equal(TwoWayPhase.Live, service.Store.Get(Make.UserId).Phase);
        Assert.Equal(1, _host.LibraryReads);

        using var inside = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _host.Saved = (_, _, _) =>
        {
            inside.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };
        Assert.True(service.Undo(Make.UserId));
        Assert.True(inside.Wait(TimeSpan.FromSeconds(10)));
        Assert.False(service.Undo(Make.UserId)); // the first Undo is still writing
        release.Set();
        await service.WaitAsync(Make.UserId);
        Assert.Equal(4, _host.Restores.Count);
    }
}

/// <summary>An import source that returns a fixed list (any mode).</summary>
public sealed class ListSource : IImportSource
{
    public List<MediaItem> Items { get; } = new();

    public Task<ImportPage> ReadPlayedAsync(string serverUserId, DateTime? savedSinceUtc, int startIndex, int limit, CancellationToken cancellationToken)
    {
        var page = Items.Skip(startIndex).Take(limit).ToList();
        return Task.FromResult(new ImportPage(page, page.Count, startIndex + page.Count >= Items.Count));
    }
}

public class SafeLinkTests
{
    [Theory]
    [InlineData("https://bingebase.com/pro", "https://bingebase.com/pro")]
    [InlineData("https://bingebase.com/pro?a=\"><script>x</script>", "https://bingebase.com/pro?a=%22%3E%3Cscript%3Ex%3C/script%3E")]
    [InlineData("https://bingebase.com/a b", "https://bingebase.com/a%20b")]
    [InlineData("http://127.0.0.1:3005/integrations/jellyfin", "http://127.0.0.1:3005/integrations/jellyfin")]
    [InlineData("http://localhost:3005/pro", "http://localhost:3005/pro")]
    [InlineData("http://bingebase.com/pro", null)]
    [InlineData("http://127.0.0.1.example.com/pro", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("ftp://bingebase.com/x", null)]
    [InlineData("/pro", null)]
    public void Links_for_the_page_are_https_absolute_and_escaped(string url, string? expected)
    {
        Assert.Equal(expected, Wire.SafeLinkUrl(url));
        Assert.DoesNotContain("\"", Wire.SafeLinkUrl(url) ?? string.Empty);
    }

    [Fact]
    public void A_quote_in_a_link_from_the_server_never_reaches_the_page_raw()
    {
        var answer = Wire.ParseChanges(Json.Parse("{\"state\":\"needs_pro\",\"items\":[],\"more\":false,\"poll_after\":300,\"pro_url\":\"https://bingebase.com/pro\\\" onmouseover=\\\"x\"}") as Dictionary<string, object?>);

        Assert.NotNull(answer!.ProUrl);
        Assert.DoesNotContain("\"", answer.ProUrl);
        // A verification link that is not https falls back to Bingebase's own page.
        var code = Wire.ParseDeviceCode(Json.Parse("{\"device_code\":\"d\",\"user_code\":\"ABCD\",\"verification_url\":\"http://evil.example/activate\"}") as Dictionary<string, object?>);
        Assert.Equal(Wire.DefaultBaseUrl + "/activate", code!.VerificationUrl);
    }
}
