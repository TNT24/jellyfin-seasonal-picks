using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.SeasonalPicks.Configuration;
using Jellyfin.Plugin.SeasonalPicks.Services;
using SkiaSharp;
using Xunit;

namespace Jellyfin.Plugin.SeasonalPicks.Tests;

public class CoverArtTests
{
    [Theory]
    [InlineData("Christmas", CoverTheme.Christmas)]
    [InlineData("Winter Warmers", CoverTheme.Snow)]
    [InlineData("Halloween", CoverTheme.Halloween)]
    [InlineData("Easter", CoverTheme.Easter)]
    [InlineData("Valentine's", CoverTheme.Hearts)]
    [InlineData("Summer", CoverTheme.Summer)]
    [InlineData("My Birthday", CoverTheme.Sparkle)]
    [InlineData("New Year", CoverTheme.Fireworks)]
    [InlineData("Bonfire Night", CoverTheme.Bonfire)]
    [InlineData("Star Wars Day", CoverTheme.Lightsabers)]
    [InlineData("Ghostbusters Day", CoverTheme.Ghosts)]
    [InlineData("Back to Hogwarts", CoverTheme.Castle)]
    [InlineData("Star Trek Day", CoverTheme.Space)]
    [InlineData("Pancake Day", CoverTheme.Pancakes)]
    [InlineData("Shrove Tuesday", CoverTheme.Pancakes)]
    [InlineData("Chinese New Year", CoverTheme.LunarNewYear)]
    [InlineData("Lunar New Year", CoverTheme.LunarNewYear)]
    public void Theme_is_guessed_from_the_season_name(string name, CoverTheme expected)
    {
        Assert.Equal(expected, CoverArt.ThemeFor("auto", name));
        Assert.Equal(expected, CoverArt.ThemeFor(null, name));
    }

    [Fact]
    public void A_chosen_theme_wins_over_the_name()
    {
        Assert.Equal(CoverTheme.Hearts, CoverArt.ThemeFor("hearts", "Halloween"));
        Assert.Equal(CoverTheme.None, CoverArt.ThemeFor("None", "Christmas"));
        Assert.Equal(CoverTheme.Christmas, CoverArt.ThemeFor("not-a-theme", "Christmas")); // unknown value falls back to auto
    }

    public static IEnumerable<object[]> AllThemes()
        => Enum.GetValues<CoverTheme>().SelectMany(t => new[] { new object[] { t, false }, new object[] { t, true } });

    [Theory]
    [MemberData(nameof(AllThemes))]
    public void Every_theme_renders_at_both_sizes(CoverTheme theme, bool wide)
    {
        var posters = FakePosters();
        var names = new Dictionary<CoverTheme, (string Name, string Colour)>
        {
            [CoverTheme.Snow] = ("Christmas", "#C8102E"),
            [CoverTheme.Halloween] = ("Halloween", "#FF7518"),
            [CoverTheme.Easter] = ("Easter", "#8CC152"),
            [CoverTheme.Hearts] = ("Valentine's", "#E0457B"),
            [CoverTheme.Summer] = ("Summer", "#F2B705"),
            [CoverTheme.Fireworks] = ("New Year", "#D4AF37"),
            [CoverTheme.Space] = ("Alien Day", "#6FBF3F"),
            [CoverTheme.Shamrock] = ("St Patrick's Day", "#169B62"),
            [CoverTheme.Christmas] = ("Christmas", "#C8102E"),
            [CoverTheme.Lightsabers] = ("Star Wars Day", "#FFE81F"),
            [CoverTheme.Ghosts] = ("Ghostbusters Day", "#4CAF50"),
            [CoverTheme.Castle] = ("Back to Hogwarts", "#740001"),
            [CoverTheme.Bonfire] = ("Bonfire Night", "#FF6D00"),
            [CoverTheme.Pancakes] = ("Pancake Day", "#E0A030"),
            [CoverTheme.LunarNewYear] = ("Chinese New Year", "#C62828"),
            [CoverTheme.Sparkle] = ("Suggested", "#3A6EA5"),
            [CoverTheme.None] = ("A Much Longer Season Name", "#3A6EA5")
        };
        var (name, colour) = names[theme];

        var bytes = CoverService.Generate(posters, colour, name, "Suggested", wide, theme);

        Assert.NotNull(bytes);
        using var img = SKBitmap.Decode(bytes);
        Assert.Equal(wide ? 1280 : 1000, img.Width);

        // Set SP_COVER_OUT to a folder to look at the results.
        var outDir = Environment.GetEnvironmentVariable("SP_COVER_OUT");
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
            File.WriteAllBytes(Path.Combine(outDir, $"{theme}-{(wide ? "wide" : "square")}.jpg"), bytes!);
        }
    }

    [Fact]
    public void Every_default_season_has_a_cover()
    {
        // Renders each built-in season exactly as the server would (its name, colour and theme).
        // With SP_COVER_OUT set, also writes them out plus a season list for the preview page.
        var outDir = Environment.GetEnvironmentVariable("SP_COVER_OUT");
        var posters = FakePosters();
        var lines = new List<string>();
        foreach (var season in SeasonRule.Defaults())
        {
            var theme = CoverArt.ThemeFor(season.Theme, season.Name);
            foreach (var wide in new[] { false, true })
            {
                var bytes = CoverService.Generate(posters, season.Color, season.Name, "Suggested", wide, theme);
                Assert.NotNull(bytes);
                if (!string.IsNullOrEmpty(outDir))
                {
                    Directory.CreateDirectory(outDir);
                    File.WriteAllBytes(Path.Combine(outDir, $"season-{season.CoverKey}-{(wide ? "wide" : "square")}.jpg"), bytes!);
                }
            }

            var when = season.IsEasterBased
                ? $"easter{season.StartEasterOffset:+0;-0} to easter{season.EndEasterOffset:+0;-0}"
                : $"{season.StartDay}/{season.StartMonth} – {season.EndDay}/{season.EndMonth}";
            lines.Add($"{season.CoverKey}\t{season.Name}\t{theme}\t{when}");
        }

        if (!string.IsNullOrEmpty(outDir))
        {
            File.WriteAllLines(Path.Combine(outDir, "seasons.tsv"), lines);
        }
    }

    public static IEnumerable<object[]> AllScenes()
        => SeasonRule.Defaults()
            .Select(s => (Name: s.Name, Color: s.Color, Theme: CoverArt.ThemeFor(s.Theme, s.Name)))
            .Append((Name: "Winter Warmers", Color: "#4A7BB0", Theme: CoverTheme.Snow))
            .SelectMany(t => Enumerable.Range(1, CoverArt.Scenes(t.Theme).Length).Select(n => new object[] { t.Name, t.Color, t.Theme, n }));

    [Theory]
    [MemberData(nameof(AllScenes))]
    public void Every_scene_renders_at_both_sizes(string name, string colour, CoverTheme theme, int scene)
    {
        var posters = FakePosters();
        var outDir = Environment.GetEnvironmentVariable("SP_COVER_OUT");
        foreach (var wide in new[] { false, true })
        {
            var bytes = CoverService.Generate(posters, colour, name, "Suggested", wide, theme, new CoverStyle { Scene = scene });
            Assert.NotNull(bytes);
            if (!string.IsNullOrEmpty(outDir))
            {
                Directory.CreateDirectory(outDir);
                File.WriteAllBytes(Path.Combine(outDir, $"scene-{SeasonRule.Slug(name)}-{scene}-{(wide ? "wide" : "square")}.jpg"), bytes!);
            }
        }
    }

    [Fact]
    public void The_scene_changes_each_week_and_can_be_pinned()
    {
        Assert.Equal(new[] { 0, 1, 2, 3, 0 }, Enumerable.Range(0, 5).Select(week => CoverArt.SceneFor(CoverTheme.Halloween, 0, week)));
        Assert.Equal(2, CoverArt.SceneFor(CoverTheme.Halloween, 3, 0));
        Assert.Equal(0, CoverArt.SceneFor(CoverTheme.Lightsabers, 0, 3)); // one scene: always it

        var a = CoverService.Generate(Array.Empty<string>(), "#FF7518", "Halloween", "Suggested", false, CoverTheme.Halloween, week: 0);
        var b = CoverService.Generate(Array.Empty<string>(), "#FF7518", "Halloween", "Suggested", false, CoverTheme.Halloween, week: 1);
        var pinned = CoverService.Generate(Array.Empty<string>(), "#FF7518", "Halloween", "Suggested", false, CoverTheme.Halloween, new CoverStyle { Scene = 1 }, week: 1);
        Assert.NotEqual(a, b);
        Assert.Equal(a, pinned);
    }

    [Theory]
    [InlineData(false, 300, 300)]
    [InlineData(true, 384, 216)]
    public void Small_previews_are_drawn_at_a_fraction_of_the_size(bool wide, int w, int h)
    {
        var bytes = CoverService.Generate(FakePosters(), "#C8102E", "Christmas", "Suggested", wide, CoverTheme.Snow, scale: 0.3f);
        using var img = SKBitmap.Decode(bytes);
        Assert.Equal(w, img.Width);
        Assert.Equal(h, img.Height);
    }

    [Fact]
    public void Posters_decode_only_as_big_as_they_are_drawn()
    {
        var poster = FakePosters()[0]; // 400 x 600
        using (var small = CoverService.DecodeToFit(poster, 90, 100))
        {
            Assert.True(small!.Width < 400 && small.Width >= 90 * 0.9f && small.Height >= 100 * 0.9f);
        }

        using var full = CoverService.DecodeToFit(poster, 1000, 1000);
        Assert.Equal(400, full!.Width);
        Assert.Null(CoverService.DecodeToFit(Path.Combine(Path.GetTempPath(), "sp-no-such-poster.jpg"), 10, 10));
    }

    [Fact]
    public void Same_season_gives_the_same_decoration_layout()
    {
        var a = CoverService.Generate(Array.Empty<string>(), "#C8102E", "Christmas", "For You", false, CoverTheme.Snow);
        var b = CoverService.Generate(Array.Empty<string>(), "#C8102E", "Christmas", "For You", false, CoverTheme.Snow);
        Assert.Equal(a, b);
    }

    [Fact]
    public void Titles_use_the_bundled_noto_sans_font()
    {
        var typeface = CoverArt.TitleTypeface.Value;
        Assert.True(CoverArt.UsingBundledFont);
        Assert.Equal("Noto Sans", typeface.FamilyName);
        Assert.True(typeface.FontWeight >= 700);

        // It has the glyphs a season name needs, including apostrophes and accented letters.
        using var font = new SKFont(typeface, 40);
        Assert.All("Valentine's Noël Día", ch => Assert.True(ch == ' ' || font.GetGlyph(ch) != 0, $"missing glyph '{ch}'"));
    }

    [Fact]
    public void Old_saved_seasons_default_to_automatic_theme()
    {
        Assert.Equal("auto", new SeasonRule().Theme);
    }

    /// <summary>Stand-in posters: coloured panels with a big letter, like busy real posters behind the title.</summary>
    private static List<string> FakePosters()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sp-fake-posters");
        Directory.CreateDirectory(dir);
        var colours = new[] { "#2E4057", "#8D6A9F", "#D1495B", "#EDAE49", "#00798C", "#30638E", "#66A182", "#A23B72", "#3B1F2B", "#C73E1D" };
        var list = new List<string>();
        for (var i = 0; i < colours.Length; i++)
        {
            var path = Path.Combine(dir, $"p{i}.jpg");
            if (!File.Exists(path))
            {
                using var surface = SKSurface.Create(new SKImageInfo(400, 600));
                surface.Canvas.Clear(SKColor.Parse(colours[i]));
                using var paint = new SKPaint { Color = SKColors.White.WithAlpha(160), IsAntialias = true };
                using var font = new SKFont(SKTypeface.Default, 300);
                surface.Canvas.DrawText(((char)('A' + i)).ToString(), 200, 420, SKTextAlign.Center, font, paint);
                using var light = new SKPaint { Color = SKColors.White.WithAlpha(60) };
                surface.Canvas.DrawCircle(80 + (i * 20), 100, 60, light);
                using var snap = surface.Snapshot();
                using var data = snap.Encode(SKEncodedImageFormat.Jpeg, 85);
                File.WriteAllBytes(path, data.ToArray());
            }

            list.Add(path);
        }

        return list;
    }
}
