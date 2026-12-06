using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.SeasonalPicks.Configuration;
using Jellyfin.Plugin.SeasonalPicks.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.SeasonalPicks.Tests;

public class EditorsChoiceTests
{
    private static readonly DateTime July = new(2026, 7, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime December = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);

    private static Series Show(string name, string overview = "", string genre = "Drama", string? tmdb = null, DateTime? premiered = null)
    {
        var s = new Series
        {
            Id = Guid.NewGuid(),
            Name = name,
            Overview = overview,
            Genres = new[] { genre },
            Tags = Array.Empty<string>(),
            CommunityRating = 7f,
            DateCreated = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            PremiereDate = premiered ?? new DateTime(2015, 3, 1, 0, 0, 0, DateTimeKind.Utc),
            ProductionYear = (premiered ?? new DateTime(2015, 3, 1)).Year
        };
        if (tmdb is not null)
        {
            s.SetProviderId(MetadataProvider.Tmdb, tmdb);
        }

        return s;
    }

    private static Movie Film(string name, string overview = "", string genre = "Drama", DateTime? released = null)
    {
        var m = PickEngineTests.Film(name, overview, new[] { genre });
        m.PremiereDate = released ?? new DateTime(2005, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        m.ProductionYear = m.PremiereDate.Value.Year;
        return m;
    }

    private static PluginConfiguration Cfg(Action<PluginConfiguration>? change = null)
    {
        var cfg = new PluginConfiguration { EnableEditorsChoice = true, EditorsChoiceCount = 20, MaxPerGenrePercent = 0 };
        change?.Invoke(cfg);
        return PickEngine.EditorsChoiceScoring(cfg);
    }

    private static List<Candidate> Candidates(PluginConfiguration cfg, DateTime now, IEnumerable<(BaseItem Item, WatchInfo Watch)> items)
    {
        var ctx = PickContext.Create(cfg, now, now);
        return PickEngine.EditorsChoiceCandidates(items.Select(x => PickEngine.Evaluate(x.Item, x.Watch, ctx)).OfType<Candidate>());
    }

    private static WatchInfo WatchedAgo(DateTime now, int days) => new(true, now.AddDays(-days), false, false, false);

    [Fact]
    public void A_show_and_a_film_with_the_same_TMDb_number_are_different_titles()
    {
        var film = PickEngineTests.Film("Film", tmdb: "1399");
        var show = Show("Show", tmdb: "1399");
        Assert.NotEqual(PickEngine.MovieKey(film), PickEngine.MovieKey(show));
        Assert.Equal("tmdb:1399", PickEngine.MovieKey(film)); // films keep their old keys, so saved state still matches
    }

    [Fact]
    public void Watched_titles_are_left_out_unless_they_fit_the_season()
    {
        var cfg = Cfg();
        var christmas = Film("Elf", "A Christmas comedy.");
        var other = Film("Heat", "A heist.");
        var candidates = Candidates(cfg, December, new (BaseItem, WatchInfo)[]
        {
            (christmas, WatchedAgo(December, 330)), // last Christmas: a fine rewatch, though under a year ago
            (other, WatchedAgo(December, 330))
        });

        Assert.Equal(new[] { christmas.Id }, candidates.Select(c => c.Item.Id));
    }

    [Fact]
    public void A_seasonal_rewatch_watched_recently_is_still_left_out()
    {
        var candidates = Candidates(Cfg(), December, new (BaseItem, WatchInfo)[] { (Film("Elf", "A Christmas comedy."), WatchedAgo(December, 5)) });
        Assert.Empty(candidates);
    }

    [Fact]
    public void Christmas_shows_are_hidden_in_July()
    {
        var candidates = Candidates(Cfg(), July, new (BaseItem, WatchInfo)[] { (Show("A Christmas Special", "Christmas at the North Pole."), default) });
        Assert.Empty(candidates);
    }

    [Fact]
    public void December_mix_has_the_season_new_releases_older_titles_and_shows()
    {
        var cfg = Cfg(c => c.EditorsChoiceNewPercent = 50);
        var items = new List<(BaseItem, WatchInfo)>();
        for (var i = 0; i < 10; i++)
        {
            items.Add((Film("Christmas film " + i, "A Christmas story."), default));
            items.Add((Film("New film " + i, released: December.AddDays(-30 - i)), default));
            items.Add((Film("Old film " + i), default));
            items.Add((Show("Old show " + i), default));
            items.Add((Show("New show " + i, premiered: December.AddDays(-60 - i)), default));
            items.Add((Film("Seen film " + i), WatchedAgo(December, 400)));
        }

        var candidates = Candidates(cfg, December, items);
        for (var seed = 0; seed < 20; seed++)
        {
            var picks = PickEngine.SelectEditorsChoice(candidates, cfg, true, new Random(seed));
            var byId = candidates.ToDictionary(c => c.Item.Id);
            var chosen = picks.Select(p => byId[p.ItemId]).ToList();

            Assert.Equal(20, picks.Count);
            Assert.Equal(7, picks.Count(p => p.Kind == PickKind.Seasonal)); // 35% of 20
            Assert.True(chosen.Count(c => c.IsNewRelease) >= 6, $"seed {seed}"); // half of the other 13
            Assert.Contains(chosen, c => c.Pool == PickKind.Unwatched && !c.IsNewRelease);
            Assert.InRange(chosen.Count(c => c.IsShow), 4, 8); // 30% of the new and older parts (no Christmas shows here)
            Assert.DoesNotContain(chosen, c => c.Item.Name.StartsWith("Seen", StringComparison.Ordinal));
            Assert.Equal(picks.Count, picks.Select(p => p.ItemId).Distinct().Count());
        }
    }

    [Fact]
    public void While_a_season_is_on_a_seasonal_pick_leads_and_not_always_the_same_one()
    {
        var cfg = Cfg();
        var items = new List<(BaseItem, WatchInfo)>();
        for (var i = 0; i < 10; i++)
        {
            items.Add((Film("Christmas film " + i, "A Christmas story."), default));
            items.Add((Film("Old film " + i), default));
        }

        var candidates = Candidates(cfg, December, items);
        var leads = new HashSet<Guid>();
        for (var seed = 0; seed < 20; seed++)
        {
            var picks = PickEngine.SelectEditorsChoice(candidates, cfg, true, new Random(seed));
            Assert.Equal(PickKind.Seasonal, picks[0].Kind);
            leads.Add(picks[0].ItemId);
        }

        Assert.True(leads.Count > 3, $"only {leads.Count} different first titles");
    }

    [Fact]
    public void Recently_added_titles_get_their_share_and_label()
    {
        var cfg = Cfg(c => { c.EditorsChoiceCount = 10; c.EditorsChoiceNewPercent = 0; c.EditorsChoiceRecentPercent = 40; c.EditorsChoiceIncludeShows = false; });
        var items = new List<(BaseItem, WatchInfo)>();
        for (var i = 0; i < 10; i++)
        {
            var added = Film("Added film " + i);
            added.DateCreated = July.AddDays(-5 - i);
            items.Add((added, default));
            items.Add((Film("Old film " + i), default));
        }

        var candidates = Candidates(cfg, July, items);
        for (var seed = 0; seed < 10; seed++)
        {
            var picks = PickEngine.SelectEditorsChoice(candidates, cfg, false, new Random(seed));
            var recent = picks.Where(p => p.Kind == PickKind.RecentlyAdded).ToList();
            Assert.Equal(4, recent.Count); // 40% of 10
            Assert.All(recent, p => Assert.Equal("Recently added", p.Reason));
        }

        // Off: nothing counts as recently added.
        var off = Cfg(c => { c.EditorsChoiceCount = 10; c.RecentlyAddedDays = 0; c.EditorsChoiceIncludeShows = false; });
        Assert.DoesNotContain(PickEngine.SelectEditorsChoice(Candidates(off, July, items), off, false, new Random(1)), p => p.Kind == PickKind.RecentlyAdded);
    }

    [Fact]
    public void A_watched_recently_added_title_is_swapped_for_another_recently_added_one()
    {
        var cfg = Cfg(c => c.EditorsChoiceIncludeShows = false);
        var added = Film("Added");
        added.DateCreated = July.AddDays(-3);
        var other = Film("Other added");
        other.DateCreated = July.AddDays(-4);
        var old = Film("Old");
        var candidates = Candidates(cfg, July, new (BaseItem, WatchInfo)[] { (added, default), (other, default), (old, default) });

        var replacement = PickEngine.PickReplacement(candidates, PickKind.RecentlyAdded, new HashSet<string> { PickEngine.MovieKey(added) }, new Random(1));
        Assert.NotNull(replacement);
        Assert.Equal(other.Id, replacement!.ItemId);
        Assert.Equal(PickKind.RecentlyAdded, replacement.Kind);
    }

    [Fact]
    public void Seasonal_first_moves_a_seasonal_pick_to_the_front_and_keeps_the_rest_in_order()
    {
        var a = new PickEntry { ItemId = Guid.NewGuid(), Kind = PickKind.Unwatched };
        var b = new PickEntry { ItemId = Guid.NewGuid(), Kind = PickKind.NewRelease };
        var c = new PickEntry { ItemId = Guid.NewGuid(), Kind = PickKind.Seasonal };
        var result = PickEngine.SeasonalFirst(new List<PickEntry> { a, b, c }, new Random(1));
        Assert.Equal(new[] { c, a, b }, result);

        var none = new List<PickEntry> { a, b };
        Assert.Equal(new[] { a, b }, PickEngine.SeasonalFirst(none, new Random(1)));
    }

    [Fact]
    public void Titles_from_recent_lists_rarely_come_back_at_a_redraw()
    {
        var cfg = Cfg(c => c.EditorsChoiceCount = 10);
        var items = Enumerable.Range(0, 40).Select(i => ((BaseItem)Film("Film " + i), default(WatchInfo))).ToList();
        var recent = items.Take(20).Select(x => PickEngine.MovieKey(x.Item1)).ToHashSet();
        var ctx = PickContext.Create(cfg, July, July, previousKeys: recent, previousWeight: 0.1);
        var candidates = PickEngine.EditorsChoiceCandidates(items.Select(x => PickEngine.Evaluate(x.Item1, x.Item2, ctx)).OfType<Candidate>());

        var repeats = 0;
        for (var seed = 0; seed < 50; seed++)
        {
            var picks = PickEngine.SelectEditorsChoice(candidates, cfg, false, new Random(seed));
            repeats += picks.Count(p => recent.Contains(PickEngine.MovieKey(items.First(x => x.Item1.Id == p.ItemId).Item1)));
        }

        // 20 fresh titles at full weight vs 20 recent ones at a tenth: well under a fifth of the picks are repeats.
        Assert.True(repeats < 50 * 10 / 5, $"{repeats} repeats in 500 picks");
    }

    [Fact]
    public void A_redraw_remembers_the_last_few_lists_newest_first()
    {
        var state = new EditorsChoiceState { PreviousIds = new List<Guid> { Guid.NewGuid() } };
        var lists = new List<List<Guid>>();
        for (var i = 0; i < 5; i++)
        {
            var ids = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };
            lists.Add(ids);
            state.Picks = ids.Select(id => new PickEntry { ItemId = id }).ToList();
            state.Remember(4);
        }

        Assert.Equal(4, state.History.Count);
        Assert.Equal(lists[4], state.History[0]);
        Assert.Equal(lists[1], state.History[3]);
        Assert.Equal(state.History[0], state.PreviousIds);
        Assert.Equal(8, state.Recent().Count());
    }

    [Fact]
    public void An_older_state_file_seeds_the_history_from_its_previous_list()
    {
        var old = new List<Guid> { Guid.NewGuid() };
        var state = new EditorsChoiceState { PreviousIds = old };
        Assert.Equal(old, state.Recent());

        state.Picks = new List<PickEntry> { new() { ItemId = Guid.NewGuid() } };
        state.Remember(4);
        Assert.Equal(2, state.History.Count);
        Assert.Equal(old, state.History[1]);
    }

    [Fact]
    public void Without_shows_only_films_are_picked()
    {
        var cfg = Cfg(c => c.EditorsChoiceIncludeShows = false);
        var items = Enumerable.Range(0, 30).Select(i => ((BaseItem)Film("Film " + i), default(WatchInfo))).ToList();
        var picks = PickEngine.SelectEditorsChoice(Candidates(cfg, July, items), cfg, false, new Random(1));
        Assert.Equal(20, picks.Count);
    }

    [Fact]
    public void A_small_library_fills_what_it_can()
    {
        var cfg = Cfg();
        var items = new (BaseItem, WatchInfo)[] { (Film("A"), default), (Show("B"), default), (Film("C"), WatchedAgo(July, 400)) };
        var picks = PickEngine.SelectEditorsChoice(Candidates(cfg, July, items), cfg, false, new Random(1));
        Assert.Equal(2, picks.Count);
    }

    [Theory]
    [InlineData(UserDataSaveReason.PlaybackFinished, true, true)]
    [InlineData(UserDataSaveReason.TogglePlayed, true, true)]
    [InlineData(UserDataSaveReason.PlaybackProgress, true, false)]
    [InlineData(UserDataSaveReason.TogglePlayed, false, false)]
    public void A_finished_episode_counts_for_Editors_Choice_but_not_for_picks(UserDataSaveReason reason, bool played, bool expected)
    {
        var episode = new Episode { Id = Guid.NewGuid(), Name = "Pilot" };
        Assert.Equal(expected, WatchedListener.IsEditorsChoiceEvent(reason, played, episode));
        Assert.False(WatchedListener.IsWatchedEvent(reason, played, episode));
    }

    // ---------- New season ----------

    [Fact]
    public void A_watched_show_with_a_new_season_is_offered_as_New_season_even_if_watched_recently()
    {
        var ctx = PickContext.Create(Cfg(), July, July);
        var c = PickEngine.Evaluate(Show("Slow Horses"), WatchedAgo(July, 10), ctx, "Season 5 (2026)");

        Assert.NotNull(c);
        Assert.True(c!.IsNewSeason);
        Assert.True(c.IsNewRelease); // shares the new releases' part of the list
        Assert.Equal(PickKind.Unwatched, c.Pool);
        Assert.Equal("New season: Season 5 (2026)", c.Reason);
        Assert.Single(PickEngine.EditorsChoiceCandidates(new[] { c }));
    }

    [Fact]
    public void Without_a_new_season_a_recently_watched_show_is_left_out()
    {
        var ctx = PickContext.Create(Cfg(), July, July);
        Assert.Null(PickEngine.Evaluate(Show("Slow Horses"), WatchedAgo(July, 10), ctx));
    }

    [Fact]
    public void A_never_watched_show_is_not_labelled_New_season()
    {
        var ctx = PickContext.Create(Cfg(), July, July);
        Assert.False(PickEngine.Evaluate(Show("Severance"), default, ctx, "Season 2 (2026)")!.IsNewSeason);
    }

    [Fact]
    public void New_season_picks_get_their_own_kind()
    {
        var cfg = Cfg();
        var ctx = PickContext.Create(cfg, July, July);
        var candidates = new[] { PickEngine.Evaluate(Show("Slow Horses"), WatchedAgo(July, 200), ctx, "Season 5 (2026)")! }.ToList();
        var picks = PickEngine.SelectEditorsChoice(candidates, cfg, false, new Random(1));
        Assert.Equal(PickKind.NewSeason, Assert.Single(picks).Kind);
    }

    // ---------- keeping the list steady ----------

    [Fact]
    public void Top_up_keeps_titles_that_still_fit_and_replaces_the_rest_like_for_like()
    {
        var cfg = Cfg(c => c.EditorsChoiceCount = 4);
        var films = Enumerable.Range(0, 6).Select(i => Film("Film " + i)).ToList();
        var shows = Enumerable.Range(0, 3).Select(i => Show("Show " + i)).ToList();
        var watchedShow = Show("Watched show");
        var deletedFilm = Film("Gone");
        var candidates = Candidates(cfg, July, films.Cast<BaseItem>().Concat(shows).Select(i => (i, default(WatchInfo))));

        var entry = (BaseItem i) => (new PickEntry { ItemId = i.Id, Kind = PickKind.Unwatched, Reason = "x" }, PickEngine.MovieKey(i));
        var current = new[] { entry(films[0]), entry(shows[0]), entry(watchedShow), entry(deletedFilm) };

        for (var seed = 0; seed < 10; seed++)
        {
            var result = PickEngine.TopUpEditorsChoice(current, candidates, cfg, new Random(seed));
            var ids = result.Select(p => p.ItemId).ToList();

            Assert.Equal(4, result.Count);
            Assert.Equal(films[0].Id, ids[0]);
            Assert.Equal(shows[0].Id, ids[1]);
            Assert.DoesNotContain(watchedShow.Id, ids);
            Assert.DoesNotContain(deletedFilm.Id, ids);
            Assert.Contains(ids[2], shows.Select(s => s.Id)); // the watched show is replaced by a show
            Assert.Equal(4, ids.Distinct().Count());
        }
    }

    [Fact]
    public void Top_up_fills_up_to_a_larger_count()
    {
        var cfg = Cfg(c => c.EditorsChoiceCount = 5);
        var films = Enumerable.Range(0, 8).Select(i => Film("Film " + i)).ToList();
        var candidates = Candidates(cfg, July, films.Select(f => ((BaseItem)f, default(WatchInfo))));
        var current = new[] { (new PickEntry { ItemId = films[0].Id, Kind = PickKind.Unwatched }, PickEngine.MovieKey(films[0])) };

        var result = PickEngine.TopUpEditorsChoice(current, candidates, cfg, new Random(3));
        Assert.Equal(5, result.Select(p => p.ItemId).Distinct().Count());
        Assert.Equal(films[0].Id, result[0].ItemId);
    }

    [Fact]
    public void Top_up_swaps_a_seasonal_pick_that_no_longer_matches_the_season()
    {
        var cfg = Cfg(c => c.EditorsChoiceCount = 2);
        var stillChristmas = Film("A Christmas Tale", "A family gathers on christmas eve.");
        var notChristmas = Film("Lads Abroad", "Four friends go travelling in Australia.");
        var otherChristmas = Film("Santa Returns", "Santa Claus has one more delivery.");
        var candidates = Candidates(cfg, December, new BaseItem[] { stillChristmas, notChristmas, otherChristmas }.Select(i => (i, default(WatchInfo))));
        Assert.Null(candidates.Single(c => c.Item.Id == notChristmas.Id).Season); // still a candidate, but not for Christmas

        // Both were kept as "Christmas pick" (picked when the season's words were different).
        var entry = (BaseItem i) => (new PickEntry { ItemId = i.Id, Kind = PickKind.Seasonal, Reason = "Christmas pick" }, PickEngine.MovieKey(i));
        var current = new[] { entry(stillChristmas), entry(notChristmas) };

        for (var seed = 0; seed < 5; seed++)
        {
            var ids = PickEngine.TopUpEditorsChoice(current, candidates, cfg, new Random(seed)).Select(p => p.ItemId).ToList();
            Assert.Equal(stillChristmas.Id, ids[0]);        // still fits: kept
            Assert.DoesNotContain(notChristmas.Id, ids);    // no longer Christmas: swapped
            Assert.Equal(otherChristmas.Id, ids[1]);        // for a real Christmas pick
        }
    }

    [Fact]
    public void Read_api_lists_only_titles_the_viewer_may_see_in_order()
    {
        var kept = Film("Kept");
        var hidden = Film("Rated too high");
        var show = Show("New season show");
        var deletedId = Guid.NewGuid();
        var library = new Dictionary<Guid, BaseItem> { [kept.Id] = kept, [hidden.Id] = hidden, [show.Id] = show };
        var picks = new[]
        {
            new PickEntry { ItemId = show.Id, Kind = PickKind.NewSeason, Reason = "New season: Season 3 (2026)" },
            new PickEntry { ItemId = hidden.Id, Kind = PickKind.Unwatched },
            new PickEntry { ItemId = deletedId, Kind = PickKind.NewRelease },
            new PickEntry { ItemId = kept.Id, Kind = PickKind.Seasonal, Reason = "Christmas" },
            new PickEntry { ItemId = kept.Id, Kind = PickKind.Seasonal } // a duplicate is listed once
        };

        var visible = EditorsChoiceService.VisibleTo(
            picks,
            id => library.TryGetValue(id, out var item) ? item : null,
            item => item.Id != hidden.Id);

        Assert.Equal(new[] { show.Id, kept.Id }, visible.Select(v => v.Item.Id));
        Assert.Equal("Christmas", visible[1].Pick.Reason);
    }

    [Fact]
    public void Read_api_sends_kinds_by_name_with_the_reason()
    {
        var show = Show("New season show");
        var dto = Api.EditorsChoiceItemDto.From(show, new PickEntry { ItemId = show.Id, Kind = PickKind.NewSeason, Reason = "New season: Season 3 (2026)" });

        Assert.Equal("NewSeason", dto.Kind); // a name, not the number stored in editors-choice.json
        Assert.True(dto.IsShow);
        Assert.Equal(show.Id.ToString("N"), dto.Id);
        Assert.Equal("New season: Season 3 (2026)", dto.Reason);
        Assert.Equal(new[] { "Seasonal", "Unwatched", "Rediscover", "NewRelease", "NewSeason", "RecentlyAdded" }, Enum.GetNames<PickKind>());
    }
}
