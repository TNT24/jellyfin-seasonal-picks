using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SeasonalPicks.Services;

/// <summary>
/// Swaps a pick out as soon as its user finishes it (or marks it played), so the For You playlist on the TV
/// doesn't keep offering a film that was just watched. Does the same for the Editor's Choice collection, where
/// finishing an episode swaps out its show.
/// </summary>
public class WatchedListener : IHostedService
{
    private readonly IUserDataManager _userData;
    private readonly IUserManager _users;
    private readonly PicksService _picks;
    private readonly EditorsChoiceService _editorsChoice;
    private readonly ILogger<WatchedListener> _logger;
    private readonly CancellationTokenSource _stopping = new();

    public WatchedListener(IUserDataManager userData, IUserManager users, PicksService picks, EditorsChoiceService editorsChoice, ILogger<WatchedListener> logger)
    {
        _userData = userData;
        _users = users;
        _picks = picks;
        _editorsChoice = editorsChoice;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _userData.UserDataSaved += OnUserDataSaved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _userData.UserDataSaved -= OnUserDataSaved;
        _stopping.Cancel();
        return Task.CompletedTask;
    }

    /// <summary>Only a finished playback or a manual "mark played" on a movie counts (not progress or imports).</summary>
    public static bool IsWatchedEvent(UserDataSaveReason reason, bool played, object? item)
        => item is Movie && IsFinished(reason, played);

    /// <summary>For the Editor's Choice collection, which also holds shows: a finished movie or episode.</summary>
    public static bool IsEditorsChoiceEvent(UserDataSaveReason reason, bool played, object? item)
        => item is Movie or Episode && IsFinished(reason, played);

    private static bool IsFinished(UserDataSaveReason reason, bool played)
        => played && reason is UserDataSaveReason.PlaybackFinished or UserDataSaveReason.TogglePlayed;

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        var cfg = Plugin.Instance?.Configuration;
        var played = e.UserData?.Played == true;
        var forPicks = cfg?.ReplaceWatchedPicks == true && IsWatchedEvent(e.SaveReason, played, e.Item);
        var forEditorsChoice = cfg?.EnableEditorsChoice == true && IsEditorsChoiceEvent(e.SaveReason, played, e.Item);
        if ((!forPicks && !forEditorsChoice) || _users.GetUserById(e.UserId) is not { } user)
        {
            return;
        }

        var item = e.Item;

        // Off the event thread: rebuilding picks reads the whole library.
        _ = Task.Run(
            async () =>
            {
                try
                {
                    if (forPicks)
                    {
                        await _picks.ReplaceWatchedAsync(user, item, _stopping.Token).ConfigureAwait(false);
                    }

                    if (forEditorsChoice)
                    {
                        await _editorsChoice.ReplaceWatchedAsync(user, item, _stopping.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "SeasonalPicks: could not replace watched pick {Title} for {User}", item.Name, user.Username);
                }
            },
            _stopping.Token);
    }
}
