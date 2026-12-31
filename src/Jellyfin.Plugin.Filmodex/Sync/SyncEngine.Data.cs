using System.Net;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Filmodex.Sync;

/// <summary>Porównywanie stanu i wysyłanie danych.</summary>
public sealed partial class SyncEngine
{

    // Okładki odrzucone chwilowo: kiedy najwcześniej spróbować ponownie, jeśli portal nadal o nie prosi.
    private readonly Dictionary<string, DateTimeOffset> _coverRetry = [];
    private readonly HashSet<string> _mismatchedCovers = [];
    private readonly List<string> _jobs = [];
    private IReadOnlyList<ActiveLibrary> _active = [];
    private int _withoutId;
    private int _ghosts;
    private int _maxItems;
    private HashSet<string> _known = [];

    private int BatchLimit => _maxItems > 0 ? _maxItems : _options.MaxItems;

    // ---------- pełna synchronizacja ----------

    /// <summary>Wywoływana przez zadanie w harmonogramie Jellyfina.</summary>
    /// <param name="shutdown">Mówi, czy przerwanie to zamykanie Jellyfina. Wtedy przebieg rusza sam po starcie.</param>
    public async Task<FullSyncResult> RunFullSyncAsync(IProgress<double> progress, CancellationToken ct, Func<bool>? shutdown = null)
    {
        if (!Connected || !Permitted)
        {
            _forceFull = false;
            return FullSyncResult.NotActive;
        }

        var result = FullSyncResult.Failed;
        _fullRunning = true;
        try
        {
            var succeeded = await GuardedAsync(
                async token =>
                {
                    if (State.StoppedUntil is not null)
                    {
                        // Od razu na dysk: ten start obowiązuje także po restarcie.
                        State.StoppedUntil = null;
                        _store.SaveState();
                    }

                    result = await ScheduledRunAsync(progress, token).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);
            return succeeded || result != FullSyncResult.Failed ? result : _connectionError is null && _syncError is null ? FullSyncResult.Interrupted : FullSyncResult.Failed;
        }
        finally
        {
            // Najpierw zapis, dopiero potem koniec przebiegu: inaczej obudzona pętla zdąży poprosić o nowy.
            if (ct.IsCancellationRequested && shutdown?.Invoke() != true && result is FullSyncResult.Failed)
            {
                await StopAutomaticRunsAsync().ConfigureAwait(false);
            }

            _fullRunning = _sendingAll = _comparing = false;
            Wake();
        }
    }

    /// <summary>Administrator przerwał zadanie: nie zaczynamy go samoczynnie aż do następnego terminu.</summary>
    private Task StopAutomaticRunsAsync() => ExclusiveAsync(
        _ =>
        {
            _forceFull = State.CompareNeeded = false;
            if (State.FullSyncNeeded || !_compare || FirstImport)
            {
                State.StoppedUntil = Now.AddDays(1);
            }

            _store.SaveState();
            return Task.CompletedTask;
        },
        CancellationToken.None,
        interrupt: false);

    private async Task<FullSyncResult> FullRunAsync(IProgress<double> progress, CancellationToken ct)
    {
        // Kolejne kliknięcie przycisku w trakcie tego przebiegu niczego już nie dodaje.
        _comparing = false;
        _sendingAll = true;
        _forceFull = false;
        _jobs.Clear();
        if (FirstImport)
        {
            await DropOutboxAsync(ct).ConfigureAwait(false);
        }

        await FlushOutboxAsync(ct).ConfigureAwait(false);
        RefreshLibraries();
        if (NothingSelected)
        {
            return FullSyncResult.NotActive;
        }

        // Od tej chwili każde przerwanie, także restart, oznacza nowy przebieg z nowym runId.
        State.FullSyncNeeded = true;
        State.LastRunBlocked = false;
        State.PartialRun = false;
        State.CompareNeeded = false;
        State.RunJobs = null;
        var asked = State.FullSyncAsked;
        _fullDiff = false;
        _dirty.Clear();

        var libraries = await ActiveLibrariesAsync(ct).ConfigureAwait(false);
        await SendLibrariesAsync(libraries, force: true, ct).ConfigureAwait(false);
        var revision = ++State.Revision;
        _store.SaveState();

        var runId = Guid.NewGuid().ToString("D");
        await PostJobAsync("/sync/runs", Wire.Bytes(new RunStartPayload(runId, revision)), ct).ConfigureAwait(false);

        _covers.RetryFailed();
        (_sentItems, _totalItems) = (0, 0);
        var scan = await CollectAsync(libraries, scope: null, forced: null, ct).ConfigureAwait(false);
        _totalItems = scan.Candidates.Count;
        var sent = new Dictionary<string, CopyEntry>();
        var batch = new List<PreparedItem>();
        var batchBytes = 0;
        var sequence = 0;
        var problems = 0;
        for (var i = 0; i < scan.Candidates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var candidate = scan.Candidates[i];
            if (Prepare(candidate) is not { } item)
            {
                problems++;
                continue;
            }

            if (batch.Count >= BatchLimit || batchBytes + item.Json.Length > _options.MaxBatchBytes)
            {
                sequence = await SendRunBatchAsync(runId, sequence, batch, sent, ct).ConfigureAwait(false);
                batch.Clear();
                batchBytes = 0;
            }

            batch.Add(item);
            batchBytes += item.Json.Length + 1;
            _sentItems = i;
            progress.Report(95.0 * i / scan.Candidates.Count);
        }

        if (batch.Count > 0)
        {
            sequence = await SendRunBatchAsync(runId, sequence, batch, sent, ct).ConfigureAwait(false);
        }

        _covers.Prune(scan.AllVersions);
        _covers.Save();

        // Dysk mógł zniknąć w trakcie, więc foldery sprawdzamy jeszcze raz tuż przed complete.
        var blocked = _blockedSeries.Count > 0 || libraries.Any(l => l.Blocked) || (await ActiveLibrariesAsync(ct).ConfigureAwait(false)).Any(l => l.Blocked);
        RefreshStats();
        if (blocked || problems > 0)
        {
            // Tylko pierwszy import albo portal z porównywaniem sum. Starszy portal, który nie zna pola partial, wziąłby to za zwykłe zakończenie
            // i usunął brakujące kopie, dlatego nie wysyłamy go, gdy portal zna już coś, czego w tym przebiegu nie ma.
            var partial = _compare || (_initialization == "importing" && State.Copies.Keys.All(sent.ContainsKey));
            if (partial)
            {
                ct.ThrowIfCancellationRequested();
                await PostJobAsync($"/sync/runs/{runId}/complete", Wire.Bytes(new RunCompletePayload(sequence, sent.Count, true)), ct).ConfigureAwait(false);
                State.PartialRun = true;
                State.RunJobs = [.. _jobs];
                _jobs.Clear();
            }

            foreach (var (id, entry) in sent)
            {
                State.Copies[id] = entry;
            }

            State.LastRunBlocked = blocked;
            State.AutoFullNotBefore = blocked ? null : Now + _options.ConflictInterval;
            _hadBlocked |= blocked;
            _syncError = new ErrorView(blocked ? "folders_blocked" : "read_errors", Now);
            _store.SaveState();
            _nextRunCheck = Now + _options.RunCheckInterval;
            _log.LogWarning("Pełna synchronizacja niepełna: portal niczego nie usunie (nieczytelne foldery: {Blocked}, błędy odczytu: {Problems})", blocked, problems);
            await CheckRunAsync(_options.JobWait, ct).ConfigureAwait(false);
            await AfterSyncAsync(ct).ConfigureAwait(false);
            return FullSyncResult.Incomplete;
        }

        ct.ThrowIfCancellationRequested();
        await PostJobAsync($"/sync/runs/{runId}/complete", Wire.Bytes(new RunCompletePayload(sequence, sent.Count)), ct).ConfigureAwait(false);
        State.Copies = sent;
        State.CheckVersion = AppInfo.Version;
        State.FullSyncDone = asked;
        State.FullSyncNeeded = false;
        State.AutoFullNotBefore = null;
        State.RunJobs = [.. _jobs];
        _jobs.Clear();
        _store.SaveState();
        _sentItems = _totalItems;
        _log.LogInformation("Pełna synchronizacja wysłana: {Count} kopii w {Batches} partiach", sent.Count, sequence);
        progress.Report(97);
        _nextRunCheck = Now + _options.RunCheckInterval;
        var processed = await CheckRunAsync(_options.JobWait, ct).ConfigureAwait(false);
        await AfterSyncAsync(ct).ConfigureAwait(false);
        progress.Report(100);
        return processed ? FullSyncResult.Completed : FullSyncResult.Processing;
    }

    /// <summary>Wysyła partię i zwraca następny numer. Partię odrzuconą jako zbyt dużą dzieli na pół.</summary>
    private async Task<int> SendRunBatchAsync(string runId, int sequence, List<PreparedItem> items, Dictionary<string, CopyEntry> sent, CancellationToken ct)
    {
        var body = Envelope($"{{\"sequence\":{sequence},\"items\":[", items, "]}");
        try
        {
            await PostJobAsync($"/sync/runs/{runId}/batches", body, ct).ConfigureAwait(false);
        }
        catch (PortalException ex) when (ex.Status == HttpStatusCode.RequestEntityTooLarge && items.Count > 1)
        {
            var half = items.Count / 2;
            _maxItems = half;
            sequence = await SendRunBatchAsync(runId, sequence, [.. items.Take(half)], sent, ct).ConfigureAwait(false);
            return await SendRunBatchAsync(runId, sequence, [.. items.Skip(half)], sent, ct).ConfigureAwait(false);
        }

        foreach (var item in items)
        {
            sent[item.CopyId] = item.Entry;
        }

        return sequence + 1;
    }

    // ---------- zmiany przyrostowe ----------

    private async Task SendChangesAsync(CancellationToken ct)
    {
        var everything = _fullDiff;
        _fullDiff = false;
        var scope = new Scope([], [], []);
        foreach (var id in _dirty.Keys)
        {
            if (_dirty.TryRemove(id, out var type))
            {
                scope.Add(id, type);
            }
        }

        try
        {
            var libraries = await ActiveLibrariesAsync(ct).ConfigureAwait(false);
            var librariesSent = await SendLibrariesAsync(libraries, force: false, ct).ConfigureAwait(false);
            if (ChangesPaused)
            {
                PostponeChanges(librariesSent);
                return;
            }

            var refresh = TakeRefreshRequests(libraries);
            foreach (var copy in refresh.Select(id => State.Copies[id]))
            {
                scope.Add(copy.VersionId, copy.Type);
            }

            var forced = Forced(refresh);
            var scan = await CollectAsync(libraries, everything ? null : scope, forced, ct).ConfigureAwait(false);
            PostponeUnavailable(refresh, scan);

            if (await SendScanAsync(libraries, scan, forced, reread: forced, [], ct).ConfigureAwait(false) is not { } changed)
            {
                PostponeChanges(librariesSent);
                return;
            }

            if (everything)
            {
                _covers.Prune(scan.AllVersions);
                RefreshStats();

                // Zapisuje też nowe daty odcinków, których treść się nie zmieniła.
                _store.SaveState();
            }

            _covers.Save();
            if (_syncError is { Code: not "folders_blocked" } && !State.FullSyncNeeded && !State.Copies.Values.Any(c => c.Rejected && c.Seen is null))
            {
                _syncError = null;
            }

            if (changed || _jobs.Count > 0)
            {
                await AfterSyncAsync(ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // Niewysłana reszta zostanie znaleziona przy następnym porównaniu.
            _fullDiff = true;
            throw;
        }
    }

    /// <summary>Wysyła różnice między odczytanym stanem a zapamiętanymi kopiami. Zwraca, czy coś wyszło; null, gdy portal nie przyjmuje zmian.</summary>
    /// <param name="forced">Kopie do wysłania mimo braku zmian.</param>
    /// <param name="reread">Kopie, których okładkę trzeba odczytać na nowo.</param>
    /// <param name="gone">Kopie do usunięcia wskazane przez porównanie z portalem.</param>
    private async Task<bool?> SendScanAsync(
        IReadOnlyList<ActiveLibrary> libraries, ScanResult scan, HashSet<string> forced, HashSet<string> reread, HashSet<string> gone, CancellationToken ct)
    {
        // Biblioteka mogła zniknąć podczas zbierania listy; wtedy niczego z niej nie usuwamy.
        var blocked = (await ActiveLibrariesAsync(ct).ConfigureAwait(false)).Concat(libraries).Where(l => l.Blocked).Select(l => l.LibraryId).ToHashSet();
        _hadBlocked |= blocked.Count > 0;
        var candidates = scan.Candidates.Select(c => c.CopyId).ToHashSet();
        var removed = State.Copies
            .Where(c => !scan.Present.Contains(c.Key) && !blocked.Contains(c.Value.LibraryId))
            .Concat(State.Copies.Where(c => gone.Contains(c.Key) && !candidates.Contains(c.Key) && !blocked.Contains(c.Value.LibraryId)))
            .DistinctBy(c => c.Key)
            .OrderBy(c => c.Value.Type == ItemTypes.Series) // Serial na końcu, po swoich odcinkach.
            .Select(c => c.Key)
            .ToList();
        if (blocked.Count == 0 && !_catalog.IsScanRunning)
        {
            // Kopie, które zna tylko portal. Nie wiemy, z jakiej są biblioteki, więc czytelne muszą być wszystkie.
            removed.InsertRange(0, gone.Where(id => !State.Copies.ContainsKey(id) && !candidates.Contains(id)));
        }

        var batch = new List<PreparedItem>();
        var batchBytes = 0;
        var changed = removed.Count > 0;
        foreach (var chunk in removed.Chunk(BatchLimit))
        {
            await SendChangeBatchAsync([], chunk, ct).ConfigureAwait(false);
            if (ChangesPaused)
            {
                return null;
            }
        }

        foreach (var candidate in scan.Candidates)
        {
            ct.ThrowIfCancellationRequested();
            var requested = forced.Contains(candidate.CopyId);
            if (Prepare(candidate, rereadCover: reread.Contains(candidate.CopyId)) is not { } item)
            {
                if (requested)
                {
                    // Nieczytelna pozycja też zużywa próbę, żeby jej nie odczytywać co kilka sekund.
                    MarkRefreshed([candidate.CopyId]);
                }

                continue;
            }

            if (!requested && State.Copies.GetValueOrDefault(item.CopyId) is { } known && known.Hash == item.Entry.Hash && (known.FileHash is null || known.FileHash == item.Entry.FileHash))
            {
                (known.Stamp, known.Stale) = (item.Entry.Stamp, known.Check is not null && known.Check != item.Entry.Check);
                continue;
            }

            changed = true;
            if (batch.Count >= BatchLimit || batchBytes + item.Json.Length > _options.MaxBatchBytes)
            {
                await SendChangeBatchAsync(batch, [], ct).ConfigureAwait(false);
                if (ChangesPaused)
                {
                    return null;
                }

                batch.Clear();
                batchBytes = 0;
            }

            batch.Add(item);
            batchBytes += item.Json.Length + 1;
        }

        if (batch.Count > 0)
        {
            await SendChangeBatchAsync(batch, [], ct).ConfigureAwait(false);
            if (ChangesPaused)
            {
                return null;
            }
        }

        return changed;
    }

    /// <summary>
    /// Portal nie obsługuje jeszcze zmian: zostaną znalezione przy następnej próbie albo w codziennej pełnej synchronizacji.
    /// Tylko zmiana listy bibliotek wymaga pełnej synchronizacji od razu.
    /// </summary>
    private void PostponeChanges(bool librariesSent)
    {
        _changesWaiting = true;
        if (librariesSent)
        {
            RequireFullSync();
            _store.SaveState();
        }
    }

    private async Task SendChangeBatchAsync(IReadOnlyList<PreparedItem> upserts, IReadOnlyList<string> removed, CancellationToken ct)
    {
        var changeId = Guid.NewGuid().ToString("D");
        var revision = ++State.Revision;
        var removedJson = Encoding.UTF8.GetString(Wire.Bytes(removed));
        State.Outbox = new Outbox
        {
            ChangeId = changeId,
            Body = Envelope($"{{\"changeId\":\"{changeId}\",\"revision\":{revision},\"upserts\":[", upserts, $"],\"removedCopyIds\":{removedJson}}}"),
            Upserts = upserts.ToDictionary(u => u.CopyId, u => u.Entry),
            Removed = [.. removed]
        };

        // Rewizja i treść trafiają na dysk jednym zapisem, zanim cokolwiek wyjdzie do portalu.
        _store.SaveState();
        MarkRefreshed(upserts.Select(u => u.CopyId));
        await FlushOutboxAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Wysyła zapisaną partię w niezmienionej treści, także po restarcie.</summary>
    private async Task FlushOutboxAsync(CancellationToken ct)
    {
        if (State.Outbox is not { } outbox)
        {
            return;
        }

        var rejected = false;
        try
        {
            var job = await PostJobAsync("/sync/changes", outbox.Body, ct).ConfigureAwait(false);
            if (_sentJobs is { } sentJobs && job is not null)
            {
                foreach (var id in outbox.Upserts.Keys)
                {
                    sentJobs[id] = job;
                }
            }
        }
        catch (PortalException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            _changesNotBefore = Now + _options.UnsupportedRetry;
            _changesWaiting = true;
            State.Outbox = null;
            _store.SaveState();
            _log.LogInformation("Portal nie obsługuje jeszcze zmian na bieżąco; trafią do niego w pełnej synchronizacji");
            return;
        }
        catch (PortalException ex) when (ex.Status == HttpStatusCode.RequestEntityTooLarge && outbox.Upserts.Count + outbox.Removed.Count > 1)
        {
            // Podzielona partia ma inną treść, więc dostanie nowe changeId przy ponownym porównaniu.
            _maxItems = (outbox.Upserts.Count + outbox.Removed.Count) / 2;
            foreach (var id in outbox.Upserts.Keys)
            {
                _refreshSent.Remove(id);
            }

            State.Outbox = null;
            _store.SaveState();
            RequestFullDiff();
            throw;
        }
        catch (PortalException ex) when (!ex.IsTransient && ex.Status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Conflict))
        {
            // Zła treść: zapamiętujemy ją jako odrzuconą, żeby nie wysyłać jej w kółko.
            rejected = true;
            _syncError = new ErrorView(ex.Code, Now);
            _log.LogWarning("Portal odrzucił partię zmian ({Code}, pozycji: {Count})", ex.Code, outbox.Upserts.Count);
        }

        foreach (var (id, entry) in outbox.Upserts)
        {
            entry.Rejected = rejected;
            State.Copies[id] = entry;
        }

        foreach (var id in outbox.Removed)
        {
            State.Copies.Remove(id);
        }

        State.Outbox = null;
        State.LastChange = Now;
        _store.SaveState();
    }

    // ---------- wspólne ----------

    /// <summary>Dopasowuje biblioteki Jellyfina do zapamiętanych libraryId.</summary>
    private Dictionary<string, LibraryInfo> RefreshLibraries()
    {
        var current = _catalog.GetLibraries();
        var keys = current.Select(l => l.Key).Where(k => k is not null).ToHashSet();
        var result = new Dictionary<string, LibraryInfo>();

        // Najpierw zgodne ID, dopiero potem zgodne foldery: zmiana nazwy biblioteki zmienia jej ID w Jellyfinie.
        foreach (var library in current.OrderBy(l => State.Libraries.Values.Any(e => e.Key == l.Key) ? 0 : 1))
        {
            var id = State.Libraries.FirstOrDefault(e => library.Key is not null && e.Value.Key == library.Key).Key
                ?? State.Libraries.FirstOrDefault(e => !result.ContainsKey(e.Key) && !keys.Contains(e.Value.Key) && e.Value.Locations.Count > 0
                    && e.Value.Locations.ToHashSet().SetEquals(library.Locations)).Key;
            if (id is null)
            {
                if (library.Key is null)
                {
                    continue;
                }

                id = Guid.NewGuid().ToString("D");
                State.Libraries[id] = new LibraryEntry();
            }

            var entry = State.Libraries[id];
            entry.Key = library.Key ?? entry.Key;
            entry.Name = library.Name;
            if (entry.Kind != library.Kind)
            {
                // Wpisy z 0.1.x nie mają rodzaju: filmy i mieszane były wtedy na liście, seriale nie.
                // Każda inna zmiana rodzaju oznacza bibliotekę założoną od nowa, więc trzeba ją wybrać świadomie.
                entry.Selected &= entry.Kind is null && library.Kind != LibraryKind.Shows;
                entry.SeriesConfirmed = false;
                entry.Kind = library.Kind;
            }

            entry.Locations = [.. library.Locations];
            entry.ConfirmedEmpty.RemoveAll(l => !library.Locations.Contains(l));
            result[id] = library;
        }

        // Biblioteka usunięta z Jellyfina traci wybór. Gdyby powstała nowa o tej samej nazwie, trzeba ją wybrać świadomie.
        if (current.All(l => l.Key is not null))
        {
            foreach (var (id, entry) in State.Libraries)
            {
                entry.Selected &= result.ContainsKey(id);
            }
        }

        _known = [.. result.Keys];
        return result;
    }

    /// <summary>Wybrane biblioteki wraz z powodem wstrzymania usuwania, jeśli któryś folder jest nieczytelny.</summary>
    private async Task<IReadOnlyList<ActiveLibrary>> ActiveLibrariesAsync(CancellationToken ct)
    {
        var current = RefreshLibraries();
        var result = new List<ActiveLibrary>();
        foreach (var (id, info) in current.OrderBy(l => l.Key, StringComparer.Ordinal))
        {
            var entry = State.Libraries[id];
            if (!entry.Selected || (entry.Kind == LibraryKind.Shows && !State.Series))
            {
                // Portal bez obsługi seriali nie zobaczy nawet nazwy biblioteki seriali.
                continue;
            }

            var reason = info.Key is null ? "not_ready" : null;
            foreach (var location in info.Locations)
            {
                switch (await FolderProbe.CheckAsync(location, ct).ConfigureAwait(false))
                {
                    case FolderState.Unreadable:
                        reason = "unreadable";
                        break;
                    case FolderState.Empty when !entry.ConfirmedEmpty.Contains(location):
                        reason ??= "empty";
                        break;
                    case FolderState.Readable:
                        // Potwierdzenie pustki jest jednorazowe: po pojawieniu się plików kolejna pustka znów jest podejrzana.
                        entry.ConfirmedEmpty.Remove(location);
                        break;
                }
            }

            result.Add(new ActiveLibrary(id, info.Key, info.Name, reason, State.Series && (entry.Kind == LibraryKind.Shows || entry.SeriesConfirmed)));
        }

        return _active = result;
    }

    private async Task CheckBlockedFoldersAsync(CancellationToken ct)
    {
        if ((await ActiveLibrariesAsync(ct).ConfigureAwait(false)).Any(l => l.Blocked))
        {
            return;
        }

        foreach (var (_, folder) in _blockedSeries.Values)
        {
            if (!await FolderProbe.IsSeriesReadableAsync(folder, ct).ConfigureAwait(false))
            {
                return;
            }
        }

        _blockedSeries.Clear();
        _hadBlocked = false;
        State.LastRunBlocked = false;
        _store.SaveState();
        _fullDiff = true;
        if (_syncError?.Code == "folders_blocked")
        {
            _syncError = null;
        }
    }

    private async Task<bool> SendLibrariesAsync(IReadOnlyList<ActiveLibrary> libraries, bool force, CancellationToken ct)
    {
        var list = libraries.Select(l => new LibraryPayload(l.LibraryId, ItemMapper.Limit(l.Name, 200)!)).ToList();
        var signature = JsonSerializer.Serialize(list, Wire.Json);
        if (!force && signature == State.SentLibraries)
        {
            return false;
        }

        var revision = ++State.Revision;
        _store.SaveState();
        await PostJobAsync("/libraries", Wire.Bytes(new LibrariesPayload(revision, list)), ct, HttpMethod.Put).ConfigureAwait(false);

        // Portal sam ukrywa kopie z bibliotek, których nie ma na liście.
        var ids = libraries.Select(l => l.LibraryId).ToHashSet();
        foreach (var copy in State.Copies.Where(c => !ids.Contains(c.Value.LibraryId)).Select(c => c.Key).ToList())
        {
            State.Copies.Remove(copy);
        }

        State.SentLibraries = signature;
        _store.SaveState();
        return true;
    }

    private sealed record ScanResult(HashSet<string> Present, List<Candidate> Candidates, HashSet<Guid> AllVersions);

    /// <summary>Pozycje, których dotyczyły zdarzenia, osobno według rodzaju.</summary>
    private sealed record Scope(HashSet<Guid> Movies, HashSet<Guid> Series, HashSet<Guid> Episodes)
    {
        public void Add(Guid id, string? type)
            => (type switch { ItemTypes.Series => Series, ItemTypes.Episode => Episodes, _ => Movies }).Add(id);
    }

    /// <summary>Czyta aktualny stan bibliotek. Z zakresem sprawdza tylko wskazane pozycje; reszta uchodzi za obecną.</summary>
    private async Task<ScanResult> CollectAsync(IReadOnlyList<ActiveLibrary> libraries, Scope? scope, HashSet<string>? forced, CancellationToken ct)
    {
        var byKey = libraries.Where(l => l.Key is not null).ToDictionary(l => l.Key!);
        var result = new ScanResult([], [], []);
        if (scope is null || scope.Movies.Count > 0)
        {
            CollectMovies(byKey, scope?.Movies, result);
        }
        else
        {
            result.Present.UnionWith(State.Copies.Where(c => c.Value.Type is null).Select(c => c.Key));
        }

        if (scope is null)
        {
            await CollectAllShowsAsync(byKey, forced, result, ct).ConfigureAwait(false);
        }
        else
        {
            await CollectChangedShowsAsync(byKey, scope, forced, result, ct).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>Z zakresem sprawdza dokładnie tylko wskazane filmy, ich wersje i kopie nieznane portalowi.</summary>
    private void CollectMovies(Dictionary<string, ActiveLibrary> byKey, HashSet<Guid>? scope, ScanResult result)
    {
        var movies = _catalog.ListMovies();
        var groups = scope is null ? null : movies.Where(m => scope.Contains(m.VersionId) || scope.Contains(m.GroupId)).Select(m => m.GroupId).ToHashSet();
        var withoutId = new HashSet<Guid>();
        var ghosts = 0;
        foreach (var movie in movies)
        {
            result.AllVersions.Add(movie.VersionId);
            foreach (var key in movie.LibraryKeys)
            {
                if (!byKey.TryGetValue(key, out var library))
                {
                    continue;
                }

                var copyId = _store.CopyId(library.LibraryId, movie.VersionId);
                var inScope = groups is null || groups.Contains(movie.GroupId) || scope!.Contains(movie.VersionId) || !State.Copies.ContainsKey(copyId);

                // „Duch”: Jellyfin 12.4 potrafi zostawić w bazie film, którego plik zniknął.
                if (inScope && !library.Blocked && !_catalog.FileExists(movie))
                {
                    ghosts++;
                    continue;
                }

                if (!movie.ProviderIds.HasAny)
                {
                    withoutId.Add(movie.VersionId);
                }

                result.Present.Add(copyId);
                if (inScope)
                {
                    result.Candidates.Add(new Candidate(copyId, movie, library.LibraryId, library.Blocked));
                }
            }
        }

        _withoutId = withoutId.Count;
        _ghosts = scope is null ? ghosts : Math.Max(_ghosts, ghosts);
    }

    /// <summary>Null, gdy pozycji nie udało się odczytać.</summary>
    private PreparedItem? Prepare(Candidate candidate, bool rereadCover = false)
    {
        try
        {
            var (id, copyId, libraryId) = (ItemId(candidate), candidate.CopyId, candidate.LibraryId);
            string? Cover(MovieDetails details) => _covers.GetSha(id, details.Cover, rereadCover, keepMissing: candidate.Blocked);
            var entry = new CopyEntry { LibraryId = libraryId, VersionId = id };
            byte[] json;
            byte[] compared;
            switch (candidate.Item)
            {
                case SeriesRef series:
                    var seriesDetails = _catalog.Read(series);
                    compared = json = Wire.Bytes(ItemMapper.Map(seriesDetails, copyId, libraryId, Cover(seriesDetails.Common), State.Fields));
                    entry.Type = ItemTypes.Series;
                    break;
                case EpisodeRef episode:
                    var file = ItemMapper.Map(_catalog.Read(episode, !candidate.Blocked), copyId, libraryId, candidate.SeriesCopyId!, State.Fields);
                    (json, compared) = (Wire.Bytes(file), Wire.Bytes(file with { AddedAt = null, Technical = file.Technical with { File = null } }));
                    entry.FileHash = FileHash(file.Technical);
                    (entry.Type, entry.SeriesCopyId, entry.Stamp) = (ItemTypes.Episode, candidate.SeriesCopyId, episode.Stamp);
                    break;
                default:
                    var movie = (MovieRef)candidate.Item;
                    var details = _catalog.Read(movie, !candidate.Blocked);
                    var item = ItemMapper.Map(movie, details, copyId, libraryId, Cover(details), State.Fields);
                    (json, compared) = (Wire.Bytes(item), Wire.Bytes(item with { AddedAt = null, Technical = item.Technical with { File = null } }));
                    entry.FileHash = FileHash(item.Technical);
                    break;
            }

            // Bez daty dodania: jej zmiana niczego nie wysyła. Dane o pliku mają osobny skrót, więc skróty ze starszych wersji pozostają ważne.
            entry.Hash = RequestSigner.Hash(compared);
            entry.Check = RequestSigner.Hash(json)[..CheckLength];
            return new PreparedItem(copyId, _compare ? WithCheck(json, entry.Check) : json, entry);
        }
#pragma warning disable CA1031 // Jeden uszkodzony wpis biblioteki nie może zatrzymać reszty ani Jellyfina.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            // Bez komunikatu wyjątku, bo może zawierać ścieżkę pliku.
            _log.LogWarning("Nie udało się odczytać pozycji {ItemId} ({Error})", ItemId(candidate), ex.GetType().Name);
            return null;
        }
    }

    /// <summary>16 znaków wystarczy do wykrycia zmiany, a przy tysiącach odcinków plik stanu jest mniejszy.</summary>
    private static string FileHash(TechnicalPayload technical) => RequestSigner.Hash(Wire.Bytes(technical.File))[..16];

    private static Guid ItemId(Candidate candidate) => candidate.Item switch
    {
        MovieRef movie => movie.VersionId,
        SeriesRef series => series.Id,
        EpisodeRef episode => episode.VersionId,
        _ => throw new InvalidOperationException()
    };

    private static byte[] Envelope(string start, IReadOnlyList<PreparedItem> items, string end)
    {
        using var stream = new MemoryStream();
        stream.Write(Encoding.UTF8.GetBytes(start));
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0)
            {
                stream.WriteByte((byte)',');
            }

            stream.Write(items[i].Json);
        }

        stream.Write(Encoding.UTF8.GetBytes(end));
        return stream.ToArray();
    }

    /// <summary>Zwraca numer przyjętego zadania.</summary>
    private async Task<string?> PostJobAsync(string path, byte[] body, CancellationToken ct, HttpMethod? method = null)
    {
        var job = await _client.SendAsync<JobAccepted>(Credentials(), method ?? HttpMethod.Post, path, body, ct).ConfigureAwait(false);
        if (Guid.TryParse(job.JobId, out var id))
        {
            _jobs.Add(id.ToString("D"));
            return _jobs[^1];
        }

        return null;
    }

    /// <summary>Po synchronizacji: wynik ostatniego zadania, świeży status i brakujące okładki.</summary>
    private async Task AfterSyncAsync(CancellationToken ct)
    {
        await CheckLastJobAsync(ct).ConfigureAwait(false);
        await PollStatusAsync(ct).ConfigureAwait(false);
        await UploadCoversAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Portal przetwarza zadania po kolei, więc koniec ostatniego oznacza koniec wszystkich.</summary>
    private async Task CheckLastJobAsync(CancellationToken ct)
    {
        var jobs = _jobs.ToList();
        _jobs.Clear();
        if (jobs.Count == 0 || await WaitForJobAsync(jobs[^1], _options.JobWait, ct).ConfigureAwait(false) is not { } last)
        {
            return;
        }

        if (last.Status == "failed")
        {
            throw JobFailed(last);
        }

        State.SkippedCount += await CountSkippedAsync(jobs, ct).ConfigureAwait(false);
        _store.SaveState();
    }

    /// <summary>Pełna synchronizacja jest udana dopiero wtedy, gdy portal wykona zadanie complete. Zwraca false, gdy jeszcze trwa.</summary>
    private async Task<bool> CheckRunAsync(TimeSpan wait, CancellationToken ct)
    {
        if (State.RunJobs is not { Count: > 0 } jobs)
        {
            return true;
        }

        JobStatus? complete;
        var skipped = 0;
        try
        {
            complete = await WaitForJobAsync(jobs[^1], wait, ct).ConfigureAwait(false);
            if (complete is null)
            {
                return false;
            }

            if (complete.Status == "done")
            {
                skipped = await CountSkippedAsync(jobs, ct).ConfigureAwait(false);
            }
        }
        catch (PortalException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            // Portal nie zna już tego zadania, więc wyniku nie poznamy.
            State.RunJobs = null;
            throw;
        }

        State.RunJobs = null;
        if (complete.Status == "failed")
        {
            throw JobFailed(complete);
        }

        if (State.PartialRun)
        {
            // To nie była pełna synchronizacja: ostrzeżenie zostaje, a zwykły przebieg ruszy po powrocie folderu.
            State.SkippedCount = skipped;
            _store.SaveState();
            return true;
        }

        State.LastFullSync = Now;
        State.RemovalSkipped = complete.Counts?.RemovalSkipped ?? false;
        State.SkippedCount = skipped;
        _syncError = null;
        _store.SaveState();
        _log.LogInformation("Portal przetworzył pełną synchronizację (pominięte pozycje: {Skipped}, usuwanie pominięte: {RemovalSkipped})", skipped, State.RemovalSkipped);
        return true;
    }

    /// <summary>Konflikt oznacza dla obsługi błędów nowy pełny przebieg, najwyżej raz na godzinę.</summary>
    private static PortalException JobFailed(JobStatus job)
        => new(job.Error is "incomplete_run" ? "incomplete_run" : "job_failed", HttpStatusCode.Conflict);

    /// <summary>Null, gdy portal nie skończył zadania w podanym czasie.</summary>
    private async Task<JobStatus?> WaitForJobAsync(string id, TimeSpan wait, CancellationToken ct)
    {
        var deadline = Now + wait;
        while (true)
        {
            var job = await _client.SendAsync<JobStatus>(Credentials(), HttpMethod.Get, "/sync/jobs/" + id, null, ct).ConfigureAwait(false);
            if (job.Status is "done" or "failed")
            {
                return job;
            }

            if (Now >= deadline)
            {
                return null;
            }

            await Task.Delay(_options.JobPoll, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Pominięte pozycje są w wyniku każdej partii osobno.</summary>
    private async Task<int> CountSkippedAsync(IReadOnlyList<string> jobs, CancellationToken ct)
    {
        var total = 0;
        foreach (var id in jobs)
        {
            var job = await _client.SendAsync<JobStatus>(Credentials(), HttpMethod.Get, "/sync/jobs/" + id, null, ct).ConfigureAwait(false);
            total += job.Counts?.Skipped?.Values.Sum() ?? 0;
        }

        return total;
    }

    private async Task UploadCoversAsync(CancellationToken ct)
    {
        if (Now < _coversNotBefore)
        {
            return;
        }

        // Jeden skrót najwyżej raz w tej serii, nawet jeśli portal ciągle o niego prosi.
        var tried = new HashSet<string>();
        while (true)
        {
            var progress = false;
            foreach (var sha in _missingCovers.Where(s => !_covers.IsRefused(s) && _coverRetry.GetValueOrDefault(s) <= Now))
            {
                if (!tried.Add(sha))
                {
                    continue;
                }

                if (_covers.Find(sha, out var stale) is not { } cover)
                {
                    if (stale is { } id)
                    {
                        MarkCoverDirty(id);
                    }

                    continue;
                }

                try
                {
                    await _client.SendAsync(Credentials(), HttpMethod.Put, "/covers/" + sha, cover.Bytes, cover.ContentType, ct).ConfigureAwait(false);
                    progress = true;
                    State.SentCovers++;
                    _coverRetry.Remove(sha);
                    _mismatchedCovers.Remove(sha);
                }
                catch (PortalException ex) when (ex.Status == HttpStatusCode.NotFound)
                {
                    _coversNotBefore = Now + _options.UnsupportedRetry;
                    _missingCovers = [];
                    _log.LogInformation("Portal nie przyjmuje jeszcze okładek");
                    return;
                }
                catch (PortalException ex) when (ex.Status is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnprocessableEntity or HttpStatusCode.UnsupportedMediaType)
                {
                    HandleRefusedCover(sha, ex.Code);
                }
            }

            _missingCovers = [];
            if (!progress)
            {
                return;
            }

            // Lista ma najwyżej 100 pozycji, więc pytamy o następne.
            await PollStatusAsync(ct).ConfigureAwait(false);
        }
    }

    private void HandleRefusedCover(string sha, string code)
    {
        _log.LogWarning("Portal odrzucił okładkę ({Code})", code);
        switch (code)
        {
            case "invalid_cover":
                _covers.Refuse(sha);
                break;
            case "cover_hash_mismatch":
                var changed = _covers.Recompute(sha);
                foreach (var id in changed)
                {
                    // Pozycja pójdzie jeszcze raz, już z właściwym skrótem.
                    MarkCoverDirty(id);
                }

                // Skrót się zgadza: jedna ponowna próba na wypadek uszkodzenia po drodze, potem koniec.
                if (!_mismatchedCovers.Add(sha))
                {
                    _covers.Refuse(sha);
                }

                break;
            default:
                // Chwilowe, np. cover_not_requested. Pierwszy raz wystarczy, że portal znów poprosi; potem zachowujemy odstęp.
                _coverRetry[sha] = _coverRetry.ContainsKey(sha) ? Now + _options.StatusInterval : DateTimeOffset.MinValue;
                break;
        }

        _covers.Save();
    }

    // ---------- widok dla strony ustawień ----------

    /// <summary>Odświeża listę bibliotek bez kontaktu z portalem, np. po otwarciu strony ustawień.</summary>
    public Task RefreshLibrariesAsync(CancellationToken ct) => IfIdleAsync(
        async token =>
        {
            await ActiveLibrariesAsync(token).ConfigureAwait(false);
            RefreshStats();
            _store.SaveState();
            _nextFolderCheck = DateTimeOffset.MinValue;
            Wake();
        },
        ct);

    private void Publish()
    {
        _view = BuildView();
        _portal = BuildPortal();
        _copies = BuildCopies(ItemTypes.Movie, ItemTypes.Episode);
        _favoriteCopies = BuildCopies(ItemTypes.Movie, ItemTypes.Series);
    }

    private PortalView BuildPortal() => new(
        Connected ? _store.Secrets.InstanceId : null,
        Connected ? _portalState : "disconnected",
        Connected ? _store.Secrets.PortalUrl : null,
        Connected && Permitted ? Credentials() : null,
        _history,
        _favorites,
        _statusAt,
        FirstImport);

    private CopyIndex BuildCopies(params string[] types) => new(
        State.Copies
            .Where(c => !c.Value.Rejected && types.Contains(c.Value.Type ?? ItemTypes.Movie) && c.Value.VersionId != Guid.Empty && State.Libraries.GetValueOrDefault(c.Value.LibraryId) is { Selected: true })
            .Select(c => (c.Key, c.Value.VersionId)),
        (State.LastFullSync, State.LastChange),
        State.RunJobs is not null);

    private SyncView BuildView() => new(
        Connected,
        _store.Secrets.PortalUrl,
        _store.Secrets.InstanceId,
        Connected ? _portalState : "disconnected",
        _connectionError,
        _syncError,
        _lastContact,
        State.LastFullSync,
        State.LastChange,
        State.FullSyncNeeded,
        false,
        State.Copies.Values.Count(c => c.Type != ItemTypes.Series),
        State.Copies.Values.Count(c => c.Rejected || c.Seen is not null),
        _ghosts,
        [.. State.Libraries
            .Where(l => _known.Contains(l.Key))
            .OrderBy(l => l.Value.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(l =>
            {
                var reason = _active.FirstOrDefault(a => a.LibraryId == l.Key)?.BlockedReason;
                return new LibraryView(l.Key, l.Value.Name, l.Value.Selected, reason, reason == "empty", l.Value.Kind ?? LibraryKind.Movies,
                    l.Value is { Selected: true, Kind: LibraryKind.Mixed, SeriesConfirmed: false }, _stats.GetValueOrDefault(l.Key));
            })],
        _withoutId,
        State.RunJobs is not null,
        State.RemovalSkipped,
        State.SkippedCount,
        ChangesPaused,
        State.Copies.Values.Count(c => c.Type == ItemTypes.Series),
        State.Series,
        [.. _blockedSeries.Values.Select(s => s.Title)],
        FirstImport ? BuildImport() : null,
        State.ImportedAt,
        State.FullSyncNeeded && State.LastFullSync is null,
        false,
        State.LastCompare,
        Consent.Http is not null,
        Consent.Certificate is not null,
        _store.Secrets.SecretExposed,
        Stopped);

    private ImportView BuildImport() => new(
        NothingSelected ? "libraries" : Stopped ? "stopped" : State.FullSyncNeeded && !State.PartialRun ? "waiting" : State.RunJobs is not null ? "processing" : "covers",
        _sentItems,
        _totalItems,
        State.SentCovers,
        _initialization is not null || State.Importing);
}
