// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using Bingebase.MediaServers.Core;

namespace Bingebase.Emby
{
    /// <summary>
    /// What the plugin reads from an Emby item, in plain values: the host reads them off Emby's
    /// types (EmbyItems), this turns them into the core's <see cref="MediaItem"/>. No Emby types
    /// here, so the tests compile it on its own.
    /// </summary>
    public sealed class EmbyItemFacts
    {
        public bool IsMovie { get; set; }

        public bool IsEpisode { get; set; }

        /// <summary>The item id Emby's own API and clients use (its internal number, as a string).</summary>
        public string ItemId { get; set; } = string.Empty;

        public string? Name { get; set; }

        public int? ProductionYear { get; set; }

        /// <summary>The item's own ids as Emby keeps them ("Imdb", "IMDB", "Tmdb", "Tvdb", "EIDR", ...).</summary>
        public IDictionary<string, string>? ProviderIds { get; set; }

        public string? SeriesName { get; set; }

        public int? SeriesProductionYear { get; set; }

        /// <summary>The series' ids: what finds an episode (Emby episodes rarely carry a Tmdb id).</summary>
        public IDictionary<string, string>? SeriesProviderIds { get; set; }

        public int? ParentIndexNumber { get; set; }

        public int? IndexNumber { get; set; }

        public int? IndexNumberEnd { get; set; }

        /// <summary>Emby keeps it as a DateTimeOffset.</summary>
        public DateTimeOffset? LastPlayedDate { get; set; }

        public int? PlayCount { get; set; }
    }

    public static class EmbyMapping
    {
        /// <summary>Emby user ids as the contract sends them: 32 hex digits, lower case, no dashes.</summary>
        public static string Id(Guid id) => id.ToString("N");

        public static MediaItem ToMediaItem(EmbyItemFacts facts)
        {
            var media = new MediaItem
            {
                ServerItemId = facts.ItemId,
                Title = facts.Name,
                ProviderIds = Copy(facts.ProviderIds),
                // A DateTimeOffset goes through UtcDateTime: the wire takes UTC with Z, never local time.
                LastPlayed = facts.LastPlayedDate?.UtcDateTime,
                PlayCount = facts.PlayCount,
            };

            if (facts.IsMovie)
            {
                media.Kind = MediaKind.Movie;
                media.Year = facts.ProductionYear;
            }
            else if (facts.IsEpisode)
            {
                media.Kind = MediaKind.Episode;
                media.SeasonNumber = facts.ParentIndexNumber;
                media.EpisodeNumber = facts.IndexNumber;
                media.EpisodeNumberEnd = facts.IndexNumberEnd;
                media.SeriesTitle = facts.SeriesName;
                media.SeriesProviderIds = Copy(facts.SeriesProviderIds);
                media.Year = facts.SeriesProductionYear ?? facts.ProductionYear;
            }
            else
            {
                media.Kind = MediaKind.Other;
            }

            return media;
        }

        private static Dictionary<string, string?>? Copy(IDictionary<string, string>? ids)
        {
            if (ids == null)
            {
                return null;
            }

            // Emby writes the same provider in more than one casing ("Imdb" on movies, "IMDB" on
            // episodes); the core keeps tmdb, tvdb and imdb whatever the case.
            var copy = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in ids)
            {
                if (!string.IsNullOrWhiteSpace(pair.Value) && !copy.ContainsKey(pair.Key))
                {
                    copy[pair.Key] = pair.Value;
                }
            }

            return copy;
        }
    }
}
