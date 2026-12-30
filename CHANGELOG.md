# Changelog

The settings page shows this list under **What's new**. The newest version goes first.

## 1.12.3 - 2026-12-30
- "Save and refresh everyone now" no longer makes you wait. It starts the "Refresh Seasonal Picks" scheduled task and you can leave the page; see its progress under Scheduled Tasks.
- If a refresh is already running, another one runs after it, so your new settings are used.

## 1.12.2 - 2026-12-30
- Security: the Suggested screen leaves out saved picks you are no longer allowed to see, for example after a library or age limit changed.
- "Not now" and "Never" only accept titles you can see, so made-up entries can no longer fill up the saved list.

## 1.12.1 - 2026-12-28
- Dates are written the UK way, day first: 25/12 in the season start and end boxes, and 28 Dec 2026 on the Suggested screen.
- New: a "Date format" setting on the Seasons tab switches to US dates (12/25, Dec 25) on the settings page, the Suggested screen and in Discord messages. Your seasons' dates stay the same.

## 1.12.0 - 2026-12-06
- New: a "Recently added" share in Editor's Choice for titles added to your library lately that nobody has watched, labelled "Recently added". Set its share and how many days count as recent on the Editor's Choice tab.
- New: "Reset shares to recommended" button on the Editor's Choice tab: in-season 35%, new releases 40%, recently added 40%, shows 30%.
- While a season is on, Editor's Choice starts with one of its seasonal titles (a different one each time), so a banner opens on it.
- Editor's Choice rotates more: a new list avoids titles from the last four lists, not just the last one, so the same favourites don't keep coming back.

## 1.11.2 - 2026-12-01
- The settings page opens faster. Cover previews are drawn only when you can see them, at a smaller size, a few at a time.
- Covers are drawn faster: posters are read only as big as they are shown.
- Picks are worked out faster: each season's words are searched once per film instead of twice.
- The home screen row waits a minute before trying again if loading picks fails, instead of retrying straight away.

## 1.11.1 - 2026-12-01
- The Always and Never lists only search the libraries picks come from: your chosen movie libraries and TV libraries. The Suggested folder's copies are left out.

## 1.11.0 - 2026-12-01
- New: each season has an "Always count" and a "Never count" list. Search your films and shows to add one. A title on the Always list is a strong match for that season whatever its tags or description say, such as Die Hard for Christmas. A title on the Never list is never a seasonal pick for it, and isn't hidden when the season is off.
- Titles are remembered by their IMDb or TMDb ID, so they still match after a rescan or on another copy of the same film.

## 1.10.1 - 2026-11-30
- Fixed: films about going on holiday (a vacation), such as The Inbetweeners 2, were picked for Christmas. The Christmas season no longer counts the "holiday" tag, which TMDb also uses for trips away. Your other Christmas words are kept.
- The Editor's Choice settings have their own tab.
- Seasons are listed by date, January to December.
- The boxes on the settings page line up in neat rows.
- Editor's Choice: a title kept from earlier in the week as a Christmas pick is swapped for one that really fits the season if it no longer matches.

## 1.10.0 - 2026-11-29
- New: an Editor's Choice collection for the whole server, for the Editor's Choice plugin's Collections mode. It holds new films and shows, older ones nobody has watched, and titles for the season that's on. Turn it on under Where picks show.
- You choose whose watching counts. A title counts as watched once any of those users has watched it, and a show once any of its episodes has been played. A title is swapped out as soon as someone finishes it.
- The collection can be hidden from everyone except administrators, using a blocked tag. Editor's Choice still shows its films and shows to everyone, and administrators can still tick it there.
- New season: a show you've watched before counts as new when a new season hasn't been started yet, labelled "New season".
- The collection keeps the same titles for a week by default, swapping only ones that are watched or no longer fit. A season starting or ending draws a new list.
- Only titles with a backdrop picture are picked, so every title can show in the banner.
- Preview shows what the collection would hold.
- Made for Seasonal Picks Banner, which finds the collection by itself (even hidden) and labels each title with why it was picked, such as "New Season Added" or "Christmas pick". It also works with the Editor's Choice plugin's Collections mode.
- New for banner plugins: GET /SeasonalPicks/EditorsChoice lists the collection's titles that the signed-in user may see, each with its kind and reason.

## 1.9.0 - 2026-11-21
- Every cover has been redrawn with more detailed scenes: snowy cottages, a fireplace, Santa's sleigh and baubles for Christmas; a pumpkin patch, graveyard, haunted house and witch's cauldron for Halloween; and new pictures for every other season and special day.
- Your picks' posters are softened behind the scenes, so the artwork and title stand out.
- The cover designer shows a small picture of each scene under the Scene list. Click one to always use it, or click it again to go back to a new scene each week.

## 1.8.0 - 2026-11-21
- New: "During a season, pick only films that fit it". While a season such as Christmas is on, the picks are only films that fit it, even if that makes the list shorter. If none fit, you get the usual mix. It's under the shares on the settings page.
- Every built-in season and special day knows many more words and famous titles, so more of your films are found for it. Words you added yourself are kept.

## 1.7.0 - 2026-11-18
- Discord: today's picks are one short card instead of a card per film. It's a numbered list with each film's year, runtime and age rating, the top pick's poster beside it, and the season and its end date at the bottom.
- Discord: during a season such as Christmas, today's picks are that season's picks, the same films as its playlist. With season playlists turned off, the main picks that fit the season come first.

## 1.6.0 - 2026-11-03
- New: Discord messages include pictures. A season or special day is announced with its cover (the same one as its playlist), and each of today's picks shows its poster.
- Pictures are sent with the message, so they show even when Discord can't reach your server. Turn them off under Discord → Include pictures.
- The server address is now only needed for links to Jellyfin.

## 1.5.1 - 2026-11-03
- Discord: if one message fails to post, the ones before it are no longer posted again on the next refresh.
- Discord: today's picks are always the same films the mirror library shows, when they're for the same user.
- Discord: long film titles or reasons no longer make Discord refuse today's picks, and titles with * or _ show as written.
- Discord: a renamed or deleted season, or one that ended while announcements were off, is no longer announced as over, and "its playlists have been removed" only appears when the season had playlists.
- Discord: never waits more than a minute when Discord asks it to slow down.
- Discord settings: the webhook check matches what the server accepts, and the page says that "Save and refresh everyone now" posts too (still only once).

## 1.5.0 - 2026-10-28
- New: post to Discord. Add a Discord webhook URL under Where picks show → Discord.
- Each season or special day is announced when it starts, with a few films from your library that fit and how many users got its playlist, and again when it ends.
- Optionally post one user's top picks every day, with posters when you add your server's address.

## 1.4.2 - 2026-10-27
- The home row starts on the first pick, and the ‹ › buttons move by whole cards, stopping at the same left margin as Jellyfin's other rows instead of running off the edge.

## 1.4.1 - 2026-10-27
- The home row has ‹ › buttons beside See all instead of a scrollbar (swipe still works on phones and tablets).
- A little more space between the home row title and its cards.

## 1.4.0 - 2026-10-27
- Each pick's reason is now a readable line under the title, instead of small text over the poster.
- The home row's cards are the same size as Jellyfin's other home rows.
- Choose where the home row goes: at the top, after any of the first six rows, or at the bottom.
- Choose portrait (poster) or thumb (landscape) cards for the home row.
- Suggested is no longer in the profile menu. Open the full Suggested screen with See all on the home row.

## 1.3.2 - 2026-10-24
- Fixed the web Suggested screen and home row sometimes not appearing, especially alongside Theme Builder or other plugins that add to the web client. The plugin now keeps retrying at startup, and checks every few minutes that the web client still has the screen.

## 1.3.1 - 2026-10-13
- Now also runs on Jellyfin 10.11. Each release comes in two builds, one for 10.11 and one for 12, and Jellyfin installs the right one by itself.

## 1.3.0 - 2026-10-13
- Longer seasons now change their cover each week: Halloween (pumpkin patch, graveyard, haunted house, witch's cauldron), Christmas (tree, living room by the fire, Santa's sleigh, baubles and holly), winter (snowfall, snowy forest), Easter (bunny and eggs, basket of chicks), Valentine's (floating hearts, hearts and roses, heart balloons) and Chinese New Year (red lanterns, lantern festival).
- New Scene option in the cover designer: change each week, or always use one scene. It also lets you preview every scene.
- New days: Pancake Day (Shrove Tuesday, follows Easter) and Chinese New Year (New Year's Day to the Lantern Festival, follows the lunar calendar). Dates relative to Chinese New Year are written lunar+0, lunar+14 and so on.
- Remastered covers for New Year, Star Wars Day, Ghostbusters Day, Back to Hogwarts, St Patrick's Day, Bonfire Night and the out-of-season cover.
- Covers are more detailed, and decorations no longer cross the title or each other.
- The plugin now updates itself: new releases are installed by Jellyfin's Update Plugins task.

## 1.2.2 - 2026-10-13
- New logo, shown in the plugin catalog and on the plugin's page in the dashboard.
- Rewritten README with install steps, a getting started guide and answers to common questions.

## 1.2.1 - 2026-10-11
- Season rows on the settings page are no longer squashed: the name and dates show in full, and on phones the badges and the On box move to a second line.
- The settings page uses more of a wide screen, and the Picks settings sit in three tidy columns.
- Buttons such as Remove and Upload picture are readable again, and "Remove finished cover" only shows when there is an uploaded cover.
- What's new loads again on Jellyfin 12.1.
- On phones, the chosen tab scrolls into view.
- The Suggested screen fills the whole screen in older browsers.

## 1.2.0 - 2026-09-27
- Seasonal Picks now has its own entry in the dashboard side menu.
- New look for the settings page: tabs, a header showing what's on today and what's next, and seasons that fold up into a one-line summary with a cover thumbnail.
- The Save buttons stay at the bottom of the screen while you scroll.
- This changelog, under What's new.

## 1.1.0 - 2026-09-27
- Cover designer with a live preview: decoration, title text, size, position and colour, the label, and the background (posters, your own picture or plain colour), with colour wash, darkness and decoration sliders.
- Add a day or season from a ready-made list: Alien Day, James Bond Day, Talk Like a Pirate Day, Sherlock Holmes Day, Pride Month, Remembrance and Winter Warmers, or a blank one.
- Uploaded covers and pictures now follow a season when you rename it.

## 1.0.9 - 2026-09-27
- New cover scenes: crossed lightsabers (Star Wars Day), a decorated Christmas tree, ghosts, a lit castle (Back to Hogwarts) and a bonfire.
- Removed Mario Day, Star Trek Day, Back to the Future Day, Groundhog Day and Hobbit Day.

## 1.0.8 - 2026-09-27
- Added St Patrick's Day and Bonfire Night.
- Shamrock covers, and an Easter bunny on the Easter cover.

## 1.0.7 - 2026-09-27
- Removed the Summer season.
- Added New Year and film days (Star Wars Day and others), which push their films forward on the day without hiding them the rest of the year.
- Fireworks and space cover designs.

## 1.0.6 - 2026-09-27
- Everything is now called "Suggested".
- More detailed bats on the Halloween cover.

## 1.0.5 - 2026-09-27
- Cover titles use Noto Sans, Jellyfin's own font, so they look right on any server.

## 1.0.4 - 2026-09-26
- Themed covers (snow, pumpkins and bats, eggs, hearts) with the season's name large in the centre.

## 1.0.3 - 2026-09-26
- Added the Easter season, which follows Easter's real date each year.
- Every season keeps its films out of picks for the rest of the year.
- Longer keyword and tag lists, including famous titles.
- A share of the picks is kept for new releases.

## 1.0.2 - 2026-09-26
- Cover art on the Suggested library.
- Option to clear anything in the mirror folder that isn't one of the plugin's links.

## 1.0.1 - 2026-09-26
- Fixed playlist covers being replaced by Jellyfin's default collage.

## 1.0.0 - 2026-09-26
- First release: picks from each user's watch history and the time of year, as playlists, a mirror library folder, a web Suggested screen and seasonal covers.
