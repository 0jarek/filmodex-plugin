using System.Collections.Frozen;
using System.Net;
using System.Security.Cryptography;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Sync;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Filmodex.Links;

public sealed record LinkOptions
{
    /// <summary>Tyle ciszy po ostatnim zdarzeniu, zanim wyjdzie historia.</summary>
    public TimeSpan Quiet { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Najdłuższe odkładanie; z zapasem na krok pętli mieści się w minucie, której oczekuje portal.</summary>
    public TimeSpan MaxQuiet { get; init; } = TimeSpan.FromSeconds(55);

    public TimeSpan CompareInterval { get; init; } = TimeSpan.FromDays(1);

    /// <summary>Co ile sprawdzać wydany kod, gdy strona z kodem jest już zamknięta.</summary>
    public TimeSpan WaitingInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Najczęstsze pytanie portalu o jeden kod, niezależnie od tego, jak często pyta strona.</summary>
    public TimeSpan TicketInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Zapas na różnicę zegarów, zanim uznamy kod za wygasły bez pytania portalu.</summary>
    public TimeSpan ExpiryMargin { get; init; } = TimeSpan.FromMinutes(10);

    public TimeSpan BackoffBase { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan BackoffMax { get; init; } = TimeSpan.FromMinutes(30);

    public int CodesPerHour { get; init; } = 5;

    public int MaxItems { get; init; } = 1000;
}

/// <summary>Dla zwykłego użytkownika: tylko to, co dotyczy jego samego.</summary>
public sealed record OwnLinkView(bool Available, bool Linked, string UserName, string? PortalUrl);

/// <param name="Ticket">Losowy bilet do sprawdzania tego jednego kodu bez sesji Jellyfina.</param>
public sealed record LinkCodeView(string Code, string Ticket);

/// <param name="State">waiting, active albo expired.</param>
public sealed record LinkCheckView(string State, string? AccountName);

public sealed record LinksView(
    bool Enabled,
    IReadOnlyList<LinkView> Links,
    IReadOnlyList<OrphanView> Orphans,
    IReadOnlyList<UserView> Users,
    ErrorView? Error,
    ErrorView? FavoritesError = null);

public sealed record LinkView(string LinkId, string? UserName, string? AccountName, DateTimeOffset Since, DateTimeOffset? LastSent);

/// <summary>Powiązanie, które portal zna, a plugin nie, np. po utracie pliku. Nie zgadujemy, czyje jest.</summary>
public sealed record OrphanView(string LinkId, string? AccountName);

public sealed record UserView(Guid Id, string Name);

/// <summary>
/// Łączenie kont i historia oglądania. Działa obok synchronizacji biblioteki i niczego w niej nie wymusza.
/// Blokada chroni tylko pamięć i pliki; żadne żądanie do portalu nie odbywa się pod blokadą.
/// Ta część: powiązania. Wysyłanie historii jest w LinkEngine.History.cs.
/// </summary>
public sealed partial class LinkEngine
{
    private readonly LinkStore _store;
    private readonly SyncEngine _sync;
    private readonly IWatchSource _source;
    private readonly PortalClient _client;
    private readonly ILogger<LinkEngine> _log;
    private readonly LinkOptions _options;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Runtime> _runtime = [];
    private readonly Dictionary<string, Ticket> _tickets = [];
    private readonly Dictionary<Guid, List<DateTimeOffset>> _codes = [];
    private readonly HashSet<Guid> _busy = [];
    private readonly Dictionary<string, string> _accountNames = [];
    private readonly Dictionary<string, DateTimeOffset> _ended = [];

    /// <summary>Połączone osoby. Zdarzenia wszystkich innych kończą się na sprawdzeniu tej listy.</summary>
    private volatile FrozenDictionary<Guid, string> _linked = FrozenDictionary<Guid, string>.Empty;

    private DateTimeOffset _appliedStatus = DateTimeOffset.MinValue;
    private DateTimeOffset _nextWaiting = DateTimeOffset.MinValue;
    private readonly PortalPause _pause = new();
    private int _failures;
    private ErrorView? _error;

    public LinkEngine(LinkStore store, SyncEngine sync, IWatchSource source, PortalClient client, ILogger<LinkEngine> log, LinkOptions options)
    {
        _store = store;
        _sync = sync;
        _source = source;
        _client = client;
        _log = log;
        _options = options;
        _nextCompare = Now + options.CompareInterval;
        RefreshLinked();
    }

    private static DateTimeOffset Now => DateTimeOffset.UtcNow;

    /// <summary>Połączone osoby i ich linkId. Nowy obiekt po każdej zmianie.</summary>
    public IReadOnlyDictionary<Guid, string> Linked => _linked;

    private List<LinkEntry> Links => _store.File.Links;

    // ---------- krok pętli ----------

    public async Task TickAsync(CancellationToken ct)
    {
        var portal = _sync.Portal;
        MatchInstance(portal);
        if (!portal.HistoryEnabled)
        {
            // Stary portal, blokada, pierwszy import albo brak kontaktu: nic nie wychodzi i nic się nie rozłącza.
            KeepCleared();
            return;
        }

        ApplyStatus(portal);
        if (_pause.Active(portal.StatusAt))
        {
            return;
        }

        try
        {
            await EndAsync(ct).ConfigureAwait(false);
            await CheckWaitingAsync(ct).ConfigureAwait(false);
            await SendHistoryAsync(ct).ConfigureAwait(false);
        }
        catch (PortalException ex)
        {
            HandleError(ex);
        }
    }

    // ---------- zwykły użytkownik ----------

    /// <param name="userId">Zawsze z sesji Jellyfina, nigdy z parametru żądania.</param>
    public OwnLinkView Own(Guid userId)
    {
        var portal = _sync.Portal;
        var name = _source.Users().FirstOrDefault(u => u.Id == userId).Name ?? string.Empty;
        return new OwnLinkView(portal.HistoryEnabled, _linked.ContainsKey(userId), name, portal.HistoryEnabled ? portal.Url : null);
    }

    public async Task<LinkCodeView> CreateCodeAsync(Guid userId, CancellationToken ct)
    {
        RequireEnabled();
        LinkEntry? previous;
        lock (_lock)
        {
            RequireUnlinked(userId);
            var times = _codes.TryGetValue(userId, out var list) ? list : _codes[userId] = [];
            times.RemoveAll(t => t < Now.AddHours(-1));
            if (times.Count >= _options.CodesPerHour || !_busy.Add(userId))
            {
                throw new PortalException("too_many_codes", HttpStatusCode.TooManyRequests);
            }

            previous = Links.Find(l => l.UserId == userId && l.State == LinkState.Waiting);
        }

        try
        {
            if (previous is not null)
            {
                // Poprzedni kod mógł już zadziałać, a my jeszcze o tym nie wiemy.
                await RefreshWaitingAsync(previous, ct).ConfigureAwait(false);
                lock (_lock)
                {
                    RequireUnlinked(userId);
                }
            }

            // Bez ponawiania: kod wraca tylko raz, więc po zgubionej odpowiedzi trzeba poprosić o nowy.
            var response = await CallAsync<LinkCodeResponse>(HttpMethod.Post, "/links/codes", "{}"u8.ToArray(), 1, CancellationToken.None).ConfigureAwait(false);
            if (Normalize(response.LinkId) is not { } linkId || response.Code is not { Length: > 0 and <= 32 })
            {
                throw new PortalException("bad_response", HttpStatusCode.BadGateway);
            }

            lock (_lock)
            {
                if (Links.Any(l => l.LinkId == linkId))
                {
                    throw new PortalException("bad_response", HttpStatusCode.BadGateway);
                }

                var entry = new LinkEntry { LinkId = linkId, UserId = userId, State = LinkState.Waiting, Since = Now, ExpiresAt = response.ExpiresAt };
                Links.Add(entry);
                if (_linked.ContainsKey(userId) || _source.UserExists(userId) == false)
                {
                    // W tym czasie połączył je administrator albo konto zniknęło.
                    End(entry);
                    throw new PortalException("already_linked", HttpStatusCode.Conflict);
                }

                _codes.GetValueOrDefault(userId)?.Add(Now);
                Replace(userId, linkId);
                _store.Save();

                foreach (var old in _tickets.Where(t => t.Value.Created < Now.AddHours(-1)).Select(t => t.Key).ToList())
                {
                    _tickets.Remove(old);
                }

                var ticket = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                _tickets[ticket] = new Ticket(linkId, Now) { Checked = Now };
                return new LinkCodeView(response.Code, ticket);
            }
        }
        finally
        {
            lock (_lock)
            {
                _busy.Remove(userId);
            }
        }
    }

    /// <summary>Stan wydanego kodu. Bilet nie daje niczego poza tą odpowiedzią.</summary>
    public async Task<LinkCheckView> CheckCodeAsync(string? value, CancellationToken ct)
    {
        LinkEntry? entry;
        Ticket? ticket;
        bool ask;
        lock (_lock)
        {
            if (value is null || !_tickets.TryGetValue(value, out ticket))
            {
                return new LinkCheckView("expired", null);
            }

            entry = Links.Find(l => l.LinkId == ticket.LinkId);
            ask = entry?.State == LinkState.Waiting && Now - ticket.Checked >= _options.TicketInterval;
            if (ask)
            {
                ticket.Checked = Now;
            }
        }

        if (ask && _sync.Portal.HistoryEnabled)
        {
            await RefreshWaitingAsync(entry!, ct).ConfigureAwait(false);
        }

        lock (_lock)
        {
            var state = Links.Find(l => l.LinkId == ticket.LinkId)?.State switch
            {
                LinkState.Active => "active",
                LinkState.Waiting => "waiting",
                _ => "expired"
            };
            return new LinkCheckView(state, state == "active" ? _accountNames.GetValueOrDefault(ticket.LinkId) : null);
        }
    }

    // ---------- administrator Jellyfina ----------

    public LinksView View()
    {
        var portal = _sync.Portal;
        if (!portal.HistoryEnabled)
        {
            return new LinksView(false, [], [], [], null);
        }

        var users = _source.Users();
        lock (_lock)
        {
            var known = Links.Select(l => l.LinkId).ToHashSet();
            return new LinksView(
                true,
                [.. Links.Where(l => l.State == LinkState.Active)
                    .Select(l => new LinkView(l.LinkId, users.FirstOrDefault(u => u.Id == l.UserId).Name, _accountNames.GetValueOrDefault(l.LinkId), l.Since, l.LastSent))
                    .OrderBy(l => l.UserName, StringComparer.CurrentCultureIgnoreCase)],
                [.. PortalLinks(portal).Keys.Where(id => !known.Contains(id) && !_ended.ContainsKey(id)).Select(id => new OrphanView(id, _accountNames.GetValueOrDefault(id)))],
                [.. users.Where(u => !_linked.ContainsKey(u.Id)).Select(u => new UserView(u.Id, u.Name))],
                _error);
        }
    }

    /// <summary>Nazwy kont portalu trzymamy tylko w pamięci, żeby administrator widział, kto jest z kim połączony.</summary>
    public async Task RefreshNamesAsync(CancellationToken ct)
    {
        var view = View();
        foreach (var id in view.Links.Where(l => l.AccountName is null).Select(l => l.LinkId).Concat(view.Orphans.Where(o => o.AccountName is null).Select(o => o.LinkId)))
        {
            try
            {
                var state = await CallAsync<LinkStateResponse>(HttpMethod.Get, "/links/" + id, null, 1, ct).ConfigureAwait(false);
                Remember(id, state.AccountName);
            }
            catch (PortalException ex) when (ex.Status is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                _sync.RequestStatus();
            }
            catch (PortalException)
            {
                // Bez nazwy lista nadal jest użyteczna.
                return;
            }
        }
    }

    public async Task<IReadOnlyList<PortalAccount>> AccountsAsync(CancellationToken ct)
    {
        RequireEnabled();
        var response = await CallAsync<AccountsResponse>(HttpMethod.Get, "/accounts", null, 1, ct).ConfigureAwait(false);
        return [.. (response.Accounts ?? []).Where(a => Normalize(a.AccountRef) is not null && !string.IsNullOrWhiteSpace(a.Name))];
    }

    public async Task ConnectAsync(Guid userId, string? accountRef, CancellationToken ct)
    {
        RequireEnabled();
        if (Normalize(accountRef) is not { } account || _source.UserExists(userId) != true)
        {
            throw new PortalException("missing_data", HttpStatusCode.BadRequest);
        }

        // Niedokończone rozłączenie blokowałoby to samo konto portalu.
        await EndAsync(ct).ConfigureAwait(false);
        LinkEntry entry;
        lock (_lock)
        {
            RequireUnlinked(userId);
            if (!_busy.Add(userId))
            {
                throw new PortalException("already_linked", HttpStatusCode.Conflict);
            }

            entry = new LinkEntry { LinkId = Guid.NewGuid().ToString("D"), UserId = userId, State = LinkState.Waiting, Since = Now, ExpiresAt = Now };
            Links.Add(entry);
            Replace(userId, entry.LinkId);

            // Zapis przed wysłaniem: po awarii portal może już mieć to powiązanie.
            _store.Save();
        }

        try
        {
            await CallAsync(HttpMethod.Put, "/links/" + entry.LinkId, Wire.Bytes(new LinkAccountPayload(account)), null, CancellationToken.None).ConfigureAwait(false);
            Activate(entry);
        }
        catch (PortalException ex)
        {
            lock (_lock)
            {
                if (ex.IsTransient)
                {
                    // Nie wiadomo, czy portal połączył konta. Wycofujemy to, żeby stan po obu stronach był ten sam.
                    End(entry);
                }
                else
                {
                    Remove(entry);
                }
            }

            throw;
        }
        finally
        {
            lock (_lock)
            {
                _busy.Remove(userId);
            }
        }
    }

    /// <summary>Wysyłanie ustaje od razu, także gdy portal nie odpowiada. DELETE poczeka wtedy na swoją kolej.</summary>
    public async Task DisconnectAsync(string? value, CancellationToken ct)
    {
        RequireEnabled();
        lock (_lock)
        {
            var linkId = Normalize(value);
            var entry = Links.Find(l => l.LinkId == linkId);
            if (entry is null)
            {
                if (linkId is null || !PortalLinks(_sync.Portal).ContainsKey(linkId))
                {
                    throw new PortalException("unknown_link", HttpStatusCode.NotFound);
                }

                entry = new LinkEntry { LinkId = linkId, Since = Now };
                Links.Add(entry);
            }

            End(entry);
        }

        _log.LogInformation("An administrator unlinked an account from the portal");
        try
        {
            await EndAsync(ct).ConfigureAwait(false);
        }
        catch (PortalException ex)
        {
            HandleError(ex);
        }
    }

    /// <summary>Usunięte konto Jellyfina kończy powiązanie. Nowe konto o tej samej nazwie ma inne ID i go nie dostanie.</summary>
    public void UserDeleted(Guid userId)
    {
        lock (_lock)
        {
            foreach (var entry in Links.Where(l => l.UserId == userId && l.State != LinkState.Ending).ToList())
            {
                End(entry);
            }

            _codes.Remove(userId);
        }
    }

    // ---------- uzgadnianie z portalem ----------

    /// <summary>Powiązania należą do jednej instancji. Po odłączeniu, cofnięciu albo nowej rejestracji tracą sens.</summary>
    private void MatchInstance(PortalView portal)
    {
        lock (_lock)
        {
            if (_store.File.InstanceId == portal.InstanceId && (portal.State != "revoked" || Links.Count == 0))
            {
                return;
            }

            foreach (var entry in Links.ToList())
            {
                Forget(entry);
            }

            _store.File.InstanceId = portal.InstanceId;
            _store.Save();
            RefreshLinked();
        }
    }

    private void ApplyStatus(PortalView portal)
    {
        if (portal.StatusAt == _appliedStatus)
        {
            return;
        }

        _appliedStatus = portal.StatusAt;
        var listed = PortalLinks(portal);
        lock (_lock)
        {
            foreach (var id in _ended.Where(e => e.Value < portal.StatusAt).Select(e => e.Key).ToList())
            {
                _ended.Remove(id);
            }

            foreach (var entry in Links.ToList())
            {
                if (entry.State != LinkState.Ending && _source.UserExists(entry.UserId) == false)
                {
                    End(entry);
                    continue;
                }

                var present = listed.TryGetValue(entry.LinkId, out var revision);
                switch (entry.State)
                {
                    case LinkState.Waiting when present:
                        Activate(entry);
                        break;
                    case LinkState.Waiting when entry.ExpiresAt + _options.ExpiryMargin < portal.StatusAt:
                    case LinkState.Active when !present && entry.Since < portal.StatusAt:
                        Remove(entry);
                        _log.LogInformation("An account link was ended in the portal");
                        break;
                    case LinkState.Active when revision > entry.Revision:
                        // Nasz plik jest starszy niż portal, np. z kopii zapasowej: cały stan jeszcze raz.
                        entry.Revision = revision;
                        _store.Save();
                        ResendAll(entry);
                        break;
                }
            }
        }
    }

    private async Task CheckWaitingAsync(CancellationToken ct)
    {
        if (Now < _nextWaiting)
        {
            return;
        }

        _nextWaiting = Now + _options.WaitingInterval;
        List<LinkEntry> waiting;
        lock (_lock)
        {
            waiting = [.. Links.Where(l => l.State == LinkState.Waiting && !_busy.Contains(l.UserId))];
        }

        foreach (var entry in waiting)
        {
            await RefreshWaitingAsync(entry, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Pyta portal o wydany kod. Błąd niczego nie zmienia: rozstrzygnie następne pytanie albo /status.</summary>
    private async Task RefreshWaitingAsync(LinkEntry entry, CancellationToken ct)
    {
        LinkStateResponse response;
        try
        {
            response = await CallAsync<LinkStateResponse>(HttpMethod.Get, "/links/" + entry.LinkId, null, 1, ct).ConfigureAwait(false);
        }
        catch (PortalException ex)
        {
            if (ex.Status == HttpStatusCode.NotFound)
            {
                _sync.RequestStatus();
            }

            return;
        }

        switch (response.State)
        {
            case "active":
                Remember(entry.LinkId, response.AccountName);
                Activate(entry);
                break;
            case "expired" or "ended":
                lock (_lock)
                {
                    if (entry.State == LinkState.Waiting)
                    {
                        Remove(entry);
                    }
                }

                break;
        }
    }

    /// <summary>Zgłasza portalowi zakończone powiązania. Portal zawsze odpowiada 204.</summary>
    private async Task EndAsync(CancellationToken ct)
    {
        List<LinkEntry> ending;
        lock (_lock)
        {
            ending = [.. Links.Where(l => l.State == LinkState.Ending)];
        }

        foreach (var entry in ending)
        {
            try
            {
                await CallAsync(HttpMethod.Delete, "/links/" + entry.LinkId, null, 1, ct).ConfigureAwait(false);
            }
            catch (PortalException ex) when (ex.Status is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
            }

            lock (_lock)
            {
                _ended[entry.LinkId] = Now;
                Remove(entry);
            }
        }
    }

    // ---------- zmiany stanu, zawsze pod blokadą ----------

    private void Activate(LinkEntry entry)
    {
        lock (_lock)
        {
            if (entry.State != LinkState.Waiting || !Links.Contains(entry))
            {
                return;
            }

            (entry.State, entry.Since, entry.ExpiresAt) = (LinkState.Active, Now, null);
            _store.Save();
            RefreshLinked();
            _log.LogInformation("An account was linked to the portal");
        }
    }

    /// <summary>Najwyżej jeden czekający kod na osobę: poprzednie kończymy także w portalu.</summary>
    private void Replace(Guid userId, string newest)
    {
        foreach (var old in Links.Where(l => l.UserId == userId && l.State == LinkState.Waiting && l.LinkId != newest).ToList())
        {
            End(old);
        }
    }

    private void End(LinkEntry entry)
    {
        Forget(entry);
        entry.State = LinkState.Ending;
        entry.UserId = Guid.Empty;
        Links.Add(entry);
        _store.Save();
        RefreshLinked();
    }

    private void Remove(LinkEntry entry)
    {
        Forget(entry);
        _store.Save();
        RefreshLinked();
    }

    private void Forget(LinkEntry entry)
    {
        Links.Remove(entry);
        _runtime.Remove(entry.LinkId);
        _accountNames.Remove(entry.LinkId);
        _store.DeleteHistory(entry.LinkId);
    }

    private void RefreshLinked()
    {
        foreach (var entry in Links.Where(l => l.State == LinkState.Active))
        {
            _runtime.TryAdd(entry.LinkId, new Runtime());
        }

        _linked = Links.Where(l => l.State == LinkState.Active).DistinctBy(l => l.UserId).ToFrozenDictionary(l => l.UserId, l => l.LinkId);
    }

    private void RequireUnlinked(Guid userId)
    {
        if (_linked.ContainsKey(userId))
        {
            throw new PortalException("already_linked", HttpStatusCode.Conflict);
        }
    }

    private void RequireEnabled()
    {
        var portal = _sync.Portal;

        // Zaraz po rejestracji pętla mogła jeszcze nie przypisać pliku do nowej instancji.
        MatchInstance(portal);
        if (!portal.HistoryEnabled)
        {
            throw new PortalException("links_unavailable", HttpStatusCode.Conflict);
        }
    }

    private void Remember(string linkId, string? name)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            lock (_lock)
            {
                _accountNames[linkId] = name.Length > 200 ? name[..200] : name;
            }
        }
    }

    // ---------- portal ----------

    private static string? Normalize(string? id) => Guid.TryParse(id, out var guid) && guid != Guid.Empty ? guid.ToString("D") : null;

    private static Dictionary<string, long> PortalLinks(PortalView portal)
    {
        var result = new Dictionary<string, long>();
        foreach (var link in portal.History?.Links ?? [])
        {
            if (Normalize(link.LinkId) is { } id)
            {
                result[id] = link.LastRevision;
            }
        }

        return result;
    }

    internal async Task<T> CallAsync<T>(HttpMethod method, string path, byte[]? body, int? attempts, CancellationToken ct)
        => await SignedAsync(c => _client.SendAsync<T>(c, method, path, body, ct, attempts)).ConfigureAwait(false);

    internal Task<byte[]> CallAsync(HttpMethod method, string path, byte[]? body, int? attempts, CancellationToken ct)
        => SignedAsync(c => _client.SendAsync(c, method, path, body, "application/json", ct, attempts));

    private async Task<T> SignedAsync<T>(Func<PortalCredentials, Task<T>> send)
    {
        var credentials = Credentials();
        try
        {
            return await send(credentials).ConfigureAwait(false);
        }
        catch (PortalException ex) when (ex.Status == HttpStatusCode.Unauthorized && !Credentials().Secret.AsSpan().SequenceEqual(credentials.Secret))
        {
            // Sekret zmienił się w trakcie żądania.
            return await send(Credentials()).ConfigureAwait(false);
        }
    }

    private PortalCredentials Credentials() => _sync.Portal.Credentials ?? throw new PortalException("not_connected", HttpStatusCode.BadRequest);

    /// <summary>Błąd zatrzymuje tylko historię. Synchronizacja biblioteki ma własną obsługę i nic o nim nie wie.</summary>
    private void HandleError(PortalException ex)
    {
        _error = new ErrorView(ex.Code, Now);
        _pause.Fail(ex, Backoff(_failures++));
        if (ex.Status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            _sync.RequestStatus();
        }

        _log.LogWarning("Watch history is waiting, portal error: {Code}", ex.Code);
    }

    private TimeSpan Backoff(int failures)
    {
        var seconds = Math.Min(_options.BackoffMax.TotalSeconds, _options.BackoffBase.TotalSeconds * Math.Pow(2, Math.Min(failures, 10)));
        return TimeSpan.FromSeconds(seconds * (0.75 + (Random.Shared.NextDouble() / 2)));
    }

    private sealed class Ticket(string linkId, DateTimeOffset created)
    {
        public string LinkId { get; } = linkId;

        public DateTimeOffset Created { get; } = created;

        public DateTimeOffset Checked { get; set; }
    }
}
