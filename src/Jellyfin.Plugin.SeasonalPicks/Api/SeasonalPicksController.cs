using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.SeasonalPicks.Configuration;
using Jellyfin.Plugin.SeasonalPicks.Services;
using Jellyfin.Plugin.SeasonalPicks.Tasks;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SeasonalPicks.Api;

[ApiController]
[Route("SeasonalPicks")]
public class SeasonalPicksController : ControllerBase
{
    // Jellyfin.Api's InternalClaimTypes.UserId (that assembly isn't referenced by plugins).
    private const string UserIdClaim = "Jellyfin-UserId";

    private readonly PicksService _picks;
    private readonly IUserManager _users;
    private readonly ILibraryManager _library;
    private readonly CoverService _covers;

    public SeasonalPicksController(PicksService picks, IUserManager users, ILibraryManager library, CoverService covers)
    {
        _picks = picks;
        _users = users;
        _library = library;
        _covers = covers;
    }

    /// <summary>The calling user's current picks. Generates them on first use.</summary>
    [HttpGet("Picks")]
    [Authorize]
    public async Task<ActionResult<PicksResponse>> GetPicks(CancellationToken ct)
    {
        var user = CurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        var state = _picks.GetState(user.Id);
        if (state.GeneratedAt is null || state.Picks.Count == 0)
        {
            state = await _picks.RefreshUserAsync(user, WritesPlaylist(user), ct).ConfigureAwait(false);
        }

        return ToResponse(state, user);
    }

    /// <summary>Reroll the calling user's picks now.</summary>
    [HttpPost("Refresh")]
    [Authorize]
    public async Task<ActionResult<PicksResponse>> Refresh(CancellationToken ct)
    {
        var user = CurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        return ToResponse(await _picks.RefreshUserAsync(user, WritesPlaylist(user), ct).ConfigureAwait(false), user);
    }

    /// <summary>Swap one pick out: "not now" (30 days) or forever.</summary>
    [HttpPost("Picks/{itemId}/Swap")]
    [Authorize]
    public async Task<ActionResult<PicksResponse>> Swap([FromRoute] Guid itemId, [FromQuery] bool forever, CancellationToken ct)
    {
        var user = CurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        return ToResponse(await _picks.SwapAsync(user, itemId, forever, ct).ConfigureAwait(false), user);
    }

    /// <summary>Bring back everything the calling user hid or snoozed.</summary>
    [HttpPost("Unhide")]
    [Authorize]
    public async Task<ActionResult> Unhide(CancellationToken ct)
    {
        var user = CurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        await _picks.UnhideAllAsync(user, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// The Editor's Choice list and why each title is in it, for banner plugins (e.g. Seasonal Picks Banner) to label
    /// their slides. Any signed-in user; only titles the caller may see, in the collection's order. 404 when it's off.
    /// Reads the saved list, so it's quick and never triggers a refresh.
    /// </summary>
    [HttpGet("EditorsChoice")]
    [Authorize]
    public ActionResult<EditorsChoiceResponse> GetEditorsChoice([FromServices] EditorsChoiceService editorsChoice)
    {
        var user = CurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null || !cfg.EnableEditorsChoice)
        {
            return NotFound();
        }

        var state = editorsChoice.Current();
        var visible = EditorsChoiceService.VisibleTo(state.Picks, _library.GetItemById, item => item.IsVisible(user));
        return new EditorsChoiceResponse
        {
            CollectionId = state.CollectionId?.ToString("N"),
            Name = EditorsChoiceService.CollectionName(cfg),
            GeneratedAt = state.GeneratedAt,
            ActiveSeasons = state.ActiveSeasons.ToArray(),
            Items = visible.Select(x => EditorsChoiceItemDto.From(x.Item, x.Pick)).ToArray()
        };
    }

    /// <summary>
    /// Admin: start the "Refresh Seasonal Picks" scheduled task and return without waiting for it. If it's already
    /// running, it runs again afterwards, so settings saved in the meantime are used.
    /// </summary>
    [HttpPost("RefreshAll")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult RefreshAll([FromServices] ITaskManager tasks)
    {
        tasks.QueueScheduledTask<RefreshPicksTask>();
        return Accepted();
    }

    /// <summary>Admin: send a test message to the saved Discord webhook.</summary>
    [HttpPost("TestDiscord")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<object>> TestDiscord([FromServices] DiscordService discord, CancellationToken ct)
    {
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (string.IsNullOrWhiteSpace(cfg.DiscordWebhookUrl))
        {
            return new { ok = false, message = "Enter a Discord webhook URL first." };
        }

        try
        {
            await discord.TestAsync(cfg, ct).ConfigureAwait(false);
            return new { ok = true, message = "Sent. Check your Discord channel." };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { ok = false, message = ex.Message };
        }
    }

    /// <summary>
    /// Admin: dry run for one user. The body may hold unsaved settings from the config page (same shape as the
    /// plugin configuration); empty = the saved settings. Nothing is written.
    /// </summary>
    [HttpPost("Preview")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult<PreviewResponse>> Preview([FromQuery] Guid userId, [FromServices] EditorsChoiceService editorsChoice)
    {
        var user = _users.GetUserById(userId);
        if (user is null)
        {
            return NotFound();
        }

        PluginConfiguration? cfg = null;
        using (var reader = new StreamReader(Request.Body))
        {
            var body = await reader.ReadToEndAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    cfg = JsonSerializer.Deserialize<PluginConfiguration>(body, PreviewJson);
                }
                catch (JsonException ex)
                {
                    return BadRequest("Settings could not be read: " + ex.Message);
                }
            }
        }

        cfg ??= Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var result = _picks.Preview(user, cfg);
        return new PreviewResponse
        {
            User = user.Username,
            ActiveSeasons = result.ActiveSeasons.ToArray(),
            UnwatchedCandidates = result.UnwatchedCandidates,
            RediscoverCandidates = result.RediscoverCandidates,
            SeasonalCandidates = result.SeasonalCandidates,
            Picks = ToDtos(result.Picks),
            SeasonPlaylists = result.SeasonPicks
                .Select(kv => new SeasonPreviewDto { Name = PicksService.SeasonPlaylistName(cfg, kv.Key), Picks = ToDtos(kv.Value) })
                .ToArray(),
            EditorsChoice = cfg.EnableEditorsChoice
                ? new SeasonPreviewDto { Name = EditorsChoiceService.CollectionName(cfg), Picks = ToDtos(editorsChoice.Preview(cfg)) }
                : null
        };
    }

    private static readonly JsonSerializerOptions PreviewJson = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    /// <summary>Admin: upload a cover for a season key (or "default"), as base64 JSON like Jellyfin's own image upload.</summary>
    [HttpPost("Covers/{key}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult UploadCover([FromRoute] string key, [FromBody] CoverUpload upload)
    {
        if (!CoverService.IsValidKey(key) || DecodeUpload(upload) is not { } bytes)
        {
            return BadRequest();
        }

        _covers.SaveUpload(key, bytes, upload.MimeType ?? "image/jpeg");
        return NoContent();
    }

    /// <summary>Admin: upload a picture to go behind a season's generated cover (decorations and title are drawn over it).</summary>
    [HttpPost("Covers/{key}/Background")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult UploadBackground([FromRoute] string key, [FromBody] CoverUpload upload)
    {
        if (!CoverService.IsValidKey(key) || DecodeUpload(upload) is not { } bytes)
        {
            return BadRequest();
        }

        _covers.SaveBackground(key, bytes, upload.MimeType ?? "image/jpeg");
        return NoContent();
    }

    [HttpDelete("Covers/{key}/Background")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult DeleteBackground([FromRoute] string key)
    {
        if (!CoverService.IsValidKey(key))
        {
            return BadRequest();
        }

        _covers.DeleteBackground(key);
        return NoContent();
    }

    /// <summary>Admin: a season was renamed, so move its uploaded cover and background picture to the new name.</summary>
    [HttpPost("Covers/{key}/Rename")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult RenameCover([FromRoute] string key, [FromQuery] string to)
    {
        if (!CoverService.IsValidKey(key) || string.IsNullOrEmpty(to) || !CoverService.IsValidKey(to) || key == CoverService.DefaultKey || to == CoverService.DefaultKey)
        {
            return BadRequest();
        }

        if (key != to)
        {
            _covers.RenameKey(key, to);
        }

        return NoContent();
    }

    /// <summary>Small previews on the settings page show at about 120px, so 300px (or 384 wide) is plenty, even on hi-dpi screens.</summary>
    private const float SmallPreviewScale = 0.3f;

    /// <summary>
    /// Admin: draw a cover design as it stands on the settings page (saved or not), using the admin's own picks as posters.
    /// With useUpload, a finished uploaded cover is returned instead when there is one. Header X-SP-Source says which.
    /// With small, a 0.3-size picture for the page's small previews.
    /// </summary>
    [HttpPost("Covers/Render")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public async Task<ActionResult> RenderCover([FromQuery] bool wide, [FromQuery] bool useUpload, [FromQuery] bool small = false)
    {
        var user = CurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        CoverRenderRequest? req;
        using (var reader = new StreamReader(Request.Body))
        {
            try
            {
                req = JsonSerializer.Deserialize<CoverRenderRequest>(await reader.ReadToEndAsync().ConfigureAwait(false), PreviewJson);
            }
            catch (JsonException ex)
            {
                return BadRequest("Design could not be read: " + ex.Message);
            }
        }

        if (req is null || !CoverService.IsValidKey(req.Key ?? string.Empty))
        {
            return BadRequest();
        }

        Response.Headers.CacheControl = "no-cache";
        if (useUpload && _covers.FindUploaded(req.Key!) is { } uploaded)
        {
            Response.Headers["X-SP-Source"] = "upload";
            return PhysicalFile(uploaded, CoverService.MimeFor(uploaded));
        }

        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var label = string.IsNullOrWhiteSpace(req.Label)
            ? string.IsNullOrWhiteSpace(cfg.PlaylistName) ? PluginConfiguration.DefaultName : cfg.PlaylistName.Trim()
            : req.Label.Trim();
        var ids = _picks.GetState(user.Id).Picks.Select(p => p.ItemId).ToList();
        try
        {
            var name = string.IsNullOrWhiteSpace(req.Name) ? null : req.Name.Trim();

            // The scene this week, going by the saved season's dates (a season that isn't saved yet shows its first).
            var week = name is null ? 0 : cfg.Seasons.FirstOrDefault(s => s.CoverKey == req.Key)?.WeekOfSeason(DateTime.Now) ?? 0;
            var bytes = _covers.Design(ids, req.Key!, name, req.Color ?? cfg.DefaultCoverColor, req.Theme, req.Cover, label, wide, week, small ? SmallPreviewScale : 1f);
            if (bytes is null)
            {
                return NotFound();
            }

            var theme = CoverService.ThemeOf(name, req.Theme, label);
            Response.Headers["X-SP-Source"] = "design";
            Response.Headers["X-SP-Scenes"] = string.Join('|', CoverArt.Scenes(theme));
            Response.Headers["X-SP-Scene"] = CoverArt.SceneFor(theme, 0, week).ToString(CultureInfo.InvariantCulture);
            return File(bytes, "image/jpeg");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Problem("Cover generation failed: " + ex.Message);
        }
    }

    private static byte[]? DecodeUpload(CoverUpload upload)
    {
        if (string.IsNullOrEmpty(upload.Data))
        {
            return null;
        }

        try
        {
            var data = upload.Data;
            var comma = data.IndexOf(',', StringComparison.Ordinal);
            return Convert.FromBase64String(data.StartsWith("data:", StringComparison.Ordinal) && comma > 0 ? data[(comma + 1)..] : data);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    [HttpDelete("Covers/{key}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult DeleteCover([FromRoute] string key)
    {
        if (!CoverService.IsValidKey(key))
        {
            return BadRequest();
        }

        _covers.DeleteUpload(key);
        return NoContent();
    }

    /// <summary>Admin: the cover that would be used for a season, built from the admin's own current picks.</summary>
    [HttpGet("Covers/{key}/Preview")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult PreviewCover([FromRoute] string key, [FromQuery] bool wide)
    {
        var cfg = Plugin.Instance?.Configuration;
        var user = CurrentUser();
        if (cfg is null || user is null || !CoverService.IsValidKey(key))
        {
            return BadRequest();
        }

        var season = cfg.Seasons.FirstOrDefault(s => s.CoverKey == key);
        var title = string.IsNullOrWhiteSpace(cfg.PlaylistName) ? PluginConfiguration.DefaultName : cfg.PlaylistName.Trim();
        var ids = _picks.GetState(user.Id).Picks.Select(p => p.ItemId).ToList();
        var cover = _covers.Resolve(cfg, season, title, ids, wide);
        if (cover is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-cache";
        return File(cover.Value.Data, cover.Value.MimeType);
    }

    /// <summary>Admin: the changelog (CHANGELOG.md, built into the plugin) for the settings page's "What's new".</summary>
    [HttpGet("Changelog")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Produces("text/markdown")]
    public ActionResult Changelog()
    {
        var stream = typeof(Plugin).Assembly.GetManifestResourceStream($"{typeof(Plugin).Namespace}.CHANGELOG.md");
        if (stream is null)
        {
            return NotFound();
        }

        using var reader = new StreamReader(stream);
        return Content(reader.ReadToEnd(), "text/markdown; charset=utf-8");
    }

    /// <summary>The web client script (loaded by index.html via File Transformation).</summary>
    [HttpGet("ClientScript")]
    [AllowAnonymous]
    [Produces("application/javascript")]
    public ActionResult ClientScript()
    {
        var cfg = Plugin.Instance?.Configuration;
        var stream = typeof(Plugin).Assembly.GetManifestResourceStream($"{typeof(Plugin).Namespace}.Web.forYou.js");
        if (stream is null)
        {
            return NotFound();
        }

        using var reader = new StreamReader(stream);
        var js = reader.ReadToEnd()
            .Replace("__SP_HOME_ROW__", cfg?.EnableHomeRow == false ? "false" : "true", StringComparison.Ordinal)
            .Replace("__SP_HOME_POS__", Math.Max(-1, cfg?.HomeRowPosition ?? 0).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("__SP_HOME_THUMB__", string.Equals(cfg?.HomeRowCardStyle, "Thumb", StringComparison.OrdinalIgnoreCase) ? "true" : "false", StringComparison.Ordinal)
            .Replace("__SP_DATE_LOCALE__", cfg?.UsDates == true ? "en-US" : "en-GB", StringComparison.Ordinal)
            .Replace("__SP_ENABLED__", cfg?.EnableWebScreen == false ? "false" : "true", StringComparison.Ordinal)
            .Replace("__SP_TITLE__", JsonSerializer.Serialize(string.IsNullOrWhiteSpace(cfg?.PlaylistName) ? PluginConfiguration.DefaultName : cfg.PlaylistName.Trim()), StringComparison.Ordinal);

        Response.Headers.CacheControl = "no-cache";
        return Content(js, "application/javascript");
    }

    private User? CurrentUser()
    {
        var claim = HttpContext.User.FindFirst(UserIdClaim)?.Value;
        return Guid.TryParse(claim, out var id) ? _users.GetUserById(id) : null;
    }

    private bool WritesPlaylist(User user) => (Plugin.Instance?.Configuration.EnablePlaylists ?? true) && _picks.IsEnabledFor(user);

    private PicksResponse ToResponse(UserPickState state, User user)
    {
        return new PicksResponse
        {
            GeneratedAt = state.GeneratedAt,
            ActiveSeasons = state.ActiveSeasons.ToArray(),
            ActiveSeasonColors = state.ActiveSeasons
                .Select(n => Plugin.Instance?.Configuration.Seasons.FirstOrDefault(s => s.Name == n)?.Color ?? "#3A6EA5")
                .ToArray(),
            PlaylistId = state.PlaylistId?.ToString("N"),
            HiddenCount = state.Hidden.Count + state.Snoozed.Count,
            Picks = ToDtos(state.Picks, user)
        };
    }

    /// <summary>With a user, leaves out saved picks that user may no longer see.</summary>
    private PickDto[] ToDtos(IEnumerable<PickEntry> entries, User? user = null)
    {
        return entries
            .Select(p => (p, item: _library.GetItemById(p.ItemId)))
            .Where(x => x.item is not null && (user is null || x.item.IsVisible(user)))
            .Select(x => new PickDto
            {
                Id = x.item!.Id.ToString("N"),
                Name = x.item.Name,
                Year = x.item.ProductionYear,
                Rating = x.item.CommunityRating,
                OfficialRating = x.item.OfficialRating,
                RuntimeMinutes = x.item.RunTimeTicks is long t ? (int)(t / TimeSpan.TicksPerMinute) : null,
                Overview = x.item.Overview,
                Genres = x.item.Genres,
                Kind = x.p.Kind.ToString(),
                IsShow = x.item is MediaBrowser.Controller.Entities.TV.Series,
                Reason = x.p.Reason
            })
            .ToArray();
    }
}

public class PreviewResponse
{
    [JsonPropertyName("user")]
    public string User { get; set; } = string.Empty;

    [JsonPropertyName("activeSeasons")]
    public string[] ActiveSeasons { get; set; } = Array.Empty<string>();

    [JsonPropertyName("unwatchedCandidates")]
    public int UnwatchedCandidates { get; set; }

    [JsonPropertyName("rediscoverCandidates")]
    public int RediscoverCandidates { get; set; }

    [JsonPropertyName("seasonalCandidates")]
    public int SeasonalCandidates { get; set; }

    [JsonPropertyName("picks")]
    public PickDto[] Picks { get; set; } = Array.Empty<PickDto>();

    [JsonPropertyName("seasonPlaylists")]
    public SeasonPreviewDto[] SeasonPlaylists { get; set; } = Array.Empty<SeasonPreviewDto>();

    /// <summary>The Editor's Choice collection (the same for every user). Null when it's off.</summary>
    [JsonPropertyName("editorsChoice")]
    public SeasonPreviewDto? EditorsChoice { get; set; }
}

public class SeasonPreviewDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("picks")]
    public PickDto[] Picks { get; set; } = Array.Empty<PickDto>();
}

public class PicksResponse
{
    [JsonPropertyName("generatedAt")]
    public DateTime? GeneratedAt { get; set; }

    [JsonPropertyName("activeSeasons")]
    public string[] ActiveSeasons { get; set; } = Array.Empty<string>();

    [JsonPropertyName("activeSeasonColors")]
    public string[] ActiveSeasonColors { get; set; } = Array.Empty<string>();

    [JsonPropertyName("playlistId")]
    public string? PlaylistId { get; set; }

    [JsonPropertyName("hiddenCount")]
    public int HiddenCount { get; set; }

    [JsonPropertyName("picks")]
    public PickDto[] Picks { get; set; } = Array.Empty<PickDto>();
}

public class PickDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("year")]
    public int? Year { get; set; }

    [JsonPropertyName("rating")]
    public float? Rating { get; set; }

    [JsonPropertyName("officialRating")]
    public string? OfficialRating { get; set; }

    [JsonPropertyName("runtimeMinutes")]
    public int? RuntimeMinutes { get; set; }

    [JsonPropertyName("overview")]
    public string? Overview { get; set; }

    [JsonPropertyName("genres")]
    public string[] Genres { get; set; } = Array.Empty<string>();

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("isShow")]
    public bool IsShow { get; set; }

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;
}

/// <summary>GET /SeasonalPicks/EditorsChoice: the list a banner plugin reads.</summary>
public class EditorsChoiceResponse
{
    /// <summary>The collection's id (N format). Null before the first refresh.</summary>
    [JsonPropertyName("collectionId")]
    public string? CollectionId { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("generatedAt")]
    public DateTime? GeneratedAt { get; set; }

    /// <summary>The seasons on when the list was drawn, e.g. "Christmas".</summary>
    [JsonPropertyName("activeSeasons")]
    public string[] ActiveSeasons { get; set; } = Array.Empty<string>();

    [JsonPropertyName("items")]
    public EditorsChoiceItemDto[] Items { get; set; } = Array.Empty<EditorsChoiceItemDto>();
}

public class EditorsChoiceItemDto
{
    /// <summary>Item id, N format.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("year")]
    public int? Year { get; set; }

    [JsonPropertyName("isShow")]
    public bool IsShow { get; set; }

    /// <summary>The kind's name, not its number: Seasonal, Unwatched, NewRelease or NewSeason.</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    /// <summary>e.g. "New season: Season 3 (2026)".</summary>
    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;

    public static EditorsChoiceItemDto From(MediaBrowser.Controller.Entities.BaseItem item, PickEntry pick) => new()
    {
        Id = item.Id.ToString("N"),
        Name = item.Name,
        Year = item.ProductionYear,
        IsShow = item is MediaBrowser.Controller.Entities.TV.Series,
        Kind = pick.Kind.ToString(),
        Reason = pick.Reason
    };
}

/// <summary>A cover design from the settings page. Name empty = the out-of-season cover.</summary>
public class CoverRenderRequest
{
    /// <summary>Upload key: the season's name slug, or "default".</summary>
    public string? Key { get; set; }

    public string? Name { get; set; }

    public string? Color { get; set; }

    public string? Theme { get; set; }

    /// <summary>The playlist name to show as the label; empty = the saved one.</summary>
    public string? Label { get; set; }

    public CoverStyle? Cover { get; set; }
}

public class CoverUpload
{
    public string? MimeType { get; set; }

    /// <summary>Base64 image, optionally as a data: URL.</summary>
    public string Data { get; set; } = string.Empty;
}
