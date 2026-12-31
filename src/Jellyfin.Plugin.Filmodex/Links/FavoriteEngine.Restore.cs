using Jellyfin.Plugin.Filmodex.Catalog;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Filmodex.Links;

/// <summary>
/// Jellyfin zapisuje cały wiersz, więc nasz zapis ulubionego może cofnąć równoczesny zapis odtwarzacza albo tej osoby.
/// Zwykle naprawia to następna próba prośby. Tu trafia to, co zostało po ostatniej.
/// </summary>
public sealed partial class FavoriteEngine
{
    private const int RestoreTries = 5;

    /// <summary>Jeden krok osobnej pętli, żeby ani prośby, ani wysyłanie na nią nie czekały.</summary>
    public async Task RestoreAsync(CancellationToken ct)
    {
        await Task.Delay(_options.Settle, ct).ConfigureAwait(false);
        Restore(stopping: false);
    }

    /// <summary>Przy zamykaniu Jellyfina: od razu, bo pamięć o cofniętym stanie zaraz zniknie. Drugi krok sprawdza pierwszy.</summary>
    public void RestoreNow()
    {
        Restore(stopping: true);
        Restore(stopping: true);
    }

    private void Restore(bool stopping)
    {
        List<OpenWrite> waiting;
        lock (_lock)
        {
            waiting = [.. _open.Values.Where(o => !o.Busy && (stopping || o.WrittenAt + _options.Settle <= Now))];
        }

        foreach (var open in waiting)
        {
            // Prośba z portalu mogłaby pisać ten sam wiersz w tej samej chwili.
            lock (_writes)
            {
                RestoreOne(open);
            }
        }
    }

    private void RestoreOne(OpenWrite open)
    {
        PlaybackState? foreign, ours;
        bool? favorite;
        bool unmarked;
        lock (_lock)
        {
            if (open.Busy)
            {
                return;
            }

            (foreign, ours, favorite, unmarked) = (open.Foreign, open.Ours, open.UserFavorite, open.Unmarked);
        }

        FavoriteState? state = null;
        var read = false;
        try
        {
            state = _links.Linked.ContainsKey(open.UserId) ? _source.Read(open.UserId, [open.Id]) is [var found, ..] ? found : null : null;
            read = true;
        }
#pragma warning disable CA1031 // Zajęta baza Jellyfina to nieudana próba.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.LogWarning("Could not read a favorite: {Error}", ex.GetType().Name);
        }

        bool lost;
        lock (_lock)
        {
            if (open.Busy || !ReferenceEquals(foreign, open.Foreign) || favorite != open.UserFavorite)
            {
                // Przyszło coś nowszego niż ten odczyt. Następny krok sprawdzi od nowa.
                return;
            }

            lost = state is not null && open.Lost(state.Playback);
            favorite = state?.Favorite == favorite ? null : favorite;
            if (read && (state is null || (!lost && favorite is null)))
            {
                if (state is not null && open.Tries > 0)
                {
                    _log.LogInformation("Restored the playback state that was saved at the same moment as a favorite");
                }

                _open.Remove((open.UserId, open.Id));
                return;
            }

            if (open.Tries++ >= RestoreTries)
            {
                _log.LogWarning("Could not restore the playback state that was saved at the same moment as a favorite, attempts: {Tries}", RestoreTries);
                _open.Remove((open.UserId, open.Id));
                return;
            }
        }

        if (read)
        {
            Write(open.UserId, open.Id, favorite, lost ? foreign : null, ours, unmarked);
        }
    }
}
