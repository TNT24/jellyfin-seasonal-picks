using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Serialization;
using Jellyfin.Plugin.SeasonalPicks.Configuration;
using Jellyfin.Plugin.SeasonalPicks.Services;
using Xunit;

namespace Jellyfin.Plugin.SeasonalPicks.Tests;

public class DiscordTests
{
    private static readonly DiscordFilm Film = new(Guid.Parse("11111111-2222-3333-4444-555555555555"), "Hocus Pocus", 1993, "Halloween favourite");

    [Fact]
    public void Last_day_of_a_season_and_of_a_one_day_event()
    {
        var halloween = new SeasonRule { Name = "Halloween", StartMonth = 10, StartDay = 1, EndMonth = 10, EndDay = 31 };
        Assert.Equal(new DateTime(2026, 10, 31), DiscordService.LastDay(halloween, new DateTime(2026, 10, 1)));

        var starWars = SeasonRule.Defaults().Single(s => s.Name == "Star Wars Day"); // 4 and 5 May
        Assert.Equal(new DateTime(2026, 5, 5), DiscordService.LastDay(starWars, new DateTime(2026, 5, 4)));

        var oneDay = new SeasonRule { Name = "Pi Day", StartMonth = 3, StartDay = 14, EndMonth = 3, EndDay = 14 };
        var day = new DateTime(2026, 3, 14);
        Assert.Equal(day, DiscordService.LastDay(oneDay, day));
    }

    [Fact]
    public void Last_day_of_a_season_that_wraps_the_new_year()
    {
        var winter = new SeasonRule { Name = "Winter", StartMonth = 12, StartDay = 20, EndMonth = 1, EndDay = 5 };
        Assert.Equal(new DateTime(2027, 1, 5), DiscordService.LastDay(winter, new DateTime(2026, 12, 20)));
    }

    [Theory]
    [InlineData("#FF7518", 0xFF7518)]
    [InlineData("3a6ea5", 0x3A6EA5)]
    [InlineData("orange", 0x00A4DC)]
    [InlineData(null, 0x00A4DC)]
    public void Season_colour_becomes_a_discord_colour(string? hex, int expected)
    {
        Assert.Equal(expected, DiscordMessages.Color(hex));
    }

    [Fact]
    public void Season_start_says_until_when_and_who_got_a_playlist()
    {
        var msg = DiscordMessages.SeasonStarted("Halloween", "#FF7518", new DateTime(2026, 10, 1), new DateTime(2026, 10, 31), "Halloween Picks", 3, new[] { Film }, "https://jf.example.com/");
        var content = msg["content"]!.GetValue<string>();
        Assert.Contains("Halloween is here!", content);
        Assert.Contains("Until 31 October", content);
        Assert.Contains("3 users have a new **Halloween Picks** playlist", content);
        Assert.Contains("(https://jf.example.com/web/#/details?id=11111111222233334444555555555555)", msg["embeds"]![0]!["description"]!.GetValue<string>());
        Assert.Equal(0xFF7518, msg["embeds"]![0]!["color"]!.GetValue<int>());
    }

    [Fact]
    public void Us_date_format_puts_the_month_first()
    {
        var last = new DateTime(2026, 10, 31);
        var start = DiscordMessages.SeasonStarted("Halloween", "#FF7518", Oct18, last, null, 0, new[] { Film }, string.Empty, usDates: true);
        Assert.Contains("Until October 31.", start["content"]!.GetValue<string>());

        var daily = DiscordMessages.DailyPicks("mark", new[] { "Halloween" }, new[] { Film }, "#FF7518", string.Empty, Oct18, last, usDates: true);
        Assert.Contains("until October 31", daily["embeds"]![0]!["footer"]!["text"]!.GetValue<string>());

        Assert.False(new Configuration.PluginConfiguration().UsDates); // UK unless changed
    }

    [Fact]
    public void One_day_event_and_no_films()
    {
        var day = new DateTime(2026, 5, 4);
        var msg = DiscordMessages.SeasonStarted("Star Wars Day", "#FFE81F", day, day, null, 0, Array.Empty<DiscordFilm>(), string.Empty);
        Assert.Equal("🎉 **It's Star Wars Day!**", msg["content"]!.GetValue<string>());
        Assert.Null(msg["embeds"]);
    }

    private static readonly DateTime Oct18 = new(2026, 10, 18);

    [Fact]
    public void Daily_picks_are_one_numbered_list_card()
    {
        var films = Enumerable.Range(0, 12).Select(i => Film with { Name = "Film " + i }).ToList();
        films[0] = films[0] with { Runtime = TimeSpan.FromMinutes(96), Rating = "PG" };
        var msg = DiscordMessages.DailyPicks("mark", new[] { "Halloween" }, films, "#FF7518", "https://jf.example.com", Oct18, new DateTime(2026, 10, 31));
        var embeds = msg["embeds"]!.AsArray();
        Assert.Single(embeds);
        var lines = embeds[0]!["description"]!.GetValue<string>().Split('\n');
        Assert.Equal(20, lines.Length); // ten films (at most), each with its reason underneath
        Assert.Equal("**1.** [Film 0](https://jf.example.com/web/#/details?id=11111111222233334444555555555555) · 1993 · 1h 36m · PG", lines[0]);
        Assert.Equal("*Halloween favourite*", lines[1]);
        Assert.StartsWith("**10.** [Film 9]", lines[18]);
        Assert.EndsWith("/Images/Primary?maxHeight=300", embeds[0]!["thumbnail"]!["url"]!.GetValue<string>());
        Assert.Equal("Halloween · until 31 October · new picks every morning", embeds[0]!["footer"]!["text"]!.GetValue<string>());
        Assert.Equal(0xFF7518, embeds[0]!["color"]!.GetValue<int>());
        Assert.Equal("🍿 **Today's picks for mark** · Halloween", msg["content"]!.GetValue<string>());
    }

    [Fact]
    public void Footer_outside_a_season_and_on_a_one_day_event()
    {
        var plain = DiscordMessages.DailyPicks("mark", Array.Empty<string>(), new[] { Film }, "#000000", string.Empty, Oct18);
        Assert.Equal("new picks every morning", plain["embeds"]![0]!["footer"]!["text"]!.GetValue<string>());

        var day = new DateTime(2026, 5, 4);
        var oneDay = DiscordMessages.DailyPicks("mark", new[] { "Star Wars Day" }, new[] { Film }, "#000000", string.Empty, day, day);
        Assert.Equal("Star Wars Day · today only · new picks every morning", oneDay["embeds"]![0]!["footer"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void A_film_without_a_reason_is_one_line()
    {
        var msg = DiscordMessages.DailyPicks("mark", Array.Empty<string>(), new[] { Film with { Reason = string.Empty, Year = null } }, "#000000", string.Empty, Oct18);
        Assert.Equal("**1.** **Hocus Pocus**", msg["embeds"]![0]!["description"]!.GetValue<string>());
        Assert.Null(msg["embeds"]![0]!["thumbnail"]);
    }

    [Theory]
    [InlineData(96, "1h 36m")]
    [InlineData(120, "2h 0m")]
    [InlineData(45, "45m")]
    public void Runtime_is_hours_and_minutes(int minutes, string expected)
    {
        Assert.Equal(expected, DiscordMessages.Runtime(TimeSpan.FromMinutes(minutes)));
    }

    [Fact]
    public void Never_pings_anyone_and_escapes_markdown()
    {
        var msg = DiscordMessages.DailyPicks("@everyone", Array.Empty<string>(), new[] { Film with { Reason = "*bold*" } }, "#000000", string.Empty, Oct18);
        Assert.Empty(msg["allowed_mentions"]!["parse"]!.AsArray());
        Assert.EndsWith("\n*\\*bold\\**", msg["embeds"]![0]!["description"]!.GetValue<string>());
        Assert.DoesNotContain("](", msg["embeds"]![0]!["description"]!.GetValue<string>());
    }

    [Fact]
    public void A_season_lists_its_own_picks()
    {
        var christmas = new SeasonRule { Name = "Christmas", StartMonth = 12, StartDay = 1, EndMonth = 12, EndDay = 26 };
        var winter = new SeasonRule { Name = "Winter", StartMonth = 12, StartDay = 1, EndMonth = 2, EndDay = 28 };
        var elf = Guid.NewGuid();
        var state = new UserPickState
        {
            ActiveSeasons = new() { "Christmas", "Winter" },
            Picks = new() { new PickEntry { ItemId = Guid.NewGuid(), Kind = PickKind.Unwatched, Reason = "Unwatched" } },
            SeasonPicks = new()
            {
                ["Christmas"] = new() { new PickEntry { ItemId = elf, Kind = PickKind.Seasonal, Reason = "Christmas pick" }, new PickEntry { ItemId = Guid.NewGuid(), Kind = PickKind.Seasonal, Reason = "Christmas rewatch" } },
                ["Winter"] = new() { new PickEntry { ItemId = Guid.NewGuid(), Kind = PickKind.Seasonal, Reason = "Winter pick" } },
            },
        };

        var (picks, season) = DiscordService.ChoosePicks(state, new[] { christmas, winter });
        Assert.Same(christmas, season);
        Assert.Equal(elf, picks[0].ItemId);
        Assert.Equal(string.Empty, picks[0].Reason); // "Christmas pick" under a Christmas heading says nothing
        Assert.Equal("A rewatch", picks[1].Reason);
        Assert.Equal("Christmas pick", state.SeasonPicks["Christmas"][0].Reason); // the stored picks are left alone
    }

    [Fact]
    public void Without_season_playlists_the_seasonal_main_picks_go_first()
    {
        var christmas = new SeasonRule { Name = "Christmas", StartMonth = 12, StartDay = 1, EndMonth = 12, EndDay = 26 };
        var seasonal = new PickEntry { ItemId = Guid.NewGuid(), Kind = PickKind.Seasonal, Reason = "Christmas pick" };
        var state = new UserPickState
        {
            ActiveSeasons = new() { "Christmas" },
            Picks = new() { new PickEntry { ItemId = Guid.NewGuid(), Kind = PickKind.Unwatched }, seasonal },
        };

        var (picks, season) = DiscordService.ChoosePicks(state, new[] { christmas });
        Assert.Null(season);
        Assert.Same(seasonal, picks[0]);

        var outside = new UserPickState { Picks = state.Picks };
        Assert.Same(outside.Picks, DiscordService.ChoosePicks(outside, Array.Empty<SeasonRule>()).Picks);
    }

    [Fact]
    public void Discord_settings_survive_an_xml_round_trip()
    {
        var cfg = new PluginConfiguration { DiscordWebhookUrl = "https://discord.com/api/webhooks/1/x", DiscordPicksUserId = "abc", DiscordPicksCount = 7, DiscordAnnounceSeasons = false };
        var xml = new XmlSerializer(typeof(PluginConfiguration));
        using var ms = new MemoryStream();
        xml.Serialize(ms, cfg);
        ms.Position = 0;
        var back = (PluginConfiguration)xml.Deserialize(ms)!;
        Assert.Equal(cfg.DiscordWebhookUrl, back.DiscordWebhookUrl);
        Assert.Equal("abc", back.DiscordPicksUserId);
        Assert.Equal(7, back.DiscordPicksCount);
        Assert.False(back.DiscordAnnounceSeasons);
    }

    [Fact]
    public async Task A_failed_post_keeps_what_was_already_posted()
    {
        var state = new DiscordState();
        var outbox = new[]
        {
            new DiscordOutgoing(DiscordMessages.Test(), s => s.AnnouncedSeasons.Add("Halloween")),
            new DiscordOutgoing(DiscordMessages.Test(), s => s.PicksPostedOn = "2026-11-03"),
        };
        var saves = 0;
        var calls = 0;
        Task Send(DiscordOutgoing m, CancellationToken c) => ++calls == 2 ? throw new HttpRequestException("down") : Task.CompletedTask;

        await Assert.ThrowsAsync<HttpRequestException>(() => DiscordService.SendEachAsync(Send, outbox, state, _ => saves++, CancellationToken.None));
        Assert.Equal(new[] { "Halloween" }, state.AnnouncedSeasons);
        Assert.Null(state.PicksPostedOn);
        Assert.Equal(1, saves);
    }

    [Fact]
    public void Renamed_or_deleted_seasons_are_not_said_to_be_over()
    {
        var halloween = new SeasonRule { Name = "Halloween" };
        var cfg = new PluginConfiguration { Seasons = new[] { halloween, new SeasonRule { Name = "Christmas" } } };
        var state = new DiscordState { AnnouncedSeasons = new List<string> { "Halloween", "Spooky Season", "Christmas" } };

        var (starting, ending) = DiscordService.SeasonChanges(cfg, state, new[] { halloween });
        Assert.Empty(starting);
        Assert.Equal(new[] { "Christmas" }, ending);
    }

    [Fact]
    public void Season_end_mentions_playlists_only_when_there_were_some()
    {
        Assert.Contains("playlists have been removed", DiscordMessages.SeasonEnded("Halloween", true)["content"]!.GetValue<string>());
        Assert.Contains("See you next time", DiscordMessages.SeasonEnded("Halloween", false)["content"]!.GetValue<string>());
    }

    [Fact]
    public void Ten_long_picks_stay_under_discords_description_limit()
    {
        var films = Enumerable.Range(0, 10)
            .Select(i => Film with { Name = new string('*', 400) + i, Reason = new string('_', 400) })
            .ToList();
        var msg = DiscordMessages.DailyPicks("mark", Array.Empty<string>(), films, "#FF7518", "https://jf.example.com", Oct18);
        var description = msg["embeds"]![0]!["description"]!.GetValue<string>();

        // Discord refuses the whole message over 4096, so the last films are left off instead.
        Assert.True(description.Length <= DiscordMessages.MaxDescription);
        Assert.StartsWith("**1.** ", description);
        Assert.DoesNotContain("**10.** ", description);
    }

    [Theory]
    [InlineData("a*b", 10, @"a\*b")]
    [InlineData("abcdef", 3, "abc…")]
    [InlineData("ab*cd", 3, "ab…")] // cutting "ab\*cd" to "ab\" would escape the "…"
    [InlineData("a**b", 4, @"a\*…")]
    [InlineData(@"a\b", 3, @"a\\…")] // a real backslash, escaped, is kept whole
    public void Escaped_text_is_cut_without_a_lone_backslash(string text, int length, string expected)
    {
        Assert.Equal(expected, DiscordMessages.EscapeAndTruncate(text, length));
    }

    [Fact]
    public void Film_titles_are_escaped()
    {
        var msg = DiscordMessages.DailyPicks("mark", Array.Empty<string>(), new[] { Film with { Name = "*batteries not included", Year = null, Reason = string.Empty } }, "#000000", string.Empty, Oct18);
        Assert.Equal(@"**1.** **\*batteries not included**", msg["embeds"]![0]!["description"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(3600, 60)]
    [InlineData(0, 0.5)]
    [InlineData(2, 2)]
    public async Task Discords_wait_is_kept_between_half_a_second_and_a_minute(int headerSeconds, double expected)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(headerSeconds));
        Assert.Equal(TimeSpan.FromSeconds(expected), await DiscordNotifier.RetryAfterAsync(response, CancellationToken.None));
    }

    [Fact]
    public async Task Discords_wait_from_the_body_is_kept_to_a_minute()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{\"retry_after\": 9000}") };
        Assert.Equal(TimeSpan.FromSeconds(60), await DiscordNotifier.RetryAfterAsync(response, CancellationToken.None));
    }

    [Theory]
    [InlineData("https://discord.com/api/webhooks/1/x", true)]
    [InlineData("https://ptb.discord.com/api/webhooks/1/x", true)]
    [InlineData("https://discordapp.com/api/webhooks/1/x", true)]
    [InlineData("https://ptb.discordapp.com/api/webhooks/1/x", false)]
    [InlineData("http://discord.com/api/webhooks/1/x", false)]
    [InlineData("https://discord.com.evil.example/api/webhooks/1/x", false)]
    public void Only_discord_webhooks_are_accepted(string url, bool ok)
    {
        Assert.Equal(ok, DiscordNotifier.IsWebhookUrl(url));
    }

    [Fact]
    public async Task A_message_without_images_is_plain_json()
    {
        using var content = DiscordNotifier.BuildContent(DiscordMessages.Test(), Array.Empty<DiscordAttachment>());
        Assert.Equal("application/json", content.Headers.ContentType!.MediaType);
        Assert.Contains("can post to this channel", await content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Images_are_uploaded_with_the_message_and_named_in_it()
    {
        var images = new[]
        {
            new DiscordAttachment("poster-0.jpg", new byte[] { 1, 2, 3 }, "image/jpeg"),
            new DiscordAttachment("poster-1.jpg", new byte[] { 4, 5 }, "image/jpeg"),
        };
        var message = DiscordMessages.Test();
        using var content = DiscordNotifier.BuildContent(message, images);

        var form = Assert.IsType<MultipartFormDataContent>(content);
        var parts = form.ToList();
        Assert.Equal(3, parts.Count);

        Assert.Equal("payload_json", parts[0].Headers.ContentDisposition!.Name!.Trim('"'));
        var payload = JsonNode.Parse(await parts[0].ReadAsStringAsync())!;
        Assert.Equal("poster-1.jpg", payload["attachments"]![1]!["filename"]!.GetValue<string>());
        Assert.Equal(1, payload["attachments"]![1]!["id"]!.GetValue<int>());

        Assert.Equal("files[0]", parts[1].Headers.ContentDisposition!.Name!.Trim('"'));
        Assert.Equal("poster-0.jpg", parts[1].Headers.ContentDisposition!.FileName!.Trim('"'));
        Assert.Equal("image/jpeg", parts[1].Headers.ContentType!.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await parts[1].ReadAsByteArrayAsync());

        // The message itself isn't changed, so a retry builds the same request.
        Assert.Null(message["attachments"]);
    }

    [Fact]
    public void Season_start_shows_its_cover_under_the_films()
    {
        var day = new DateTime(2026, 10, 1);
        var msg = DiscordMessages.SeasonStarted("Halloween", "#FF7518", day, new DateTime(2026, 10, 31), null, 0, new[] { Film }, string.Empty, "attachment://cover.jpg");
        var embed = msg["embeds"]![0]!;
        Assert.Equal("attachment://cover.jpg", embed["image"]!["url"]!.GetValue<string>());
        Assert.Contains("Hocus Pocus", embed["description"]!.GetValue<string>());
    }

    [Fact]
    public void Season_start_with_a_cover_but_no_films_still_shows_the_cover()
    {
        var day = new DateTime(2026, 5, 4);
        var msg = DiscordMessages.SeasonStarted("Star Wars Day", "#FFE81F", day, day, null, 0, Array.Empty<DiscordFilm>(), string.Empty, "attachment://cover.jpg");
        var embed = msg["embeds"]![0]!;
        Assert.Equal("attachment://cover.jpg", embed["image"]!["url"]!.GetValue<string>());
        Assert.Null(embed["title"]);
        Assert.Null(embed["description"]);
    }

    [Fact]
    public void An_uploaded_poster_is_used_and_the_title_still_links_to_jellyfin()
    {
        var msg = DiscordMessages.DailyPicks("mark", Array.Empty<string>(), new[] { Film with { Poster = "attachment://poster.jpg" }, Film }, "#000000", "https://jf.example.com", Oct18);
        var embed = msg["embeds"]![0]!;
        Assert.Equal("attachment://poster.jpg", embed["thumbnail"]!["url"]!.GetValue<string>());
        Assert.Contains("[Hocus Pocus](https://jf.example.com/web/#/details", embed["description"]!.GetValue<string>());
    }

    [Fact]
    public void An_uploaded_poster_needs_no_server_address()
    {
        var msg = DiscordMessages.DailyPicks("mark", Array.Empty<string>(), new[] { Film with { Poster = "attachment://poster.jpg" } }, "#000000", string.Empty, Oct18);
        Assert.Equal("attachment://poster.jpg", msg["embeds"]![0]!["thumbnail"]!["url"]!.GetValue<string>());
        Assert.Null(msg["embeds"]![0]!["url"]);
    }

    [Fact]
    public void Posters_are_shrunk_to_a_small_jpeg()
    {
        using var bitmap = new SkiaSharp.SKBitmap(1000, 1500);
        bitmap.Erase(SkiaSharp.SKColors.OrangeRed);
        using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);

        var shrunk = DiscordImages.Shrink(png.ToArray(), DiscordImages.PosterHeight, DiscordImages.PosterHeight);
        Assert.NotNull(shrunk);
        using var back = SkiaSharp.SKBitmap.Decode(shrunk);
        Assert.Equal(DiscordImages.PosterHeight, back.Height);
        Assert.Equal(300, back.Width);
        Assert.Equal(0xFF, shrunk![0]);
        Assert.Equal(0xD8, shrunk[1]); // JPEG
    }

    [Fact]
    public void A_small_image_is_not_made_bigger()
    {
        using var bitmap = new SkiaSharp.SKBitmap(200, 300);
        bitmap.Erase(SkiaSharp.SKColors.Teal);
        using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        using var back = SkiaSharp.SKBitmap.Decode(DiscordImages.Shrink(png.ToArray(), DiscordImages.CoverWidth, DiscordImages.CoverWidth));
        Assert.Equal(200, back.Width);
        Assert.Equal(300, back.Height);
    }

    [Fact]
    public void Something_that_isnt_an_image_gives_nothing()
    {
        Assert.Null(DiscordImages.Shrink(new byte[] { 1, 2, 3, 4 }, 100, 100));
    }

    [Fact]
    public void Pictures_are_on_by_default()
    {
        Assert.True(new PluginConfiguration().DiscordImages);
    }
}
