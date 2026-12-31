using System.Text.Json.Serialization;
using Jellyfin.Plugin.Filmodex.Catalog;

namespace Jellyfin.Plugin.Filmodex.Storage;

/// <summary>Zawartość sekrety.json. Nic stąd nie trafia do logów ani na stronę ustawień.</summary>
public sealed class Secrets
{
    public string? CopyIdKey { get; set; }

    public string? PortalUrl { get; set; }

    public string? InstanceId { get; set; }

    public string? Secret { get; set; }

    /// <summary>Sekret z rotacji, jeszcze niepotwierdzony udanym żądaniem.</summary>
    public string? PendingSecret { get; set; }

    /// <summary>Adres, z którym administrator zgodził się rozmawiać bez szyfrowania.</summary>
    public string? HttpConsent { get; set; }

    /// <summary>Adres, którego certyfikatu administrator kazał nie sprawdzać.</summary>
    public string? CertificateConsent { get; set; }

    /// <summary>Sekret przyszedł połączeniem, na którym ktoś mógł go odczytać.</summary>
    public bool SecretExposed { get; set; }

    /// <summary>To samo o <see cref="PendingSecret"/>.</summary>
    public bool PendingExposed { get; set; }
}

/// <summary>Zawartość stan.json: wszystko, co musi przetrwać restart.</summary>
public sealed class SyncState
{
    public long Revision { get; set; }

    /// <summary>Instancja, której dotyczy ten stan. Nowa instancja w portalu zaczyna od pustej listy kopii.</summary>
    public string? InstanceId { get; set; }

    /// <summary>Skrót klucza copyId. Inny niż bieżący oznacza, że stare identyfikatory są nieważne.</summary>
    public string? KeyFingerprint { get; set; }

    public Dictionary<string, LibraryEntry> Libraries { get; set; } = [];

    /// <summary>Ostatnio przyjęta przez portal lista bibliotek (bez rewizji).</summary>
    public string? SentLibraries { get; set; }

    /// <summary>Kopie znane portalowi. Klucz: copyId.</summary>
    public Dictionary<string, CopyEntry> Copies { get; set; } = [];

    public Outbox? Outbox { get; set; }

    public bool FullSyncNeeded { get; set; }

    public DateTimeOffset? AutoFullNotBefore { get; set; }

    /// <summary>Administrator zatrzymał zadanie: do tej chwili nic nie rusza samo. Zdejmuje to każdy start zadania i nowa prośba portalu.</summary>
    public DateTimeOffset? StoppedUntil { get; set; }

    /// <summary>Kiedy ostatnio konflikt (404, 409, nieudane zadanie) wymusił pełną synchronizację.</summary>
    public DateTimeOffset? LastForcedFull { get; set; }

    /// <summary>Ostatni pełny przebieg nie wysłał complete przez nieczytelny folder.</summary>
    public bool LastRunBlocked { get; set; }

    /// <summary>Ostatni przebieg wyszedł jako niepełny. Zwykły pełny przebieg nadal jest potrzebny.</summary>
    public bool PartialRun { get; set; }

    /// <summary>Wysłany pełny przebieg, którego wyniku portal jeszcze nie podał. Zadania w kolejności, ostatnie to complete.</summary>
    public List<string>? RunJobs { get; set; }

    /// <summary>Portal przyjął ostatni przebieg, ale niczego nie usunął.</summary>
    public bool RemovalSkipped { get; set; }

    /// <summary>Pozycje pominięte przez portal od ostatniej pełnej synchronizacji.</summary>
    public int SkippedCount { get; set; }

    public List<string> Fields { get; set; } = [];

    /// <summary>Portal przyjmuje seriale i odcinki (itemTypes w /status).</summary>
    public bool Series { get; set; }

    public DateTimeOffset? LastFullSync { get; set; }

    /// <summary>Portal podał „importing”: czeka na pierwszy przebieg i okładki.</summary>
    public bool Importing { get; set; }

    /// <summary>Okładki wysłane od połączenia z portalem.</summary>
    public int SentCovers { get; set; }

    /// <summary>Kiedy portal potwierdził, że przyjął cały pierwszy import. Null także dla serwerów sprzed tej zmiany.</summary>
    public DateTimeOffset? ImportedAt { get; set; }

    public DateTimeOffset? LastChange { get; set; }

    /// <summary>Porównanie z portalem jest potrzebne albo zaczęte i nieskończone.</summary>
    public bool CompareNeeded { get; set; }

    public CompareSummary? LastCompare { get; set; }

    /// <summary>Kiedy ostatnio trwała niezgodność sum wymusiła pełny przebieg.</summary>
    public DateTimeOffset? LastCompareFull { get; set; }

    /// <summary>Numer kolejnego porównania. Wyznacza jedną siódmą odcinków do odczytania na nowo.</summary>
    public int CompareRound { get; set; }

    /// <summary>Wersja pluginu, która policzyła sumy. Po aktualizacji liczymy wszystkie jeszcze raz.</summary>
    public string? CheckVersion { get; set; }

    /// <summary>Ostatnia prośba portalu o pełną listę, którą przyjęliśmy do wykonania.</summary>
    public string? FullSyncAsked { get; set; }

    /// <summary>Ostatnia taka prośba zakończona zwykłym complete.</summary>
    public string? FullSyncDone { get; set; }

    /// <summary>Od kiedy wolno było wykonać ostatnią prośbę. Następna najwcześniej godzinę później.</summary>
    public DateTimeOffset? FullSyncAskedAt { get; set; }
}

/// <param name="Result">same, sent, partial (część folderów nieczytelna), full (zakończone pełnym przebiegiem) albo mismatch.</param>
/// <param name="Count">Wysłane różnice.</param>
public sealed record CompareSummary(DateTimeOffset At, string Result, int Count);

public sealed class LibraryEntry
{
    /// <summary>ID biblioteki w Jellyfinie. Zmienia się po zmianie nazwy, dlatego pamiętamy też foldery.</summary>
    public string Key { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public List<string> Locations { get; set; } = [];

    /// <summary>Null we wpisach z wersji 0.1.x, które znały tylko biblioteki filmów i mieszane.</summary>
    public LibraryKind? Kind { get; set; }

    public bool Selected { get; set; }

    /// <summary>Administrator wie, że z tej biblioteki mieszanej wychodzą też seriale.</summary>
    public bool SeriesConfirmed { get; set; }

    /// <summary>Foldery, których pustkę administrator potwierdził jako zamierzoną.</summary>
    public List<string> ConfirmedEmpty { get; set; } = [];
}

public sealed class CopyEntry
{
    public string LibraryId { get; set; } = string.Empty;

    /// <summary>Null oznacza film; tak zapisywały kopie wersje 0.1.x.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Type { get; set; }

    /// <summary>Tylko dla odcinka.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SeriesCopyId { get; set; }

    /// <summary>Data zapisu odcinka w Jellyfinie. Dopóki się nie zmieni, porównanie nie czyta szczegółów. Zero: nieznana.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long Stamp { get; set; }

    /// <summary>ID wersji pliku filmu lub odcinka albo ID serialu.</summary>
    public Guid VersionId { get; set; }

    public string Hash { get; set; } = string.Empty;

    /// <summary>Skrót danych o pliku. Null: wysłała je starsza wersja, więc dojdą z pełną synchronizacją.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FileHash { get; set; }

    /// <summary>Suma wysłanej treści, razem z datą dodania i danymi o pliku. Null: wysłała ją starsza wersja.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Check { get; set; }

    /// <summary>Szczegóły trzeba odczytać przy porównaniu, choć data zapisu się nie zmieniła.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Stale { get; set; }

    /// <summary>
    /// Portal nie przyjął treści o sumie <see cref="Check"/>. Zapisane jest to, co ma zamiast niej:
    /// „-” (nie zna tej kopii), pusty tekst (kopia bez sumy) albo suma starszej treści.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Seen { get; set; }

    /// <summary>Portal odrzucił tę treść. Nie ponawiamy jej, dopóki się nie zmieni.</summary>
    public bool Rejected { get; set; }
}

/// <summary>Partia zmian zapisana przed wysłaniem. Po restarcie idzie dokładnie ta sama treść.</summary>
public sealed class Outbox
{
    public string ChangeId { get; set; } = string.Empty;

    public byte[] Body { get; set; } = [];

    public Dictionary<string, CopyEntry> Upserts { get; set; } = [];

    public List<string> Removed { get; set; } = [];
}

public sealed class CoverEntry
{
    public string Path { get; set; } = string.Empty;

    public long ModifiedTicks { get; set; }

    public long Length { get; set; }

    /// <summary>Null: okładki nie da się wysłać.</summary>
    public string? Sha256 { get; set; }

    /// <summary>Wysyłamy przerobioną kopię z folderu pluginu, a nie oryginał.</summary>
    public bool Converted { get; set; }

    /// <summary>Portal na stałe odrzucił tę treść.</summary>
    public bool Refused { get; set; }

    /// <summary>Wersja zasad, według których policzono skrót. Wpisy z wydania 0.1.0 mają 0.</summary>
    public int Rules { get; set; }
}
