// Bingebase media server plugins. GPL-3.0-only.
using Bingebase.MediaServers.Core;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;

namespace Bingebase.Emby
{
    /// <summary>Reads the facts the plugin needs off Emby's item types (see <see cref="EmbyMapping"/>).</summary>
    internal static class EmbyItems
    {
        public static bool IsSupported(BaseItem? item) => item is Movie || item is Episode;

        public static MediaItem ToMediaItem(BaseItem item, ILibraryManager libraryManager, UserItemData? userData = null)
        {
            var facts = new EmbyItemFacts
            {
                IsMovie = item is Movie,
                IsEpisode = item is Episode,
                // Emby's API calls an item by its internal number ("12"), not by its Guid.
                ItemId = item.InternalId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Name = item.Name,
                ProductionYear = item.ProductionYear,
                ProviderIds = item.ProviderIds,
                ParentIndexNumber = item.ParentIndexNumber,
                IndexNumber = item.IndexNumber,
                LastPlayedDate = userData?.LastPlayedDate,
                PlayCount = userData?.PlayCount,
            };

            if (item is Episode episode)
            {
                facts.IndexNumberEnd = episode.IndexNumberEnd;
                var series = episode.Series ?? (episode.SeriesId > 0 ? libraryManager.GetItemById(episode.SeriesId) as Series : null);
                facts.SeriesName = series?.Name ?? episode.SeriesName;
                facts.SeriesProductionYear = series?.ProductionYear;
                facts.SeriesProviderIds = series?.ProviderIds;
            }

            return EmbyMapping.ToMediaItem(facts);
        }
    }
}
