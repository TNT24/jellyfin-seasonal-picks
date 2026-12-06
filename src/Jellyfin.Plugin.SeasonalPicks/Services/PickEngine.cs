using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.SeasonalPicks.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.SeasonalPicks.Services;

/// <summary>A movie the user could be offered, with its computed weight and why.</summary>
public sealed class Candidate
{
    public required BaseItem Item { get; init; }

    /// <summary>Same value for every copy of a film (see <see cref="PickEngine.MovieKey"/>).</summary>
    public required string Key { get; init; }

    public required PickKind Pool { get; init; }

    public double Weight { get; set; }

    /// <summary>The best-matching active season, if any.</summary>
    public SeasonRule? Season { get; set; }

    public double SeasonStrength { get; set; }

    /// <summary>Every active season this movie matches, with its strength (drives the per-season playlists).</summary>
    public IReadOnlyDictionary<SeasonRule, double> SeasonMatches { get; init; } = new Dictionary<SeasonRule, double>();

    /// <summary>Unwatched and released within NewReleaseDays (or a new season, below).</summary>
    public bool IsNewRelease { get; init; }

    /// <summary>A show watched before, with a new season nobody has started.</summary>
    public bool IsNewSeason { get; init; }

    /// <summary>Unwatched, not new, and added to the library within RecentlyAddedDays.</summary>
    public bool IsRecentlyAdded { get; init; }

    /// <summary>First listed genre, used for the per-genre cap.</summary>
    public string? Genre { get; init; }

    public required string Reason { get; init; }

    /// <summary>A TV show (only the Editor's Choice collection offers shows).</summary>
    public bool IsShow => Item is Series;
}

/// <summary>What the user's history says about one film (merged across its copies).</summary>
public readonly record struct WatchInfo(bool Played, DateTime? LastPlayed, bool InProgress, bool IsFavorite, bool Liked)
{
    public static WatchInfo From(UserItemData? ud) => ud is null
        ? default
        : new WatchInfo(ud.Played || ud.PlayCount > 0, ud.LastPlayedDate, ud.PlaybackPositionTicks > 0, ud.IsFavorite, ud.Likes == true);

    public static WatchInfo Merge(WatchInfo a, WatchInfo b) => new(
        a.Played || b.Played,
        a.LastPlayed is null ? b.LastPlayed : b.LastPlayed is null ? a.LastPlayed : (a.LastPlayed > b.LastPlayed ? a.LastPlayed : b.LastPlayed),
        a.InProgress || b.InProgress,
        a.IsFavorite || b.IsFavorite,
        a.Liked || b.Liked);
}

/// <summary>Where a film sits in a collection (box set) the user has.</summary>
public sealed class SeriesPosition
{
    public required string CollectionName { get; init; }

    /// <summary>An earlier film in the collection hasn't been watched (so don't suggest this one yet).</summary>
    public bool EarlierUnwatched { get; init; }

    /// <summary>Everything before it has been watched and it hasn't: the natural next one.</summary>
    public bool IsNext { get; init; }
}

/// <summary>Everything the per-movie rules need, computed once per refresh. Pure data, so tests can build one.</summary>
public sealed class PickContext
{
    public required PluginConfiguration Config { get; init; }

    public required DateTime Now { get; init; }

    public required IReadOnlyList<SeasonRule> Active { get; init; }

    public required IReadOnlyList<SeasonRule> InactiveHidden { get; init; }

    public required IReadOnlyDictionary<SeasonRule, Regex?> Keywords { get; init; }

    /// <summary>Hidden or snoozed films (by <see cref="PickEngine.MovieKey"/>, so every copy is covered).</summary>
    public IReadOnlySet<string> ExcludedKeys { get; init; } = new HashSet<string>();

    /// <summary>Films picked last time, down-weighted so the list rotates.</summary>
    public IReadOnlySet<string> PreviousKeys { get; init; } = new HashSet<string>();

    /// <summary>What a recently picked film's weight is multiplied by.</summary>
    public double PreviousWeight { get; init; } = 0.25;

    public IReadOnlyDictionary<string, SeriesPosition> Series { get; init; } = new Dictionary<string, SeriesPosition>();

    public DateTime RecentCutoff => Now.AddDays(-Math.Max(0, Config.RecentlyWatchedDays));

    public DateTime RediscoverCutoff => Now.AddDays(-Math.Max(Config.RediscoverAfterDays, Config.RecentlyWatchedDays));

    /// <param name="localNow">The server's local date, which decides which seasons are on.</param>
    public static PickContext Create(PluginConfiguration cfg, DateTime now, DateTime localNow, IReadOnlySet<string>? excludedKeys = null, IReadOnlySet<string>? previousKeys = null, IReadOnlyDictionary<string, SeriesPosition>? series = null, double previousWeight = 0.25)
    {
        var active = PickEngine.ActiveSeasons(cfg, localNow);
        var inactiveHidden = cfg.Seasons.Where(s => s.Enabled && s.HideOutOfSeason && !active.Contains(s)).ToList();
        return new PickContext
        {
            Config = cfg,
            Now = now,
            Active = active,
            InactiveHidden = inactiveHidden,
            Keywords = PickEngine.KeywordPatterns(active.Concat(inactiveHidden)),
            ExcludedKeys = excludedKeys ?? new HashSet<string>(),
            PreviousKeys = previousKeys ?? new HashSet<string>(),
            PreviousWeight = previousWeight,
            Series = series ?? new Dictionary<string, SeriesPosition>()
        };
    }
}

/// <summary>
/// Scores a user's movies. Library reads only: no playlist or file writes.
/// The rules themselves are static and pure (<see cref="Evaluate"/>, <see cref="Select"/>) so they can be unit tested.
/// </summary>
public class PickEngine
{
    public const double StrongMatch = 1.0;
    public const double GenreMatch = 0.6;

    /// <summary>Marks the Editor's Choice collection: finds it again, hides it (blocked tag) and keeps it out of "Next in ...".</summary>
    public const string EditorsChoiceTag = "seasonal-picks-editors-choice";

    private readonly ILibraryManager _library;
    private readonly IUserDataManager _userData;

    public PickEngine(ILibraryManager library, IUserDataManager userData)
    {
        _library = library;
        _userData = userData;
    }

    public static IReadOnlyList<SeasonRule> ActiveSeasons(PluginConfiguration cfg, DateTime now)
        => cfg.Seasons.Where(s => s.Enabled && s.IsActive(now)).ToList();

    /// <summary>
    /// Identifies a film across copies/libraries: TMDb id, then IMDb id, then the item id.
    /// Shows get their own prefix, because TMDb numbers films and shows separately.
    /// </summary>
    public static string MovieKey(BaseItem item)
        => item is Series ? "series:" + ProviderKey(item) : ProviderKey(item);

    private static string ProviderKey(BaseItem item)
    {
        var tmdb = item.GetProviderId(MetadataProvider.Tmdb);
        if (!string.IsNullOrWhiteSpace(tmdb))
        {
            return "tmdb:" + tmdb.Trim();
        }

        var imdb = item.GetProviderId(MetadataProvider.Imdb);
        return !string.IsNullOrWhiteSpace(imdb) ? "imdb:" + imdb.Trim().ToLowerInvariant() : "id:" + item.Id.ToString("N");
    }

    /// <summary>Keys of the given item ids (items that no longer exist are skipped).</summary>
    public HashSet<string> KeysFor(IEnumerable<Guid> ids)
        => ids.Select(id => _library.GetItemById(id)).OfType<BaseItem>().Select(MovieKey).ToHashSet();

    public PickContext CreateContext(User user, PluginConfiguration cfg, UserPickState state, DateTime now)
    {
        var excluded = state.Hidden.Concat(state.Snoozed.Where(kv => kv.Value > now).Select(kv => kv.Key));
        return PickContext.Create(
            cfg,
            now,
            now.ToLocalTime(), // watch dates are UTC; season windows follow the server's local calendar (set TZ on the container)
            KeysFor(excluded),
            KeysFor(state.PreviousPickIds),
            cfg.CollectionAware ? BuildSeries(new[] { user }) : null);
    }

    public List<Candidate> BuildCandidates(User user, PluginConfiguration cfg, UserPickState state, DateTime now)
        => BuildCandidates(user, cfg, CreateContext(user, cfg, state, now));

    public List<Candidate> BuildCandidates(User user, PluginConfiguration cfg, PickContext ctx)
    {
        var list = GetItems(user, cfg, BaseItemKind.Movie, cfg.LibraryIds);
        var userData = _userData.UserDataFor(list, user);
        var entries = list.Select(i => (i, userData.TryGetValue(i.Id, out var ud) ? WatchInfo.From(ud) : default));

        var result = new List<Candidate>();
        foreach (var (item, watch) in MergeCopies(entries))
        {
            if (Evaluate(item, watch, ctx) is { } c)
            {
                result.Add(c);
            }
        }

        return result;
    }

    /// <summary>
    /// Candidates for a whole household (the Editor's Choice collection): films, and shows when asked for, that any of the
    /// users can see, with their histories merged. A title one of them watched counts as watched; a show counts as watched
    /// once any of its episodes has been played.
    /// </summary>
    public List<Candidate> BuildHouseholdCandidates(IReadOnlyList<User> users, PluginConfiguration cfg, PickContext ctx, bool includeShows)
    {
        var items = new Dictionary<Guid, BaseItem>();
        foreach (var user in users)
        {
            foreach (var item in GetItems(user, cfg, BaseItemKind.Movie, cfg.LibraryIds))
            {
                items.TryAdd(item.Id, item);
            }

            if (includeShows)
            {
                foreach (var item in GetItems(user, cfg, BaseItemKind.Series, cfg.EditorsChoiceShowLibraryIds))
                {
                    items.TryAdd(item.Id, item);
                }
            }
        }

        var movies = items.Values.Where(i => i is not Series).ToList();
        var watch = new Dictionary<Guid, WatchInfo>();
        var startedSeasons = new HashSet<Guid>();
        void Add(Guid id, WatchInfo w) => watch[id] = watch.TryGetValue(id, out var old) ? WatchInfo.Merge(old, w) : w;
        foreach (var user in users)
        {
            foreach (var (id, ud) in _userData.UserDataFor(movies, user))
            {
                Add(id, WatchInfo.From(ud));
            }

            if (includeShows)
            {
                var (shows, seasons) = ShowHistory(user);
                foreach (var (id, w) in shows)
                {
                    Add(id, w);
                }

                startedSeasons.UnionWith(seasons);
            }
        }

        var newSeasons = includeShows && cfg.EditorsChoiceNewSeasons
            ? NewSeasons(users, cfg, ctx.Now, startedSeasons)
            : new Dictionary<string, string>();

        var result = new List<Candidate>();
        foreach (var (item, w) in MergeCopies(items.Values.Select(i => (i, watch.TryGetValue(i.Id, out var x) ? x : default))))
        {
            if (Evaluate(item, w, ctx, newSeasons.GetValueOrDefault(MovieKey(item))) is { } c)
            {
                result.Add(c);
            }
        }

        return result;
    }

    /// <summary>
    /// Shows (by <see cref="MovieKey"/>) with a season that started airing within NewReleaseDays and that none of the users
    /// has started, with that season's label, e.g. "Season 3 (2026)". The newest such season wins. Specials don't count.
    /// </summary>
    private Dictionary<string, string> NewSeasons(IReadOnlyList<User> users, PluginConfiguration cfg, DateTime now, HashSet<Guid> startedSeasons)
    {
        var result = new Dictionary<string, (string Label, DateTime Start)>();
        if (cfg.NewReleaseDays <= 0)
        {
            return new Dictionary<string, string>();
        }

        var cutoff = now.AddDays(-cfg.NewReleaseDays);
        var recentSeasonIds = users
            .SelectMany(u => _library.GetItemList(new InternalItemsQuery(u)
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                Recursive = true,
                IsVirtualItem = false,
                MinPremiereDate = cutoff
            }))
            .OfType<Episode>()
            .Select(e => e.SeasonId)
            .Where(id => id != Guid.Empty && !startedSeasons.Contains(id))
            .ToHashSet();

        foreach (var seasonId in recentSeasonIds)
        {
            if (_library.GetItemById(seasonId) is not Season season || season.IndexNumber is null or 0
                || _library.GetItemById(season.SeriesId) is not Series series)
            {
                continue;
            }

            // The season itself must be new, not a long-running one that had a recent episode.
            var start = season.PremiereDate ?? _library.GetItemList(new InternalItemsQuery
            {
                ParentId = season.Id,
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                IsVirtualItem = false
            }).Select(e => e.PremiereDate).Where(d => d is not null).Min();
            if (start is not DateTime s || s < cutoff)
            {
                continue;
            }

            var label = (string.IsNullOrWhiteSpace(season.Name) ? "Season " + season.IndexNumber : season.Name) + $" ({s.Year})";
            var key = MovieKey(series);
            if (!result.TryGetValue(key, out var existing) || s > existing.Start)
            {
                result[key] = (label, s);
            }
        }

        return result.ToDictionary(kv => kv.Key, kv => kv.Value.Label);
    }

    /// <summary>
    /// Per show (by series id): the user's history across its episodes, and the seasons they've started.
    /// Only shows with a played or started episode.
    /// </summary>
    private (Dictionary<Guid, WatchInfo> Shows, HashSet<Guid> Seasons) ShowHistory(User user)
    {
        var played = _library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = new[] { BaseItemKind.Episode },
            Recursive = true,
            IsVirtualItem = false,
            IsPlayed = true
        });
        var started = _library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = new[] { BaseItemKind.Episode },
            Recursive = true,
            IsVirtualItem = false,
            IsResumable = true
        });
        var episodes = played.Concat(started).OfType<Episode>().GroupBy(e => e.Id).Select(g => g.First()).ToList();

        var userData = _userData.UserDataFor(episodes.Cast<BaseItem>().ToList(), user);
        var result = new Dictionary<Guid, WatchInfo>();
        var seasons = new HashSet<Guid>();
        foreach (var ep in episodes)
        {
            if (ep.SeriesId == Guid.Empty || !userData.TryGetValue(ep.Id, out var ud))
            {
                continue;
            }

            if (ep.SeasonId != Guid.Empty)
            {
                seasons.Add(ep.SeasonId);
            }

            // Favourites and likes belong to the show, not its episodes, so they're left out here.
            var w = WatchInfo.From(ud) with { IsFavorite = false, Liked = false };
            result[ep.SeriesId] = result.TryGetValue(ep.SeriesId, out var old) ? WatchInfo.Merge(old, w) : w;
        }

        return (result, seasons);
    }

    /// <summary>The user's items of one kind in the chosen libraries, minus the mirror folder's own copies.</summary>
    private List<BaseItem> GetItems(User user, PluginConfiguration cfg, BaseItemKind kind, string[] chosenLibraryIds)
    {
        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = new[] { kind },
            Recursive = true,
            IsVirtualItem = false,
        };
        if (cfg.ExcludeTags.Length > 0)
        {
            query.ExcludeTags = cfg.ExcludeTags;
        }

        IEnumerable<BaseItem> items = _library.GetItemList(query);

        // Never pick from the mirror folder itself (those are copies of the real movies).
        var mirror = NormalizeDir(cfg.EnableMirror ? cfg.MirrorPath : null);
        if (mirror is not null)
        {
            items = items.Where(i => i.Path is null || !i.Path.StartsWith(mirror, StringComparison.OrdinalIgnoreCase));
        }

        // Filter by library after the user-scoped query so user access rules still apply.
        // Matched on the libraries' folder paths, looked up once (not a collection-folder lookup per movie).
        var libraryIds = chosenLibraryIds.Select(id => Guid.TryParse(id, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToHashSet();
        if (libraryIds.Count > 0)
        {
            var roots = _library.GetVirtualFolders()
                .Where(v => Guid.TryParse(v.ItemId, out var g) && libraryIds.Contains(g))
                .SelectMany(v => v.Locations)
                .Select(NormalizeDir)
                .OfType<string>()
                .ToList();
            items = items.Where(i => i.Path is not null && roots.Any(r => i.Path.StartsWith(r, StringComparison.Ordinal)));
        }

        return items.ToList();
    }

    /// <summary>
    /// For each collection (box set) the user can see: which films are "next" and which come after an unwatched one.
    /// Films are ordered by release date.
    /// </summary>
    /// <remarks>With several users (a household), a film counts as watched when any of them has watched it.</remarks>
    public Dictionary<string, SeriesPosition> BuildSeries(IReadOnlyList<User> users)
    {
        var result = new Dictionary<string, SeriesPosition>();
        var sets = users
            .SelectMany(u => _library.GetItemList(new InternalItemsQuery(u) { IncludeItemTypes = new[] { BaseItemKind.BoxSet }, Recursive = true }))
            .OfType<BoxSet>()
            .GroupBy(s => s.Id)
            .Select(g => g.First())
            // The Editor's Choice collection isn't a series: "next" in it would mean nothing.
            .Where(s => !s.Tags.Contains(EditorsChoiceTag, StringComparer.OrdinalIgnoreCase));
        foreach (var set in sets)
        {
            var movies = set.GetLinkedChildren().OfType<Movie>().ToList();
            if (movies.Count < 2)
            {
                continue;
            }

            var watch = new Dictionary<Guid, WatchInfo>();
            foreach (var user in users)
            {
                foreach (var (id, ud) in _userData.UserDataFor(movies.Cast<BaseItem>().ToList(), user))
                {
                    var w = WatchInfo.From(ud);
                    watch[id] = watch.TryGetValue(id, out var old) ? WatchInfo.Merge(old, w) : w;
                }
            }

            var films = MergeCopies(movies.Select(m => ((BaseItem)m, watch.TryGetValue(m.Id, out var w) ? w : default)));
            foreach (var (key, pos) in SeriesPositions(set.Name, films))
            {
                // A film in several collections: "next" in any wins; "wait" only when no collection says next.
                if (!result.TryGetValue(key, out var existing) || (pos.IsNext && !existing.IsNext) || (pos.EarlierUnwatched && !existing.IsNext))
                {
                    result[key] = pos;
                }
            }
        }

        return result;
    }

    /// <summary>Pure: order a collection by release and mark each unwatched film as next or waiting.</summary>
    public static IEnumerable<(string Key, SeriesPosition Position)> SeriesPositions(string collectionName, IEnumerable<(BaseItem Item, WatchInfo Watch)> films)
    {
        var ordered = films
            .OrderBy(f => f.Item.PremiereDate ?? (f.Item.ProductionYear is int y ? new DateTime(y, 1, 1) : DateTime.MaxValue))
            .ThenBy(f => f.Item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var anyEarlierUnwatched = false;
        for (var i = 0; i < ordered.Count; i++)
        {
            var (item, watch) = ordered[i];
            if (!watch.Played)
            {
                yield return (MovieKey(item), new SeriesPosition
                {
                    CollectionName = collectionName,
                    EarlierUnwatched = anyEarlierUnwatched,
                    IsNext = i > 0 && !anyEarlierUnwatched
                });
                anyEarlierUnwatched = true;
            }
        }
    }

    /// <summary>
    /// Pure: one entry per film. Copies (same TMDb/IMDb id) collapse into the widest-resolution copy,
    /// with their watch history merged so a copy watched elsewhere still counts.
    /// </summary>
    public static List<(BaseItem Item, WatchInfo Watch)> MergeCopies(IEnumerable<(BaseItem Item, WatchInfo Watch)> entries)
    {
        return entries
            .GroupBy(e => MovieKey(e.Item))
            .Select(g =>
            {
                var best = g.OrderByDescending(e => e.Item.Width).ThenBy(e => e.Item.Id).First().Item;
                var watch = g.Select(e => e.Watch).Aggregate(WatchInfo.Merge);
                return (best, watch);
            })
            .ToList();
    }

    /// <summary>Pure: whether a film can be offered, from which pool, how strongly, and why. Null = not offered.</summary>
    /// <param name="newSeason">
    /// A show only: the label of a new season nobody has started (see <see cref="NewSeasons"/>). A show that's been watched
    /// before is then offered as "New season", however recently its earlier seasons were watched.
    /// </param>
    public static Candidate? Evaluate(BaseItem item, WatchInfo watch, PickContext ctx, string? newSeason = null)
    {
        var isNewSeason = newSeason is not null && watch.Played;
        var cfg = ctx.Config;
        var key = MovieKey(item);
        if (ctx.ExcludedKeys.Contains(key))
        {
            return null;
        }

        if (cfg.MinCommunityRating > 0 && item.CommunityRating is float r && r < cfg.MinCommunityRating)
        {
            return null;
        }

        // Half-watched movies already sit in Continue Watching.
        if (!watch.Played && watch.InProgress)
        {
            return null;
        }

        if (!isNewSeason && watch.LastPlayed is DateTime lp && lp > ctx.RecentCutoff)
        {
            return null;
        }

        // How well the film matches each season that's on or hiding, worked out once (the keyword search is the slow part).
        var strengths = SeasonStrengths(item, ctx);

        // Out of season: a film belongs to the strongest season it strongly (keyword/tag) matches, by boost.
        // If that season is off and hides its films, so is the film. "Christmas Vacation" matches Christmas and
        // Summer ("vacation"); it belongs to Christmas, so it's hidden in July and shown in December.
        if (OwningSeason(strengths, ctx) is { } owner && ctx.InactiveHidden.Contains(owner))
        {
            return null;
        }

        ctx.Series.TryGetValue(key, out var series);

        // Don't suggest part 3 before part 1.
        if (!watch.Played && series is { EarlierUnwatched: true })
        {
            return null;
        }

        var matches = new Dictionary<SeasonRule, double>();
        foreach (var s in ctx.Active)
        {
            if (strengths.TryGetValue(s, out var strength) && strength > 0)
            {
                matches[s] = strength;
            }
        }

        var best = matches.OrderByDescending(m => m.Value * m.Key.Boost).Select(m => (KeyValuePair<SeasonRule, double>?)m).FirstOrDefault();

        PickKind pool;
        double weight = item.CommunityRating is float cr ? 0.5 + (cr / 10.0) : 1.0;
        string reason;
        var isNewRelease = false;
        var isRecentlyAdded = false;

        if (isNewSeason)
        {
            // Counts as new (it shares the new releases' part of the list), with its own label.
            pool = PickKind.Unwatched;
            isNewRelease = true;
            weight *= 1.5;
            reason = "New season: " + newSeason;
        }
        else if (!watch.Played)
        {
            pool = PickKind.Unwatched;
            isNewRelease = IsNewRelease(item, cfg, ctx.Now);
            if (series is { IsNext: true })
            {
                weight *= 2;
                reason = "Next in " + series.CollectionName;
            }
            else if (isNewRelease)
            {
                weight *= 1.3;
                reason = "New release" + (item.ProductionYear is int ry ? $" ({ry})" : string.Empty);
            }
            else if (cfg.RecentlyAddedDays > 0 && item.DateCreated > ctx.Now.AddDays(-cfg.RecentlyAddedDays))
            {
                weight *= 1.5;
                isRecentlyAdded = true;
                reason = "Recently added";
            }
            else if (item.CommunityRating >= 7.5f)
            {
                reason = "Highly rated, not watched yet";
            }
            else
            {
                reason = "Not watched yet";
            }
        }
        else if (watch.LastPlayed is null || watch.LastPlayed < ctx.RediscoverCutoff)
        {
            pool = PickKind.Rediscover;
            if (watch.IsFavorite)
            {
                weight *= 2;
            }
            else if (watch.Liked)
            {
                weight *= 1.5;
            }

            var years = watch.LastPlayed is DateTime l ? (ctx.Now - l).TotalDays / 365.0 : 3;
            weight *= 1 + (Math.Min(years, 5) * 0.2);
            reason = watch.IsFavorite ? "Rediscover a favourite" : "Rediscover: " + Ago(watch.LastPlayed, ctx.Now);
        }
        else
        {
            // Watched too recently to rediscover, too long ago to be "recent": cooling down.
            return null;
        }

        if (ctx.PreviousKeys.Contains(key))
        {
            weight *= ctx.PreviousWeight;
        }

        return new Candidate
        {
            Item = item,
            Key = key,
            Pool = pool,
            Weight = weight,
            Season = best?.Key,
            SeasonStrength = best?.Value ?? 0,
            SeasonMatches = matches,
            IsNewRelease = isNewRelease,
            IsNewSeason = isNewSeason,
            IsRecentlyAdded = isRecentlyAdded,
            Genre = item.Genres.FirstOrDefault(g => !string.IsNullOrWhiteSpace(g)),
            Reason = reason
        };
    }

    /// <summary>
    /// Fills the seasonal quota first, then splits the rest between rediscover and unwatched, backfilling across pools.
    /// No first-listed genre may take more than MaxPerGenrePercent of the list, unless there's nothing else to fill it with.
    /// </summary>
    public static List<PickEntry> Select(List<Candidate> candidates, PluginConfiguration cfg, bool anySeasonActive, Random rng)
    {
        var count = Math.Max(1, cfg.PickCount);
        var picker = new Picker(count, cfg.MaxPerGenrePercent, rng);
        var picks = picker.Picks;
        void Take(IEnumerable<Candidate> pool, int n, Func<Candidate, double> weight, bool asSeasonal, bool capped)
            => picker.Take(pool, n, weight, asSeasonal, capped);

        // Mild in-season lift for the general picks too.
        double General(Candidate c) => c.Weight * (1 + (c.SeasonStrength * 0.5));

        // Seasonal only: the list is just in-season films, even if that leaves it short.
        if (anySeasonActive && cfg.SeasonalOnly && candidates.Any(c => c.Season is not null))
        {
            Take(candidates.Where(c => c.Season is not null), count, c => c.Weight * c.SeasonStrength * c.Season!.Boost, true, false);
            return picks.OrderBy(_ => rng.Next()).ToList();
        }

        if (anySeasonActive)
        {
            // Seasonal picks aren't capped (Halloween is allowed to be mostly horror) but they count towards the cap.
            var seasonalQuota = (int)Math.Round(count * Math.Clamp(cfg.SeasonalPercent, 0, 100) / 100.0, MidpointRounding.AwayFromZero);
            Take(candidates.Where(c => c.Season is not null), seasonalQuota, c => c.Weight * c.SeasonStrength * c.Season!.Boost, true, false);
        }

        // New releases (unwatched, released recently) get their own share of what's left.
        var newQuota = (int)Math.Round((count - picks.Count) * Math.Clamp(cfg.NewReleasePercent, 0, 100) / 100.0, MidpointRounding.AwayFromZero);
        Take(candidates.Where(c => c.IsNewRelease), newQuota, General, false, true);

        var remaining = count - picks.Count;
        var rediscoverQuota = (int)Math.Round(remaining * Math.Clamp(cfg.RediscoverPercent, 0, 100) / 100.0, MidpointRounding.AwayFromZero);
        Take(candidates.Where(c => c.Pool == PickKind.Rediscover), rediscoverQuota, General, false, true);
        Take(candidates.Where(c => c.Pool == PickKind.Unwatched), count - picks.Count, General, false, true);

        // Backfill if a pool ran short (small library, or everything watched): first within the cap, then without.
        Take(candidates, count - picks.Count, General, false, true);
        Take(candidates, count - picks.Count, General, false, false);

        // Shuffle so seasonal picks are spread through the playlist.
        return picks.OrderBy(_ => rng.Next()).ToList();
    }

    /// <summary>
    /// The Editor's Choice collection: while a season is on, its share goes to in-season titles (rewatches allowed); then
    /// new releases; then older titles nobody has watched. Each part gives shows their share where there are enough.
    /// Expects candidates from <see cref="EditorsChoiceCandidates"/>.
    /// </summary>
    public static List<PickEntry> SelectEditorsChoice(List<Candidate> candidates, PluginConfiguration cfg, bool anySeasonActive, Random rng)
    {
        var count = Math.Max(1, cfg.EditorsChoiceCount);
        var showShare = cfg.EditorsChoiceIncludeShows ? Math.Clamp(cfg.EditorsChoiceShowPercent, 0, 100) / 100.0 : 0;
        var picker = new Picker(count, cfg.MaxPerGenrePercent, rng);

        double General(Candidate c) => c.Weight * (1 + (c.SeasonStrength * 0.5));
        double Seasonal(Candidate c) => c.Weight * c.SeasonStrength * c.Season!.Boost;

        // Shows first, up to their share of this part; then films; then either, to fill the part.
        void TakeMixed(IEnumerable<Candidate> pool, int n, Func<Candidate, double> weight, bool asSeasonal, bool capped)
        {
            var list = pool.ToList();
            var start = picker.Picks.Count;
            picker.Take(list.Where(c => c.IsShow), (int)Math.Round(n * showShare, MidpointRounding.AwayFromZero), weight, asSeasonal, capped);
            picker.Take(list.Where(c => !c.IsShow), n - (picker.Picks.Count - start), weight, asSeasonal, capped);
            picker.Take(list, n - (picker.Picks.Count - start), weight, asSeasonal, capped);
        }

        if (anySeasonActive)
        {
            // Not genre-capped, like the picks' seasonal share: Halloween may be all horror.
            var seasonalQuota = (int)Math.Round(count * Math.Clamp(cfg.EditorsChoiceSeasonalPercent, 0, 100) / 100.0, MidpointRounding.AwayFromZero);
            TakeMixed(candidates.Where(c => c.Season is not null), seasonalQuota, Seasonal, true, false);
        }

        var newQuota = (int)Math.Round((count - picker.Picks.Count) * Math.Clamp(cfg.EditorsChoiceNewPercent, 0, 100) / 100.0, MidpointRounding.AwayFromZero);
        TakeMixed(candidates.Where(c => c.IsNewRelease), newQuota, General, false, true);

        // Then titles added to the library lately, labelled as such.
        var recentQuota = (int)Math.Round((count - picker.Picks.Count) * Math.Clamp(cfg.EditorsChoiceRecentPercent, 0, 100) / 100.0, MidpointRounding.AwayFromZero);
        var recentStart = picker.Picks.Count;
        TakeMixed(candidates.Where(c => c.IsRecentlyAdded), recentQuota, General, false, true);
        for (var i = recentStart; i < picker.Picks.Count; i++)
        {
            AsRecentlyAdded(picker.Picks[i]);
        }

        TakeMixed(candidates.Where(c => c.Pool == PickKind.Unwatched && !c.IsNewRelease), count - picker.Picks.Count, General, false, true);

        // Short on something (small library, most things watched): any unwatched title, then anything left, then past the genre cap.
        TakeMixed(candidates.Where(c => c.Pool == PickKind.Unwatched), count - picker.Picks.Count, General, false, true);
        TakeMixed(candidates, count - picker.Picks.Count, General, false, true);
        TakeMixed(candidates, count - picker.Picks.Count, General, false, false);

        return SeasonalFirst(picker.Picks.OrderBy(_ => rng.Next()).ToList(), rng);
    }

    /// <summary>
    /// While a season is on, the list leads with one of its seasonal picks (chosen at random, so it isn't the same one
    /// every time); the rest keep their order. A list already led by a seasonal pick, or without any, is left as it is.
    /// </summary>
    public static List<PickEntry> SeasonalFirst(List<PickEntry> picks, Random rng)
    {
        if (picks.Count == 0 || picks[0].Kind == PickKind.Seasonal)
        {
            return picks;
        }

        var seasonal = picks.Where(p => p.Kind == PickKind.Seasonal).ToList();
        if (seasonal.Count == 0)
        {
            return picks;
        }

        var lead = seasonal[rng.Next(seasonal.Count)];
        picks.Remove(lead);
        picks.Insert(0, lead);
        return picks;
    }

    /// <summary>
    /// Keeps the current Editor's Choice titles that are still candidates and fills the gaps: each dropped title with
    /// one of the same kind and type (show or film) where possible, then any unwatched title, up to the count.
    /// </summary>
    /// <param name="current">The collection now, with each title's <see cref="MovieKey"/>.</param>
    public static List<PickEntry> TopUpEditorsChoice(IReadOnlyList<(PickEntry Entry, string Key)> current, List<Candidate> candidates, PluginConfiguration cfg, Random rng)
    {
        var count = Math.Max(1, cfg.EditorsChoiceCount);
        var byKey = candidates.GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.First());
        var byItem = candidates.ToDictionary(c => c.Item.Id);
        // Still fits: still a candidate, and a seasonal pick still matches the season (its season words may have
        // changed since it was picked, so it would otherwise keep its "Christmas pick" label all week).
        bool Fits((PickEntry Entry, string Key) x) => byKey.TryGetValue(x.Key, out var c)
            && (x.Entry.Kind != PickKind.Seasonal || c.Season is not null)
            && (x.Entry.Kind != PickKind.RecentlyAdded || c.IsRecentlyAdded);
        var kept = current.Where(Fits).Take(count).ToList();
        var result = kept.Select(x => x.Entry).ToList();
        var taken = kept.Select(x => x.Key).ToHashSet();

        bool Add(PickEntry? entry)
        {
            if (entry is null || !byItem.TryGetValue(entry.ItemId, out var c))
            {
                return false;
            }

            result.Add(entry);
            taken.Add(c.Key);
            return true;
        }

        foreach (var (entry, key) in current.Where(x => !Fits(x)))
        {
            if (result.Count >= count)
            {
                break;
            }

            var isShow = key.StartsWith("series:", StringComparison.Ordinal);
            var sameType = candidates.Where(c => c.IsShow == isShow && !taken.Contains(c.Key)).ToList();
            Add(PickReplacement(sameType.Count > 0 ? sameType : candidates, entry.Kind, taken, rng));
        }

        while (result.Count < count && Add(PickReplacement(candidates, PickKind.Unwatched, taken, rng)))
        {
        }

        return SeasonalFirst(result, rng);
    }

    /// <summary>
    /// What the Editor's Choice collection may hold: titles nobody has watched, and in-season titles (those may be
    /// rewatches). Anything else someone has watched is left out.
    /// </summary>
    public static List<Candidate> EditorsChoiceCandidates(IEnumerable<Candidate> candidates)
        => candidates.Where(c => c.Pool == PickKind.Unwatched || c.Season is not null).ToList();

    /// <summary>
    /// The settings the Editor's Choice collection is scored with: anything last watched before "Hide movies watched in the
    /// last" can come back as a seasonal rewatch (Christmas films return every December, not only after a year).
    /// </summary>
    public static PluginConfiguration EditorsChoiceScoring(PluginConfiguration cfg)
    {
        var copy = cfg.ShallowCopy();
        copy.RediscoverAfterDays = 0;
        return copy;
    }

    /// <summary>Weighted draws into one list, with a per-genre cap. Shared by the picks and the Editor's Choice collection.</summary>
    private sealed class Picker
    {
        private readonly int _cap;
        private readonly Random _rng;
        private readonly Dictionary<string, int> _genreCounts = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _taken = new();

        public Picker(int count, int maxPerGenrePercent, Random rng)
        {
            _cap = maxPerGenrePercent is > 0 and < 100
                ? Math.Max(1, (int)Math.Ceiling(count * maxPerGenrePercent / 100.0))
                : int.MaxValue;
            _rng = rng;
        }

        public List<PickEntry> Picks { get; } = new();

        public void Take(IEnumerable<Candidate> pool, int n, Func<Candidate, double> weight, bool asSeasonal, bool capped)
        {
            if (n <= 0)
            {
                return;
            }

            var added = 0;
            foreach (var c in Ordered(pool.Where(c => !_taken.Contains(c.Key)), weight, _rng))
            {
                if (added >= n)
                {
                    break;
                }

                var g = c.Genre ?? string.Empty;
                if (capped && c.Genre is not null && _genreCounts.GetValueOrDefault(g) >= _cap)
                {
                    continue;
                }

                _genreCounts[g] = _genreCounts.GetValueOrDefault(g) + 1;
                _taken.Add(c.Key);
                added++;
                Picks.Add(ToEntry(c, asSeasonal ? c.Season : null));
            }
        }
    }

    /// <summary>Picks for one season's own playlist: every candidate that matches it, strongest first by weight.</summary>
    public static List<PickEntry> SelectForSeason(List<Candidate> candidates, SeasonRule season, int count, Random rng)
    {
        return Ordered(
                candidates.Where(c => c.SeasonMatches.ContainsKey(season)),
                c => c.Weight * c.SeasonMatches[season] * season.Boost,
                rng)
            .Take(Math.Max(1, count))
            .Select(c => ToEntry(c, season))
            .ToList();
    }

    /// <summary>One replacement pick, preferring the same kind (and season) as the pick being swapped out.</summary>
    /// <param name="seasonalOnly">A seasonal pick is only swapped for another seasonal one (none left = null).</param>
    public static PickEntry? PickReplacement(List<Candidate> candidates, PickKind kind, ISet<string> excludeKeys, Random rng, SeasonRule? season = null, bool seasonalOnly = false)
    {
        var pool = candidates.Where(c => !excludeKeys.Contains(c.Key)).ToList();
        if (season is not null)
        {
            var inSeason = pool.Where(c => c.SeasonMatches.ContainsKey(season)).ToList();
            return inSeason.Count == 0 ? null : SelectForSeason(inSeason, season, 1, rng).FirstOrDefault();
        }

        var sameKind = kind switch
        {
            PickKind.Seasonal => pool.Where(c => c.Season is not null).ToList(),
            PickKind.NewRelease => pool.Where(c => c.IsNewRelease).ToList(),
            PickKind.NewSeason => pool.Where(c => c.IsNewSeason).ToList(),
            PickKind.RecentlyAdded => pool.Where(c => c.IsRecentlyAdded).ToList(),
            _ => pool.Where(c => c.Pool == kind).ToList()
        };

        if (seasonalOnly && kind == PickKind.Seasonal && sameKind.Count == 0)
        {
            return null;
        }

        var seasonal = kind == PickKind.Seasonal && sameKind.Count > 0;
        var c = Ordered(sameKind.Count > 0 ? sameKind : pool, x => seasonal ? x.Weight * x.SeasonStrength * x.Season!.Boost : x.Weight, rng).FirstOrDefault();
        if (c is null)
        {
            return null;
        }

        var entry = ToEntry(c, seasonal ? c.Season : null);
        return kind == PickKind.RecentlyAdded && c.IsRecentlyAdded ? AsRecentlyAdded(entry) : entry;
    }

    /// <summary>Editor's Choice only: the personal picks keep these as "Not watched yet" with a "Recently added" reason.</summary>
    private static PickEntry AsRecentlyAdded(PickEntry entry)
    {
        entry.Kind = PickKind.RecentlyAdded;
        entry.Reason = "Recently added";
        return entry;
    }

    private static PickEntry ToEntry(Candidate c, SeasonRule? asSeason) => new()
    {
        ItemId = c.Item.Id,
        Kind = asSeason is not null ? PickKind.Seasonal : c.IsNewSeason ? PickKind.NewSeason : c.IsNewRelease ? PickKind.NewRelease : c.Pool,
        Reason = asSeason is not null ? asSeason.Name + (c.Pool == PickKind.Rediscover ? " rewatch" : " pick") : c.Reason
    };

    /// <summary>Released within NewReleaseDays (by release date, or 1 Jan of the release year when that's all there is).</summary>
    public static bool IsNewRelease(BaseItem item, PluginConfiguration cfg, DateTime now)
    {
        if (cfg.NewReleaseDays <= 0)
        {
            return false;
        }

        var released = item.PremiereDate ?? (item.ProductionYear is int y && y > 1 ? new DateTime(y, 1, 1, 0, 0, 0, DateTimeKind.Utc) : (DateTime?)null);
        return released is DateTime r && r > now.AddDays(-cfg.NewReleaseDays);
    }

    /// <summary>Efraimidis-Spirakis: a random order where heavier candidates tend to come first. Take the first n for a weighted sample.</summary>
    private static IEnumerable<Candidate> Ordered(IEnumerable<Candidate> pool, Func<Candidate, double> weight, Random rng)
    {
        return pool
            .Select(c => (c, key: Math.Pow(rng.NextDouble(), 1.0 / Math.Max(weight(c), 1e-6))))
            .OrderByDescending(x => x.key)
            .Select(x => x.c)
            .ToList();
    }

    /// <summary>One whole-word regex per season covering all its keywords, built once per refresh.</summary>
    public static Dictionary<SeasonRule, Regex?> KeywordPatterns(IEnumerable<SeasonRule> seasons)
    {
        var result = new Dictionary<SeasonRule, Regex?>();
        foreach (var s in seasons)
        {
            var words = s.Keywords.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => Regex.Escape(k.Trim())).ToList();
            result[s] = words.Count == 0
                ? null
                : new Regex(@"\b(?:" + string.Join("|", words) + @")\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        return result;
    }

    /// <summary>The highest-boost season (on, or off-and-hiding) this film strongly matches; ties go to a season that's on.</summary>
    private static SeasonRule? OwningSeason(IReadOnlyDictionary<SeasonRule, double> strengths, PickContext ctx)
    {
        return ctx.Active.Select(s => (Season: s, On: true))
            .Concat(ctx.InactiveHidden.Select(s => (Season: s, On: false)))
            .Where(x => strengths.TryGetValue(x.Season, out var v) && v >= StrongMatch)
            .OrderByDescending(x => x.Season.Boost)
            .ThenByDescending(x => x.On)
            .Select(x => x.Season)
            .FirstOrDefault();
    }

    /// <summary>The film's match strength for every season that's on or off-and-hiding (0 = no match).</summary>
    private static Dictionary<SeasonRule, double> SeasonStrengths(BaseItem item, PickContext ctx)
    {
        var result = new Dictionary<SeasonRule, double>();
        if (ctx.Active.Count == 0 && ctx.InactiveHidden.Count == 0)
        {
            return result;
        }

        var text = BuildSearchText(item);
        HashSet<string>? keys = null; // only built when some season has an Always/Never list
        foreach (var s in ctx.Active.Concat(ctx.InactiveHidden))
        {
            if (!result.ContainsKey(s))
            {
                result[s] = MatchStrength(item, text, s, ctx.Keywords, ref keys);
            }
        }

        return result;
    }

    private static double MatchStrength(BaseItem item, string text, SeasonRule s, IReadOnlyDictionary<SeasonRule, Regex?> keywords, ref HashSet<string>? titleKeys)
    {
        // Chosen by hand, so these come first: never beats every other rule, always beats tags and words.
        if (s.NeverTitles.Length > 0 || s.AlwaysTitles.Length > 0)
        {
            var keys = titleKeys ??= TitleKeys(item);
            if (s.NeverTitles.Any(t => keys.Contains(t.Key)))
            {
                return 0;
            }

            if (s.AlwaysTitles.Any(t => keys.Contains(t.Key)))
            {
                return StrongMatch;
            }
        }

        if (s.Tags.Length > 0 && item.Tags.Any(t => s.Tags.Contains(t, StringComparer.OrdinalIgnoreCase)))
        {
            return StrongMatch;
        }

        if (keywords.TryGetValue(s, out var pattern) && pattern is not null && pattern.IsMatch(text))
        {
            return StrongMatch;
        }

        if (s.Genres.Length > 0 && item.Genres.Any(g => s.Genres.Contains(g, StringComparer.OrdinalIgnoreCase)))
        {
            return GenreMatch;
        }

        return 0;
    }

    /// <summary>
    /// Every key a season's Always/Never list may use for this title (see <see cref="SeasonTitle"/>). TMDb keys say
    /// movie or tv, since TMDb numbers films and shows separately. Lower case.
    /// </summary>
    public static HashSet<string> TitleKeys(BaseItem item)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "id:" + item.Id.ToString("N") };
        if (item.GetProviderId(MetadataProvider.Imdb) is { Length: > 0 } imdb)
        {
            keys.Add("imdb:" + imdb.Trim());
        }

        if (item.GetProviderId(MetadataProvider.Tmdb) is { Length: > 0 } tmdb)
        {
            keys.Add((item is MediaBrowser.Controller.Entities.TV.Series ? "tmdb-tv:" : "tmdb-movie:") + tmdb.Trim());
        }

        return keys;
    }

    private static string BuildSearchText(BaseItem item) => item.Name + "\n" + item.OriginalTitle + "\n" + item.Overview;

    private static string Ago(DateTime? when, DateTime now)
    {
        if (when is not DateTime w)
        {
            return "watched a while ago";
        }

        var days = (now - w).TotalDays;
        if (days >= 730)
        {
            return $"last watched {(int)(days / 365)} years ago";
        }

        if (days >= 365)
        {
            return "last watched over a year ago";
        }

        return $"last watched {(int)(days / 30)} months ago";
    }

    private static string? NormalizeDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        return path.TrimEnd('/', '\\') + Path.DirectorySeparatorChar;
    }
}
