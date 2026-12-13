// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.Threading;
using Bingebase.MediaServers.Core;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Bingebase.Jellyfin
{
    /// <summary>
    /// Two-way sync on Jellyfin: the server's library in one pass or a few items by provider id, the
    /// user's played state (only of items the user can see), and the writes. A write goes through IUserDataManager.SaveUserData with the
    /// "toggle played" reason, which raises UserDataSaved inline (the core's echo guard drops it) and
    /// makes clients refresh by themselves.
    /// </summary>
    internal sealed class JellyfinTwoWayHost : ITwoWayHost
    {
        private readonly ILibraryManager _libraryManager;
        private readonly IUserManager _userManager;
        private readonly IUserDataManager _userDataManager;

        public JellyfinTwoWayHost(ILibraryManager libraryManager, IUserManager userManager, IUserDataManager userDataManager)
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
            var series = new Dictionary<Guid, Series>();
            foreach (var item in _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Series }, Recursive = true }))
            {
                if (item is Series s)
                {
                    series[s.Id] = s;
                }
            }

            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                IsVirtualItem = false,
                Recursive = true,
            });
            var entries = new List<LibraryEntry>(items.Count);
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
        /// By provider id in at most three queries for the page: the movies with any of the page's
        /// movie ids, the series with any of its series ids, then every episode of those series.
        /// </summary>
        public IReadOnlyList<LibraryEntry>? LookUp(IReadOnlyList<ChangeItem> items, CancellationToken cancellationToken)
        {
            var wanted = LookUpIds.From(items);
            var found = new List<LibraryEntry>();
            var series = new Dictionary<Guid, Series>();
            if (wanted.Movies.Count > 0)
            {
                foreach (var item in _libraryManager.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { BaseItemKind.Movie },
                    HasAnyProviderIds = wanted.Movies,
                    IsVirtualItem = false,
                    Recursive = true,
                }))
                {
                    var entry = Entry(item, series);
                    if (entry != null)
                    {
                        found.Add(entry);
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (wanted.Series.Count > 0)
            {
                foreach (var item in _libraryManager.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { BaseItemKind.Series },
                    HasAnyProviderIds = wanted.Series,
                    Recursive = true,
                }))
                {
                    if (item is Series show)
                    {
                        series[show.Id] = show;
                    }
                }

                if (series.Count > 0)
                {
                    foreach (var episode in _libraryManager.GetItemList(new InternalItemsQuery
                    {
                        IncludeItemTypes = new[] { BaseItemKind.Episode },
                        AncestorIds = new List<Guid>(series.Keys).ToArray(),
                        IsVirtualItem = false,
                        Recursive = true,
                    }))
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

        public string? Label(string itemId)
        {
            var item = Guid.TryParse(itemId, out var id) ? _libraryManager.GetItemById(id) : null;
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

        private static LibraryEntry? Entry(BaseItem item, Dictionary<Guid, Series> series)
        {
            switch (item)
            {
                case Movie movie:
                    return new LibraryEntry
                    {
                        Kind = MediaKind.Movie,
                        ItemId = movie.Id.ToString("N"),
                        ProviderIds = Copy(movie.ProviderIds),
                    };
                case Episode episode:
                    series.TryGetValue(episode.SeriesId, out var show);
                    show ??= episode.Series;
                    return new LibraryEntry
                    {
                        Kind = MediaKind.Episode,
                        ItemId = episode.Id.ToString("N"),
                        ProviderIds = Copy(episode.ProviderIds),
                        SeriesId = episode.SeriesId == Guid.Empty ? null : episode.SeriesId.ToString("N"),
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
            if (user == null || item == null)
            {
                return null;
            }

            return State(_userDataManager.GetUserData(user, item));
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
            data.LastPlayedDate = target.LastPlayedUtc.HasValue ? UtcTime.AsUtc(target.LastPlayedUtc.Value) : (DateTime?)null;
            _userDataManager.SaveUserData(user, item, data, UserDataSaveReason.TogglePlayed, CancellationToken.None);
            return State(_userDataManager.GetUserData(user, item));
        }

        private global::Jellyfin.Database.Implementations.Entities.User? User(string serverUserId)
        {
            return Guid.TryParse(serverUserId, out var id) ? _userManager.GetUserById(id) : null;
        }

        private (global::Jellyfin.Database.Implementations.Entities.User? User, BaseItem? Item) Find(string serverUserId, string itemId, bool visibleOnly)
        {
            var user = User(serverUserId);
            var item = Guid.TryParse(itemId, out var id) ? _libraryManager.GetItemById(id) : null;
            if (user == null || !(item is Movie || item is Episode))
            {
                return (user, null);
            }

            // The index is the whole server's: an item in a library this user cannot see (library access,
            // or a parental rating) is not theirs to read or mark. IsVisibleStandalone checks the item's
            // libraries; IsVisible alone checks only the rating. Undo skips it (its own writes only).
            return (user, !visibleOnly || item.IsVisibleStandalone(user) ? item : null);
        }

        /// <summary>The played part of a user-data record and its resume position (the echo guard compares played, count and date).</summary>
        internal static PlayedState? State(UserItemData? data)
        {
            if (data == null)
            {
                return null;
            }

            // Jellyfin returns its UTC dates with Kind Unspecified: marked UTC, never shifted.
            return new PlayedState
            {
                Played = data.Played,
                PlayCount = data.PlayCount,
                LastPlayedUtc = data.LastPlayedDate.HasValue ? UtcTime.AsUtc(data.LastPlayedDate.Value) : null,
                PositionTicks = data.PlaybackPositionTicks,
            };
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
