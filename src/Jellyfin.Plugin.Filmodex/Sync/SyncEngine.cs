using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Storage;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Filmodex.Sync;

/// <summary>
/// Cała logika synchronizacji. Stan zmienia zawsze jedna operacja naraz (bramka <see cref="_gate"/>).
/// Część główna: kolejność pracy, połączenie i reakcja na błędy. Wysyłanie danych jest w SyncEngine.Data.cs.
/// </summary>
public sealed partial class SyncEngine : IDisposable
{
    private readonly PluginStore _store;
    private readonly ICatalog _catalog;
    private readonly PortalClient _client;
    private readonly CoverService _covers;
    private readonly ILogger<SyncEngine> _log;
    private readonly SyncOptions _options;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Lock _interruptLock = new();
    private CancellationTokenSource? _interruptible;

    // Zapisywane przez zdarzenia biblioteki: tylko szybkie operacje w pamięci.
    private readonly ConcurrentDictionary<Guid, string> _dirty = new();
    private long _firstDirty;
    private long _lastDirty;
    private volatile bool _overflow;

    // Po starcie zawsze porównujemy całość: zdarzenia sprzed restartu mogły przepaść.
    private volatile bool _fullDiff = true;

    private string _portalState = "unknown";
    private IReadOnlyList<string> _missingCovers = [];
    private ErrorView? _connectionError;
    private ErrorView? _syncError;
    private DateTimeOffset? _lastContact;
    private DateTimeOffset _nextStatus = DateTimeOffset.MinValue;
    private readonly PortalPause _pause = new();
    private DateTimeOffset _nextFolderCheck = DateTimeOffset.MinValue;
    private DateTimeOffset _nextRunCheck = DateTimeOffset.MinValue;
    private DateTimeOffset _changesNotBefore = DateTimeOffset.MinValue;
    private DateTimeOffset _coversNotBefore = DateTimeOffset.MinValue;
    private bool _changesWaiting;
    private int _failures;
    private bool _hadBlocked;
    private volatile bool _fullRunning;
    private volatile bool _statusRequested;
    private HistoryStatus? _history;
    private FavoritesStatus? _favorites;
    private string? _initialization;
    private volatile int _sentItems;
    private volatile int _totalItems;
    private DateTimeOffset _statusAt = DateTimeOffset.MinValue;

    public SyncEngine(PluginStore store, ICatalog catalog, PortalClient client, CoverService covers, ILogger<SyncEngine> log, SyncOptions options)
    {
        _store = store;
        _catalog = catalog;
        _client = client;
        _covers = covers;
        _log = log;
        _options = options;
        _known = [.. State.Libraries.Keys];
        ApplyConsent();
        if (Connected && Consent.Http is not null)
        {
            _log.LogWarning("The connection to the portal is not encrypted, with the administrator's consent");
        }
        else if (Connected && Consent.Certificate is not null)
        {
            _log.LogWarning("The portal certificate is not checked, with the administrator's consent");
        }

        if (State.FullSyncNeeded && (State.LastRunBlocked || State.PartialRun))
        {
            // Ostrzeżenie trwa, dopóki folder nie wróci, także przez restart Jellyfina.
            _syncError = new ErrorView(State.LastRunBlocked ? "folders_blocked" : "read_errors", Now);
        }

        _view = BuildView();
        _portal = BuildPortal();
        _copies = BuildCopies(ItemTypes.Movie, ItemTypes.Episode);
        _favoriteCopies = BuildCopies(ItemTypes.Movie, ItemTypes.Series);
    }

    private volatile SyncView _view;
    private volatile PortalView _portal;
    private volatile CopyIndex _copies;
    private volatile CopyIndex _favoriteCopies;

    /// <summary>Połączenie z portalem i ostatni /status, dla historii oglądania.</summary>
    public PortalView Portal => _portal;

    /// <summary>Filmy i odcinki, które portal już zna, z bibliotek nadal wybranych do wysyłania.</summary>
    public CopyIndex Copies => _copies;

    /// <summary>To samo dla ulubionych: filmy i seriale, bez odcinków.</summary>
    public CopyIndex FavoriteCopies => _favoriteCopies;

    /// <summary>Prosi o świeży /status przy najbliższym kroku, ale nie wcześniej, niż pozwala przerwa po błędzie.</summary>
    public void RequestStatus()
    {
        _statusRequested = true;
        Wake();
    }

    /// <summary>Wywoływane, gdy potrzebna jest pełna synchronizacja. Uruchamia ją harmonogram Jellyfina.</summary>
    public Action? FullSyncRequested { get; set; }

    public SyncView View
    {
        get
        {
            var view = _view;
            return view with { Running = _fullRunning, Comparing = _comparing, Import = view.Import is { } import && _fullRunning ? import with { Stage = "sending", Sent = _sentItems, Total = _totalItems } : view.Import };
        }
    }

    private SyncState State => _store.State;

    private bool Connected => _store.Secrets is { PortalUrl: not null, InstanceId: not null, Secret: not null };

    // ---------- sygnały z Jellyfina ----------

    /// <param name="type">Rodzaj z <see cref="ItemTypes"/>: decyduje, co trzeba przeczytać.</param>
    public void MarkDirty(Guid itemId, string type = ItemTypes.Movie)
    {
        var now = Environment.TickCount64;
        if (_dirty.IsEmpty)
        {
            Interlocked.Exchange(ref _firstDirty, now);
        }

        Interlocked.Exchange(ref _lastDirty, now);
        if (_overflow)
        {
            return;
        }

        _dirty.TryAdd(itemId, type);

        // Count blokuje słownik, ale przy tym limicie i tak trwa mikrosekundy.
        if (_dirty.Count > _options.MaxDirty)
        {
            _overflow = true;
            _dirty.Clear();
        }
    }

    public void RequestFullDiff()
    {
        _fullDiff = true;
        Wake();
    }

    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    public Task WaitForWorkAsync(TimeSpan limit, CancellationToken ct) => _wake.WaitAsync(limit, ct);

    // ---------- jeden krok pętli ----------

    /// <summary>Sprawdza, co jest do zrobienia, i to robi. Błędy portalu zapisuje w stanie zamiast je zgłaszać.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        if (!Connected || !Permitted || _fullRunning)
        {
            return;
        }

        if (Now >= _nextStatus || (_statusRequested && !_pause.Active(_statusAt)))
        {
            await GuardedAsync(PollStatusAsync, ct).ConfigureAwait(false);
        }

        if (_portalState != "active" || _pause.Active(_statusAt))
        {
            return;
        }

        if (FirstImport && State.Outbox is not null)
        {
            await GuardedAsync(DropOutboxAsync, ct).ConfigureAwait(false);
        }

        if (State.Outbox is not null && !await GuardedAsync(FlushOutboxAsync, ct).ConfigureAwait(false))
        {
            return;
        }

        if (State.RunJobs is not null && Now >= _nextRunCheck)
        {
            _nextRunCheck = Now + _options.RunCheckInterval;
            if (!await GuardedAsync(async token => await CheckRunAsync(TimeSpan.Zero, token).ConfigureAwait(false), ct).ConfigureAwait(false))
            {
                return;
            }
        }

        if (_catalog.IsScanRunning)
        {
            return;
        }

        if (_changesWaiting && !ChangesPaused)
        {
            _changesWaiting = false;
            _fullDiff = true;
        }

        if (_overflow && !FirstImport)
        {
            await GuardedAsync(
                _ =>
                {
                    _overflow = false;
                    State.FullSyncNeeded = true;
                    _store.SaveState();
                    return Task.CompletedTask;
                },
                ct).ConfigureAwait(false);
        }

        if ((_hadBlocked || State.LastRunBlocked) && Now >= _nextFolderCheck)
        {
            _nextFolderCheck = Now + _options.FolderCheckInterval;
            await GuardedAsync(CheckBlockedFoldersAsync, ct).ConfigureAwait(false);
        }

        if (_fullRunning)
        {
            // Zadanie ruszyło w trakcie tego kroku.
            return;
        }

        if (State.FullSyncNeeded && !Stopped && !State.LastRunBlocked && !NothingSelected && Now >= (State.AutoFullNotBefore ?? DateTimeOffset.MinValue))
        {
            FullSyncRequested?.Invoke();
            return;
        }

        if (_forceFull || (State.CompareNeeded && !Stopped && !NothingSelected && Now >= _compareNotBefore))
        {
            FullSyncRequested?.Invoke();
            return;
        }

        // Zmiany z czasu pierwszego importu zostają w _dirty i _fullDiff. Po restarcie odtwarza je porównanie całości.
        // Bez żadnego wyboru, np. po utracie pliku stanu, pusta lista bibliotek usunęłaby z portalu wszystko.
        if (!FirstImport && !NothingSelected && (_fullDiff || DirtyReady() || RefreshReady()))
        {
            await GuardedAsync(SendChangesAsync, ct).ConfigureAwait(false);
        }
        else if (_missingCovers.Count > 0 && !(FirstImport && Stopped) && Now >= _coversNotBefore)
        {
            await GuardedAsync(UploadCoversAsync, ct).ConfigureAwait(false);
        }
    }

    // ---------- operacje ze strony ustawień ----------

    public async Task RegisterAsync(string? portalUrl, string? code, string? name, string jellyfinVersion, CancellationToken ct, bool allowHttp = false, bool skipCertificate = false)
    {
        var (url, consent) = CheckAddress(portalUrl, allowHttp, skipCertificate);
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(name))
        {
            throw new PortalException("missing_data", HttpStatusCode.BadRequest);
        }

        Interrupt();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _client.Consent = consent;

            // Kod jest jednorazowy: zamknięcie strony nie może przerwać odbierania sekretu.
            var response = await _client.RegisterAsync(
                url, new RegisterRequest(code.Trim(), name.Trim(), jellyfinVersion, AppInfo.Version, AppInfo.ContractVersion), CancellationToken.None).ConfigureAwait(false);
            if (!Guid.TryParse(response.InstanceId, out var instance) || !IsSecret(response.Secret))
            {
                throw new PortalException("bad_response", HttpStatusCode.BadGateway);
            }

            var secrets = _store.Secrets;
            (secrets.PortalUrl, secrets.InstanceId, secrets.Secret, secrets.PendingSecret) = (url, instance.ToString("D"), response.Secret, null);
            (secrets.HttpConsent, secrets.CertificateConsent) = (consent.Http, consent.Certificate);
            (secrets.SecretExposed, secrets.PendingExposed) = (consent.Exposes(new Uri(url)), false);
            _store.SaveSecrets();

            if (State.InstanceId != secrets.InstanceId)
            {
                // Nowa instancja: administrator jeszcze raz świadomie wybiera biblioteki.
                foreach (var library in State.Libraries.Values)
                {
                    library.Selected = false;
                }
            }

            ForgetPortalData();
            State.InstanceId = secrets.InstanceId;
            _store.SaveState();
            _portalState = response.Status;
            _connectionError = _syncError = null;
            _failures = 0;
            _nextStatus = DateTimeOffset.MinValue;
            _pause.Clear();
            _log.LogInformation("This server is registered in the portal");
        }
        finally
        {
            ApplyConsent();
            Publish();
            _gate.Release();
            Wake();
        }
    }

    /// <summary>
    /// Zmienia adres portalu albo zgody bez ponownej rejestracji. Nowy adres zostaje dopiero, gdy odpowie z niego ten sam portal.
    /// Cofnięcie zgody działa zawsze i od razu, także gdy portal nie odpowiada.
    /// </summary>
    public Task SaveAddressAsync(string? portalUrl, bool allowHttp, bool skipCertificate, CancellationToken ct) => ExclusiveAsync(
        async _ =>
        {
            var secrets = _store.Secrets;
            if (!Connected)
            {
                throw new PortalException("not_connected", HttpStatusCode.BadRequest);
            }

            if (PortalAddress.Normalize(portalUrl) == secrets.PortalUrl)
            {
                var same = PortalConsent.For(secrets.PortalUrl!, allowHttp, skipCertificate);
                (secrets.HttpConsent, secrets.CertificateConsent) = (same.Http, same.Certificate);
                _store.SaveSecrets();
                StartOver();
                ApplyConsent();
                if (Permitted)
                {
                    await WithErrorsAsync(token => PollStatusAsync(1, token), CancellationToken.None).ConfigureAwait(false);
                }

                return;
            }

            var (url, consent) = CheckAddress(portalUrl, allowHttp, skipCertificate);
            var old = (secrets.PortalUrl, secrets.HttpConsent, secrets.CertificateConsent);
            var saved = false;
            try
            {
                (secrets.PortalUrl, secrets.HttpConsent, secrets.CertificateConsent) = (url, consent.Http, consent.Certificate);
                _client.Consent = consent;
                await PollStatusAsync(1, CancellationToken.None).ConfigureAwait(false);
                saved = true;
                StartOver(_portalState);
                _log.LogInformation("The portal address was changed");
            }
            finally
            {
                if (!saved)
                {
                    (secrets.PortalUrl, secrets.HttpConsent, secrets.CertificateConsent) = old;
                    StartOver();
                }

                _store.SaveSecrets();
                ApplyConsent();
            }
        },
        ct);

    public Task SelectLibrariesAsync(IReadOnlyCollection<string> libraryIds, CancellationToken ct) => ExclusiveAsync(
        _ =>
        {
            RefreshLibraries();
            var changed = false;
            foreach (var (id, library) in State.Libraries)
            {
                var selected = libraryIds.Contains(id);
                changed |= selected != library.Selected;

                // Strona podpisuje bibliotekę mieszaną „filmy i seriale”, więc nowe zaznaczenie jest zgodą na oba rodzaje.
                library.SeriesConfirmed = selected && (library.SeriesConfirmed || !library.Selected);
                library.Selected = selected;
            }

            RestartFirstImport(changed);
            _store.SaveState();
            RequestFullDiff();
            return Task.CompletedTask;
        },
        ct);

    /// <summary>Administrator zgadza się, żeby z biblioteki mieszanej wybranej jeszcze dla samych filmów wychodziły też seriale.</summary>
    public Task ConfirmSeriesAsync(string libraryId, CancellationToken ct) => ExclusiveAsync(
        _ =>
        {
            if (State.Libraries.TryGetValue(libraryId, out var library) && library is { Selected: true, Kind: LibraryKind.Mixed })
            {
                library.SeriesConfirmed = true;
                RestartFirstImport(true);
                _store.SaveState();
                RequestFullDiff();
            }

            return Task.CompletedTask;
        },
        ct);

    /// <summary>Administrator potwierdza, że puste foldery biblioteki są puste celowo.</summary>
    public Task ConfirmEmptyAsync(string libraryId, CancellationToken ct) => ExclusiveAsync(
        async token =>
        {
            RefreshLibraries();
            if (State.Libraries.TryGetValue(libraryId, out var library))
            {
                foreach (var location in library.Locations)
                {
                    if (await FolderProbe.CheckAsync(location, token).ConfigureAwait(false) == FolderState.Empty && !library.ConfirmedEmpty.Contains(location))
                    {
                        library.ConfirmedEmpty.Add(location);
                    }
                }

                _nextFolderCheck = DateTimeOffset.MinValue;
                await ActiveLibrariesAsync(token).ConfigureAwait(false);
                _store.SaveState();
                RequestFullDiff();
            }
        },
        ct);

    public Task CheckStatusAsync(CancellationToken ct)
        => IfIdleAsync(token => Connected ? WithErrorsAsync(PollStatusAsync, token) : Task.CompletedTask, ct);

    public Task RotateSecretAsync(CancellationToken ct) => ExclusiveAsync(
        async _ =>
        {
            // Nowy sekret zapisujemy obok starego. Stary odchodzi dopiero po pierwszym udanym żądaniu z nowym.
            var response = await _client.SendAsync<RotateResponse>(Credentials(), HttpMethod.Post, "/secret/rotate", [], CancellationToken.None).ConfigureAwait(false);
            if (!IsSecret(response.Secret))
            {
                throw new PortalException("bad_response", HttpStatusCode.BadGateway);
            }

            _store.Secrets.PendingSecret = response.Secret;
            _store.Secrets.PendingExposed = Consent.Exposes(new Uri(_store.Secrets.PortalUrl!));
            _store.SaveSecrets();
            await PollStatusAsync(CancellationToken.None).ConfigureAwait(false);
        },
        ct);

    /// <summary>Usuwa lokalne połączenie. Wcześniej, jeśli się da, prosi portal o ukrycie bibliotek.</summary>
    public Task DisconnectAsync(CancellationToken ct) => ExclusiveAsync(
        async token =>
        {
            // „unknown” to stan tuż po starcie Jellyfina: portal może już pokazywać filmy, więc też próbujemy.
            if (Connected && _portalState is ("active" or "unknown"))
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(_options.DisconnectWait);
                try
                {
                    State.Revision++;
                    _store.SaveState();
                    await _client.SendAsync<JobAccepted>(Credentials(), HttpMethod.Put, "/libraries", Wire.Bytes(new LibrariesPayload(State.Revision, [])), limit.Token).ConfigureAwait(false);
                }
                catch (PortalException ex)
                {
                    _log.LogWarning("The portal did not accept the empty library list while disconnecting ({Code})", ex.Code);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    _log.LogWarning("The portal did not answer while disconnecting");
                }
            }

            var secrets = _store.Secrets;
            secrets.PortalUrl = secrets.InstanceId = secrets.Secret = secrets.PendingSecret = secrets.HttpConsent = secrets.CertificateConsent = null;
            secrets.SecretExposed = secrets.PendingExposed = false;
            _store.SaveSecrets();
            ApplyConsent();
            ForgetPortalData();
            _store.SaveState();
            _portalState = "unknown";
            _connectionError = _syncError = null;
        },
        ct);

    public void Dispose()
    {
        _gate.Dispose();
        _wake.Dispose();
    }

    // ---------- połączenie ----------

    private PortalConsent Consent => new(_store.Secrets.HttpConsent, _store.Secrets.CertificateConsent);

    /// <summary>False: adres jest bez szyfrowania, a administrator się na to nie zgodził albo cofnął zgodę. Nic wtedy nie wychodzi.</summary>
    private bool Permitted => _store.Secrets.PortalUrl is not { } url || Consent.Permits(new Uri(url));

    private static (string Url, PortalConsent Consent) CheckAddress(string? portalUrl, bool allowHttp, bool skipCertificate)
    {
        var url = PortalAddress.Normalize(portalUrl) ?? throw new PortalException("invalid_url", HttpStatusCode.BadRequest);
        var consent = PortalConsent.For(url, allowHttp, skipCertificate);
        return consent.Permits(new Uri(url)) ? (url, consent) : throw new PortalException(PortalException.HttpConsent, HttpStatusCode.BadRequest);
    }

    private void ApplyConsent()
    {
        _client.Consent = Consent;
        if (Connected && !Permitted)
        {
            _connectionError = new ErrorView(PortalException.HttpConsent, Now);
        }
    }

    /// <summary>Po zmianie adresu lub zgody stare przerwy po błędach nic już nie znaczą.</summary>
    private void StartOver(string state = "unknown")
    {
        _portalState = state;
        _connectionError = null;
        _failures = 0;
        _pause.Clear();
        if (state == "unknown")
        {
            _nextStatus = DateTimeOffset.MinValue;
        }
    }

    /// <summary>
    /// Do końca pierwszego importu wychodzą tylko biblioteki, pełny przebieg i okładki.
    /// O końcu decyduje portal. Starszy portal nie podaje tego pola, więc czekamy na zadania pierwszego przebiegu,
    /// chyba że skończył się on bez complete: wtedy zmiany wychodzą jak dotąd.
    /// </summary>
    private bool FirstImport => Connected && _initialization switch
    {
        "importing" => true,
        "complete" => false,
        _ => State.LastFullSync is null && (State.RunJobs is not null || State.Copies.Count == 0)
    };

    /// <summary>Tuż po połączeniu. Pusty przebieg zakończyłby pierwszy import, zanim administrator wybierze biblioteki.</summary>
    private bool NothingSelected => State.SentLibraries is null && !State.Libraries.Values.Any(l => l.Selected);

    /// <summary>Zwykła wysyłka zmian czeka, więc nowy wybór bibliotek trafia do portalu nowym pełnym przebiegiem.</summary>
    private void RestartFirstImport(bool changed)
    {
        if (changed && FirstImport)
        {
            RequireFullSync();
        }
    }

    private Task DropOutboxAsync(CancellationToken ct)
    {
        // Jej treść znajdzie porównanie po imporcie, bo te kopie nie są jeszcze zapisane jako wysłane.
        State.Outbox = null;
        _fullDiff = true;
        _store.SaveState();
        return Task.CompletedTask;
    }

    private bool Stopped => Now < State.StoppedUntil;

    private bool ChangesPaused => Now < _changesNotBefore;

    private static DateTimeOffset Now => DateTimeOffset.UtcNow;

    private static bool IsSecret(string? value)
    {
        Span<byte> buffer = stackalloc byte[64];
        return value is not null && Convert.TryFromBase64String(value, buffer, out var length) && length == 32;
    }

    private PortalCredentials Credentials(bool pending = false)
    {
        var s = _store.Secrets;
        return Connected
            ? new PortalCredentials(s.PortalUrl!, s.InstanceId!, Convert.FromBase64String(pending ? s.PendingSecret! : s.Secret!))
            : throw new PortalException("not_connected", HttpStatusCode.BadRequest);
    }

    private Task PollStatusAsync(CancellationToken ct) => PollStatusAsync(null, ct);

    private async Task PollStatusAsync(int? attempts, CancellationToken ct)
    {
        _nextStatus = Now + _options.StatusInterval;
        _statusRequested = false;
        var asked = Now;
        PortalStatus status;
        if (_store.Secrets.PendingSecret is not null)
        {
            try
            {
                status = await _client.SendAsync<PortalStatus>(Credentials(pending: true), HttpMethod.Get, "/status", null, ct, attempts).ConfigureAwait(false);
                (_store.Secrets.Secret, _store.Secrets.SecretExposed) = (_store.Secrets.PendingSecret, _store.Secrets.PendingExposed);
            }
            catch (PortalException ex) when (ex.Status == HttpStatusCode.Unauthorized)
            {
                // Nowy sekret przepadł (np. minęły 24 godziny). Stary nadal działa.
                status = await _client.SendAsync<PortalStatus>(Credentials(), HttpMethod.Get, "/status", null, ct, attempts).ConfigureAwait(false);
            }

            _store.Secrets.PendingSecret = null;
            _store.Secrets.PendingExposed = false;
            _store.SaveSecrets();
        }
        else
        {
            status = await _client.SendAsync<PortalStatus>(Credentials(), HttpMethod.Get, "/status", null, ct, attempts).ConfigureAwait(false);
        }

        _lastContact = Now;
        _connectionError = null;
        if (_portalState != status.Status)
        {
            _log.LogInformation("The status of this server in the portal: {State}", status.Status is "pending" or "active" or "blocked" or "revoked" ? status.Status : "unknown");
        }

        _portalState = status.Status;
        _history = status.History;
        _favorites = status.Favorites;
        _compare = status.Compare == true;
        ReadInitialization(status.Initialization);
        _statusAt = asked;
        _missingCovers = status.MissingCovers ?? [];
        ReadRefreshRequests(status.RefreshCopies);
        if (status.ContractVersion != AppInfo.ContractVersion)
        {
            _portalState = "unsupported";
            throw new PortalException("unsupported_contract", HttpStatusCode.BadRequest);
        }

        // Pełna synchronizacja trwa długo, a historia nie musi na nią czekać.
        _portal = BuildPortal();
        if (status.LastRevision > State.Revision)
        {
            // Lokalny stan jest starszy niż portal, np. po przywróceniu kopii zapasowej.
            State.Revision = status.LastRevision;
            if (_compare && !FirstImport)
            {
                (State.CompareNeeded, _compareNotBefore) = (true, DateTimeOffset.MinValue);
            }
            else
            {
                RequireFullSync();
            }
        }

        ReadFullSyncRequest(status.FullSync);

        // Seriale mają sens tylko razem z odcinkami. Portal bez itemTypes przyjmuje same filmy.
        var series = status.ItemTypes is { } types && types.Contains(ItemTypes.Series) && types.Contains(ItemTypes.Episode);
        if (series != State.Series)
        {
            State.Series = series;
            RequireFullSync();
        }

        var fields = (status.Fields ?? []).Where(ItemMapper.KnownFields.Contains).Distinct().Order(StringComparer.Ordinal).ToList();
        if (!fields.SequenceEqual(State.Fields))
        {
            State.Fields = fields;
            RequireFullSync();
        }

        _store.SaveState();
    }

    private void ReadInitialization(string? value)
    {
        _initialization = value;
        if (value == "importing")
        {
            State.Importing = true;
            if (!State.FullSyncNeeded || State.PartialRun)
            {
                // Zostało przetwarzanie albo okładki, więc koniec może nadejść w każdej chwili.
                _nextStatus = Now + _options.ImportStatusInterval;
            }
        }
        else if (value == "complete" && State.Importing)
        {
            State.Importing = false;
            State.ImportedAt = Now;
            _fullDiff = true;
            _log.LogInformation("The portal confirmed that it received the first import");
        }
    }

    /// <summary>Portal niczego już o nas nie wie, więc trzeba wysłać wszystko od nowa.</summary>
    private void ForgetPortalData()
    {
        State.Copies = [];
        State.SentLibraries = null;
        State.Outbox = null;
        State.LastForcedFull = null;
        State.LastFullSync = State.LastChange = null;
        State.RunJobs = null;
        State.PartialRun = false;
        State.Importing = false;
        State.ImportedAt = null;
        State.CompareNeeded = false;
        State.LastCompare = null;
        State.LastCompareFull = null;
        State.FullSyncAsked = State.FullSyncDone = null;
        State.FullSyncAskedAt = null;
        State.StoppedUntil = null;
        _compare = _forceFull = false;
        _compareBusySince = null;
        _initialization = null;
        State.SentCovers = 0;
        State.RemovalSkipped = false;
        State.SkippedCount = 0;
        _changesNotBefore = _coversNotBefore = DateTimeOffset.MinValue;
        _missingCovers = [];
        _refreshRequested = [];
        _refreshSent.Clear();
        _history = null;
        _favorites = null;
        RequireFullSync();
    }

    private void RequireFullSync()
    {
        State.FullSyncNeeded = true;
        State.AutoFullNotBefore = null;
        State.LastRunBlocked = false;
    }

    // ---------- błędy ----------

    /// <summary>Przekłada błąd portalu na przerwę, ponowienie albo pełną synchronizację.</summary>
    private void HandleError(PortalException ex)
    {
        var view = new ErrorView(ex.Code, Now, ex.Status == HttpStatusCode.Unauthorized && ex.ClockSkew is { } skew ? (int)skew.TotalSeconds : null);
        switch (ex.Status)
        {
            case HttpStatusCode.Unauthorized:
                _connectionError = view;
                _pause.Hold(Now + _options.StatusInterval);
                break;
            case HttpStatusCode.Forbidden:
                // Następny krok zapyta tylko o status; dane ruszą, gdy portal znów pozwoli.
                _connectionError = view;
                _nextStatus = DateTimeOffset.MinValue;
                _pause.Hold(Now + _options.StatusInterval);
                break;
            case HttpStatusCode.NotFound or HttpStatusCode.Conflict:
                _syncError = view;
                ForceFullAfterConflict();
                break;
            default:
                if (ex.IsTransient)
                {
                    _connectionError = view;
                    var delay = Math.Min(_options.BackoffMax.TotalSeconds, _options.BackoffBase.TotalSeconds * Math.Pow(2, Math.Min(_failures++, 10)));
                    var wait = TimeSpan.FromSeconds(delay * (0.75 + (Random.Shared.NextDouble() / 2)));
                    _pause.Fail(ex, wait);
                    _nextStatus = _nextStatus < _pause.Until ? _pause.Until : _nextStatus;
                }
                else
                {
                    _syncError = view;
                    if (ex.Status != HttpStatusCode.RequestEntityTooLarge)
                    {
                        // Zła treść nie naprawi się sama: żadnych szybkich powtórek.
                        _pause.Hold(Now + _options.StatusInterval);
                        if (State.FullSyncNeeded)
                        {
                            State.AutoFullNotBefore = Now.AddDays(1);
                            _store.SaveState();
                        }
                    }
                }

                break;
        }

        _log.LogWarning("Portal communication error: {Code}", ex.Code);
    }

    /// <summary>Konflikt stanu naprawia pełna synchronizacja, ale najwyżej raz na godzinę.</summary>
    private void ForceFullAfterConflict()
    {
        State.FullSyncNeeded = true;
        State.LastRunBlocked = false;
        State.AutoFullNotBefore = State.LastForcedFull is { } last ? last + _options.ConflictInterval : null;
        if (State.AutoFullNotBefore is null || State.AutoFullNotBefore <= Now)
        {
            State.LastForcedFull = Now;
        }
        else
        {
            _pause.Hold(State.AutoFullNotBefore.Value);
        }

        State.Outbox = null;
        _store.SaveState();
    }

    // ---------- bramka ----------

    private void Interrupt()
    {
        lock (_interruptLock)
        {
            _interruptible?.Cancel();
        }
    }

    /// <summary>Operacja administratora: przerywa trwającą synchronizację, czeka na swoją kolej i zgłasza błędy.</summary>
    private async Task ExclusiveAsync(Func<CancellationToken, Task> action, CancellationToken ct, bool interrupt = true)
    {
        if (interrupt)
        {
            Interrupt();
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await action(ct).ConfigureAwait(false);
        }
        finally
        {
            Publish();
            _gate.Release();
            Wake();
        }
    }

    /// <summary>Drobna operacja strony ustawień: pomijana, gdy trwa synchronizacja, żeby strona nie czekała.</summary>
    private async Task IfIdleAsync(Func<CancellationToken, Task> action, CancellationToken ct)
    {
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await action(ct).ConfigureAwait(false);
        }
        finally
        {
            Publish();
            _gate.Release();
        }
    }

    /// <summary>Operacja w tle: może ją przerwać administrator. Zwraca false, gdy się nie udała.</summary>
    private async Task<bool> GuardedAsync(Func<CancellationToken, Task> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_interruptLock)
        {
            _interruptible = source;
        }

        try
        {
            return await WithErrorsAsync(action, source.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _fullDiff = true;
            return false;
        }
        finally
        {
            lock (_interruptLock)
            {
                _interruptible = null;
            }

            Publish();
            _gate.Release();
        }
    }

    private async Task<bool> WithErrorsAsync(Func<CancellationToken, Task> action, CancellationToken ct)
    {
        try
        {
            await action(ct).ConfigureAwait(false);
            _failures = 0;
            return true;
        }
        catch (PortalException ex)
        {
            HandleError(ex);
            return false;
        }
    }

    private bool DirtyReady()
    {
        if (_dirty.IsEmpty)
        {
            return false;
        }

        var now = Environment.TickCount64;
        return now - Interlocked.Read(ref _lastDirty) >= _options.Quiet.TotalMilliseconds
            || now - Interlocked.Read(ref _firstDirty) >= _options.MaxQuiet.TotalMilliseconds;
    }
}
