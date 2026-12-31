using System.Globalization;
using Jellyfin.Data.Events.Users;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Filmodex.Links;

/// <summary>Łączy historię z Jellyfinem. Osobna pętla, żeby długa synchronizacja biblioteki jej nie wstrzymywała.</summary>
public sealed class LinkWorker(LinkEngine engine, LinkSessions pageSessions, IUserDataManager data, ISessionManager sessions, IHostApplicationLifetime lifetime, ILogger<LinkWorker> log)
    : BackgroundService
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(2);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        Safely(engine.KeepCleared);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        data.UserDataSaved += OnSaved;
        sessions.PlaybackStopped += OnStopped;
        try
        {
            var started = new TaskCompletionSource();
            await using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
            {
                await started.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
            }

            while (true)
            {
                await Task.Delay(Step, stoppingToken).ConfigureAwait(false);
                try
                {
                    await pageSessions.CloseOldAsync().ConfigureAwait(false);
                    await engine.TickAsync(stoppingToken).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // Błąd pluginu nie może zatrzymać Jellyfina ani samej pętli.
                catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
                {
                    // Sam typ: komunikat może zawierać dane użytkownika albo ścieżkę.
                    log.LogError("Błąd historii oglądania: {Error}", ex.GetType().Name);
                    await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            data.UserDataSaved -= OnSaved;
            sessions.PlaybackStopped -= OnStopped;
        }
    }

    private void OnSaved(object? sender, UserDataSaveEventArgs e)
    {
        if (e.Item is Movie or Episode)
        {
            Safely(() => engine.Saved(e.UserId, e.Item.Id, e.SaveReason, e.UserData.Played, e.UserData.PlaybackPositionTicks));
        }
    }

    private void OnStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (!e.PlayedToCompletion || e.Item is not (Movie or Episode))
        {
            return;
        }

        // Item to zawsze wersja główna; odtwarzany plik wskazuje MediaSourceId.
        var version = Guid.TryParse(e.MediaSourceId, CultureInfo.InvariantCulture, out var id) ? id : e.Item.Id;
        Safely(() => e.Users.ForEach(u => engine.Completed(u.Id, version)));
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
            log.LogError("Błąd historii oglądania: {Error}", ex.GetType().Name);
        }
    }
}

public sealed class UserDeletedConsumer(LinkEngine engine) : IEventConsumer<UserDeletedEventArgs>
{
    public Task OnEvent(UserDeletedEventArgs eventArgs)
    {
        engine.UserDeleted(eventArgs.Argument.Id);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Sesje, które strona łączenia zakłada przez Szybkie połączenie. Strona zamyka je sama, a to jest zabezpieczenie na wypadek
/// zamkniętej karty: Jellyfin tworzy sesję już w chwili zatwierdzenia kodu na drugim urządzeniu.
/// </summary>
public sealed class LinkSessions(ISessionManager sessions, IDeviceManager devices)
{
    /// <summary>Początek identyfikatora urządzenia nadawanego przez polacz.js.</summary>
    public const string DevicePrefix = "filmodex-polacz-";

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private long _next;

    public async Task CloseOldAsync()
    {
        if (Environment.TickCount64 < _next)
        {
            return;
        }

        _next = Environment.TickCount64 + (long)Interval.TotalMilliseconds;
        foreach (var device in devices.GetDevices(new()).Items.Where(d => d.DeviceId.StartsWith(DevicePrefix, StringComparison.Ordinal) && d.DateCreated < DateTime.UtcNow - Limit).ToList())
        {
            await sessions.Logout(device).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Zamyka sesję od razu po wydaniu kodu, ale tylko tę założoną przez stronę łączenia.
    /// Rozstrzyga urządzenie zapisane przy sesji, a nie nagłówek: inaczej strona wylogowałaby kogoś z Jellyfina.
    /// </summary>
    public async Task CloseAsync(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return;
        }

        foreach (var device in devices.GetDevices(new() { AccessToken = token }).Items.Where(d => d.DeviceId.StartsWith(DevicePrefix, StringComparison.Ordinal)).ToList())
        {
            await sessions.Logout(device).ConfigureAwait(false);
        }
    }
}
