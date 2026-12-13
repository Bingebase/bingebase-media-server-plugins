// Bingebase media server plugins. GPL-3.0-only.
using Xunit;

namespace Bingebase.MediaServers.Core.Tests;

public class ItemMapperTests
{
    [Fact]
    public void A_movie_carries_title_year_and_lower_case_ids()
    {
        var item = Make.Movie();
        item.LastPlayed = new DateTime(2025, 3, 1, 20, 0, 0, DateTimeKind.Utc);
        item.PlayCount = 2;

        var json = Wire.ItemJson(ItemMapper.Map(item)!);

        Assert.Equal("movie", json["mediaType"]);
        Assert.Equal("Heat", json["title"]);
        Assert.Equal(1995, json["year"]);
        var ids = (Dictionary<string, object?>)json["uniqueIds"]!;
        Assert.Equal("949", ids["tmdb"]);
        Assert.Equal("tt0113277", ids["imdb"]);
        Assert.Equal("5f2a", json["serverItemId"]);
        Assert.Equal("2025-03-01T20:00:00.000Z", json["lastPlayedUtc"]);
        Assert.Equal(2, json["playCount"]);
        Assert.False(json.ContainsKey("season"));
        Assert.False(json.ContainsKey("showUniqueIds"));
    }

    [Fact]
    public void An_episode_carries_series_ids_and_its_own_ids_season_and_episode()
    {
        var json = Wire.ItemJson(ItemMapper.Map(Make.Episode())!);

        Assert.Equal("episode", json["mediaType"]);
        Assert.Equal("Silo", json["tvShowTitle"]);
        Assert.Equal("Holston", json["title"]);
        Assert.Equal(2023, json["year"]);
        Assert.Equal(new Dictionary<string, object?> { ["tmdb"] = "125988", ["tvdb"] = "403245" }, (Dictionary<string, object?>)json["showUniqueIds"]!);
        Assert.Equal(new Dictionary<string, object?> { ["tmdb"] = "991002", ["tvdb"] = "9400001" }, (Dictionary<string, object?>)json["uniqueIds"]!);
        Assert.Equal(1, json["season"]);
        Assert.Equal(2, json["episode"]);
        Assert.False(json.ContainsKey("episodeEnd"));
    }

    [Fact]
    public void A_multi_episode_file_sends_episodeEnd()
    {
        var item = Make.Episode();
        item.EpisodeNumber = 1;
        item.EpisodeNumberEnd = 3;

        Assert.Equal(3, ItemMapper.Map(item)!.EpisodeEnd);
    }

    [Fact]
    public void An_episodeEnd_not_after_the_episode_is_left_out()
    {
        var item = Make.Episode();
        item.EpisodeNumberEnd = 2;

        Assert.Null(ItemMapper.Map(item)!.EpisodeEnd);
    }

    [Fact]
    public void Season_0_specials_are_sent()
    {
        var item = Make.Episode();
        item.SeasonNumber = 0;

        Assert.Equal(0, ItemMapper.Map(item)!.Season);
    }

    [Fact]
    public void Nothing_is_sent_for_a_movie_with_no_title_and_no_ids()
    {
        var item = Make.Movie(" ", null);

        Assert.Null(ItemMapper.Map(item));
        Assert.Equal("not identified by the media server (no provider ids)", ItemMapper.WhyNotSendable(item));
    }

    [Fact]
    public void An_unidentified_file_is_never_sent_on_its_file_name()
    {
        // An episode file in a Movies library that the server did not match: a Movie named after the file.
        var item = new MediaItem { Kind = MediaKind.Movie, Title = "Severance.S01E01.WEB-DLRip", Year = 2022, ServerItemId = "x1" };

        Assert.Null(ItemMapper.Map(item));
        Assert.Equal("not identified by the media server (no provider ids)", ItemMapper.WhyNotSendable(item));
    }

    [Fact]
    public void A_movie_with_only_ids_the_server_cannot_use_is_not_sent()
    {
        var item = Make.Movie("Heat", null);
        item.ProviderIds = new Dictionary<string, string?> { ["Tvdb"] = "123", ["EIDR"] = "10.5240/1234", ["Official Website"] = "https://example.com" };

        Assert.Null(ItemMapper.Map(item));
    }

    [Fact]
    public void An_episode_whose_series_is_known_only_by_its_title_is_not_sent()
    {
        var item = Make.Episode();
        item.SeriesProviderIds = null;
        item.ProviderIds = new Dictionary<string, string?> { ["Imdb"] = "tt11650328" };

        Assert.Null(ItemMapper.Map(item));
    }

    [Fact]
    public void An_episode_without_series_ids_is_not_sent_even_with_its_own_ids()
    {
        // Contract section 5: an episode needs its series' ids and numbers (ids_missing otherwise).
        var item = Make.Episode();
        item.SeriesProviderIds = null;
        item.ProviderIds = new Dictionary<string, string?> { ["Tmdb"] = "62085", ["Tvdb"] = "8891221" };

        Assert.Null(ItemMapper.Map(item));
    }

    [Fact]
    public void A_movie_known_only_by_a_tvdb_id_is_not_sent()
    {
        var item = Make.Movie("Heat", null);
        item.ProviderIds = new Dictionary<string, string?> { ["Tvdb"] = "1234" };

        Assert.Null(ItemMapper.Map(item));
    }

    [Fact]
    public void An_Emby_episode_sends_its_series_ids_and_numbers_and_only_tmdb_tvdb_imdb()
    {
        // Emby: the episode has Tvdb and IMDB (capitals) but no Tmdb; the series has Tmdb too, plus
        // keys Bingebase does not read.
        var item = new MediaItem
        {
            Kind = MediaKind.Episode,
            Title = "Good News About Hell",
            SeriesTitle = "Severance",
            Year = 2022,
            ProviderIds = new Dictionary<string, string?> { ["Tvdb"] = "8891221", ["IMDB"] = "tt11650328", ["EIDR"] = "10.5240/AAAA", ["Official Website"] = "https://example.com" },
            SeriesProviderIds = new Dictionary<string, string?> { ["Tvdb"] = "371980", ["IMDB"] = "tt11280740", ["Tmdb"] = "95396", ["EIDR"] = "10.5240/BBBB", ["Reddit"] = "SeveranceAppleTVPlus", ["Official Website"] = "https://example.com" },
            SeasonNumber = 1,
            EpisodeNumber = 1,
            ServerItemId = "e1",
        };

        var mapped = ItemMapper.Map(item)!;

        Assert.Equal(new[] { "imdb", "tvdb" }, mapped.UniqueIds.Keys);
        Assert.Equal("tt11650328", mapped.UniqueIds["imdb"]);
        Assert.Equal(new[] { "imdb", "tmdb", "tvdb" }, mapped.ShowUniqueIds.Keys);
        Assert.Equal("95396", mapped.ShowUniqueIds["tmdb"]);
        Assert.Equal(1, mapped.Season);
        Assert.Equal(1, mapped.Episode);
        var json = Json.Serialize(Wire.ItemJson(mapped));
        Assert.DoesNotContain("EIDR", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("reddit", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("website", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_Jellyfin_episode_sends_its_own_imdb_tmdb_tvdb_and_the_series_ids()
    {
        var item = Make.Episode();
        item.ProviderIds = new Dictionary<string, string?> { ["Imdb"] = "tt0959621", ["Tmdb"] = "62085", ["Tvdb"] = "349232" };
        item.SeriesProviderIds = new Dictionary<string, string?> { ["Tmdb"] = "1396", ["Imdb"] = "tt0903747", ["Tvdb"] = "81189" };

        var mapped = ItemMapper.Map(item)!;

        Assert.Equal(new[] { "imdb", "tmdb", "tvdb" }, mapped.UniqueIds.Keys);
        Assert.Equal(new[] { "imdb", "tmdb", "tvdb" }, mapped.ShowUniqueIds.Keys);
    }

    [Fact]
    public void A_movie_with_ids_but_no_title_is_sent()
    {
        Assert.NotNull(ItemMapper.Map(Make.Movie("", "949")));
    }

    [Fact]
    public void An_episode_known_only_by_its_own_title_is_not_sent()
    {
        var item = Make.Episode();
        item.SeriesTitle = null;
        item.SeriesProviderIds = null;
        item.ProviderIds = null;

        Assert.Null(ItemMapper.Map(item));
    }

    [Fact]
    public void An_episode_without_numbers_is_not_sent()
    {
        var item = Make.Episode();
        item.EpisodeNumber = null;

        Assert.Null(ItemMapper.Map(item));
        Assert.Equal("episode without season or episode number", ItemMapper.WhyNotSendable(item));
    }

    [Fact]
    public void Other_kinds_are_not_sent()
    {
        Assert.Null(ItemMapper.Map(new MediaItem { Kind = MediaKind.Other, Title = "Song" }));
    }

    [Theory]
    [InlineData("Tmdb", "949", "tmdb", "949")]
    [InlineData("TMDB", " 949 ", "tmdb", "949")]
    [InlineData("Tvdb", "81189", "tvdb", "81189")]
    [InlineData("Imdb", "TT0113277", "imdb", "tt0113277")]
    [InlineData("Tmdb", "0", null, null)]
    [InlineData("Tmdb", "abc", null, null)]
    [InlineData("Tmdb", "2147483648", null, null)]
    [InlineData("Imdb", "tt12", null, null)]
    [InlineData("TvRage", "123", null, null)]
    public void Ids_are_normalized_or_dropped(string key, string value, string? expectedKey, string? expectedValue)
    {
        var ids = ItemMapper.NormalizeIds(new Dictionary<string, string?> { [key] = value });

        if (expectedKey == null)
        {
            Assert.Empty(ids);
        }
        else
        {
            Assert.Equal(expectedValue, ids[expectedKey]);
        }
    }

    [Fact]
    public void Titles_are_squished_and_cut()
    {
        var item = Make.Movie("  The   Long\n Title " + new string('x', 400));

        var title = ItemMapper.Map(item)!.Title!;

        Assert.StartsWith("The Long Title x", title);
        Assert.Equal(Wire.MaxTitle, title.Length);
    }

    [Fact]
    public void A_placeholder_last_played_date_is_left_out()
    {
        var item = Make.Movie();
        item.LastPlayed = DateTime.MinValue;

        Assert.Null(ItemMapper.Map(item)!.LastPlayedUtc);
    }

    [Theory]
    [InlineData("4A1B77C0-E5F1-4C1F-9D6F-0E2B1A3C5D7E", "4a1b77c0e5f14c1f9d6f0e2b1a3c5d7e")]
    [InlineData("4a1b77c0e5f14c1f9d6f0e2b1a3c5d7e", "4a1b77c0e5f14c1f9d6f0e2b1a3c5d7e")]
    public void Server_and_user_ids_lose_dashes_and_case(string raw, string expected)
    {
        Assert.Equal(expected, Ids.Normalize(raw));
    }
}

public class UtcTimeTests
{
    [Fact]
    public void A_utc_time_is_written_with_milliseconds_and_Z()
    {
        Assert.Equal("2026-12-11T20:15:03.250Z", UtcTime.ToWire(new DateTime(2026, 12, 11, 20, 15, 3, 250, DateTimeKind.Utc)));
    }

    [Fact]
    public void An_unspecified_time_is_taken_as_utc_and_never_shifted()
    {
        var unspecified = new DateTime(2026, 12, 11, 20, 15, 3, 0, DateTimeKind.Unspecified);

        Assert.Equal("2026-12-11T20:15:03.000Z", UtcTime.ToWire(unspecified));
    }

    [Fact]
    public void A_local_time_is_converted_to_utc()
    {
        var utc = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        var local = utc.ToLocalTime();
        Assert.Equal(DateTimeKind.Local, local.Kind);

        Assert.Equal("2026-07-01T12:00:00.000Z", UtcTime.ToWire(local));
    }

    [Fact]
    public void A_local_time_is_converted_in_another_zone_too()
    {
        // Independent of the machine's zone: an offset time goes through its UTC value.
        var offset = new DateTimeOffset(2026, 12, 11, 21, 15, 3, TimeSpan.FromHours(1));

        Assert.Equal("2026-12-11T20:15:03.000Z", UtcTime.ToWire(offset));
    }

    [Fact]
    public void Written_times_read_back()
    {
        var parsed = UtcTime.ParseWire("2026-12-11T20:15:03.250Z")!.Value;

        Assert.Equal(DateTimeKind.Utc, parsed.Kind);
        Assert.Equal(new DateTime(2026, 12, 11, 20, 15, 3, 250, DateTimeKind.Utc), parsed);
    }

    [Theory]
    [InlineData("2026-12-11T20:15:03")]
    [InlineData("2026-12-11T20:15:03+01:00")]
    [InlineData("")]
    [InlineData(null)]
    public void Times_without_Z_are_not_read(string? text)
    {
        Assert.Null(UtcTime.ParseWire(text));
    }

    [Fact]
    public void Every_time_field_on_the_wire_ends_in_Z()
    {
        var captured = new CapturedEvent(Wire.EventStop, ItemMapper.Map(Make.Movie())!, new DateTime(2026, 12, 11, 20, 15, 3, DateTimeKind.Unspecified));

        var json = Wire.EventJson(captured);

        Assert.Equal("2026-12-11T20:15:03.000Z", json["at"]);
    }
}

public class JsonTests
{
    [Fact]
    public void Round_trips_objects_arrays_and_escapes()
    {
        var value = new Dictionary<string, object?>
        {
            ["s"] = "quote \" slash \\ newline \n tab \t unicode é \u0001",
            ["n"] = 42L,
            ["d"] = 1.5,
            ["b"] = true,
            ["z"] = null,
            ["a"] = new List<object?> { 1L, "two", new Dictionary<string, object?> { ["x"] = false } },
        };

        var parsed = (Dictionary<string, object?>)Json.Parse(Json.Serialize(value))!;

        Assert.Equal(value["s"], parsed["s"]);
        Assert.Equal(42L, parsed["n"]);
        Assert.Equal(1.5, parsed["d"]);
        Assert.Equal(true, parsed["b"]);
        Assert.Null(parsed["z"]);
        Assert.Equal("two", ((List<object?>)parsed["a"]!)[1]);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"a\":}")]
    [InlineData("[1,2")]
    [InlineData("nul")]
    [InlineData("{} trailing")]
    public void Bad_json_throws_a_format_exception(string text)
    {
        Assert.Throws<FormatException>(() => Json.Parse(text));
        Assert.Null(Json.TryParseObject(text));
    }
}

public class RedactionAndUrlTests
{
    [Theory]
    [InlineData("token bbms_Zr3abcDEF-_123 here", "token bbms_[redacted] here")]
    [InlineData("Authorization: Bearer abc.def", "Authorization: Bearer [redacted]")]
    [InlineData("{\"access_token\":\"secret\",\"device_code\":\"dc\"}", "{\"access_token\":\"[redacted]\",\"device_code\":\"[redacted]\"}")]
    public void Secrets_are_masked(string text, string expected)
    {
        Assert.Equal(expected, Redaction.Redact(text));
    }

    [Fact]
    public void The_redacting_logger_masks_messages_and_exceptions()
    {
        var inner = new MemoryLogger();
        var log = new RedactingLogger(inner);

        log.Info("sent with " + Make.Token);
        log.Error("failed", new InvalidOperationException("header Bearer " + Make.Token));

        Assert.DoesNotContain(Make.Token, inner.Text);
        Assert.Contains("bbms_[redacted]", inner.Text);
    }

    [Theory]
    [InlineData(null, null, "https://bingebase.com")]
    [InlineData("", null, "https://bingebase.com")]
    [InlineData("https://staging.bingebase.test/", null, "https://staging.bingebase.test")]
    [InlineData(null, "http://localhost:3101", "http://localhost:3101")]
    [InlineData("http://127.0.0.1:3101/", "https://ignored.test", "http://127.0.0.1:3101")]
    [InlineData("http://bingebase.com", null, "https://bingebase.com")]
    [InlineData("ftp://x", "http://192.168.1.5:3000", "https://bingebase.com")]
    public void The_server_url_is_https_or_local_http(string? configured, string? env, string expected)
    {
        Assert.Equal(expected, ServerUrl.Resolve(configured, name => name == ServerUrl.EnvironmentVariable ? env : null));
    }
}
