using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Filmodex.Sync;

/// <summary>
/// Seriale i odcinki. Zdarzenie dotyczące odcinka czyta z Jellyfina tylko ten odcinek i jego serial.
/// Porównanie całości czyta listy, a szczegóły tylko tych odcinków, które Jellyfin zapisał od ostatniej wysyłki.
/// </summary>
public sealed partial class SyncEngine
{
    // Seriale, których folderu nie da się odczytać, choć brakuje w nich znanych odcinków.
    private readonly Dictionary<Guid, (string Title, string? Folder)> _blockedSeries = [];
    private Dictionary<string, LibraryStats> _stats = [];

    private async Task CollectAllShowsAsync(Dictionary<string, ActiveLibrary> byKey, HashSet<string>? forced, ScanResult result, CancellationToken ct)
    {
        _blockedSeries.Clear();
        if (!byKey.Values.Any(l => l.Shows))
        {
            return;
        }

        var known = State.Copies.Where(c => c.Value.Type == ItemTypes.Episode).ToLookup(c => c.Value.SeriesCopyId!, c => c.Key);
        var bySeries = _catalog.ListEpisodes().ToLookup(e => e.SeriesId);
        foreach (var series in _catalog.ListSeries())
        {
            ct.ThrowIfCancellationRequested();
            result.AllVersions.Add(series.Id);
            var libraries = ShowLibraries(series, byKey);
            if (libraries.Count == 0)
            {
                continue;
            }

            List<EpisodeRef> episodes = [.. bySeries[series.Id]];
            foreach (var library in libraries)
            {
                var copyId = _store.CopyId(library.LibraryId, series.Id);
                await CollectSeriesAsync(series, copyId, library, episodes, [.. known[copyId]], always: true, null, forced, result, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task CollectChangedShowsAsync(Dictionary<string, ActiveLibrary> byKey, Scope scope, HashSet<string>? forced, ScanResult result, CancellationToken ct)
    {
        var shows = State.Copies.Where(c => c.Value.Type is not null).ToList();
        result.Present.UnionWith(shows.Select(c => c.Key));
        if (scope.Series.Count + scope.Episodes.Count == 0)
        {
            return;
        }

        // Zdarzenie o usuniętym odcinku nie mówi już, z jakiego był serialu. Wiemy to z zapamiętanych kopii.
        var found = scope.Episodes.Select(_catalog.FindEpisode).OfType<EpisodeRef>().ToLookup(e => e.SeriesId);
        var seriesIds = scope.Series.Concat(found.Select(g => g.Key))
            .Concat(shows.Where(c => scope.Episodes.Contains(c.Value.VersionId)).Select(c => State.Copies.GetValueOrDefault(c.Value.SeriesCopyId ?? string.Empty)?.VersionId).OfType<Guid>())
            .ToHashSet();
        var bySeries = shows.Where(c => c.Value.Type == ItemTypes.Episode).ToLookup(c => c.Value.SeriesCopyId!);
        var seriesCopies = shows.Where(c => c.Value.Type == ItemTypes.Series).ToLookup(c => c.Value.VersionId);
        foreach (var id in seriesIds)
        {
            ct.ThrowIfCancellationRequested();
            var series = _catalog.FindSeries(id);
            var libraries = series is null ? [] : ShowLibraries(series, byKey);

            // Serialu nie ma już w Jellyfinie albo w tej bibliotece: znika z odcinkami.
            foreach (var (copyId, _) in seriesCopies[id].Where(c => libraries.All(l => l.LibraryId != c.Value.LibraryId)))
            {
                result.Present.Remove(copyId);
                result.Present.ExceptWith(bySeries[copyId].Select(e => e.Key));
            }

            foreach (var library in libraries)
            {
                var copyId = _store.CopyId(library.LibraryId, id);
                var changed = bySeries[copyId].Where(e => scope.Episodes.Contains(e.Value.VersionId)).Select(e => e.Key).ToHashSet();
                result.Present.ExceptWith(changed);
                result.Present.Remove(copyId);
                var remaining = bySeries[copyId].Any(e => !changed.Contains(e.Key));
                await CollectSeriesAsync(series!, copyId, library, [.. found[id]], changed, scope.Series.Contains(id), remaining, forced, result, ct).ConfigureAwait(false);
            }
        }
    }

    /// <param name="episodes">Odcinki do sprawdzenia: wszystkie albo tylko te ze zdarzeń.</param>
    /// <param name="known">Kopie, które portal zna i które powinny być wśród <paramref name="episodes"/>.</param>
    /// <param name="always">Czy przeczytać sam serial, choć żaden odcinek się nie zmienił.</param>
    /// <param name="forced">Kopie do odczytania mimo braku zmian. Null: wszystkie, jak w pełnej synchronizacji.</param>
    /// <param name="remaining">Czy serial ma inne odcinki, poza sprawdzanymi. Null: sprawdzamy wszystkie.</param>
    private async Task CollectSeriesAsync(
        SeriesRef series, string seriesCopyId, ActiveLibrary library, IReadOnlyList<EpisodeRef> episodes, HashSet<string> known, bool always, bool? remaining,
        HashSet<string>? forced, ScanResult result, CancellationToken ct)
    {
        var present = new HashSet<string>();
        var candidates = new List<Candidate>();
        var ghosts = 0;
        foreach (var episode in episodes)
        {
            if (!library.Blocked && !_catalog.FileExists(episode))
            {
                ghosts++;
                continue;
            }

            var copyId = _store.CopyId(library.LibraryId, episode.VersionId);
            present.Add(copyId);

            // Przy zdarzeniu czytamy zawsze, przy porównaniu całości tylko po zmianie daty zapisu.
            if (remaining is not null || forced?.Contains(copyId) != false || episode.Stamp == 0 || State.Copies.GetValueOrDefault(copyId)?.Stamp != episode.Stamp)
            {
                candidates.Add(new Candidate(copyId, episode with { Path = null, SeriesTitle = series.Title }, library.LibraryId, library.Blocked, seriesCopyId));
            }
        }

        // Jellyfin usuwa odcinki także wtedy, gdy folderu serialu lub sezonu nie da się odczytać. Wtedy niczego nie usuwamy.
        var blocked = false;
        if (!library.Blocked && known.Any(id => !present.Contains(id)) && !await FolderProbe.IsSeriesReadableAsync(series.Folder, ct).ConfigureAwait(false))
        {
            blocked = _hadBlocked = true;
            _blockedSeries[series.Id] = (series.Title, series.Folder);
            present.UnionWith(known);
        }
        else if (remaining is null)
        {
            _ghosts += ghosts;
        }

        result.Present.UnionWith(present);
        if (present.Count == 0 && remaining != true && !library.Blocked)
        {
            // Pusty serial zostaje w Jellyfinie, ale portal dostaje tylko seriale z odcinkami.
            return;
        }

        result.Present.Add(seriesCopyId);
        if (present.Count > 0 || State.Copies.ContainsKey(seriesCopyId))
        {
            if (always || forced?.Contains(seriesCopyId) != false || !State.Copies.ContainsKey(seriesCopyId))
            {
                result.Candidates.Add(new Candidate(seriesCopyId, series, library.LibraryId, library.Blocked || blocked));
            }

            result.Candidates.AddRange(candidates);
        }
    }

    private static List<ActiveLibrary> ShowLibraries(SeriesRef series, Dictionary<string, ActiveLibrary> byKey)
        => [.. series.LibraryKeys.Distinct().Select(k => byKey.GetValueOrDefault(k)).OfType<ActiveLibrary>().Where(l => l.Shows)];

    private void MarkCoverDirty(Guid id)
        => MarkDirty(id, State.Copies.Values.Any(c => c.VersionId == id && c.Type == ItemTypes.Series) ? ItemTypes.Series : ItemTypes.Movie);

    /// <summary>Liczby dla strony ustawień. Ich brak nie może zatrzymać synchronizacji.</summary>
    private void RefreshStats()
    {
        try
        {
            var result = new Dictionary<string, LibraryStats>();
            foreach (var (id, library) in RefreshLibraries().Where(l => l.Value.Key is not null))
            {
                result[id] = _catalog.Count(library);
            }

            _stats = result;
        }
#pragma warning disable CA1031 // Tylko do wyświetlania.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            _log.LogWarning("Nie udało się policzyć pozycji w bibliotekach ({Error})", ex.GetType().Name);
        }
    }
}
