using Jellyfin.Plugin.Filmodex.Catalog;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Filmodex.Sync;

/// <summary>
/// Pole refreshCopies z /status: portal prosi o ponowne przysłanie wskazanych kopii.
/// Tu jest tylko wybór i pilnowanie powtórek. Kopie wysyła zwykła synchronizacja zmian, na zwykłych zasadach usuwania.
/// </summary>
public sealed partial class SyncEngine
{
    private const int MaxRefresh = 100;

    // Prośby z ostatniego /status oraz to, co już dla nich wysłaliśmy.
    private HashSet<string> _refreshRequested = [];
    private readonly Dictionary<string, RefreshAttempt> _refreshSent = [];
    private DateTimeOffset _refreshNotBefore = DateTimeOffset.MinValue;

    private void ReadRefreshRequests(IReadOnlyList<string>? copyIds)
    {
        _refreshRequested = [.. (copyIds ?? []).OfType<string>().Take(MaxRefresh)];
        foreach (var (id, attempt) in _refreshSent)
        {
            if (!_refreshRequested.Contains(id))
            {
                // Portal zdjął prośbę, więc następna będzie nowa.
                _refreshSent[id] = attempt with { Answered = true };
            }
        }
    }

    private bool RefreshReady() => !ChangesPaused && Now >= _refreshNotBefore && _refreshRequested.Any(ShouldRefresh);

    /// <summary>
    /// Portal powtarza prośbę, dopóki nie przetworzy danych. Drugi raz wysyłamy dopiero po RefreshRetry, trzeciego razu nie ma.
    /// Nowa prośba o tę samą kopię też zachowuje odstęp, żeby żadna lista z portalu nie wywołała wysyłania w kółko.
    /// </summary>
    private bool ShouldRefresh(string copyId)
        => State.Copies.TryGetValue(copyId, out var copy)
            && State.Libraries.GetValueOrDefault(copy.LibraryId) is { Selected: true }
            && (!_refreshSent.TryGetValue(copyId, out var attempt)
                || Now >= attempt.At + (attempt.Answered ? _options.StatusInterval : _options.RefreshRetry) && (attempt.Answered || attempt.Count < 2));

    /// <summary>Kopie do ponownego wysłania. Te z nieczytelnych folderów czekają na powrót dysku.</summary>
    private HashSet<string> TakeRefreshRequests(IReadOnlyList<ActiveLibrary> libraries)
    {
        var readable = libraries.Where(l => !l.Blocked).Select(l => l.LibraryId).ToHashSet();
        var wanted = _refreshRequested.Where(ShouldRefresh).ToList();
        HashSet<string> result = [.. wanted.Where(id => readable.Contains(State.Copies[id].LibraryId))];
        if (result.Count < wanted.Count)
        {
            _refreshNotBefore = Now + _options.FolderCheckInterval;
        }

        if (result.Count > 0)
        {
            _log.LogInformation("Portal prosi o ponowne przysłanie {Count} pozycji", result.Count);
        }

        return result;
    }

    /// <summary>Kopie, które trzeba wysłać mimo braku zmian: wskazane przez portal, a przy odcinku także jego serial.</summary>
    private HashSet<string> Forced(HashSet<string> refresh)
        => [.. refresh, .. refresh.Select(id => State.Copies[id].SeriesCopyId).OfType<string>()];

    /// <summary>Prośby, których teraz nie da się spełnić, np. przez nieczytelny folder serialu, sprawdzimy później.</summary>
    private void PostponeUnavailable(HashSet<string> refresh, ScanResult scan)
    {
        var available = scan.Candidates.Select(c => c.CopyId).ToHashSet();
        if (refresh.Any(id => scan.Present.Contains(id) && !available.Contains(id)))
        {
            _refreshNotBefore = Now + _options.FolderCheckInterval;
        }
    }

    private void MarkRefreshed(IEnumerable<string> copyIds)
    {
        foreach (var id in copyIds.Where(_refreshRequested.Contains))
        {
            var count = _refreshSent.TryGetValue(id, out var last) && !last.Answered ? last.Count + 1 : 1;
            _refreshSent[id] = new RefreshAttempt(Now, count, Answered: false);
        }
    }

    private sealed record RefreshAttempt(DateTimeOffset At, int Count, bool Answered);
}
