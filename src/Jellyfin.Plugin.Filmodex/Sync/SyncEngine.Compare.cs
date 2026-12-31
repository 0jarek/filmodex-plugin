using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Filmodex.Sync;

/// <summary>
/// Porównanie sumami kontrolnymi i prośba portalu o pełną listę.
/// Porównuje plugin. Różnice wychodzą zwykłą kolejką zmian, na zwykłych zasadach usuwania.
/// </summary>
public sealed partial class SyncEngine
{
    private const int CheckLength = 32;
    private const int GroupCount = 256;
    private const int MaxGroups = 32;

    /// <summary>W tylu porównaniach każdy odcinek zostanie odczytany na nowo, choćby data zapisu się nie zmieniła.</summary>
    private const int RereadRounds = 7;

    /// <summary>Wartość <see cref="CopyEntry.Seen"/>: portal nie ma tej kopii.</summary>
    private const string Absent = "-";

    private bool _compare;
    private volatile bool _forceFull;
    private volatile bool _sendingAll;
    private volatile bool _comparing;
    private DateTimeOffset _compareNotBefore = DateTimeOffset.MinValue;
    private DateTimeOffset? _compareBusySince;

    // Tylko w trakcie porównania: którym zadaniem wyszła dana kopia.
    private Dictionary<string, string>? _sentJobs;

    /// <summary>Przycisk na stronie ustawień: cała lista, także gdy sumy się zgadzają.</summary>
    public void RequestFullSync()
    {
        if (!_sendingAll)
        {
            _forceFull = true;
        }
    }

    /// <summary>Zadanie z harmonogramu: porównanie, a gdy jest niemożliwe albo potrzeba całości, pełny przebieg.</summary>
    private async Task<FullSyncResult> ScheduledRunAsync(IProgress<double> progress, CancellationToken ct)
    {
        // Gdyby portal teraz nie odpowiedział, porównanie ruszy samo po jego powrocie, także po restarcie.
        if (_compare && !_forceFull && !State.CompareNeeded)
        {
            State.CompareNeeded = true;
            _store.SaveState();
        }

        await PollStatusAsync(ct).ConfigureAwait(false);
        if (_portalState != "active")
        {
            _forceFull = false;
            return FullSyncResult.NotActive;
        }

        // Pełny przebieg, który czeka na powrót folderu, nic by teraz nie dał. Porównanie wyśle przynajmniej zmiany z pozostałych.
        var full = _forceFull || !_compare || FirstImport || (State.FullSyncNeeded && !State.LastRunBlocked);
        return full ? await FullRunAsync(progress, ct).ConfigureAwait(false) : await CompareRunAsync(progress, ct).ConfigureAwait(false);
    }

    private async Task<FullSyncResult> CompareRunAsync(IProgress<double> progress, CancellationToken ct)
    {
        _comparing = true;
        _jobs.Clear();
        await FlushOutboxAsync(ct).ConfigureAwait(false);
        RefreshLibraries();
        if (NothingSelected)
        {
            State.CompareNeeded = false;
            _store.SaveState();
            return FullSyncResult.NotActive;
        }

        // Zapisane przed pracą: po przerwaniu i restarcie porównanie zacznie się od nowa.
        State.CompareNeeded = true;
        _store.SaveState();
        if (_catalog.IsScanRunning)
        {
            return FullSyncResult.Postponed;
        }

        // Nieoczekiwany błąd biblioteki nie może powtarzać porównania w kółko.
        _compareNotBefore = Now + _options.CompareRetry;
        if (State.Copies.Count > 0 && State.Copies.Values.All(c => c.Check is null))
        {
            // Wszystko wysłała wersja sprzed sum, więc portal nie ma żadnej: różni się każda pozycja.
            return await FullRunAsync(progress, ct).ConfigureAwait(false);
        }

        try
        {
            return await CompareAsync(progress, ct).ConfigureAwait(false);
        }
        catch (CompareBusyException)
        {
            _compareBusySince ??= Now;
            if (Now - _compareBusySince >= _options.CompareGiveUp)
            {
                _compareBusySince = null;
                State.CompareNeeded = false;
                _store.SaveState();
                _log.LogWarning("The portal is still busy. The comparison will run at the next scheduled time");
            }

            _fullDiff = true;
            return FullSyncResult.Postponed;
        }
        catch (CompareUnsupportedException)
        {
            return await FullRunAsync(progress, ct).ConfigureAwait(false);
        }
        catch
        {
            // Niewysłana reszta zostanie znaleziona przy następnym porównaniu.
            _fullDiff = true;
            throw;
        }
        finally
        {
            _sentJobs = null;
        }
    }

    private async Task<FullSyncResult> CompareAsync(IProgress<double> progress, CancellationToken ct)
    {
        // Sumy nie obejmują listy bibliotek, dlatego wychodzi zawsze.
        var libraries = await ActiveLibrariesAsync(ct).ConfigureAwait(false);
        await SendLibrariesAsync(libraries, force: true, ct).ConfigureAwait(false);
        if (!(await FinishJobsAsync(ct).ConfigureAwait(false)).Values.All(done => done))
        {
            throw new PortalException("job_failed", HttpStatusCode.Conflict);
        }

        _fullDiff = false;
        var local = await ReadLocalAsync(libraries, progress, ct).ConfigureAwait(false);
        var (total, groups) = Sums(local.Rows);
        var answer = await AskAsync(local.Rows.Count, total, local.Partial, ct).ConfigureAwait(false);
        if (answer is null)
        {
            // Portal ma już dokładnie to, co odczytaliśmy, także gdy plugin tego nie pamiętał.
            foreach (var (id, entry) in local.Read)
            {
                State.Copies[id] = entry;
            }

            Forget(local.Removed);
            return await FinishCompareAsync(local, "same", 0, ct).ConfigureAwait(false);
        }

        var portal = await PortalRowsAsync(groups, answer, ct).ConfigureAwait(false);
        var (send, remove) = Differences(local, portal);
        if (send.Count + remove.Count > _options.MaxDifferences)
        {
            _log.LogInformation("Comparison with the portal: {Count} differences, so the whole list is sent", send.Count + remove.Count);
            return await FullRunAsync(progress, ct).ConfigureAwait(false);
        }

        _store.SaveState();
        progress.Report(60);
        var done = await SendDifferencesAsync(libraries, local, send, remove, ct).ConfigureAwait(false);
        progress.Report(90);
        var agreed = await VerifyAsync(local.Partial, done, ct).ConfigureAwait(false);
        var count = send.Count + remove.Count;
        if (agreed)
        {
            return await FinishCompareAsync(local, count > 0 ? "sent" : "same", count, ct).ConfigureAwait(false);
        }

        if (local.Partial)
        {
            // Reszty przy nieczytelnym folderze nie wolno ruszać, a pełny przebieg też by jej nie wyrównał.
            return await FinishCompareAsync(local, "partial", count, ct).ConfigureAwait(false);
        }

        if (State.LastCompareFull is { } last && Now < last + _options.CompareFullInterval)
        {
            _log.LogWarning("The checksums still do not match the portal. A full run was already done in the last 24 hours");
            return await FinishCompareAsync(local, "mismatch", count, ct).ConfigureAwait(false);
        }

        _log.LogWarning("The checksums still do not match the portal, so the whole list is sent");
        State.LastCompareFull = Now;
        State.LastCompare = new CompareSummary(Now, "full", count);
        RequireFullSync();
        _store.SaveState();
        return await FullRunAsync(progress, ct).ConfigureAwait(false);
    }

    /// <param name="Rows">Wiersze sumy: copyId i suma, pusty tekst oznacza kopię bez sumy.</param>
    /// <param name="Read">Pozycje, których treść jest inna, niż pamięta plugin.</param>
    /// <param name="Removed">Znane kopie, których już nie ma i które wolno usunąć.</param>
    /// <param name="Partial">Części bibliotek nie dało się sprawdzić.</param>
    private sealed record LocalState(
        Dictionary<string, string> Rows, Dictionary<string, CopyEntry> Read, HashSet<string> Removed, HashSet<string> Blocked, bool Partial, HashSet<Guid> AllVersions);

    /// <summary>
    /// Stan według Jellyfina. Filmy i seriale czytamy wszystkie. Odcinek tylko wtedy, gdy zmieniła się jego data zapisu,
    /// gdy wiemy o niewysłanej różnicy, po aktualizacji pluginu oraz co siódme porównanie, żeby przeoczona zmiana nie została na zawsze.
    /// </summary>
    private async Task<LocalState> ReadLocalAsync(IReadOnlyList<ActiveLibrary> libraries, IProgress<double> progress, CancellationToken ct)
    {
        _covers.RetryFailed();
        var round = State.CompareRound % RereadRounds;
        HashSet<string>? reread = State.CheckVersion != AppInfo.Version
            ? null
            : [.. State.Copies.Where(c => c.Value.Type == ItemTypes.Episode && (MustRead(c.Value) || Group(c.Key) % RereadRounds == round)).Select(c => c.Key)];
        var scan = await CollectAsync(libraries, scope: null, reread, ct).ConfigureAwait(false);
        var rows = new Dictionary<string, string>(State.Copies.Count);
        var read = new Dictionary<string, CopyEntry>();
        var problems = 0;
        for (var i = 0; i < scan.Candidates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress.Report(50.0 * i / scan.Candidates.Count);
            var candidate = scan.Candidates[i];
            var known = State.Copies.GetValueOrDefault(candidate.CopyId);
            if (candidate.Blocked || Prepare(candidate) is not { } item)
            {
                // Czego nie da się odczytać, to nie różnica. Odczytamy to przy następnym porównaniu.
                problems += candidate.Blocked ? 0 : 1;
                if (known is not null)
                {
                    known.Stale = true;
                }
            }
            else if (known is not null && known.Check == item.Entry.Check && !(known.Rejected && known.Seen is null))
            {
                (known.Stamp, known.Stale) = (item.Entry.Stamp, false);
            }
            else
            {
                read[item.CopyId] = item.Entry;
            }
        }

        // Dysk mógł zniknąć w trakcie czytania, więc foldery sprawdzamy jeszcze raz.
        var blocked = (await ActiveLibrariesAsync(ct).ConfigureAwait(false)).Concat(libraries).Where(l => l.Blocked).Select(l => l.LibraryId).ToHashSet();
        _hadBlocked |= blocked.Count > 0;
        var removed = new HashSet<string>();
        foreach (var (id, known) in State.Copies)
        {
            if (!scan.Present.Contains(id) && !blocked.Contains(known.LibraryId))
            {
                removed.Add(id);
            }
            else if (Row(known) is { } row)
            {
                rows[id] = row;
            }
        }

        foreach (var (id, entry) in read)
        {
            rows[id] = entry.Check!;
        }

        return new LocalState(rows, read, removed, blocked, blocked.Count > 0 || _blockedSeries.Count > 0 || problems > 0, scan.AllVersions);
    }

    private static bool MustRead(CopyEntry copy) => copy.Check is null || copy.Stale || (copy.Rejected && copy.Seen is null);

    /// <summary>Wiersz, jaki według pluginu ma portal. Null: portal nie ma tej kopii.</summary>
    private static string? Row(CopyEntry copy) => copy.Seen == Absent ? null : copy.Seen ?? copy.Check ?? string.Empty;

    /// <summary>Co wysłać i co usunąć. To, co portal już ma, od razu trafia do zapamiętanych kopii.</summary>
    private (HashSet<string> Send, HashSet<string> Remove) Differences(LocalState local, PortalRows portal)
    {
        var send = new HashSet<string>();
        var remove = new HashSet<string>();
        foreach (var (id, row) in local.Rows)
        {
            var seen = portal.Of(id, row);
            if (seen == row)
            {
                if (local.Read.TryGetValue(id, out var entry))
                {
                    State.Copies[id] = entry;
                }
            }
            else if (!local.Read.ContainsKey(id) && State.Copies[id] is var known && known.Seen is not null && string.IsNullOrEmpty(seen))
            {
                // Odrzucona treść się nie zmieniła, tylko portal inaczej ją teraz widzi.
                known.Seen = seen ?? Absent;
            }
            else if (local.Read.ContainsKey(id) || !local.Blocked.Contains(State.Copies[id].LibraryId))
            {
                send.Add(id);
            }
        }

        foreach (var (id, seen) in portal.Rows)
        {
            if (local.Rows.ContainsKey(id))
            {
                continue;
            }

            if (State.Copies.TryGetValue(id, out var known) && !local.Removed.Contains(id))
            {
                // Pozycja odrzucona wcześniej jako nieznana, a teraz portal już ją ma.
                if (seen == known.Check)
                {
                    (known.Seen, known.Rejected) = (null, false);
                }
                else if (seen.Length == 0)
                {
                    known.Seen = seen;
                }
                else if (!local.Blocked.Contains(known.LibraryId))
                {
                    send.Add(id);
                }
            }
            else if (known is not null || !local.Partial)
            {
                remove.Add(id);
            }
        }

        // Tych portal i tak już nie ma.
        Forget(local.Removed.Where(id => !remove.Contains(id)));
        return (send, remove);
    }

    private void Forget(IEnumerable<string> copyIds)
    {
        foreach (var id in copyIds)
        {
            State.Copies.Remove(id);
        }
    }

    /// <summary>Wysyła różnice zwykłą kolejką. Zwraca kopie, których partię portal na pewno przetworzył.</summary>
    private async Task<HashSet<string>> SendDifferencesAsync(
        IReadOnlyList<ActiveLibrary> libraries, LocalState local, HashSet<string> send, HashSet<string> remove, CancellationToken ct)
    {
        if (send.Count + remove.Count == 0)
        {
            return [];
        }

        var scope = new Scope([], [], []);
        foreach (var entry in send.Select(id => local.Read.GetValueOrDefault(id) ?? State.Copies[id]))
        {
            scope.Add(entry.VersionId, entry.Type);
        }

        _sentJobs = [];
        var scan = await CollectAsync(libraries, scope, send, ct).ConfigureAwait(false);
        if (await SendScanAsync(libraries, scan, send, reread: [], remove, ct).ConfigureAwait(false) is null)
        {
            // 404 na /sync/changes: taki portal nie obsługuje też porównania.
            throw new CompareUnsupportedException();
        }

        _log.LogInformation("Comparison with the portal: items sent {Sent}, removed {Removed}", send.Count, remove.Count);
        var jobs = await FinishJobsAsync(ct).ConfigureAwait(false);
        return [.. _sentJobs.Where(s => jobs.GetValueOrDefault(s.Value)).Select(s => s.Key)];
    }

    /// <summary>
    /// Drugie porównanie, już tylko z zapamiętanych sum. Pozycja z przetworzonej partii, której portal nie ma albo ma ją bez sumy,
    /// jest odrzucona: odtąd liczymy ją tak, jak widzi ją portal.
    /// </summary>
    /// <returns>Czy portal potwierdził zgodność.</returns>
    private async Task<bool> VerifyAsync(bool partial, HashSet<string> done, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var rows = State.Copies.Select(c => (Id: c.Key, Row: Row(c.Value))).Where(c => c.Row is not null).ToDictionary(c => c.Id, c => c.Row!);
            var (total, groups) = Sums(rows);
            if (await AskAsync(rows.Count, total, partial, ct).ConfigureAwait(false) is not { } answer)
            {
                return true;
            }

            if (attempt > 0)
            {
                return false;
            }

            var portal = await PortalRowsAsync(groups, answer, ct).ConfigureAwait(false);
            var refused = 0;
            var other = 0;
            foreach (var (id, row) in rows)
            {
                var seen = portal.Of(id, row);
                if (seen == row)
                {
                    continue;
                }

                var copy = State.Copies[id];
                if ((done.Contains(id) && string.IsNullOrEmpty(seen)) || (copy.Rejected && copy.Seen is null))
                {
                    copy.Seen = seen ?? Absent;
                    copy.Rejected = seen is null;
                    refused++;
                }
                else
                {
                    other++;
                }
            }

            other += portal.Rows.Keys.Count(id => !rows.ContainsKey(id));
            if (refused > 0)
            {
                _store.SaveState();
                _log.LogWarning("The portal did not accept {Count} items. They are not sent again until they change", refused);
            }

            if (other > 0 || refused == 0)
            {
                return false;
            }
        }
    }

    private async Task<FullSyncResult> FinishCompareAsync(LocalState local, string result, int count, CancellationToken ct)
    {
        State.CompareNeeded = false;
        State.CompareRound++;
        State.CheckVersion = AppInfo.Version;
        State.LastCompare = new CompareSummary(Now, local.Partial ? "partial" : result, count);
        _compareBusySince = null;
        if (!local.Partial && result != "mismatch")
        {
            State.SkippedCount = 0;
            State.RemovalSkipped = false;
            if (!State.FullSyncNeeded)
            {
                _syncError = null;
            }
        }

        _covers.Prune(local.AllVersions);
        _covers.Save();
        RefreshStats();
        _store.SaveState();
        _log.LogInformation("Comparison with the portal finished: {Result}, differences: {Count}", State.LastCompare.Result, count);
        await AfterSyncAsync(ct).ConfigureAwait(false);
        return local.Partial ? FullSyncResult.Incomplete : FullSyncResult.Completed;
    }

    /// <summary>Czeka na zadania wysłane od ostatniego razu. Mówi, które się udały.</summary>
    private async Task<Dictionary<string, bool>> FinishJobsAsync(CancellationToken ct)
    {
        var jobs = _jobs.ToList();
        _jobs.Clear();
        var result = new Dictionary<string, bool>();
        if (jobs.Count == 0)
        {
            return result;
        }

        // Portal przetwarza zadania po kolei, więc koniec ostatniego oznacza koniec wszystkich.
        var last = await WaitForJobAsync(jobs[^1], _options.JobWait, ct).ConfigureAwait(false) ?? throw new CompareBusyException();
        result[jobs[^1]] = last.Status == "done";
        foreach (var id in jobs.Take(jobs.Count - 1))
        {
            result[id] = (await _client.SendAsync<JobStatus>(Credentials(), HttpMethod.Get, "/sync/jobs/" + id, null, ct).ConfigureAwait(false)).Status == "done";
        }

        return result;
    }

    // ---------- rozmowa z portalem ----------

    /// <summary>Krok 1. Null oznacza zgodność, inaczej sumy 256 grup według portalu.</summary>
    private async Task<IReadOnlyList<string>?> AskAsync(int count, string total, bool partial, CancellationToken ct)
    {
        var answer = await CompareCallAsync<CompareResponse>("/sync/compare", Wire.Bytes(new ComparePayload(State.Revision, count, total, partial ? true : null)), ct).ConfigureAwait(false);
        return answer switch
        {
            { Same: true } => null,
            { Groups.Count: GroupCount } => answer.Groups,
            _ => throw new CompareUnsupportedException()
        };
    }

    /// <summary>Krok 2: wiersze portalu z grup, których suma jest inna.</summary>
    private async Task<PortalRows> PortalRowsAsync(string[] own, IReadOnlyList<string> theirs, CancellationToken ct)
    {
        var different = Enumerable.Range(0, GroupCount).Where(g => own[g] != theirs[g]).ToHashSet();
        var rows = new Dictionary<string, string>();
        foreach (var chunk in different.Order().Chunk(MaxGroups))
        {
            var body = Wire.Bytes(new CompareItemsPayload(State.Revision, [.. chunk.Select(g => g.ToString("x2", CultureInfo.InvariantCulture))]));
            var answer = await CompareCallAsync<CompareItemsResponse>("/sync/compare/items", body, ct).ConfigureAwait(false);
            foreach (var item in answer.Items ?? throw new CompareUnsupportedException())
            {
                // Błędny identyfikator nie może trafić z powrotem do portalu ani do stanu.
                if (item is { CopyId: { Length: 64 } id } && id.All(char.IsAsciiHexDigitLower) && different.Contains(Group(id)))
                {
                    rows[id] = item.Check ?? string.Empty;
                }
            }
        }

        return new PortalRows(different, rows);
    }

    private sealed record PortalRows(HashSet<int> Different, Dictionary<string, string> Rows)
    {
        /// <summary>Wiersz portalu; w zgodnych grupach jest taki sam jak nasz. Null: portal nie ma tej kopii.</summary>
        public string? Of(string id, string own) => Different.Contains(Group(id)) ? Rows.GetValueOrDefault(id) : own;
    }

    /// <summary>Dla porównania 409 i 404 znaczą co innego niż zwykle.</summary>
    private async Task<T> CompareCallAsync<T>(string path, byte[] body, CancellationToken ct)
    {
        try
        {
            return await _client.SendAsync<T>(Credentials(), HttpMethod.Post, path, body, ct).ConfigureAwait(false);
        }
        catch (PortalException ex) when (ex.Status == HttpStatusCode.Conflict)
        {
            throw new CompareBusyException();
        }
        catch (PortalException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            throw new CompareUnsupportedException();
        }
    }

    private sealed class CompareBusyException : Exception;

    private sealed class CompareUnsupportedException : Exception;

    // ---------- sumy ----------

    private static int Group(string copyId) => int.Parse(copyId.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    /// <summary>Suma wspólna i sumy 256 grup z wierszy „copyId:suma” posortowanych po copyId.</summary>
    private static (string Total, string[] Groups) Sums(Dictionary<string, string> rows)
    {
        using var total = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var group = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var groups = new string[GroupCount];
        var ids = rows.Keys.ToArray();
        Array.Sort(ids, StringComparer.Ordinal);
        var next = 0;
        for (var g = 0; g < GroupCount; g++)
        {
            for (; next < ids.Length && Group(ids[next]) == g; next++)
            {
                var line = Encoding.ASCII.GetBytes($"{ids[next]}:{rows[ids[next]]}\n");
                total.AppendData(line);
                group.AppendData(line);
            }

            groups[g] = Convert.ToHexStringLower(group.GetHashAndReset());
        }

        return (Convert.ToHexStringLower(total.GetHashAndReset()), groups);
    }

    /// <summary>Dokłada pole check na końcu gotowej treści.</summary>
    private static byte[] WithCheck(byte[] json, string check) => [.. json.AsSpan(0, json.Length - 1), .. Encoding.ASCII.GetBytes($",\"check\":\"{check}\"}}")];

    // ---------- prośba portalu o pełną listę ----------

    /// <summary>
    /// Jeden przebieg na numer. Numer zostaje „do wykonania” także po restarcie, a za wykonany uchodzi dopiero po zwykłym complete.
    /// </summary>
    private void ReadFullSyncRequest(string? value)
    {
        if (!Guid.TryParse(value, out var id) || FirstImport)
        {
            return;
        }

        var number = id.ToString("D");
        if (number == State.FullSyncAsked || number == State.FullSyncDone)
        {
            return;
        }

        State.FullSyncAsked = number;
        _log.LogInformation("The portal asks for the full list");
        var stopped = Stopped;
        State.StoppedUntil = null;
        if (State.FullSyncNeeded && (!stopped || State.LastRunBlocked))
        {
            // I tak czeka pełny przebieg, na swoich zasadach: po powrocie folderu, po godzinie od błędu albo w następnym terminie.
            return;
        }

        var earliest = State.FullSyncAskedAt + _options.FullSyncInterval;
        RequireFullSync();
        State.AutoFullNotBefore = earliest > Now ? earliest : null;
        State.FullSyncAskedAt = earliest > Now ? earliest : Now;
    }
}
