using Jellyfin.Extensions;
using Jellyfin.Plugin.Filmodex.Catalog;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Filmodex.Sync;

/// <summary>Łączy silnik z Jellyfinem: zbiera zdarzenia biblioteki i co kilka sekund uruchamia krok synchronizacji.</summary>
public sealed class SyncWorker(SyncEngine engine, ILibraryManager library, ITaskManager tasks, IHostApplicationLifetime lifetime, ILogger<SyncWorker> log) : BackgroundService
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        library.ItemAdded += OnChanged;
        library.ItemUpdated += OnChanged;
        library.ItemRemoved += OnChanged;
        engine.FullSyncRequested = tasks.QueueIfNotRunning<FullSyncTask>;
        try
        {
            // Najpierw niech Jellyfin w całości wstanie: biblioteki i zadania są gotowe dopiero wtedy.
            var started = new TaskCompletionSource();
            await using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
            {
                await started.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
            }

            await Task.Delay(Step, stoppingToken).ConfigureAwait(false);
            while (true)
            {
                try
                {
                    await engine.TickAsync(stoppingToken).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // Błąd pluginu nie może zatrzymać Jellyfina ani samej pętli.
                catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
                {
                    // Sam typ: komunikat może zawierać ścieżkę pliku.
                    log.LogError("Sync error: {Error}", ex.GetType().Name);
                    await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken).ConfigureAwait(false);
                }

                await engine.WaitForWorkAsync(Step, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            library.ItemAdded -= OnChanged;
            library.ItemUpdated -= OnChanged;
            library.ItemRemoved -= OnChanged;
        }
    }

    private void OnChanged(object? sender, ItemChangeEventArgs e)
    {
        switch (e.Item)
        {
            case Movie movie:
                engine.MarkDirty(movie.Id);
                break;
            case Episode episode:
                engine.MarkDirty(episode.Id, ItemTypes.Episode);
                break;
            case Series series:
                engine.MarkDirty(series.Id, ItemTypes.Series);
                break;
            case Season season when !season.SeriesId.IsEmpty():
                // Podmianę okładki serialu na dysku Jellyfin zgłasza tylko jako zmianę sezonu.
                engine.MarkDirty(season.SeriesId, ItemTypes.Series);
                break;
        }
    }
}

/// <summary>Skan nie zgłasza dodania ani usunięcia wersji pobocznych, więc po nim porównujemy całość.</summary>
public sealed class AfterLibraryScan(SyncEngine engine) : ILibraryPostScanTask
{
    public Task Run(IProgress<double> progress, CancellationToken cancellationToken)
    {
        engine.RequestFullDiff();
        return Task.CompletedTask;
    }
}

public sealed class FullSyncTask(SyncEngine engine, IHostApplicationLifetime lifetime, ServerLanguage language) : IScheduledTask
{
    public string Name => AppInfo.DisplayName + language.Pick(": full sync", ": pełna synchronizacja");

    public string Key => "FilmodexFullSync";

    public string Description => language.Pick(
        "Compares the list of movies and series from the selected libraries with the portal and sends the differences. An older portal gets the whole list.",
        "Porównuje z portalem listę filmów i seriali z wybranych bibliotek i wysyła różnice. Do starszego portalu wysyła całą listę.");

    public string Category => AppInfo.DisplayName;

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => engine.RunFullSyncAsync(progress, cancellationToken, () => lifetime.ApplicationStopping.IsCancellationRequested);

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks }];
}
