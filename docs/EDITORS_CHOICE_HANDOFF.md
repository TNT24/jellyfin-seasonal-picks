# Editor's Choice collection: handoff for the new banner plugin

Written 2026-11-29. Status: **built and tested locally, not committed or released.** It's in the Seasonal Picks repo
(`C:\Users\Mark\Projects\jellyfin-suggested`, GitHub `TNT24/jellyfin-seasonal-picks`) and will ship as **Seasonal Picks 1.10.0**.

## The goal

The user wants a curated "Editor's Choice" set for a home-screen banner. It should hold:

1. new films and shows,
2. older films and shows nobody in the household has watched,
3. titles that suit the season or holiday that's on (Christmas, Halloween, …).

It should be **hidden** from normal browsing but still **selectable/usable** by the banner plugin.

The split of work:

- **Seasonal Picks** (already has the watch-history, new-release and season logic) decides *what* goes in, and keeps it
  in an ordinary Jellyfin collection (BoxSet).
- **The banner plugin** (the one you're building, replacing lachlandcp's `jellyfin-editors-choice-plugin`) decides *how*
  it's shown. It reads that collection.

## What Seasonal Picks does

### The collection

| | |
|---|---|
| Type | A normal Jellyfin collection (`BoxSet`), server-wide, one only |
| Name | "Editor's Choice" by default (changeable in settings) |
| Tag | `seasonal-picks-editors-choice`. **Use this to find it**, not the name |
| Locked | Yes (`IsLocked`). Stops metadata refreshes replacing its name/art, and Franchise Collections' "Sync and override" from deleting it |
| Size | 20 titles by default |
| Contents | Movies and Series (never episodes or seasons). Every title has a **Backdrop** image |
| Overview | One line per title: `Title (Year): reason` |
| Poster | The Seasonal Picks seasonal cover, labelled with the collection name |
| ID | Stable: remembered and found again by tag. A new ID only if someone deletes the collection by hand |

### What goes in it

The settings are on the Seasonal Picks page → *Where picks show* → *Editor's Choice collection*. The defaults are in brackets.

- **The household:** a chosen list of users (none ticked = the users Seasonal Picks makes picks for). A title counts as
  watched once **any** of them has watched it. A show counts as watched once anyone has played or started any episode.
- **In-season share (35%)**, only while a season is on: titles matching the season. These **may be rewatches** if nobody
  watched them in the last 60 days. Out of season, holiday titles are hidden entirely.
- **New share (50% of the rest):** unwatched films and shows released within 365 days (shows by first air date), plus
  **New season** shows (below).
- **The remainder:** older titles nobody has watched.
- **Shows share (30%)** of each part goes to TV shows when there are enough.
- The genre cap, minimum rating, excluded tags, "part 1 before part 3" for film collections, and 4K/HD copies counting as
  one all work as they do for normal Seasonal Picks.

**New season:** a show the household has watched before counts as new when a season that started airing within 365 days
hasn't been started by anyone. Its reason reads `New season: Season 3 (2026)`. It counts however recently the earlier
seasons were watched. Specials (season 0) don't count.

### When it changes

- It's refreshed by Seasonal Picks' scheduled task (daily 04:00) and by "Save and refresh everyone now".
- **It stays steady for 7 days** (setting; 0 = new every day). In between, only titles that are watched, deleted or no
  longer fit are swapped, like for like (show for show, film for film). A season starting or ending draws a new list.
- **When someone in the household finishes** a film in it, or an episode of a show in it, that title is swapped out
  within seconds.
- Turning the feature off **deletes the collection** and removes the blocked tag (below).

### Hidden but usable

With "Hide the collection from everyone except administrators" on (the default), Seasonal Picks adds the tag
`seasonal-picks-editors-choice` to every **non-admin** user's blocked tags (Users → Parental control). Only that tag is
added or removed; their other blocked tags are kept.

What that means for a reader (checked against the Jellyfin 12.1 server source):

- **Non-admins don't see the collection** in Collections or in item queries. `BoxSet.IsVisible` checks the box set's own
  tags. The films and shows inside are **not** tagged, so they show normally everywhere.
- **Looking it up by ID still works for anyone.** `ILibraryManager.GetItemById(id)` and `GetParentItem(id, userId)` don't
  check visibility. `boxSet.GetChildren(viewer, true)` then returns the children *that viewer* may see (parental rating,
  library access).
- **Admins still see it**, so an admin can pick it in a settings page that lists collections.
- *Group movies into collections*: an admin with this turned on sees the picks folded into the collection in Movies.
  Hidden users aren't affected, because the grouping only uses collections the viewer can see.

### Where the data is

- **The collection itself** is the source of truth: find the `BoxSet` with the tag above, then read its linked children.
- **Seasonal Picks' own state file** is `<Seasonal Picks data folder>/editors-choice.json`:
  `CollectionId`, `GeneratedAt`, `ActiveSeasons`, `PreviousIds`, and `Picks: [{ ItemId, Kind, Reason }]`.
  `Kind` is written as a **number**: 0 Seasonal, 1 Unwatched, 2 Rediscover (not used here), 3 NewRelease, 4 NewSeason, 5 RecentlyAdded.
  This is internal. Prefer the API proposed below over reading the file.
- The Seasonal Picks plugin id is `6e3ba9d2-8036-4708-9ce7-35413b443d8f`.

## Lessons from the old Editor's Choice plugin (to avoid in the new one)

1. **A missing collection ID broke the whole banner.** `GetParentItem` throws on an unknown ID, and the banner endpoint
   failed instead of skipping that collection. Treat a missing or deleted collection as empty and fall back.
2. **Its settings page dropped collections it couldn't list.** It lists collections by browsing the Collections folder as
   the current admin, then saves only the ticked ones. A collection the admin can't see is silently removed on save.
   Better: find the collection by tag, or store the ID and show "not found" rather than dropping it.
3. **It skipped any item without a Backdrop.** Seasonal Picks now only picks titles with one.
4. **"Show played" was decided per viewer.** In-season picks can be rewatches, so hiding played items removes those for
   viewers who've seen them. Fine, but expect it.
5. **Kids' accounts:** parental filtering per viewer can empty the banner if most picks are rated 15/18. Consider a
   fallback.

## Update 2026-11-29: the banner plugin is built

The new banner is **Seasonal Picks Banner** (`C:\Users\Mark\Projects\jellyfin-editors-choice-netflix`,
`docs/SEASONAL_PICKS_INTEGRATION.md` there has the full contract). Answers to the questions below:

- It finds the collection **by its tag**, with no user attached, so hiding it from admins too is now safe (item 3).
- It wants the reasons, so the read API (item 1) is **built**: `GET /SeasonalPicks/EditorsChoice`, with `kind` as a
  name. See `SeasonalPicksController.GetEditorsChoice` and the tests in `EditorsChoiceTests`.
- Pointing it at the collection (item 2) isn't needed: choosing its "Seasonal Picks: Editor's Choice" mode is enough.
- It applies parental limits itself, so unrated picks never reach viewers with a limit (lesson 5), and it falls back to
  a random selection when a viewer can see none of the picks.

## Originally not built (waiting on the new plugin's design)

1. **A read API in Seasonal Picks (proposed)** so the banner can show *why* each title is there, e.g. badges like
   "New season", "New release", "Christmas pick" or "Not watched yet". Suggested shape:

   ```
   GET /SeasonalPicks/EditorsChoice          (any signed-in user)
   {
     "collectionId": "…",                    // N-format GUID
     "name": "Editor's Choice",
     "generatedAt": "2026-11-29T04:00:00Z",
     "activeSeasons": ["Christmas"],
     "items": [
       { "id": "…", "name": "…", "year": 2026, "isShow": true,
         "kind": "NewSeason",                // Seasonal | Unwatched | NewRelease | NewSeason | RecentlyAdded
         "reason": "New season: Season 3 (2026)" }
     ]
   }
   ```
   Items would be filtered to what the calling user may see, in the collection's order.
2. **Pointing the banner plugin at the collection automatically** (on hold). For the old plugin this meant writing its
   settings by its plugin id. For the new one it's simpler if the banner plugin finds the collection by tag itself, or
   asks the API above. Then no plugin needs to edit another's settings.
3. **Hiding from admins too.** Only safe once the banner plugin finds the collection by tag or ID without listing it
   (lesson 2).

## Questions for the banner plugin's design

- Will it read one collection (by tag or ID), call the API above, or both?
- Does it want the reasons/kinds for badges? If so, the API is worth building.
- Should the collection be hidden from admins too (needs the above)?
- Does it need anything else per title (e.g. a logo image, a "season on now" flag, a sort order)?
