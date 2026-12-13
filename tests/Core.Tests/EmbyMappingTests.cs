// Bingebase media server plugins. GPL-3.0-only.
using Bingebase.Emby;
using Xunit;

namespace Bingebase.MediaServers.Core.Tests;

/// <summary>Items as Emby 4.10.3 really keeps them (the shapes read from a real server's API).</summary>
public class EmbyMappingTests
{
    private static readonly Guid UserId = new("0e9a3d7c-5b21-4f8e-9c6d-2a7b1e4f8c03");

    private static EmbyItemFacts SeveranceEpisode() => new()
    {
        IsEpisode = true,
        ItemId = "18",
        Name = "Good News About Hell",
        ProductionYear = 2022,
        // Emby episodes: IMDB in capitals, Tvdb, no Tmdb, plus keys Bingebase has no use for.
        ProviderIds = new Dictionary<string, string> { ["Tvdb"] = "8891221", ["EIDR"] = "10.5240/A88B-BC20-AC4E-3611-71DF-V", ["IMDB"] = "tt11650328", ["Official Website"] = "https://example.invalid/sev" },
        SeriesName = "Severance",
        SeriesProductionYear = 2022,
        SeriesProviderIds = new Dictionary<string, string> { ["EIDR"] = "10.5240/x", ["IMDB"] = "tt11280740", ["Official Website"] = "https://example.invalid", ["Reddit"] = "SeveranceAppleTVPlus", ["Tmdb"] = "95396", ["Tvdb"] = "371980" },
        ParentIndexNumber = 1,
        IndexNumber = 1,
    };

    [Fact]
    public void An_episode_sends_its_own_ids_the_series_ids_season_and_episode_whatever_the_key_case()
    {
        var mapped = ItemMapper.Map(EmbyMapping.ToMediaItem(SeveranceEpisode()))!;

        Assert.Equal("episode", mapped.MediaType);
        Assert.Equal(new[] { "imdb", "tvdb" }, mapped.UniqueIds.Keys);
        Assert.Equal("tt11650328", mapped.UniqueIds["imdb"]);
        Assert.Equal(new[] { "imdb", "tmdb", "tvdb" }, mapped.ShowUniqueIds.Keys);
        Assert.Equal("95396", mapped.ShowUniqueIds["tmdb"]);
        Assert.Equal("Severance", mapped.TvShowTitle);
        Assert.Equal(1, mapped.Season);
        Assert.Equal(1, mapped.Episode);
        Assert.Equal(2022, mapped.Year);
        // Emby's API item id (its internal number), as its clients and webhooks report it.
        Assert.Equal("18", mapped.ServerItemId);
    }

    [Fact]
    public void A_movie_sends_tmdb_and_imdb_from_Emby_keys()
    {
        var facts = new EmbyItemFacts
        {
            IsMovie = true,
            ItemId = "18",
            Name = "Spider-Man: Brand New Day",
            ProductionYear = 2026,
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt22084616", ["Tmdb"] = "969681", ["TmdbCollection"] = "531241" },
        };

        var mapped = ItemMapper.Map(EmbyMapping.ToMediaItem(facts))!;

        Assert.Equal("movie", mapped.MediaType);
        Assert.Equal(new[] { "imdb", "tmdb" }, mapped.UniqueIds.Keys);
        Assert.Equal("969681", mapped.UniqueIds["tmdb"]);
        Assert.Empty(mapped.ShowUniqueIds);
    }

    [Fact]
    public void A_multi_episode_file_sends_its_last_episode_number()
    {
        var facts = SeveranceEpisode();
        facts.IndexNumberEnd = 2;

        Assert.Equal(2, ItemMapper.Map(EmbyMapping.ToMediaItem(facts))!.EpisodeEnd);
    }

    [Fact]
    public void An_episode_whose_series_has_no_ids_is_not_sent_even_with_its_own_ids()
    {
        var facts = SeveranceEpisode();
        facts.SeriesProviderIds = new Dictionary<string, string> { ["Official Website"] = "https://example.invalid" };

        var item = EmbyMapping.ToMediaItem(facts);

        Assert.Null(ItemMapper.Map(item));
        Assert.Equal("not identified by the media server (no provider ids)", ItemMapper.WhyNotSendable(item));
    }

    [Fact]
    public void An_unidentified_folder_item_with_no_ids_is_not_sent()
    {
        var facts = new EmbyItemFacts { IsMovie = true, ItemId = "7", Name = "Nocturne (Season 1) WEB-DL 1080p", ProviderIds = new Dictionary<string, string>() };

        Assert.Null(ItemMapper.Map(EmbyMapping.ToMediaItem(facts)));
    }

    [Fact]
    public void Emby_last_played_offsets_become_UTC_with_Z()
    {
        var facts = SeveranceEpisode();
        facts.LastPlayedDate = new DateTimeOffset(2026, 12, 11, 19, 43, 37, TimeSpan.FromHours(1));
        facts.PlayCount = 2;

        var mapped = ItemMapper.Map(EmbyMapping.ToMediaItem(facts))!;

        Assert.Equal("2026-12-11T18:43:37.000Z", mapped.LastPlayedUtc);
        Assert.Equal(2, mapped.PlayCount);
    }

    [Fact]
    public void User_ids_go_out_lower_case_without_dashes()
    {
        Assert.Equal("0e9a3d7c5b214f8e9c6d2a7b1e4f8c03", EmbyMapping.Id(UserId));
        Assert.Equal(EmbyMapping.Id(UserId), Ids.Normalize(UserId.ToString("D").ToUpperInvariant()));
    }
}
