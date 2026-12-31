using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Storage;

namespace Jellyfin.Plugin.Filmodex.Sync;

public sealed record SyncOptions
{
    /// <summary>Tyle ciszy po ostatnim zdarzeniu, zanim zmiany zostaną wysłane.</summary>
    public TimeSpan Quiet { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Najdłuższe odkładanie zmian przy ciągłych zdarzeniach.</summary>
    public TimeSpan MaxQuiet { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan StatusInterval { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>W trakcie pierwszego importu: co ile pytać, czy portal przyjął już wszystko.</summary>
    public TimeSpan ImportStatusInterval { get; init; } = TimeSpan.FromMinutes(1);

    public TimeSpan ConflictInterval { get; init; } = TimeSpan.FromHours(1);

    public TimeSpan FolderCheckInterval { get; init; } = TimeSpan.FromMinutes(1);

    public TimeSpan BackoffBase { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan BackoffMax { get; init; } = TimeSpan.FromMinutes(30);

    public TimeSpan JobPoll { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan JobWait { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Co ile pytać o wynik przebiegu, którego portal nie przetworzył w czasie JobWait.</summary>
    public TimeSpan RunCheckInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Po 404 na /sync/changes lub /covers portal jeszcze ich nie obsługuje; tyle czekamy z następną próbą.</summary>
    public TimeSpan UnsupportedRetry { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Po tym czasie jeszcze raz wysyłamy pozycję, o którą portal nadal prosi. Trzeciego razu nie ma.</summary>
    public TimeSpan RefreshRetry { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Najdłuższe czekanie na portal przy odłączaniu.</summary>
    public TimeSpan DisconnectWait { get; init; } = TimeSpan.FromSeconds(15);

    public int MaxDirty { get; init; } = 5000;

    /// <summary>Po „409 busy” całe porównanie powtarzamy po CompareRetry, najwyżej przez CompareGiveUp.</summary>
    public TimeSpan CompareRetry { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan CompareGiveUp { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Pełny przebieg z powodu trwałej niezgodności sum: najwyżej raz w tym czasie.</summary>
    public TimeSpan CompareFullInterval { get; init; } = TimeSpan.FromDays(1);

    /// <summary>Pełne przebiegi na prośbę portalu: najwyżej jeden w tym czasie, nawet gdyby portal prosił częściej.</summary>
    public TimeSpan FullSyncInterval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Przy większej liczbie różnic wychodzi jeden pełny przebieg.</summary>
    public int MaxDifferences { get; init; } = 5000;

    public int MaxItems { get; init; } = 200;

    /// <summary>Z zapasem na opakowanie poniżej limitu 2 MiB.</summary>
    public int MaxBatchBytes { get; init; } = (2 * 1024 * 1024) - 65536;
}

public enum FullSyncResult
{
    Completed,

    /// <summary>Wszystko wysłane, portal jeszcze przetwarza dane. Wynik sprawdzi zwykły krok pętli.</summary>
    Processing,

    /// <summary>Dane wysłane, ale bez complete.</summary>
    Incomplete,

    /// <summary>Porównanie czeka na koniec skanu albo na portal i ruszy samo.</summary>
    Postponed,

    /// <summary>Instancja nie jest połączona albo aktywna.</summary>
    NotActive,

    /// <summary>Błąd zapisany w stanie, próba zostanie powtórzona.</summary>
    Failed,

    /// <summary>Administrator zmienił ustawienia w trakcie.</summary>
    Interrupted
}

/// <summary>Zdjęcie stanu dla strony ustawień. Bez sekretów.</summary>
public sealed record SyncView(
    bool Connected,
    string? PortalUrl,
    string? InstanceId,
    string State,
    ErrorView? ConnectionError,
    ErrorView? SyncError,
    DateTimeOffset? LastContact,
    DateTimeOffset? LastFullSync,
    DateTimeOffset? LastChange,
    bool FullSyncNeeded,
    bool Running,
    int CopyCount,
    int RejectedCount,
    int GhostCount,
    IReadOnlyList<LibraryView> Libraries,
    int WithoutIdCount,
    bool PortalProcessing,
    bool RemovalSkipped,
    int SkippedCount,
    bool ChangesPaused,
    int SeriesCount,
    bool PortalSeries,
    IReadOnlyList<string> BlockedSeries,
    ImportView? Import,
    DateTimeOffset? ImportedAt,
    bool ImportedPartly,
    bool Comparing,
    CompareSummary? LastCompare,
    bool AllowHttp,
    bool SkipCertificate,
    bool SecretExposed,
    bool Stopped);

/// <summary>Postęp pierwszego importu.</summary>
/// <param name="Stage">libraries (nic nie wybrano), waiting, sending, processing, covers albo stopped (zatrzymany przez administratora).</param>
/// <param name="Covers">Okładki wysłane od połączenia. Portal podaje braki po najwyżej 100, więc nie znamy sumy.</param>
/// <param name="Confirms">Portal sam potwierdzi koniec. Starszy portal tego nie robi.</param>
public sealed record ImportView(string Stage, int Sent, int Total, int Covers, bool Confirms);

/// <summary>To, co o połączeniu z portalem wie synchronizacja. Niezmienne, więc można je czytać z innego wątku.</summary>
/// <param name="History">Null: portal nie obsługuje historii albo nie mógł podać listy powiązań.</param>
/// <param name="FirstImport">Do końca pierwszego importu historia czeka.</param>
/// <param name="StatusAt">Kiedy zapytaliśmy o ten /status. Nowsze powiązania mogą na nim jeszcze nie być.</param>
public sealed record PortalView(string? InstanceId, string State, string? Url, PortalCredentials? Credentials, HistoryStatus? History, FavoritesStatus? Favorites, DateTimeOffset StatusAt, bool FirstImport)
{
    public bool HistoryEnabled => State == "active" && !FirstImport && Credentials is not null && History?.Links is not null;

    public bool FavoritesEnabled => HistoryEnabled && Favorites?.Links is not null;
}

/// <summary>Kopie według pliku w Jellyfinie. Jeden plik może należeć do dwóch bibliotek i mieć dwie kopie.</summary>
public sealed class CopyIndex
{
    private readonly Dictionary<Guid, List<string>> _byVersion = [];
    private readonly Dictionary<string, Guid> _byCopy = [];

    public CopyIndex(IEnumerable<(string CopyId, Guid VersionId)> copies, (DateTimeOffset? Full, DateTimeOffset? Change) synced, bool processing)
    {
        (Synced, Processing) = (synced, processing);
        foreach (var (copyId, version) in copies)
        {
            _byCopy[copyId] = version;
            if (!_byVersion.TryGetValue(version, out var list))
            {
                _byVersion[version] = list = new(1);
            }

            list.Add(copyId);
        }
    }

    /// <summary>Zmienia się po każdej zakończonej synchronizacji.</summary>
    public (DateTimeOffset? Full, DateTimeOffset? Change) Synced { get; }

    /// <summary>Portal jeszcze przetwarza dane, więc może nie znać tych kopii.</summary>
    public bool Processing { get; }

    public IReadOnlyList<string> Of(Guid versionId) => _byVersion.TryGetValue(versionId, out var list) ? list : [];

    public Guid? VersionOf(string copyId) => _byCopy.TryGetValue(copyId, out var version) ? version : null;

    public bool HasMoreThan(CopyIndex other) => _byCopy.Keys.Any(id => !other._byCopy.ContainsKey(id));
}

public sealed record ErrorView(string Code, DateTimeOffset At, int? ClockSkewSeconds = null);

public sealed record LibraryView(string Id, string Name, bool Selected, string? BlockedReason, bool CanConfirmEmpty, LibraryKind Kind, bool NeedsSeriesConfirm, LibraryStats? Stats);

/// <summary>Wybrana biblioteka w trakcie jednej operacji.</summary>
/// <param name="Shows">Z tej biblioteki wolno wysyłać seriale.</param>
internal sealed record ActiveLibrary(string LibraryId, string? Key, string Name, string? BlockedReason, bool Shows)
{
    public bool Blocked => BlockedReason is not null;
}

/// <param name="Item">MovieRef, SeriesRef albo EpisodeRef.</param>
/// <param name="Blocked">Folder jest nieczytelny, więc brak okładki na dysku niczego nie znaczy.</param>
internal sealed record Candidate(string CopyId, object Item, string LibraryId, bool Blocked, string? SeriesCopyId = null);

internal sealed record PreparedItem(string CopyId, byte[] Json, Storage.CopyEntry Entry);
