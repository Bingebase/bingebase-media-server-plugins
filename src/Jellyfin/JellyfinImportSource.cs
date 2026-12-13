// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bingebase.MediaServers.Core;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Bingebase.Jellyfin
{
    /// <summary>
    /// A user's played movies and episodes. Only libraries the user can see (the queries run as that user).
    ///
    /// The first import reads every played item in a stable order (date added, then name), page by page.
    ///
    /// The catch-up cannot use Jellyfin's MinDateLastSavedForUser: on Jellyfin 10.11 / 12 it matches
    /// the item's own DateLastSaved (its metadata), not the user's data, so a play or a mark made since
    /// the last run was never read (seen on a test server, 12.4). Instead it reads, once per run:
    /// <list type="bullet">
    /// <item>the played items sorted by date played, newest first, stopping at the window start (only
    /// what was played since is read, never the whole played set);</item>
    /// <item>the ids of all played items (one query, ids only), compared with the ids kept when the last
    /// run completed (<see cref="PlayedSnapshots"/>): this finds a "mark played" sent without a date,
    /// which keeps the item's old last played date (BaseItem.MarkPlayed in Jellyfin 12.4:
    /// LastPlayedDate = datePlayed ?? the old date ?? now).</item>
    /// </list>
    /// </summary>
    internal sealed class JellyfinImportSource : IImportSource, IImportRunEvents
    {
        private const int WalkPage = 200;

        private readonly ILibraryManager _libraryManager;
        private readonly IUserManager _userManager;
        private readonly IUserDataManager _userDataManager;
        private readonly CatchUpRuns _runs;

        public JellyfinImportSource(ILibraryManager libraryManager, IUserManager userManager, IUserDataManager userDataManager, PlayedSnapshots snapshots)
        {
            _libraryManager = libraryManager;
            _userManager = userManager;
            _userDataManager = userDataManager;
            _runs = new CatchUpRuns(snapshots);
        }

        public Task<ImportPage> ReadPlayedAsync(string serverUserId, DateTime? savedSinceUtc, int startIndex, int limit, CancellationToken cancellationToken)
        {
            var user = Guid.TryParse(serverUserId, out var id) ? _userManager.GetUserById(id) : null;
            if (user == null)
            {
                return Task.FromResult(new ImportPage(Array.Empty<MediaItem>(), 0, true));
            }

            return Task.FromResult(savedSinceUtc.HasValue
                ? CatchUpPage(serverUserId, user, savedSinceUtc.Value, startIndex, limit, cancellationToken)
                : FullPage(serverUserId, user, startIndex, limit, cancellationToken));
        }

        public void RunCompleted(string serverUserId) => _runs.RunCompleted(serverUserId);

        private ImportPage FullPage(string serverUserId, User user, int startIndex, int limit, CancellationToken cancellationToken)
        {
            // What is played as the import starts: the next catch-up compares with it.
            _runs.FullImportPage(serverUserId, startIndex, () => PlayedIds(user));

            var query = new InternalItemsQuery(user)
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                IsPlayed = true,
                IsVirtualItem = false,
                Recursive = true,
                StartIndex = startIndex,
                Limit = limit,
                OrderBy = new[] { (ItemSortBy.DateCreated, SortOrder.Ascending), (ItemSortBy.SortName, SortOrder.Ascending) },
            };
            var items = _libraryManager.GetItemList(query);
            var page = new List<MediaItem>(items.Count);
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (JellyfinItems.IsSupported(item))
                {
                    page.Add(JellyfinItems.ToMediaItem(item, _userDataManager.GetUserData(user, item)));
                }
            }

            return new ImportPage(page, items.Count, items.Count < limit);
        }

        /// <summary>One page of the run's list (built on the run's first page, or again after a restart).</summary>
        private ImportPage CatchUpPage(string serverUserId, User user, DateTime since, int startIndex, int limit, CancellationToken cancellationToken)
        {
            var (ids, isLast) = _runs.Page(
                serverUserId,
                since,
                startIndex,
                limit,
                start => CatchUpRuns.PlayedSince((from, count) => PlayedNewestFirst(user, from, count), start, WalkPage, cancellationToken),
                () => PlayedIds(user));
            var page = new List<MediaItem>(ids.Count);
            foreach (var itemId in ids)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = Guid.TryParse(itemId, out var guid) ? _libraryManager.GetItemById(guid) : null;
                if (!JellyfinItems.IsSupported(item))
                {
                    continue;
                }

                var data = _userDataManager.GetUserData(user, item!);
                if (data == null || !data.Played)
                {
                    // Unmarked since the list was read.
                    continue;
                }

                page.Add(JellyfinItems.ToMediaItem(item!, data));
            }

            return new ImportPage(page, ids.Count, isLast);
        }

        /// <summary>One page of the user's played movies and episodes by date played, newest first, with that date.</summary>
        private IReadOnlyList<KeyValuePair<string, DateTime?>> PlayedNewestFirst(User user, int start, int count)
        {
            var items = _libraryManager.GetItemList(new InternalItemsQuery(user)
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                IsPlayed = true,
                IsVirtualItem = false,
                Recursive = true,
                StartIndex = start,
                Limit = count,
                OrderBy = new[] { (ItemSortBy.DatePlayed, SortOrder.Descending), (ItemSortBy.SortName, SortOrder.Ascending) },
            });
            return items.Select(i => new KeyValuePair<string, DateTime?>(i.Id.ToString("N"), _userDataManager.GetUserData(user, i)?.LastPlayedDate)).ToList();
        }

        /// <summary>The ids of every played movie and episode the user can see: one query, ids only.</summary>
        private List<string> PlayedIds(User user)
        {
            return _libraryManager.GetItemIds(new InternalItemsQuery(user)
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                IsPlayed = true,
                IsVirtualItem = false,
                Recursive = true,
            }).Select(g => g.ToString("N")).ToList();
        }
    }
}
