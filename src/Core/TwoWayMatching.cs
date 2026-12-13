// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace Bingebase.MediaServers.Core
{
    /// <summary>
    /// One movie or episode of the library as two-way sync sees it, read by the host in one pass.
    /// Ids as the server holds them ("Tmdb", "IMDB", any case); the index normalizes them.
    /// </summary>
    public sealed class LibraryEntry
    {
        public MediaKind Kind { get; set; }

        /// <summary>The server's item id, as the host's own calls take it back.</summary>
        public string ItemId { get; set; } = string.Empty;

        /// <summary>Movie title, or the episode's own title. Shown in the dry run's short list only; never logged.</summary>
        public string? Name { get; set; }

        public int? Year { get; set; }

        /// <summary>The movie's ids, or the episode's own ids.</summary>
        public IDictionary<string, string?>? ProviderIds { get; set; }

        /// <summary>Episodes: the series' item id (groups the episodes of one library series).</summary>
        public string? SeriesId { get; set; }

        public string? SeriesName { get; set; }

        public IDictionary<string, string?>? SeriesProviderIds { get; set; }

        public int? SeasonNumber { get; set; }

        public int? EpisodeNumber { get; set; }

        public int? EpisodeNumberEnd { get; set; }

        /// <summary>"Heat (1995)" or "Silo S01E02": the library's own name for the dry run's list.</summary>
        public string Label
        {
            get
            {
                if (Kind == MediaKind.Episode)
                {
                    return (SeriesName ?? Name ?? "?") + " S" + (SeasonNumber ?? 0).ToString("00", CultureInfo.InvariantCulture)
                        + "E" + (EpisodeNumber ?? 0).ToString("00", CultureInfo.InvariantCulture);
                }

                return (Name ?? "?") + (Year.HasValue ? " (" + Year.Value.ToString(CultureInfo.InvariantCulture) + ")" : string.Empty);
            }
        }
    }

    /// <summary>
    /// The library in memory for one two-way run: every movie and episode the server user can see,
    /// read once (one query per id is far too slow on a real library). Items are found by provider
    /// ids only, never by title (contract 8a):
    ///
    /// - a movie by its tmdb or imdb id;
    /// - an episode by its series' ids (tmdb, imdb, tvdb), then inside each matching series by the
    ///   episode's own ids (tmdb, then tvdb), else by season and episode number. An episode whose
    ///   series is not in the library is not found (the episode's own ids are not used on their own);
    /// - keys carry the media type, so a TMDB movie id and a TMDB TV id with the same number never meet;
    /// - every matching item is returned: all versions and duplicates (two libraries, 4K and 1080p);
    /// - an item whose id for the same provider differs from the watch's is never a match (bad metadata
    ///   on one side, or another ordering for numbers).
    /// </summary>
    /// <summary>
    /// The provider ids a page of watches asks the server for, for a look-up in one query per kind:
    /// movies by their own tmdb and imdb ids, episodes by their series' tmdb, imdb and tvdb ids. Each
    /// provider name comes in the casings servers are seen to store ("Imdb" and "IMDB" on Emby), since a
    /// server's provider id filter may compare names exactly.
    /// </summary>
    public sealed class LookUpIds
    {
        private static readonly string[] MovieKeys = { "tmdb", "imdb" };
        private static readonly string[] SeriesKeys = { "tmdb", "imdb", "tvdb" };

        private LookUpIds()
        {
        }

        /// <summary>Provider name (each casing) to the movie ids wanted under it.</summary>
        public Dictionary<string, string[]> Movies { get; } = new Dictionary<string, string[]>(StringComparer.Ordinal);

        /// <summary>Provider name (each casing) to the series ids wanted under it.</summary>
        public Dictionary<string, string[]> Series { get; } = new Dictionary<string, string[]>(StringComparer.Ordinal);

        /// <summary>"tmdb" to "Tmdb", "tmdb", "TMDB".</summary>
        public static string[] Casings(string key)
        {
            var title = char.ToUpperInvariant(key[0]) + key.Substring(1);
            return new[] { title, key, key.ToUpperInvariant() };
        }

        public static LookUpIds From(IReadOnlyList<ChangeItem> items)
        {
            var movies = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var series = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                var movie = item.MediaType == Wire.MediaTypeMovie;
                if (!movie && item.MediaType != Wire.MediaTypeEpisode)
                {
                    continue;
                }

                var ids = movie ? item.UniqueIds : item.ShowUniqueIds;
                foreach (var key in movie ? MovieKeys : SeriesKeys)
                {
                    if (ids.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value))
                    {
                        var into = movie ? movies : series;
                        if (!into.TryGetValue(key, out var set))
                        {
                            set = new HashSet<string>(StringComparer.Ordinal);
                            into[key] = set;
                        }

                        set.Add(value);
                    }
                }
            }

            var result = new LookUpIds();
            Fill(movies, result.Movies);
            Fill(series, result.Series);
            return result;
        }

        private static void Fill(Dictionary<string, HashSet<string>> from, Dictionary<string, string[]> into)
        {
            foreach (var pair in from)
            {
                var values = new List<string>(pair.Value);
                values.Sort(StringComparer.Ordinal);
                foreach (var name in Casings(pair.Key))
                {
                    into[name] = values.ToArray();
                }
            }
        }
    }

    public sealed class LibraryIndex
    {
        private static readonly string[] MovieKeys = { "tmdb", "imdb" };
        private static readonly string[] SeriesKeys = { "tmdb", "imdb", "tvdb" };
        private static readonly string[] EpisodeKeys = { "tmdb", "tvdb" };

        // Key spaces: one dictionary, the space in the top byte of the key. Each space has its own
        // chain array, so an item found under several keys needs no list per key.
        private const int MovieTmdb = 0;
        private const int MovieImdb = 1;
        private const int EpisodeTmdb = 2;
        private const int EpisodeTvdb = 3;
        private const int EpisodeNumber = 4;
        private const int SeriesTmdb = 5;
        private const int SeriesImdb = 6;
        private const int SeriesTvdb = 7;
        private const int Spaces = 8;

        private readonly Dictionary<long, int> _first = new Dictionary<long, int>();
        private readonly List<Slot> _slots = new List<Slot>();
        private readonly List<IdSet> _groups = new List<IdSet>();
        private readonly List<int>[] _next = new List<int>[Spaces];

        public LibraryIndex(IEnumerable<LibraryEntry> entries)
        {
            for (var i = 0; i < Spaces; i++)
            {
                _next[i] = new List<int>();
            }

            // Only while reading: which group a library series is (its server id once, not per episode).
            var groupBySeries = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                if (entry == null || string.IsNullOrEmpty(entry.ItemId))
                {
                    continue;
                }

                if (entry.Kind == MediaKind.Movie)
                {
                    AddMovie(entry);
                }
                else if (entry.Kind == MediaKind.Episode)
                {
                    AddEpisode(entry, groupBySeries);
                }
            }
        }

        public int Movies { get; private set; }

        public int Episodes { get; private set; }

        /// <summary>How many items the index holds (tests, logs).</summary>
        public int Count => _slots.Count;

        /// <summary>
        /// For an episode <see cref="Find"/> did not find: true when an episode of this library carries
        /// one of its own ids, under a series whose ids do not match. Only counted, never matched.
        /// </summary>
        public bool HeldUnderAnotherSeries(ChangeItem item)
        {
            if (item.MediaType != Wire.MediaTypeEpisode)
            {
                return false;
            }

            var own = IdSet.From(item.UniqueIds);
            return (own.Tmdb != 0 && _first.ContainsKey(Key(EpisodeTmdb, own.Tmdb)))
                || (own.Tvdb != 0 && _first.ContainsKey(Key(EpisodeTvdb, own.Tvdb)));
        }

        /// <summary>Every library item a watch stands for (empty: not in the library). Never by title.</summary>
        public IReadOnlyList<LibraryEntry> Find(ChangeItem item)
        {
            var found = new List<int>();
            if (item.MediaType == Wire.MediaTypeMovie)
            {
                var wanted = IdSet.From(item.UniqueIds);
                foreach (var (space, value) in new[] { (MovieTmdb, wanted.Tmdb), (MovieImdb, wanted.Imdb) })
                {
                    if (value == 0)
                    {
                        continue;
                    }

                    foreach (var slot in Chain(space, Key(space, value)))
                    {
                        if (!Conflicts(_slots[slot].Ids, wanted, MovieKeys, item.UniqueIds) && !found.Contains(slot))
                        {
                            found.Add(slot);
                        }
                    }
                }

                return Entries(found);
            }

            if (item.MediaType != Wire.MediaTypeEpisode || item.Season == null || item.Episode == null)
            {
                return Entries(found);
            }

            var show = IdSet.From(item.ShowUniqueIds);
            var groups = new List<int>();
            foreach (var (space, value) in new[] { (SeriesTmdb, show.Tmdb), (SeriesImdb, show.Imdb), (SeriesTvdb, show.Tvdb) })
            {
                if (value == 0)
                {
                    continue;
                }

                foreach (var group in GroupChain(space, Key(space, value)))
                {
                    if (!Conflicts(_groups[group], show, SeriesKeys, item.ShowUniqueIds) && !groups.Contains(group))
                    {
                        groups.Add(group);
                    }
                }
            }

            var own = IdSet.From(item.UniqueIds);
            foreach (var group in groups)
            {
                // Inside each library series on its own: a duplicate series without episode ids is still found by numbers.
                var inGroup = new List<int>();
                foreach (var (space, value) in new[] { (EpisodeTmdb, own.Tmdb), (EpisodeTvdb, own.Tvdb) })
                {
                    if (value != 0)
                    {
                        foreach (var slot in Chain(space, Key(space, value)))
                        {
                            if (_slots[slot].Group == group && !Conflicts(_slots[slot].Ids, own, EpisodeKeys, item.UniqueIds) && !inGroup.Contains(slot))
                            {
                                inGroup.Add(slot);
                            }
                        }
                    }

                    if (inGroup.Count > 0)
                    {
                        break;
                    }
                }

                var number = NumberKey(group, item.Season.Value, item.Episode.Value);
                if (inGroup.Count == 0 && number != 0)
                {
                    foreach (var slot in Chain(EpisodeNumber, number))
                    {
                        if (!Conflicts(_slots[slot].Ids, own, EpisodeKeys, item.UniqueIds))
                        {
                            inGroup.Add(slot);
                        }
                    }
                }

                foreach (var slot in inGroup)
                {
                    if (!found.Contains(slot))
                    {
                        found.Add(slot);
                    }
                }
            }

            return Entries(found);
        }

        private IReadOnlyList<LibraryEntry> Entries(List<int> slots)
        {
            // In library order, as the host read it.
            slots.Sort();
            var list = new List<LibraryEntry>(slots.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var slot in slots)
            {
                var id = _slots[slot].Item.ToString();
                if (seen.Add(id))
                {
                    list.Add(new LibraryEntry { Kind = _slots[slot].Kind, ItemId = id });
                }
            }

            return list;
        }

        private void AddMovie(LibraryEntry entry)
        {
            var ids = IdSet.From(ItemMapper.NormalizeIds(entry.ProviderIds));
            if (ids.Tmdb == 0 && ids.Imdb == 0)
            {
                return;
            }

            var slot = AddSlot(new Slot(ItemRef.From(entry.ItemId), MediaKind.Movie, ids, -1));
            Link(MovieTmdb, ids.Tmdb, slot);
            Link(MovieImdb, ids.Imdb, slot);
            Movies++;
        }

        private void AddEpisode(LibraryEntry entry, Dictionary<string, int> groupBySeries)
        {
            var own = IdSet.From(ItemMapper.NormalizeIds(entry.ProviderIds));
            var seriesIds = ItemMapper.NormalizeIds(entry.SeriesProviderIds);
            var group = -1;
            if (seriesIds.Count > 0 && entry.SeasonNumber != null && entry.EpisodeNumber != null)
            {
                var seriesKey = !string.IsNullOrEmpty(entry.SeriesId) ? "id|" + entry.SeriesId : "ids|" + string.Join(",", seriesIds);
                if (!groupBySeries.TryGetValue(seriesKey, out group))
                {
                    var set = IdSet.From(seriesIds);
                    group = _groups.Count;
                    _groups.Add(set);
                    for (var i = SeriesTmdb; i <= SeriesTvdb; i++)
                    {
                        _next[i].Add(-1);
                    }

                    LinkGroup(SeriesTmdb, set.Tmdb, group);
                    LinkGroup(SeriesImdb, set.Imdb, group);
                    LinkGroup(SeriesTvdb, set.Tvdb, group);
                    groupBySeries[seriesKey] = group;
                }
            }
            else if (own.Tmdb == 0 && own.Tvdb == 0)
            {
                return;
            }

            // An episode the server did not identify (no series ids, or no numbers) is kept only so a
            // watch of it can be counted as "under a series with other ids"; it is never matched.
            var slot = AddSlot(new Slot(ItemRef.From(entry.ItemId), MediaKind.Episode, own, group));
            Link(EpisodeTmdb, own.Tmdb, slot);
            Link(EpisodeTvdb, own.Tvdb, slot);
            if (group >= 0)
            {
                // A multi-episode file (S01E04-E05) is found by its first episode: the one its own ids belong to.
                Link(EpisodeNumber, NumberKey(group, entry.SeasonNumber!.Value, entry.EpisodeNumber!.Value), slot);
                Episodes++;
            }
        }

        private int AddSlot(Slot slot)
        {
            _slots.Add(slot);
            for (var i = 0; i <= EpisodeNumber; i++)
            {
                _next[i].Add(-1);
            }

            return _slots.Count - 1;
        }

        private void Link(int space, long value, int slot)
        {
            if (value == 0)
            {
                return;
            }

            var key = space == EpisodeNumber ? value : Key(space, value);
            if (_first.TryGetValue(key, out var head))
            {
                _next[space][slot] = head;
            }

            _first[key] = slot;
        }

        private void LinkGroup(int space, long value, int group)
        {
            if (value == 0)
            {
                return;
            }

            var key = Key(space, value);
            if (_first.TryGetValue(key, out var head))
            {
                _next[space][group] = head;
            }

            _first[key] = group;
        }

        private IEnumerable<int> Chain(int space, long key)
        {
            if (!_first.TryGetValue(key, out var at))
            {
                yield break;
            }

            // Newest first in the chain; Entries puts the found items back in library order.
            for (; at >= 0; at = _next[space][at])
            {
                yield return at;
            }
        }

        private IEnumerable<int> GroupChain(int space, long key) => Chain(space, key);

        private static long Key(int space, long value) => ((long)space << 56) | value;

        /// <summary>0 when a number does not fit (then the episode is found by its own ids only).</summary>
        private static long NumberKey(int group, int season, int episode)
        {
            if (group < 0 || group >= (1 << 24) || season < 0 || season > 0xFFFF || episode < 0 || episode > 0xFFFF)
            {
                return 0;
            }

            return ((long)EpisodeNumber << 56) | ((long)group << 32) | ((long)season << 16) | (uint)episode;
        }

        /// <summary>True when the item holds an id for one of the keys that differs from the watch's.</summary>
        private static bool Conflicts(IdSet have, IdSet wanted, string[] keys, IDictionary<string, string> wantedRaw)
        {
            foreach (var key in keys)
            {
                var a = have.Get(key);
                if (a == 0 || !wantedRaw.ContainsKey(key))
                {
                    continue;
                }

                // A watch id that cannot be read as an id (0) never equals one the item holds.
                if (wanted.Get(key) != a)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>A server item id in 16 bytes when it is a GUID ("N" form) or a number, else the string.</summary>
        private readonly struct ItemRef
        {
            private readonly long _a;
            private readonly long _b;
            private readonly string? _text;
            private readonly byte _form; // 0 text, 1 number, 2 guid

            private ItemRef(long a, long b, string? text, byte form)
            {
                _a = a;
                _b = b;
                _text = text;
                _form = form;
            }

            public static ItemRef From(string id)
            {
                if (long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                    && number.ToString(CultureInfo.InvariantCulture) == id)
                {
                    return new ItemRef(number, 0, null, 1);
                }

                if (id.Length == 32 && Guid.TryParseExact(id, "N", out var guid) && guid.ToString("N") == id)
                {
                    var bytes = guid.ToByteArray();
                    return new ItemRef(BitConverter.ToInt64(bytes, 0), BitConverter.ToInt64(bytes, 8), null, 2);
                }

                return new ItemRef(0, 0, id, 0);
            }

            public override string ToString()
            {
                switch (_form)
                {
                    case 1:
                        return _a.ToString(CultureInfo.InvariantCulture);
                    case 2:
                        var bytes = new byte[16];
                        Array.Copy(BitConverter.GetBytes(_a), 0, bytes, 0, 8);
                        Array.Copy(BitConverter.GetBytes(_b), 0, bytes, 8, 8);
                        return new Guid(bytes).ToString("N");
                    default:
                        return _text ?? string.Empty;
                }
            }
        }

        /// <summary>The tmdb, imdb and tvdb ids as numbers (0: none). An imdb id keeps its digit count.</summary>
        private readonly struct IdSet
        {
            public IdSet(int tmdb, long imdb, int tvdb)
            {
                Tmdb = tmdb;
                Imdb = imdb;
                Tvdb = tvdb;
            }

            public int Tmdb { get; }

            public long Imdb { get; }

            public int Tvdb { get; }

            public long Get(string key) => key == "tmdb" ? Tmdb : key == "imdb" ? Imdb : key == "tvdb" ? Tvdb : 0;

            public static IdSet From(IDictionary<string, string> ids)
            {
                ids.TryGetValue("tmdb", out var tmdb);
                ids.TryGetValue("imdb", out var imdb);
                ids.TryGetValue("tvdb", out var tvdb);
                return new IdSet(Number(tmdb), ParseImdb(imdb), Number(tvdb));
            }

            private static int Number(string? value)
            {
                return value != null && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
                    && n.ToString(CultureInfo.InvariantCulture) == value ? n : 0;
            }

            private static long ParseImdb(string? value)
            {
                if (value == null || value.Length < 3 || value.Length > 12 || !value.StartsWith("tt", StringComparison.Ordinal))
                {
                    return 0;
                }

                var digits = value.Substring(2);
                return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                    ? (n * 16) + digits.Length
                    : 0;
            }
        }

        private readonly struct Slot
        {
            public Slot(ItemRef item, MediaKind kind, IdSet ids, int group)
            {
                Item = item;
                Kind = kind;
                Ids = ids;
                Group = group;
            }

            public ItemRef Item { get; }

            public MediaKind Kind { get; }

            public IdSet Ids { get; }

            /// <summary>The library series of an episode; -1 for a movie or an unidentified episode.</summary>
            public int Group { get; }
        }
    }
}
