// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Bingebase.MediaServers.Core;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Bingebase.Emby
{
    /// <summary>
    /// Two-way sync on Emby (Premiere not needed): the server's library in one pass or a few items by
    /// provider id, the user's played state (only of items the user can see), and the writes through IUserDataManager.SaveUserData with the
    /// "toggle played" reason (UserDataSaved is raised inline; the core's echo guard drops it).
    /// Item ids are Emby's internal numbers, as everywhere in this plugin.
    /// </summary>
    internal sealed class EmbyTwoWayHost : ITwoWayHost
    {
        private readonly ILibraryManager _libraryManager;
        private readonly IUserManager _userManager;
        private readonly IUserDataManager _userDataManager;

        public EmbyTwoWayHost(ILibraryManager libraryManager, IUserManager userManager, IUserDataManager userDataManager)
        {
            _libraryManager = libraryManager;
            _userManager = userManager;
            _userDataManager = userDataManager;
        }

        /// <summary>The library manager's own flag: set while a library scan or refresh runs (the "Scan Media Library" task, a refresh from the dashboard, a library added).</summary>
        public bool IsLibraryScanRunning() => _libraryManager.IsScanRunning;

        public bool UserExists(string serverUserId) => User(serverUserId) != null;

        /// <summary>Every movie and episode on the server, for every user (no user in the query).</summary>
        public IReadOnlyList<LibraryEntry> ReadLibrary(CancellationToken cancellationToken)
        {
            var series = new Dictionary<long, Series>();
            foreach (var item in _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { "Series" }, Recursive = true }, cancellationToken))
            {
                if (item is Series s)
                {
                    series[s.InternalId] = s;
                }
            }

            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "Movie", "Episode" },
                IsVirtualItem = false,
                Recursive = true,
            }, cancellationToken);
            var entries = new List<LibraryEntry>(items.Length);
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = Entry(item, series);
                if (entry != null)
                {
                    entries.Add(entry);
                }
            }

            return entries;
        }

        /// <summary>
        /// By provider id in at most three queries for the page: the movies with any of the page's movie
        /// ids, the series with any of its series ids, then every episode of those series. Emby's provider
        /// id filter ignores the case of the provider name (seen on a test server), so each name is
        /// asked once. Episodes by their series' ids directly (AnySeriesProviderIdEquals) took over a
        /// second for 10 series on a 15,000-episode library; through the series it takes a fraction.
        /// </summary>
        public IReadOnlyList<LibraryEntry>? LookUp(IReadOnlyList<ChangeItem> items, CancellationToken cancellationToken)
        {
            var wanted = LookUpIds.From(items);
            var found = new List<LibraryEntry>();
            var series = new Dictionary<long, Series>();
            if (wanted.Movies.Count > 0)
            {
                foreach (var item in Query("Movie", wanted.Movies, cancellationToken))
                {
                    var entry = Entry(item, series);
                    if (entry != null)
                    {
                        found.Add(entry);
                    }
                }
            }

            if (wanted.Series.Count > 0)
            {
                foreach (var item in Query("Series", wanted.Series, cancellationToken))
                {
                    if (item is Series show)
                    {
                        series[show.InternalId] = show;
                    }
                }

                if (series.Count > 0)
                {
                    var episodes = _libraryManager.GetItemList(new InternalItemsQuery
                    {
                        IncludeItemTypes = new[] { "Episode" },
                        SeriesIds = new List<long>(series.Keys).ToArray(),
                        IsVirtualItem = false,
                        Recursive = true,
                    }, cancellationToken);
                    foreach (var episode in episodes)
                    {
                        var entry = Entry(episode, series);
                        if (entry != null)
                        {
                            found.Add(entry);
                        }
                    }
                }
            }

            return found;
        }

        private BaseItem[] Query(string type, Dictionary<string, string[]> ids, CancellationToken cancellationToken)
        {
            var pairs = new List<KeyValuePair<string, string>>();
            foreach (var pair in ids)
            {
                // One casing ("Tmdb"): Emby compares provider names without case.
                if (pair.Key.Length > 1 && char.IsUpper(pair.Key[0]) && char.IsLower(pair.Key[1]))
                {
                    foreach (var value in pair.Value)
                    {
                        pairs.Add(new KeyValuePair<string, string>(pair.Key, value));
                    }
                }
            }

            return _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { type },
                AnyProviderIdEquals = pairs,
                IsVirtualItem = type == "Series" ? (bool?)null : false,
                Recursive = true,
            }, cancellationToken);
        }

        public string? Label(string itemId)
        {
            var item = long.TryParse(itemId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? _libraryManager.GetItemById(id) : null;
            switch (item)
            {
                case Movie movie:
                    return new LibraryEntry { Kind = MediaKind.Movie, Name = movie.Name, Year = movie.ProductionYear }.Label;
                case Episode episode:
                    return new LibraryEntry { Kind = MediaKind.Episode, Name = episode.Name, SeriesName = episode.SeriesName, SeasonNumber = episode.ParentIndexNumber, EpisodeNumber = episode.IndexNumber }.Label;
                default:
                    return null;
            }
        }

        private LibraryEntry? Entry(BaseItem item, Dictionary<long, Series> series)
        {
            switch (item)
            {
                case Movie movie:
                    return new LibraryEntry
                    {
                        Kind = MediaKind.Movie,
                        ItemId = movie.InternalId.ToString(CultureInfo.InvariantCulture),
                        ProviderIds = Copy(movie.ProviderIds),
                    };
                case Episode episode:
                    if (!series.TryGetValue(episode.SeriesId, out var show) && episode.SeriesId > 0)
                    {
                        show = _libraryManager.GetItemById(episode.SeriesId) as Series;
                        if (show != null)
                        {
                            series[episode.SeriesId] = show;
                        }
                    }

                    return new LibraryEntry
                    {
                        Kind = MediaKind.Episode,
                        ItemId = episode.InternalId.ToString(CultureInfo.InvariantCulture),
                        ProviderIds = Copy(episode.ProviderIds),
                        SeriesId = episode.SeriesId > 0 ? episode.SeriesId.ToString(CultureInfo.InvariantCulture) : null,
                        SeriesProviderIds = show == null ? null : Copy(show.ProviderIds),
                        SeasonNumber = episode.ParentIndexNumber,
                        EpisodeNumber = episode.IndexNumber,
                        EpisodeNumberEnd = episode.IndexNumberEnd,
                    };
                default:
                    return null;
            }
        }

        public PlayedState? GetPlayed(string serverUserId, string itemId, bool visibleOnly = true)
        {
            var (user, item) = Find(serverUserId, itemId, visibleOnly);
            return user == null || item == null ? null : State(_userDataManager.GetUserData(user, item));
        }

        public PlayedState? Write(string serverUserId, string itemId, PlayedState expected, PlayedState target, bool visibleOnly = true)
        {
            var (user, item) = Find(serverUserId, itemId, visibleOnly);
            if (user == null || item == null)
            {
                return null;
            }

            var data = _userDataManager.GetUserData(user, item);
            if (data == null || !PlayedState.SameWithPosition(State(data), expected))
            {
                // Changed since the core read it (a person, or another copy sharing the user data): left alone.
                return null;
            }

            // Played, count, date and the resume position (0 for a mark: the item leaves Continue Watching;
            // Undo puts back the position it had). Everything else stays.
            data.Played = target.Played;
            data.PlayCount = target.PlayCount;
            data.PlaybackPositionTicks = target.PositionTicks;
            data.LastPlayedDate = target.LastPlayedUtc.HasValue ? new DateTimeOffset(UtcTime.AsUtc(target.LastPlayedUtc.Value)) : (DateTimeOffset?)null;
            _userDataManager.SaveUserData(user, item, data, UserDataSaveReason.TogglePlayed, CancellationToken.None);
            return State(_userDataManager.GetUserData(user, item));
        }

        private User? User(string serverUserId)
        {
            return Guid.TryParse(serverUserId, out var id) ? _userManager.GetUserById(id) : null;
        }

        private (User? User, BaseItem? Item) Find(string serverUserId, string itemId, bool visibleOnly)
        {
            var user = User(serverUserId);
            var item = long.TryParse(itemId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? _libraryManager.GetItemById(id) : null;
            if (user == null || !(item is Movie || item is Episode))
            {
                return (user, null);
            }

            // The index is the whole server's: an item in a library this user cannot see is not theirs to
            // read or mark. Emby's IsVisible asks the library which items the user may see (library
            // access; seen on a test server). Undo skips it (its own writes only).
            return (user, !visibleOnly || item.IsVisible(user) ? item : null);
        }

        /// <summary>The played part of a user-data record and its resume position (the echo guard compares played, count and date).</summary>
        internal static PlayedState? State(UserItemData? data)
        {
            if (data == null)
            {
                return null;
            }

            return new PlayedState
            {
                Played = data.Played,
                PlayCount = data.PlayCount,
                LastPlayedUtc = data.LastPlayedDate?.UtcDateTime,
                PositionTicks = data.PlaybackPositionTicks,
            };
        }

        private static Dictionary<string, string?>? Copy(IDictionary<string, string>? ids)
        {
            if (ids == null)
            {
                return null;
            }

            // Emby writes one provider in more than one casing ("Imdb", "IMDB"): the first non-empty wins.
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
