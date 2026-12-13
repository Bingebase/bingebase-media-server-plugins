// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using Bingebase.MediaServers.Core;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;

namespace Bingebase.Jellyfin
{
    /// <summary>Jellyfin items to the core's host-neutral <see cref="MediaItem"/>.</summary>
    internal static class JellyfinItems
    {
        public static bool IsSupported(BaseItem? item) => item is Movie || item is Episode;

        public static MediaItem ToMediaItem(BaseItem item, UserItemData? userData = null)
        {
            var media = new MediaItem
            {
                ServerItemId = item.Id.ToString("N"),
                Title = item.Name,
                ProviderIds = Copy(item.ProviderIds),
                LastPlayed = userData?.LastPlayedDate,
                PlayCount = userData?.PlayCount,
            };

            switch (item)
            {
                case Movie movie:
                    media.Kind = MediaKind.Movie;
                    media.Year = movie.ProductionYear;
                    break;
                case Episode episode:
                    media.Kind = MediaKind.Episode;
                    media.SeasonNumber = episode.ParentIndexNumber;
                    media.EpisodeNumber = episode.IndexNumber;
                    media.EpisodeNumberEnd = episode.IndexNumberEnd;
                    var series = episode.Series;
                    media.SeriesTitle = series?.Name ?? episode.SeriesName;
                    media.SeriesProviderIds = series == null ? null : Copy(series.ProviderIds);
                    media.Year = series?.ProductionYear ?? episode.ProductionYear;
                    break;
                default:
                    media.Kind = MediaKind.Other;
                    break;
            }

            return media;
        }

        private static Dictionary<string, string?>? Copy(Dictionary<string, string>? ids)
        {
            if (ids == null)
            {
                return null;
            }

            var copy = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in ids)
            {
                copy[pair.Key] = pair.Value;
            }

            return copy;
        }
    }
}
