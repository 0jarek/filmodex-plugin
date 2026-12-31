using Jellyfin.Plugin.Filmodex.Catalog;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Filmodex.Links;

/// <summary>Trzy pętle: wysyłanie ulubionych, czekanie na prośby z portalu (do 45 sekund) i odtwarzanie stanu, który cofnął nasz zapis.</summary>
public sealed class FavoriteWorker(FavoriteEngine engine, IUserDataManager data, IHostApplicationLifetime lifetime, ILogger<FavoriteWorker> log) : BackgroundService
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(2);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        Safely(engine.Keep);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        data.UserDataSaved += OnSaved;
        try
        {
            var started = new TaskCompletionSource();
            await using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
            {
                await started.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
            }

            // Zatrzymanie serwera przerywa czekające żądanie od razu, zanim Jellyfin zacznie zamykać usługi.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
            await Task.WhenAll(
                LoopAsync(
                    async ct =>
                    {
                        await Task.Delay(Step, ct).ConfigureAwait(false);
                        await engine.TickAsync(ct).ConfigureAwait(false);
                    },
                    stop.Token),
                LoopAsync(engine.ListenAsync, stop.Token),
                LoopAsync(engine.RestoreAsync, stop.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested)
        {
        }
        finally
        {
            Safely(engine.RestoreNow);
            data.UserDataSaved -= OnSaved;
        }
    }

    private async Task LoopAsync(Func<CancellationToken, Task> step, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await step(ct).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Błąd pluginu nie może zatrzymać Jellyfina ani samej pętli.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                // Sam typ: komunikat może zawierać dane użytkownika albo ścieżkę.
                log.LogError("Favorites error: {Error}", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
            }
        }
    }

    private void OnSaved(object? sender, UserDataSaveEventArgs e)
    {
        if (e.Item is Movie or Series)
        {
            Safely(() => engine.Saved(e.UserId, e.Item.Id, e.SaveReason, e.UserData.IsFavorite, JellyfinFavoriteSource.Playback(e.UserData)));
        }
    }

    /// <summary>Jellyfin wywołuje nas w środku własnego zapisu, więc nasz błąd nie może do niego wrócić.</summary>
    private void Safely(Action action)
    {
        try
        {
            action();
        }
#pragma warning disable CA1031
        catch (Exception ex)
#pragma warning restore CA1031
        {
            log.LogError("Favorites error: {Error}", ex.GetType().Name);
        }
    }
}
