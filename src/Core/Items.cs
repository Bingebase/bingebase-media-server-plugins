// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Bingebase.MediaServers.Core
{
    public enum MediaKind
    {
        Other = 0,
        Movie = 1,
        Episode = 2,
    }

    /// <summary>
    /// A library item as the host reads it, before mapping. The host fills it from its own types
    /// (Jellyfin BaseItem, Emby BaseItem) and passes provider ids exactly as the server holds them
    /// ("Tmdb", "Imdb", "Tvdb", any case).
    /// </summary>
    public sealed class MediaItem
    {
        public MediaKind Kind { get; set; }

        /// <summary>The server's item id (Jellyfin Item.Id).</summary>
        public string? ServerItemId { get; set; }

        /// <summary>Movie title, or the episode's own title.</summary>
        public string? Title { get; set; }

        /// <summary>Movie year, or the series' year for an episode.</summary>
        public int? Year { get; set; }

        /// <summary>The item's own ids: the movie's, or the episode's (not the series').</summary>
        public IDictionary<string, string?>? ProviderIds { get; set; }

        public string? SeriesTitle { get; set; }

        public IDictionary<string, string?>? SeriesProviderIds { get; set; }

        public int? SeasonNumber { get; set; }

        public int? EpisodeNumber { get; set; }

        /// <summary>The last episode of a multi-episode file (S01E01-E03: 3).</summary>
        public int? EpisodeNumberEnd { get; set; }

        /// <summary>The user's last played date as the server stores it (see <see cref="UtcTime.ToWire(DateTime)"/>).</summary>
        public DateTime? LastPlayed { get; set; }

        public int? PlayCount { get; set; }
    }

    /// <summary>
    /// The item descriptor the server reads (contract section 5): the Kodi add-on's shape plus
    /// episodeEnd, serverItemId, lastPlayedUtc and playCount. Built only by <see cref="ItemMapper"/>;
    /// written to JSON only by <see cref="Wire"/>.
    /// </summary>
    public sealed class ItemDescriptor
    {
        public string MediaType { get; internal set; } = string.Empty;

        public string? Title { get; internal set; }

        public int? Year { get; internal set; }

        public IDictionary<string, string> UniqueIds { get; internal set; } = new SortedDictionary<string, string>(StringComparer.Ordinal);

        public string? TvShowTitle { get; internal set; }

        public IDictionary<string, string> ShowUniqueIds { get; internal set; } = new SortedDictionary<string, string>(StringComparer.Ordinal);

        public int? Season { get; internal set; }

        public int? Episode { get; internal set; }

        public int? EpisodeEnd { get; internal set; }

        public string? ServerItemId { get; internal set; }

        public string? LastPlayedUtc { get; internal set; }

        public int? PlayCount { get; internal set; }

        /// <summary>A short label for logs (no ids, no user data).</summary>
        public string Label
        {
            get
            {
                if (MediaType == Wire.MediaTypeEpisode)
                {
                    return (TvShowTitle ?? "?") + " S" + (Season ?? 0).ToString("00", System.Globalization.CultureInfo.InvariantCulture)
                        + "E" + (Episode ?? 0).ToString("00", System.Globalization.CultureInfo.InvariantCulture);
                }

                return (Title ?? "?") + (Year.HasValue ? " (" + Year.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")" : string.Empty);
            }
        }
    }

    /// <summary>
    /// Maps a host item to the descriptor, or to nothing when it cannot be sent.
    ///
    /// One rule for playback events, marks and the import, the contract's (section 5, "Ids are
    /// required"): an item is sent only when the media server identified it. A movie needs its own
    /// tmdb or imdb id (a tvdb id alone does not find a movie); an episode needs its series' ids
    /// (tmdb, imdb or tvdb) and its season and episode numbers; its own ids are sent too when
    /// known. An item without them is never sent on its title alone: for an unidentified item the
    /// title is the file name ("Severance.S01E01.WEB-DLRip" sitting in a Movies library). Such
    /// items are skipped here and counted; the server would refuse them anyway (ids_missing).
    ///
    /// Also never sent: anything not a movie or an episode, and an episode without season and
    /// episode numbers.
    /// </summary>
    public static class ItemMapper
    {
        private static readonly Regex IntId = new Regex(@"^\d{1,10}$", RegexOptions.Compiled);
        private static readonly Regex ImdbId = new Regex(@"^tt\d{5,10}$", RegexOptions.Compiled);

        public static ItemDescriptor? Map(MediaItem? item)
        {
            if (item == null)
            {
                return null;
            }

            switch (item.Kind)
            {
                case MediaKind.Movie: return MapMovie(item);
                case MediaKind.Episode: return MapEpisode(item);
                default: return null;
            }
        }

        /// <summary>Why an item maps to nothing, for logs; null when it maps.</summary>
        public static string? WhyNotSendable(MediaItem? item)
        {
            if (item == null || item.Kind == MediaKind.Other)
            {
                return "not a movie or an episode";
            }

            if (item.Kind == MediaKind.Episode && (item.SeasonNumber == null || item.EpisodeNumber == null))
            {
                return "episode without season or episode number";
            }

            return Map(item) == null ? "not identified by the media server (no provider ids)" : null;
        }

        /// <summary>
        /// Provider ids as the server reads them: lower-case keys tmdb, imdb, tvdb; tmdb and tvdb
        /// 1 to 10 digits up to 2147483647; imdb "tt" and 5 to 10 digits. Anything else is left out.
        /// </summary>
        public static SortedDictionary<string, string> NormalizeIds(IDictionary<string, string?>? ids)
        {
            var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
            if (ids == null)
            {
                return result;
            }

            foreach (var pair in ids)
            {
                var key = (pair.Key ?? string.Empty).Trim().ToLowerInvariant();
                var value = (pair.Value ?? string.Empty).Trim();
                if (value.Length == 0)
                {
                    continue;
                }

                if ((key == "tmdb" || key == "tvdb") && IntId.IsMatch(value) && long.TryParse(value, out var number) && number >= 1 && number <= int.MaxValue)
                {
                    result[key] = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                else if (key == "imdb" && ImdbId.IsMatch(value.ToLowerInvariant()))
                {
                    result[key] = value.ToLowerInvariant();
                }
            }

            return result;
        }

        private static ItemDescriptor? MapMovie(MediaItem item)
        {
            var descriptor = Common(item, Wire.MediaTypeMovie);
            if (!descriptor.UniqueIds.ContainsKey("tmdb") && !descriptor.UniqueIds.ContainsKey("imdb"))
            {
                return null;
            }

            return descriptor;
        }

        private static ItemDescriptor? MapEpisode(MediaItem item)
        {
            if (item.SeasonNumber == null || item.EpisodeNumber == null || item.SeasonNumber < 0 || item.EpisodeNumber < 0)
            {
                return null;
            }

            var descriptor = Common(item, Wire.MediaTypeEpisode);
            descriptor.TvShowTitle = Clean(item.SeriesTitle, Wire.MaxTitle);
            descriptor.ShowUniqueIds = NormalizeIds(item.SeriesProviderIds);
            descriptor.Season = item.SeasonNumber;
            descriptor.Episode = item.EpisodeNumber;
            if (item.EpisodeNumberEnd.HasValue && item.EpisodeNumberEnd.Value > item.EpisodeNumber.Value)
            {
                descriptor.EpisodeEnd = item.EpisodeNumberEnd;
            }

            // The contract requires the series' ids with the numbers; the episode's own ids alone are
            // refused (ids_missing).
            if (descriptor.ShowUniqueIds.Count == 0)
            {
                return null;
            }

            return descriptor;
        }

        private static ItemDescriptor Common(MediaItem item, string mediaType)
        {
            var descriptor = new ItemDescriptor
            {
                MediaType = mediaType,
                Title = Clean(item.Title, Wire.MaxTitle),
                Year = item.Year.HasValue && item.Year.Value >= 1800 && item.Year.Value <= 3000 ? item.Year : null,
                UniqueIds = NormalizeIds(item.ProviderIds),
                ServerItemId = Clean(item.ServerItemId, Wire.MaxId),
                LastPlayedUtc = UtcTime.ToWireOrNull(item.LastPlayed),
                PlayCount = item.PlayCount.HasValue && item.PlayCount.Value >= 0 ? item.PlayCount : null,
            };
            return descriptor;
        }

        private static string? Clean(string? text, int max)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var collapsed = Regex.Replace(text!.Trim(), @"\s+", " ");
            return collapsed.Length > max ? collapsed.Substring(0, max) : collapsed;
        }
    }

    /// <summary>Server and user ids as the server stores them: lower case, no dashes.</summary>
    public static class Ids
    {
        public static string Normalize(string? id)
        {
            return (id ?? string.Empty).Trim().ToLowerInvariant().Replace("-", string.Empty);
        }
    }
}
