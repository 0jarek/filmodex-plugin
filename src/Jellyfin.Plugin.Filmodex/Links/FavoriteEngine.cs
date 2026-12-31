using System.Net;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Sync;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Filmodex.Links;

public sealed record FavoriteOptions
{
    public TimeSpan Quiet { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan CompareInterval { get; init; } = TimeSpan.FromDays(1);

    /// <summary>
    /// Brak oznaczenia znaleziony samym porównaniem musi się utrzymać tyle czasu. Po powrocie pliku Jellyfin podłącza
    /// dane użytkownika dopiero przy odświeżeniu metadanych, więc pierwszy odczyt mógłby fałszywie pokazać brak.
    /// </summary>
    public TimeSpan Confirm { get; init; } = TimeSpan.FromMinutes(1);

    public TimeSpan BackoffBase { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan BackoffMax { get; init; } = TimeSpan.FromMinutes(30);

    public int MaxItems { get; init; } = 1000;

    /// <summary>Tyle portal może trzymać pytanie o prośby. Mieści się w limicie nginx i Cloudflare.</summary>
    public int WaitSeconds { get; init; } = 45;

    /// <summary>Zapas na sieć ponad WaitSeconds. Potem uznajemy połączenie za martwe.</summary>
    public TimeSpan WaitMargin { get; init; } = TimeSpan.FromSeconds(15);

    public IReadOnlyList<TimeSpan> ListenBackoff { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];

    /// <summary>Przerwa, gdy portal odpowiada od razu, a nic z tego nie wynika.</summary>
    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Po tylu od zapisu sprawdzamy, czy nie nadpisał go równoczesny zapis Jellyfina.</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(1);

    public int WritesPerMinute { get; init; } = 60;
}

/// <summary>
/// Ulubione. Ta część wysyła stan z Jellyfina, prośby z portalu są w FavoriteEngine.Requests.cs.
/// Blokada chroni tylko pamięć i pliki; zapytania do Jellyfina i portalu idą poza nią.
/// </summary>
public sealed partial class FavoriteEngine
{
    /// <summary>Jellyfin zgłasza zapis w tym samym wątku, więc tak odróżniamy własny zapis od zmiany użytkownika.</summary>
    [ThreadStatic]
    private static bool _writing;

    private static readonly TimeSpan KeepChanges = TimeSpan.FromHours(25);

    private readonly FavoriteStore _store;
    private readonly SyncEngine _sync;
    private readonly LinkEngine _links;
    private readonly IWatchSource _users;
    private readonly IFavoriteSource _source;
    private readonly ILogger<FavoriteEngine> _log;
    private readonly FavoriteOptions _options;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Runtime> _runtime = [];
    private IReadOnlyDictionary<Guid, string>? _matched;
    private DateTimeOffset _appliedStatus = DateTimeOffset.MinValue;
    private DateTimeOffset _nextCompare;
    private readonly PortalPause _pause = new();
    private CopyIndex? _seenCopies;
    private int _failures;

    public FavoriteEngine(FavoriteStore store, SyncEngine sync, LinkEngine links, IWatchSource users, IFavoriteSource source, ILogger<FavoriteEngine> log, FavoriteOptions options)
    {
        (_store, _sync, _links, _users, _source, _log, _options) = (store, sync, links, users, source, log, options);
        _nextCompare = Now + options.CompareInterval;
        Match();
    }

    /// <summary>Ostatni błąd wysyłania ulubionych, dla strony ustawień.</summary>
    public ErrorView? Error { get; private set; }

    private static DateTimeOffset Now => DateTimeOffset.UtcNow;

    // ---------- sygnał z Jellyfina, wywoływany w trakcie zapisu ----------

    public void Saved(Guid userId, Guid id, UserDataSaveReason reason, bool favorite, PlaybackState playback)
    {
        if (!_links.Linked.TryGetValue(userId, out var linkId))
        {
            return;
        }

        Match();
        lock (_lock)
        {
            if (!_runtime.TryGetValue(linkId, out var link))
            {
                return;
            }

            var write = _open.GetValueOrDefault((userId, id));
            if (write is not null && _writing)
            {
                (write.Ours, write.WrittenAt) = (playback, Now);
            }
            else if (write is not null)
            {
                (write.Foreign, write.Unmarked) = (playback, !playback.Played && (reason is UserDataSaveReason.TogglePlayed or UserDataSaveReason.UpdateUserData));
            }

            var known = Known(link);
            if (known.Contains(id) == favorite)
            {
                return;
            }

            _ = favorite ? known.Add(id) : known.Remove(id);
            var byUser = !_writing && (reason is UserDataSaveReason.UpdateUserRating or UserDataSaveReason.UpdateUserData);
            if (byUser)
            {
                link.File.Changed[id] = Now;
                write?.UserFavorite = favorite;
                link.Dirty = true;
            }

            link.Pending[id] = byUser || _writing || link.Pending.GetValueOrDefault(id);
            link.LastEvent = Now;
        }
    }

    // ---------- krok pętli ----------

    public async Task TickAsync(CancellationToken ct)
    {
        Match();
        Keep();
        var portal = _sync.Portal;
        if (!portal.FavoritesEnabled)
        {
            return;
        }

        var listed = Listed(portal);
        ApplyStatus(portal, listed);
        ScheduleCompare(_sync.FavoriteCopies);
        if (_pause.Active(portal.StatusAt))
        {
            return;
        }

        try
        {
            foreach (var (userId, linkId) in _links.Linked.Where(l => listed.ContainsKey(l.Value)))
            {
                await SendAsync(userId, linkId, ct).ConfigureAwait(false);
            }

            _failures = 0;
            Error = null;
        }
        catch (PortalException ex)
        {
            Error = new ErrorView(ex.Code, Now);
            _pause.Fail(ex, Backoff(_failures++));
            if (ex.Status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                _sync.RequestStatus();
            }

            _log.LogWarning("Favorites are waiting, portal error: {Code}", ex.Code);
        }
    }

    /// <summary>Zapisuje chwile zmian. Wywoływane w każdym kroku i przy zamykaniu Jellyfina.</summary>
    public void Keep()
    {
        lock (_lock)
        {
            foreach (var (linkId, link) in _runtime.Where(l => l.Value.Dirty))
            {
                foreach (var old in link.File.Changed.Where(c => c.Value < Now - KeepChanges).Select(c => c.Key).ToList())
                {
                    link.File.Changed.Remove(old);
                }

                _store.Save(linkId, link.File);
                link.Dirty = false;
            }
        }
    }

    /// <summary>Lista powiązań należy do LinkEngine. Tu tylko za nią podążamy.</summary>
    private void Match()
    {
        var linked = _links.Linked;
        lock (_lock)
        {
            if (ReferenceEquals(linked, _matched))
            {
                return;
            }

            _matched = linked;
            var ids = linked.Values.ToHashSet();
            foreach (var gone in _runtime.Keys.Where(id => !ids.Contains(id)).ToList())
            {
                _runtime.Remove(gone);
            }

            _store.Keep(ids);
            foreach (var id in ids.Where(id => !_runtime.ContainsKey(id)))
            {
                _runtime[id] = new Runtime(_store.Load(id));
            }
        }
    }

    private void ApplyStatus(PortalView portal, Dictionary<string, long> listed)
    {
        lock (_lock)
        {
            // Nowe powiązanie portal wymieni dopiero w następnym /status, a zwykły przychodzi co 15 minut.
            foreach (var link in _runtime.Where(l => !listed.ContainsKey(l.Key) && !l.Value.StatusAsked).Select(l => l.Value))
            {
                link.StatusAsked = true;
                _sync.RequestStatus();
            }

            if (portal.StatusAt == _appliedStatus)
            {
                return;
            }

            _appliedStatus = portal.StatusAt;
            foreach (var (linkId, link) in _runtime)
            {
                if (listed.TryGetValue(linkId, out var revision) && revision > link.File.Revision)
                {
                    // Nasz plik jest starszy niż portal, np. z kopii zapasowej: cały stan jeszcze raz.
                    link.File.Revision = revision;
                    foreach (var id in link.File.Sent.Keys.ToList())
                    {
                        link.File.Sent[id] = link.File.Sent[id] with { Resend = true };
                    }

                    (link.Dirty, link.Compare) = (true, true);
                }
            }
        }
    }

    private void ScheduleCompare(CopyIndex copies)
    {
        lock (_lock)
        {
            var daily = Now >= _nextCompare;
            if (daily)
            {
                _nextCompare = Now + _options.CompareInterval;
            }

            var (synced, added) = (false, false);
            if (!ReferenceEquals(copies, _seenCopies) && !copies.Processing)
            {
                synced = _seenCopies is not null && copies.Synced != _seenCopies.Synced;
                added = _seenCopies is not null && copies.HasMoreThan(_seenCopies);
                _seenCopies = copies;
            }

            foreach (var link in _runtime.Values)
            {
                if (daily || (synced && link.RetryAfterSync))
                {
                    link.Compare = link.RetryUnknown = true;
                    link.RetryAfterSync = false;
                }

                link.Compare |= added || (link.Doubts.Count > 0 && link.Doubts.Values.Any(d => d + _options.Confirm <= Now));
            }
        }
    }

    // ---------- wysyłanie stanu ----------

    private async Task SendAsync(Guid userId, string linkId, CancellationToken ct)
    {
        Runtime? link;
        Dictionary<Guid, bool> pending;
        bool compare, retry;
        lock (_lock)
        {
            if (!_runtime.TryGetValue(linkId, out link) || Now < link.NotBefore || (!link.Compare && (link.Pending.Count == 0 || Now < link.LastEvent + _options.Quiet)))
            {
                return;
            }

            (pending, compare, retry) = (new(link.Pending), link.Compare, link.RetryUnknown);
            link.Pending.Clear();
            link.Compare = link.RetryUnknown = false;
        }

        var finished = false;
        try
        {
            finished = await SendAsync(userId, linkId, link, pending, compare, retry, ct).ConfigureAwait(false);
        }
        finally
        {
            if (!finished)
            {
                lock (_lock)
                {
                    foreach (var (id, byUser) in pending)
                    {
                        link.Pending[id] = byUser || link.Pending.GetValueOrDefault(id);
                    }

                    link.Compare |= compare;
                    link.RetryUnknown |= retry;
                }
            }
        }
    }

    private async Task<bool> SendAsync(Guid userId, string linkId, Runtime link, Dictionary<Guid, bool> pending, bool compare, bool retry, CancellationToken ct)
    {
        var copies = _sync.FavoriteCopies;
        var favorites = compare ? _source.Favorites(userId).ToHashSet() : [];
        List<Guid> ask;
        lock (_lock)
        {
            ask = [.. pending.Keys.Concat(compare ? link.File.Sent.Keys.Select(copies.VersionOf).OfType<Guid>() : []).Distinct().Where(id => !favorites.Contains(id) && copies.Of(id).Count > 0)];
        }

        var states = _source.Read(userId, ask).ToDictionary(s => s.Id, s => s.Favorite);
        var changes = Changes(link, copies, favorites, states, pending, compare, retry);
        for (var (start, size) = (0, _options.MaxItems); start < changes.Count;)
        {
            var batch = changes.GetRange(start, Math.Min(size, changes.Count - start));
            long revision;
            lock (_lock)
            {
                if (_links.Linked.GetValueOrDefault(userId) != linkId)
                {
                    return true;
                }

                // Rewizja na dysku, zanim cokolwiek wyjdzie.
                revision = ++link.File.Revision;
                _store.Save(linkId, link.File);
            }

            try
            {
                var result = await _links.CallAsync<HistoryResult>(HttpMethod.Post, $"/links/{linkId}/favorites", Wire.Bytes(new FavoritesPayload(revision, batch)), 1, ct).ConfigureAwait(false);
                Accepted(linkId, link, batch, result);
                start += batch.Count;
            }
            catch (PortalException ex) when (ex.Status == HttpStatusCode.RequestEntityTooLarge && batch.Count > 1)
            {
                size = batch.Count / 2;
            }
            catch (PortalException ex) when (ex.Status is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                // O tym, czy powiązanie istnieje, rozstrzyga tylko /status.
                link.NotBefore = Now + Backoff(link.Failures++);
                _sync.RequestStatus();
                return false;
            }
        }

        link.Failures = 0;
        return true;
    }

    private List<FavoritePayload> Changes(Runtime link, CopyIndex copies, HashSet<Guid> favorites, Dictionary<Guid, bool> states, Dictionary<Guid, bool> pending, bool compare, bool retry)
    {
        var changes = new List<FavoritePayload>();
        lock (_lock)
        {
            if (compare)
            {
                // Zdarzenia, które przyszły w trakcie odczytu, są nowsze od niego.
                var known = favorites.ToHashSet();
                foreach (var id in link.Pending.Keys)
                {
                    _ = Known(link).Contains(id) ? known.Add(id) : known.Remove(id);
                }

                link.Known = known;
            }

            var sent = link.File.Sent;
            foreach (var version in favorites.Concat(states.Where(s => s.Value).Select(s => s.Key)))
            {
                foreach (var copyId in copies.Of(version))
                {
                    link.Doubts.Remove(copyId);
                    if (sent.GetValueOrDefault(copyId) is not { } known || known.Resend || (known.Unknown && (retry || pending.ContainsKey(version))))
                    {
                        changes.Add(new FavoritePayload(copyId, true));
                    }
                }
            }

            foreach (var version in states.Where(s => !s.Value).Select(s => s.Key))
            {
                foreach (var copyId in copies.Of(version).Where(sent.ContainsKey))
                {
                    if (sent[copyId].Unknown)
                    {
                        sent.Remove(copyId);
                        link.Dirty = true;
                    }
                    else if (pending.GetValueOrDefault(version) || (link.Doubts.TryGetValue(copyId, out var since) && since + _options.Confirm <= Now))
                    {
                        changes.Add(new FavoritePayload(copyId, false));
                    }
                    else
                    {
                        link.Doubts.TryAdd(copyId, Now);
                    }
                }
            }

            // Pozycja, której nie da się odczytać, nie jest wątpliwością, tylko brakiem danych.
            foreach (var copyId in link.Doubts.Keys.Where(id => copies.VersionOf(id) is not { } v || (compare && !states.ContainsKey(v))).ToList())
            {
                link.Doubts.Remove(copyId);
            }
        }

        return changes;
    }

    private void Accepted(string linkId, Runtime link, List<FavoritePayload> batch, HistoryResult result)
    {
        var unknown = (result.UnknownCopyIds ?? []).ToHashSet();
        lock (_lock)
        {
            foreach (var (copyId, favorite) in batch)
            {
                link.Doubts.Remove(copyId);
                if (favorite)
                {
                    link.File.Sent[copyId] = new SentFavorite { Unknown = unknown.Contains(copyId) };
                }
                else
                {
                    link.File.Sent.Remove(copyId);
                }
            }

            link.RetryAfterSync |= batch.Any(c => c.Favorite && unknown.Contains(c.CopyId));
            if (_runtime.ContainsKey(linkId))
            {
                _store.Save(linkId, link.File);
            }
        }

        if (result.Outdated > 0)
        {
            _sync.RequestStatus();
        }
    }

    /// <summary>Co wiemy o ulubionych tej osoby. Przed pierwszym porównaniem: to, co ma portal.</summary>
    private HashSet<Guid> Known(Runtime link)
        => link.Known ??= [.. link.File.Sent.Keys.Select(_sync.FavoriteCopies.VersionOf).OfType<Guid>()];

    private static Dictionary<string, long> Listed(PortalView portal)
    {
        var result = new Dictionary<string, long>();
        foreach (var link in portal.Favorites?.Links ?? [])
        {
            if (Guid.TryParse(link.LinkId, out var id))
            {
                result[id.ToString("D")] = link.LastRevision;
            }
        }

        return result;
    }

    private TimeSpan Backoff(int failures)
        => TimeSpan.FromSeconds(Math.Min(_options.BackoffMax.TotalSeconds, _options.BackoffBase.TotalSeconds * Math.Pow(2, Math.Min(failures, 10))) * (0.75 + (Random.Shared.NextDouble() / 2)));

    private sealed class Runtime(FavoriteFile file)
    {
        public FavoriteFile File { get; } = file;

        public bool Dirty { get; set; }

        public HashSet<Guid>? Known { get; set; }

        /// <summary>Zmienione pozycje. True: zmienił je człowiek albo prośba, więc brak oznaczenia jest pewny.</summary>
        public Dictionary<Guid, bool> Pending { get; } = [];

        public DateTimeOffset LastEvent { get; set; }

        /// <summary>Kopie bez oznaczenia, które czekają na drugi odczyt.</summary>
        public Dictionary<string, DateTimeOffset> Doubts { get; } = [];

        public bool Compare { get; set; } = true;

        public bool RetryUnknown { get; set; } = true;

        public bool RetryAfterSync { get; set; }

        public bool StatusAsked { get; set; }

        public DateTimeOffset NotBefore { get; set; } = DateTimeOffset.MinValue;

        public int Failures { get; set; }

        /// <summary>Chwile zapisów z ostatniej minuty, dla limitu.</summary>
        public Queue<DateTimeOffset> Writes { get; } = [];
    }
}
