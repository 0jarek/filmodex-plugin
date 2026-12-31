using System.Diagnostics;
using System.Net;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Portal;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Filmodex.Links;

/// <summary>
/// Prośby z portalu. Jedyne, co mogą zrobić, to ustawić ulubione na tak albo nie u osoby, którą plugin sam zna z linkId,
/// i tylko dla kopii z wybranych bibliotek, do których ta osoba ma dostęp.
/// </summary>
public sealed partial class FavoriteEngine
{
    private const int MaxRequests = 100;
    private const int MaxCopies = 50;
    private const int Attempts = 3;
    private const string Done = "done";
    private const string Superseded = "superseded";
    private const string NotAvailable = "not_available";
    private const string FailedResult = "failed";

    /// <summary>Trwające zapisy, żeby zauważyć równoczesny zapis Jellyfina.</summary>
    private readonly Dictionary<(Guid User, Guid Id), OpenWrite> _open = [];

    /// <summary>Jeden własny zapis naraz: prośba i odtwarzanie działają w osobnych pętlach.</summary>
    private readonly Lock _writes = new();

    private HashSet<string> _answered = [];
    private DateTimeOffset? _unsupportedAt;
    private int _listenFailures;

    /// <summary>Jedno pytanie o prośby razem z ich wykonaniem. Najwyżej jedno naraz, wołane w pętli.</summary>
    public async Task ListenAsync(CancellationToken ct)
    {
        var portal = _sync.Portal;
        var listed = Listed(portal);
        if (!portal.FavoritesEnabled || portal.StatusAt == _unsupportedAt || !_links.Linked.Values.Any(listed.ContainsKey))
        {
            await Task.Delay(_options.Quiet, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            var clock = Stopwatch.StartNew();
            var response = await AskAsync(ct).ConfigureAwait(false);
            var received = Now;
            Match();
            var requests = (response.Requests ?? []).Where(r => r is not null && Guid.TryParse(r.RequestId, out _)).Take(MaxRequests).ToList();
            var results = await ExecuteAsync(requests, received, ct).ConfigureAwait(false);
            if (results.Count > 0)
            {
                await _links.CallAsync(HttpMethod.Post, "/favorites/results", Wire.Bytes(new FavoriteResultsPayload(results)), null, ct).ConfigureAwait(false);
            }

            _listenFailures = 0;
            var ids = results.Select(r => r.RequestId).ToHashSet();
            var idle = ids.Count == 0 ? clock.Elapsed < _options.Pause : ids.IsSubsetOf(_answered);
            _answered = ids;
            if (idle)
            {
                await Task.Delay(_options.Pause, ct).ConfigureAwait(false);
            }
        }
        catch (PortalException ex)
        {
            if (ex.Status == HttpStatusCode.NotFound)
            {
                // Portal jeszcze tego nie obsługuje. Zapytamy znów po następnym /status.
                _unsupportedAt = portal.StatusAt;
                return;
            }

            if (ex.Status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                _sync.RequestStatus();
            }

            var wait = _options.ListenBackoff[Math.Min(_listenFailures, _options.ListenBackoff.Count - 1)] * (0.75 + (Random.Shared.NextDouble() / 2));
            if (_listenFailures++ == 0)
            {
                _log.LogWarning("Pytanie o ulubione nie powiodło się, błąd portalu: {Code}", ex.Code);
            }

            await Task.Delay(ex.RetryAfter is { } retry && retry > wait ? retry : wait, ct).ConfigureAwait(false);
        }
    }

    private async Task<FavoriteRequestsResponse> AskAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(_options.WaitSeconds) + _options.WaitMargin);
        try
        {
            return await _links.CallAsync<FavoriteRequestsResponse>(HttpMethod.Get, "/favorites/requests?wait=" + _options.WaitSeconds, null, 1, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PortalException("timeout");
        }
    }

    // ---------- wykonanie ----------

    private async Task<List<FavoriteResult>> ExecuteAsync(List<FavoriteRequest> requests, DateTimeOffset received, CancellationToken ct)
    {
        // Dwie prośby o ten sam tytuł naraz: liczy się tylko nowsza, a przy równym wieku ta podana później.
        var jobs = new List<Job>();
        foreach (var request in requests.OrderBy(r => r.AgeSeconds).ThenByDescending(requests.IndexOf))
        {
            var job = Plan(request, received);
            if (job.Result is null or Done && jobs.Exists(j => j.UserId == job.UserId && j.Scope.Intersect(job.Scope).Any()))
            {
                job.Result = Superseded;
            }

            jobs.Add(job);
        }

        var work = jobs.Where(j => j is { Result: null, Postponed: false }).ToList();
        if (work.Count > 0)
        {
            lock (_lock)
            {
                foreach (var key in work.SelectMany(j => j.Targets.Select(t => (j.UserId, t))))
                {
                    // Pozycja może jeszcze czekać na odtworzenie po poprzedniej prośbie. Ta prośba jest nowsza od decyzji tej osoby.
                    var open = _open.TryGetValue(key, out var waiting) ? waiting : _open[key] = new OpenWrite(key.Item1, key.t);
                    (open.Busy, open.UserFavorite) = (true, null);
                }
            }

            try
            {
                for (var attempt = 1; attempt <= Attempts && work.Any(j => j.Result is null); attempt++)
                {
                    foreach (var job in work.Where(j => j.Result is null))
                    {
                        lock (_writes)
                        {
                            Write(job);
                        }
                    }

                    await Task.Delay(_options.Settle, ct).ConfigureAwait(false);
                    foreach (var job in work.Where(j => j.Result is null))
                    {
                        Verify(job, last: attempt == Attempts);
                    }
                }
            }
            finally
            {
                lock (_lock)
                {
                    foreach (var key in work.SelectMany(j => j.Targets.Select(t => (j.UserId, t))))
                    {
                        // Wynik mówi o ulubionym. Cudzy stan, który mogliśmy cofnąć, sprawdza jeszcze RestoreAsync.
                        if (_open.GetValueOrDefault(key) is { Foreign: null, UserFavorite: null })
                        {
                            _open.Remove(key);
                        }
                        else if (_open.TryGetValue(key, out var open))
                        {
                            (open.Busy, open.Tries) = (false, 0);
                        }
                    }
                }
            }

            _log.LogInformation("Prośby o zmianę ulubionych: {Done} wykonanych, {Other} pozostałych", jobs.Count(j => j.Result == Done), jobs.Count(j => j.Result != Done));
        }

        return [.. jobs.Where(j => j.Result is not null).Select(j => new FavoriteResult(j.Request.RequestId!, j.Result!))];
    }

    /// <summary>Sprawdza uprawnienia i ustala, które pozycje trzeba zmienić.</summary>
    private Job Plan(FavoriteRequest request, DateTimeOffset received)
    {
        var job = new Job(request, received - TimeSpan.FromSeconds(Math.Clamp(request.AgeSeconds, 0, 7 * 86400)));
        var linkId = Guid.TryParse(request.LinkId, out var parsed) ? parsed.ToString("D") : null;
        var userId = _links.Linked.FirstOrDefault(l => l.Value == linkId).Key;
        var copies = _sync.FavoriteCopies;
        if (request.Favorite is not { } favorite || linkId is null || userId == Guid.Empty || !_users.CanSignIn(userId)
            || request.CopyIds is not { Count: > 0 and <= MaxCopies })
        {
            job.Result = NotAvailable;
            return job;
        }

        (job.UserId, job.LinkId) = (userId, linkId);
        var asked = request.CopyIds.Where(id => id is not null).Select(copies.VersionOf).OfType<Guid>().Distinct().ToList();

        // Inne wersje tego samego filmu też muszą należeć do wybranych bibliotek.
        var all = asked.SelectMany(_source.Versions).Concat(asked).Distinct().Where(id => copies.Of(id).Count > 0).ToList();
        var states = _source.Read(userId, all).ToDictionary(s => s.Id);
        var first = asked.FirstOrDefault(states.ContainsKey);
        if (first == Guid.Empty)
        {
            job.Result = NotAvailable;
            return job;
        }

        if (favorite)
        {
            // Oznaczenia przy wersji pobocznej Jellyfin nie pokazuje na liście „Ulubione”.
            job.Targets = [_source.Versions(first) is [var primary, ..] && states.ContainsKey(primary) ? primary : first];
        }
        else
        {
            job.Targets = [.. states.Values.Where(s => s.Favorite).Select(s => s.Id)];
        }

        job.Scope = [.. states.Keys];
        lock (_lock)
        {
            if (!_runtime.TryGetValue(linkId, out var link))
            {
                job.Result = NotAvailable;
            }
            else if (job.Targets.TrueForAll(id => states[id].Favorite == favorite))
            {
                job.Result = Done;
                foreach (var id in job.Scope)
                {
                    _open.GetValueOrDefault((userId, id))?.UserFavorite = null;
                }
            }
            else if (ChangedLater(link, job))
            {
                job.Result = Superseded;
            }
            else
            {
                while (link.Writes.TryPeek(out var old) && old < Now.AddMinutes(-1))
                {
                    link.Writes.Dequeue();
                }

                // Ponad limit: bez wyniku, więc portal poda tę prośbę jeszcze raz.
                job.Postponed = link.Writes.Count >= _options.WritesPerMinute;
                if (!job.Postponed)
                {
                    link.Writes.Enqueue(Now);
                }
            }
        }

        return job;
    }

    private void Write(Job job)
    {
        foreach (var id in job.Targets)
        {
            PlaybackState? foreign, ours;
            bool unmarked;
            lock (_lock)
            {
                if (_runtime.TryGetValue(job.LinkId!, out var link) && ChangedLater(link, job))
                {
                    job.Result = Superseded;
                    return;
                }

                // Tylko gdy sprawdzenie wykazało, że cofnęliśmy ten stan, i nic nowszego od tego czasu nie przyszło.
                var open = _open.GetValueOrDefault((job.UserId, id));
                foreign = open?.Undone is { } undone && ReferenceEquals(undone, open.Foreign) ? undone : null;
                (ours, unmarked) = (open?.Ours, open?.Unmarked == true);
            }

            Write(job.UserId, id, job.Request.Favorite!.Value, foreign, ours, unmarked);
        }
    }

    private void Write(Guid userId, Guid id, bool? favorite, PlaybackState? playback, PlaybackState? expected, bool unmarked)
    {
        _writing = true;
        try
        {
            _source.Write(userId, id, favorite, playback, expected);
        }
#pragma warning disable CA1031 // Zajęta baza Jellyfina to nieudana próba, a nie błąd całej partii.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.LogWarning("Zapis ulubionego nie powiódł się: {Error}", ex.GetType().Name);
        }
        finally
        {
            _writing = false;
        }

        if (playback is not null)
        {
            _links.Restored(userId, id, unmarked);
        }
    }

    /// <summary>Jellyfin zapisuje cały wiersz, więc równoczesny postęp mógł zgubić ulubione, a nasz zapis postęp.</summary>
    private void Verify(Job job, bool last)
    {
        Dictionary<Guid, PlaybackState?> before;
        lock (_lock)
        {
            before = job.Targets.ToDictionary(id => id, id => _open.GetValueOrDefault((job.UserId, id))?.Foreign);
        }

        var states = _source.Read(job.UserId, job.Targets).ToDictionary(s => s.Id);
        lock (_lock)
        {
            if (_links.Linked.GetValueOrDefault(job.UserId) != job.LinkId || states.Count < job.Targets.Count)
            {
                job.Result = NotAvailable;
                return;
            }

            if (_runtime.TryGetValue(job.LinkId!, out var link) && ChangedLater(link, job))
            {
                job.Result = Superseded;
                return;
            }

            var saved = states.Values.All(s => s.Favorite == job.Request.Favorite);
            var intact = true;
            foreach (var state in states.Values)
            {
                // Zapis, który przyszedł w trakcie odczytu, jest nowszy od niego i niczego nie dowodzi.
                if (_open.GetValueOrDefault((job.UserId, state.Id)) is { Foreign: { } foreign } open
                    && ReferenceEquals(foreign, before[state.Id]) && open.Lost(state.Playback))
                {
                    open.Undone = foreign;
                    intact = false;
                }
            }

            if (saved && (intact || last))
            {
                job.Result = Done;
            }
            else if (last)
            {
                job.Result = FailedResult;
            }
        }
    }

    private static bool ChangedLater(Runtime link, Job job) => job.Scope.Exists(id => link.File.Changed.TryGetValue(id, out var at) && at > job.WishedAt);

    private sealed class OpenWrite(Guid userId, Guid id)
    {
        public Guid UserId { get; } = userId;

        public Guid Id { get; } = id;

        /// <summary>Trwa prośba z portalu, więc odtwarzanie należy do niej.</summary>
        public bool Busy { get; set; }

        /// <summary>Stan oglądania po naszym ostatnim zapisie i jego chwila.</summary>
        public PlaybackState? Ours { get; set; }

        public DateTimeOffset WrittenAt { get; set; }

        /// <summary>Ulubione zmienione w tym czasie przez tę osobę.</summary>
        public bool? UserFavorite { get; set; }

        /// <summary>Nieudane próby odtworzenia po zakończeniu prośby.</summary>
        public int Tries { get; set; }

        /// <summary>Ostatni stan zapisany w tym czasie przez samego Jellyfina.</summary>
        public PlaybackState? Foreign { get; set; }

        /// <summary>Ten stan to odznaczenie „obejrzane” przez tę osobę.</summary>
        public bool Unmarked { get; set; }

        /// <summary>Stan, który nasz zapis cofnął i trzeba go odtworzyć.</summary>
        public PlaybackState? Undone { get; set; }

        /// <summary>W bazie leży dokładnie to, co sami zapisaliśmy, a nie to, co zapisał Jellyfin. Każdy inny stan jest nowszy.</summary>
        public bool Lost(PlaybackState current) => Foreign is not null && !Foreign.Same(current) && Ours?.Same(current) == true;
    }

    private sealed class Job(FavoriteRequest request, DateTimeOffset wishedAt)
    {
        public FavoriteRequest Request { get; } = request;

        public DateTimeOffset WishedAt { get; } = wishedAt;

        public Guid UserId { get; set; }

        public string? LinkId { get; set; }

        /// <summary>Wszystkie dostępne kopie tytułu: zmiana dowolnej z nich rozstrzyga konflikt.</summary>
        public List<Guid> Scope { get; set; } = [];

        public List<Guid> Targets { get; set; } = [];

        public bool Postponed { get; set; }

        public string? Result { get; set; }
    }
}
