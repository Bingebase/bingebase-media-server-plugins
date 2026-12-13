// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Bingebase.MediaServers.Core;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;

namespace Bingebase.Emby
{
    /// <summary>
    /// A user's played movies and episodes in a stable order (date added, then name), page by page.
    /// Only libraries the user can see (the query runs as that user).
    /// </summary>
    internal sealed class EmbyImportSource : IImportSource
    {
        private readonly ILibraryManager _libraryManager;
        private readonly IUserManager _userManager;
        private readonly IUserDataManager _userDataManager;

        public EmbyImportSource(ILibraryManager libraryManager, IUserManager userManager, IUserDataManager userDataManager)
        {
            _libraryManager = libraryManager;
            _userManager = userManager;
            _userDataManager = userDataManager;
        }

        public Task<ImportPage> ReadPlayedAsync(string serverUserId, DateTime? savedSinceUtc, int startIndex, int limit, CancellationToken cancellationToken)
        {
            var user = Guid.TryParse(serverUserId, out var id) ? _userManager.GetUserById(id) : null;
            if (user == null)
            {
                return Task.FromResult(new ImportPage(Array.Empty<MediaItem>(), 0, true));
            }

            var query = new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "Movie", "Episode" },
                IsPlayed = true,
                IsVirtualItem = false,
                Recursive = true,
                StartIndex = startIndex,
                Limit = limit,
                OrderBy = new[] { (ItemSortBy.DateCreated, SortOrder.Ascending), (ItemSortBy.SortName, SortOrder.Ascending) },
            };
            query.SetUser(user);
            if (savedSinceUtc.HasValue)
            {
                query.MinDateLastSavedForUser = new DateTimeOffset(DateTime.SpecifyKind(savedSinceUtc.Value, DateTimeKind.Utc));
            }

            var items = _libraryManager.GetItemList(query, cancellationToken);
            var page = new List<MediaItem>(items.Length);
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!EmbyItems.IsSupported(item))
                {
                    continue;
                }

                var data = _userDataManager.GetUserData(user, item);
                page.Add(EmbyItems.ToMediaItem(item, _libraryManager, data));
            }

            return Task.FromResult(new ImportPage(page, items.Length, items.Length < limit));
        }
    }
}
