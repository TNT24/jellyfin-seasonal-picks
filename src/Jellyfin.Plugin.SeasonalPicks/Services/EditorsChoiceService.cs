using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SeasonalPicks.Configuration;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SeasonalPicks.Services;

/// <summary>What's remembered about the Editor's Choice collection between refreshes.</summary>
public class EditorsChoiceState
{
    public Guid? CollectionId { get; set; }

    /// <summary>When the list was last drawn afresh (topping it up doesn't count).</summary>
    public DateTime? GeneratedAt { get; set; }

    /// <summary>The seasons that were on then; a change redraws the list.</summary>
    public List<string> ActiveSeasons { get; set; } = new();

    public List<PickEntry> Picks { get; set; } = new();

    /// <summary>The list before the current one (older installs only remembered this one).</summary>
    public List<Guid> PreviousIds { get; set; } = new();

    /// <summary>The last few lists before the current one, newest first, down-weighted so the collection rotates.</summary>
    public List<List<Guid>> History { get; set; } = new();

    /// <summary>Titles from every remembered earlier list.</summary>
    public IEnumerable<Guid> Recent()
        => History.Count > 0 ? History.SelectMany(l => l) : PreviousIds;

    /// <summary>A redraw: the current list joins the history, keeping the newest <paramref name="keep"/> lists.</summary>
    public void Remember(int keep)
    {
        if (History.Count == 0 && PreviousIds.Count > 0)
        {
            History.Add(PreviousIds.ToList());
        }

        History.Insert(0, Picks.Select(p => p.ItemId).ToList());
        if (History.Count > keep)
        {
            History.RemoveRange(keep, History.Count - keep);
        }

        PreviousIds = History[0];
    }
}

/// <summary>
/// One server-wide collection of new films and shows, older ones nobody in the household has watched, and titles for
/// the season that's on. Made for the Editor's Choice plugin's "Collections" mode. The collection is locked (so metadata
/// refreshes and Franchise Collections leave it alone), tagged, and hidden from non-administrators with a blocked tag:
/// admins can still pick it in Editor's Choice, and Editor's Choice reads it by id, so it shows for everyone.
/// </summary>
public class EditorsChoiceService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly PickEngine _engine;
    private readonly CoverService _covers;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly ICollectionManager _collections;
    private readonly ILogger<EditorsChoiceService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>How many earlier lists are down-weighted at a redraw (about a month at the default 7 days).</summary>
    private const int HistoryLists = 4;

    /// <summary>A title from a recent list keeps this share of its weight: the collection is meant to rotate.</summary>
    private const double RecentWeight = 0.1;

    public EditorsChoiceService(PickEngine engine, CoverService covers, ILibraryManager library, IUserManager users, ICollectionManager collections, ILogger<EditorsChoiceService> logger)
    {
        _engine = engine;
        _covers = covers;
        _library = library;
        _users = users;
        _collections = collections;
        _logger = logger;
    }

    private static string StatePath
    {
        get
        {
            var root = Plugin.Instance?.DataFolderPath ?? Path.Combine(AppContext.BaseDirectory, "SeasonalPicks");
            Directory.CreateDirectory(root);
            return Path.Combine(root, "editors-choice.json");
        }
    }

    public static string CollectionName(PluginConfiguration cfg)
        => string.IsNullOrWhiteSpace(cfg.EditorsChoiceName) ? PluginConfiguration.DefaultEditorsChoiceName : cfg.EditorsChoiceName.Trim();

    /// <summary>The current Editor's Choice list as saved by the last refresh (for the read API). Writes nothing.</summary>
    public EditorsChoiceState Current() => Load();

    /// <summary>
    /// The picks a viewer may see, in the collection's order: titles that still exist and pass the viewer's parental
    /// rating and library access. Pure, so it's testable without a server.
    /// </summary>
    public static List<(BaseItem Item, PickEntry Pick)> VisibleTo(IEnumerable<PickEntry> picks, Func<Guid, BaseItem?> lookup, Func<BaseItem, bool> canSee)
    {
        var seen = new HashSet<Guid>();
        var result = new List<(BaseItem, PickEntry)>();
        foreach (var pick in picks)
        {
            if (!seen.Add(pick.ItemId) || lookup(pick.ItemId) is not { } item || !canSee(item))
            {
                continue;
            }

            result.Add((item, pick));
        }

        return result;
    }

    /// <summary>Whose history counts: the chosen users, else everyone who gets picks, else everyone. Disabled accounts never.</summary>
    public IReadOnlyList<User> Household(PluginConfiguration cfg)
    {
        var ids = (cfg.EditorsChoiceUserIds.Length > 0 ? cfg.EditorsChoiceUserIds : cfg.EnabledUserIds)
            .Select(id => Guid.TryParse(id, out var g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty)
            .ToHashSet();
        return _users.AllUsers()
            .Where(u => !u.HasPermission(PermissionKind.IsDisabled) && (ids.Count == 0 || ids.Contains(u.Id)))
            .ToList();
    }

    /// <summary>What a refresh would put in the collection with these settings. Writes nothing.</summary>
    public List<PickEntry> Preview(PluginConfiguration cfg)
    {
        var users = Household(cfg);
        if (users.Count == 0)
        {
            return new List<PickEntry>();
        }

        var (candidates, ctx, scoring) = Score(cfg, users, Load().Picks.Select(p => p.ItemId), DateTime.UtcNow);
        return PickEngine.SelectEditorsChoice(candidates, scoring, ctx.Active.Count > 0, Random.Shared);
    }

    /// <summary>Nightly (and "refresh everyone now"): pick a fresh list and write the collection. Switched off: remove it.</summary>
    public async Task RefreshAsync(PluginConfiguration cfg, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = Load();
            if (!cfg.EnableEditorsChoice)
            {
                RemoveCollection(state);
                await ApplyHidingAsync(false).ConfigureAwait(false);
                return;
            }

            var users = Household(cfg);
            if (users.Count == 0)
            {
                _logger.LogWarning("SeasonalPicks: Editor's Choice has no users to go by; skipping");
                return;
            }

            var now = DateTime.UtcNow;
            var seasons = PickEngine.ActiveSeasons(cfg, now.ToLocalTime()).Select(s => s.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
            var keep = cfg.EditorsChoiceKeepDays > 0
                && state.Picks.Count > 0
                && state.GeneratedAt is DateTime drawn
                && now - drawn < TimeSpan.FromDays(cfg.EditorsChoiceKeepDays)
                && state.ActiveSeasons.SequenceEqual(seasons);

            // Kept: last redraw's down-weighting still applies. Redrawn: the current titles and the last few lists are
            // down-weighted, so the same high scorers don't come back week after week.
            var (candidates, ctx, scoring) = Score(cfg, users, keep ? state.Recent() : state.Recent().Concat(state.Picks.Select(p => p.ItemId)), now);
            List<PickEntry> picks;
            if (keep)
            {
                var current = state.Picks.Select(p => (p, _library.GetItemById(p.ItemId) is { } i ? PickEngine.MovieKey(i) : "id:" + p.ItemId.ToString("N"))).ToList();
                picks = PickEngine.TopUpEditorsChoice(current, candidates, scoring, Random.Shared);
            }
            else
            {
                picks = PickEngine.SelectEditorsChoice(candidates, scoring, ctx.Active.Count > 0, Random.Shared);
                if (state.Picks.Count > 0)
                {
                    state.Remember(HistoryLists);
                }

                state.GeneratedAt = now;
            }

            state.Picks = picks;
            state.ActiveSeasons = seasons;
            await WriteCollectionAsync(cfg, state, ctx.Active.FirstOrDefault(), ct).ConfigureAwait(false);
            Save(state);
            await ApplyHidingAsync(cfg.EditorsChoiceHidden).ConfigureAwait(false);

            _logger.LogInformation(
                "SeasonalPicks: Editor's Choice {How}: {Count} titles ({Shows} shows) from {Candidates} candidates, going by {Users} users",
                keep ? "topped up" : "redrawn",
                picks.Count,
                picks.Count(p => _library.GetItemById(p.ItemId) is Series),
                candidates.Count,
                users.Count);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Someone in the household finished a film or an episode. If that film (or the episode's show) is in the collection,
    /// swap it for a similar title straight away. Returns true when something was swapped.
    /// </summary>
    public async Task<bool> ReplaceWatchedAsync(User user, BaseItem watched, CancellationToken ct)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null || !cfg.EnableEditorsChoice)
        {
            return false;
        }

        var users = Household(cfg);
        if (!users.Any(u => u.Id == user.Id))
        {
            return false;
        }

        var title = watched is Episode ep ? _library.GetItemById(ep.SeriesId) : watched;
        if (title is null)
        {
            return false;
        }

        var key = PickEngine.MovieKey(title);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = Load();
            var keys = state.Picks.Select(p => _library.GetItemById(p.ItemId) is { } i ? PickEngine.MovieKey(i) : "id:" + p.ItemId.ToString("N")).ToList();
            var index = keys.IndexOf(key);
            if (index < 0)
            {
                return false;
            }

            var (candidates, ctx, _) = Score(cfg, users, state.Recent(), DateTime.UtcNow);
            var exclude = keys.ToHashSet();

            // A show is swapped for a show and a film for a film, when there's one to swap in.
            var sameType = candidates.Where(c => c.IsShow == title is Series).ToList();
            var replacement = PickEngine.PickReplacement(sameType.Any(c => !exclude.Contains(c.Key)) ? sameType : candidates, state.Picks[index].Kind, exclude, Random.Shared);
            if (replacement is null)
            {
                state.Picks.RemoveAt(index);
            }
            else
            {
                state.Picks[index] = replacement;
            }

            state.Picks = PickEngine.SeasonalFirst(state.Picks, Random.Shared);

            await WriteCollectionAsync(cfg, state, ctx.Active.FirstOrDefault(), ct).ConfigureAwait(false);
            Save(state);
            _logger.LogInformation("SeasonalPicks: {User} watched {Title}; swapped it out of Editor's Choice", user.Username, title.Name);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private (List<Candidate> Candidates, PickContext Context, PluginConfiguration Scoring) Score(PluginConfiguration cfg, IReadOnlyList<User> users, IEnumerable<Guid> previousIds, DateTime now)
    {
        var scoring = PickEngine.EditorsChoiceScoring(cfg);
        var ctx = PickContext.Create(
            scoring,
            now,
            now.ToLocalTime(),
            null,
            _engine.KeysFor(previousIds),
            scoring.CollectionAware ? _engine.BuildSeries(users) : null,
            RecentWeight);
        // A banner shows a title over its backdrop, and Editor's Choice skips titles without one.
        var candidates = PickEngine.EditorsChoiceCandidates(_engine.BuildHouseholdCandidates(users, scoring, ctx, scoring.EditorsChoiceIncludeShows))
            .Where(c => c.Item.HasImage(ImageType.Backdrop))
            .ToList();
        return (candidates, ctx, scoring);
    }

    /// <summary>Create or update the collection to hold exactly the picks, with its name, tag, lock, reasons and cover.</summary>
    private async Task WriteCollectionAsync(PluginConfiguration cfg, EditorsChoiceState state, SeasonRule? season, CancellationToken ct)
    {
        var name = CollectionName(cfg);
        var ids = state.Picks.Select(p => p.ItemId).Where(id => _library.GetItemById(id) is not null).ToList();

        var set = Find(state);
        if (set is null)
        {
            // Locked from the start: otherwise Jellyfin looks the name up on TMDb and may give it some other collection's
            // poster and overview.
            set = await _collections.CreateCollectionAsync(new CollectionCreationOptions
            {
                Name = name,
                IsLocked = true,
                ItemIdList = ids.Select(id => id.ToString("N")).ToArray()
            }).ConfigureAwait(false);
            _logger.LogInformation("SeasonalPicks: created the {Name} collection", name);
        }
        else
        {
            var members = set.GetLinkedChildren().Select(i => i.Id).ToHashSet();
            var toAdd = ids.Where(id => !members.Contains(id)).ToList();
            var toRemove = members.Where(id => !ids.Contains(id)).ToList();
            if (toRemove.Count > 0)
            {
                await _collections.RemoveFromCollectionAsync(set.Id, toRemove).ConfigureAwait(false);
            }

            if (toAdd.Count > 0)
            {
                await _collections.AddToCollectionAsync(set.Id, toAdd).ConfigureAwait(false);
            }
        }

        state.CollectionId = set.Id;

        var changed = false;
        if (!string.Equals(set.Name, name, StringComparison.Ordinal))
        {
            set.Name = name;
            changed = true;
        }

        if (!set.Tags.Contains(PickEngine.EditorsChoiceTag, StringComparer.OrdinalIgnoreCase))
        {
            set.Tags = set.Tags.Append(PickEngine.EditorsChoiceTag).ToArray();
            changed = true;
        }

        if (!set.IsLocked)
        {
            set.IsLocked = true;
            changed = true;
        }

        var overview = PicksService.Describe(_library, state.Picks);
        if (!string.Equals(set.Overview ?? string.Empty, overview, StringComparison.Ordinal))
        {
            set.Overview = overview;
            changed = true;
        }

        if (changed)
        {
            await set.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
        }

        if (cfg.EnableSeasonalCovers)
        {
            await _covers.ApplyAsync(set, cfg, season, name, ids, false, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The collection: by the remembered id, else by its tag (state lost, or made by an earlier install).</summary>
    private BoxSet? Find(EditorsChoiceState state)
    {
        if (state.CollectionId is Guid id && _library.GetItemById(id) is BoxSet known)
        {
            return known;
        }

        return _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.BoxSet },
            Recursive = true,
            Tags = new[] { PickEngine.EditorsChoiceTag }
        }).OfType<BoxSet>().FirstOrDefault();
    }

    /// <summary>Switched off: delete the collection this plugin made (only one carrying its tag).</summary>
    private void RemoveCollection(EditorsChoiceState state)
    {
        var set = Find(state);
        if (set is not null && set.Tags.Contains(PickEngine.EditorsChoiceTag, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                _library.DeleteItem(set, new DeleteOptions { DeleteFileLocation = true }, true);
                _logger.LogInformation("SeasonalPicks: Editor's Choice is off; removed the {Name} collection", set.Name);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SeasonalPicks: could not remove the Editor's Choice collection");
                return;
            }
        }

        if (state.CollectionId is not null || state.Picks.Count > 0)
        {
            Save(new EditorsChoiceState());
        }
    }

    /// <summary>
    /// Hidden: every non-administrator has the collection's tag in their blocked tags (Dashboard → Users → Parental
    /// control), so it isn't listed for them. Only the tag is touched; the user's other blocked tags are kept.
    /// </summary>
    private async Task ApplyHidingAsync(bool hide)
    {
        foreach (var user in _users.AllUsers().ToList())
        {
            var block = hide && !user.HasPermission(PermissionKind.IsAdministrator);
            var tags = user.GetPreference(PreferenceKind.BlockedTags) ?? Array.Empty<string>();
            var has = tags.Contains(PickEngine.EditorsChoiceTag, StringComparer.OrdinalIgnoreCase);
            if (has == block)
            {
                continue;
            }

            try
            {
                user.SetPreference(
                    PreferenceKind.BlockedTags,
                    block
                        ? tags.Append(PickEngine.EditorsChoiceTag).ToArray()
                        : tags.Where(t => !string.Equals(t, PickEngine.EditorsChoiceTag, StringComparison.OrdinalIgnoreCase)).ToArray());
                await _users.UpdateUserAsync(user).ConfigureAwait(false);
                _logger.LogInformation("SeasonalPicks: Editor's Choice collection {Action} {User}", block ? "hidden from" : "shown to", user.Username);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SeasonalPicks: could not change {User}'s blocked tags", user.Username);
            }
        }
    }

    private EditorsChoiceState Load()
    {
        try
        {
            var path = StatePath;
            return File.Exists(path)
                ? JsonSerializer.Deserialize<EditorsChoiceState>(File.ReadAllText(path), JsonOptions) ?? new EditorsChoiceState()
                : new EditorsChoiceState();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SeasonalPicks: could not read the Editor's Choice state, starting fresh");
            return new EditorsChoiceState();
        }
    }

    private static void Save(EditorsChoiceState state)
    {
        var path = StatePath;
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOptions));
        File.Move(tmp, path, true);
    }
}
