using Jellyfin.Plugin.Filmodex.Portal;

namespace Jellyfin.Plugin.Filmodex.Catalog;

/// <summary>Biblioteka Jellyfina. <see cref="Key"/> to jej natywne ID; null, dopóki Jellyfin go nie nadał.</summary>
public sealed record LibraryInfo(string? Key, string Name, IReadOnlyList<string> Locations, LibraryKind Kind = LibraryKind.Movies);

public enum LibraryKind
{
    Movies,
    Shows,
    Mixed
}

/// <summary>Rodzaje pozycji, które zna portal.</summary>
public static class ItemTypes
{
    public const string Movie = "movie";
    public const string Series = "series";
    public const string Episode = "episode";
}

/// <summary>Liczby pokazywane przy bibliotece na stronie ustawień. Loose: odcinki bez serialu.</summary>
public sealed record LibraryStats(int Movies, int Series, int Episodes, int Loose, int SeriesWithoutId);

/// <summary>Lekki opis jednej wersji filmu: tyle, ile trzeba do porównania stanu.</summary>
public sealed record MovieRef(
    Guid VersionId,
    Guid GroupId,
    IReadOnlyList<string> LibraryKeys,
    string Title,
    int? Year,
    ProviderIdsPayload ProviderIds,
    object? Handle = null);

public sealed record SeriesRef(Guid Id, IReadOnlyList<string> LibraryKeys, string Title, string? Folder);

/// <summary>Jeden plik odcinka. <see cref="Stamp"/> to data ostatniego zapisu w Jellyfinie albo zero.</summary>
/// <param name="SeriesTitle">Uzupełnia silnik; szukanie serialu osobno dla każdego odcinka jest wolne.</param>
public sealed record EpisodeRef(Guid VersionId, Guid SeriesId, string? Path, long Stamp, string? SeriesTitle = null);

public sealed record SeriesDetails
{
    public string Title { get; init; } = string.Empty;

    public int? Year { get; init; }

    public int? EndYear { get; init; }

    public string? Status { get; init; }

    public string? DisplayOrder { get; init; }

    public ProviderIdsPayload ProviderIds { get; init; } = new(null, null, null);

    /// <summary>Opis, okładka i reszta pól wspólnych z filmem.</summary>
    public MovieDetails Common { get; init; } = new();
}

public sealed record EpisodeDetails
{
    /// <summary>Tytuł z Jellyfina. Może pochodzić z nazwy pliku, dlatego wychodzi dopiero po sprawdzeniu w <see cref="ItemMapper"/>.</summary>
    public string? Title { get; init; }

    public string? Path { get; init; }

    public string? SeriesTitle { get; init; }

    public int? Season { get; init; }

    public int? Number { get; init; }

    public int? NumberEnd { get; init; }

    public DateOnly? AirDate { get; init; }

    public ProviderIdsPayload ProviderIds { get; init; } = new(null, null, null);

    /// <summary>Dane techniczne i czas trwania.</summary>
    public MovieDetails Media { get; init; } = new();
}

public sealed record CoverSource(string Path, DateTime ModifiedUtc);

/// <summary>Co Jellyfin zapamiętał o pliku. O tym, czemu z tego wierzyć, decyduje <see cref="ItemMapper.File"/>.</summary>
public sealed record FileFacts
{
    public long? Size { get; init; }

    /// <summary>Rozmiar na dysku w tej chwili. Null: nie udało się sprawdzić.</summary>
    public long? SizeOnDisk { get; init; }

    public long? RuntimeTicks { get; init; }

    public int? Bitrate { get; init; }

    public string? Container { get; init; }

    public int? VideoBitrate { get; init; }

    public float? FrameRate { get; init; }

    public int? BitDepth { get; init; }

    public bool HasVideo { get; init; }

    /// <summary>Folder DVD lub Blu-ray.</summary>
    public bool IsDisc { get; init; }

    /// <summary>Plik .strm: sam odnośnik.</summary>
    public bool IsLink { get; init; }
}

/// <summary>Surowe dane filmu, zanim mapowanie wybierze to, co wolno wysłać.</summary>
public sealed record MovieDetails
{
    public string? OriginalTitle { get; init; }

    public string? Language { get; init; }

    public int? Width { get; init; }

    public int? Height { get; init; }

    public string? VideoRange { get; init; }

    public string? VideoCodec { get; init; }

    public IReadOnlyList<AudioPayload> Audio { get; init; } = [];

    public IReadOnlyList<SubtitlePayload> Subtitles { get; init; } = [];

    public CoverSource? Cover { get; init; }

    public string? Overview { get; init; }

    public IReadOnlyList<string> Genres { get; init; } = [];

    public IReadOnlyList<string> Countries { get; init; } = [];

    public IReadOnlyList<PersonPayload> People { get; init; } = [];

    public long? RuntimeTicks { get; init; }

    public string? AgeRating { get; init; }

    public float? CommunityRating { get; init; }

    public FileFacts? File { get; init; }

    /// <summary>Data dodania według Jellyfina. Nie wchodzi do porównania zmian.</summary>
    public DateTime? Added { get; init; }
}

/// <summary>Jedyne miejsce, przez które synchronizacja widzi Jellyfina. Tylko odczyt.</summary>
public interface ICatalog
{
    bool IsScanRunning { get; }

    IReadOnlyList<LibraryInfo> GetLibraries();

    IReadOnlyList<MovieRef> ListMovies();

    bool FileExists(MovieRef movie);

    /// <param name="disk">Czy wolno zapytać dysk o rozmiar. Nie, gdy folder biblioteki jest nieczytelny.</param>
    MovieDetails Read(MovieRef movie, bool disk = true);

    IReadOnlyList<SeriesRef> ListSeries();

    /// <summary>Null, gdy Jellyfin nie zna już tego serialu.</summary>
    SeriesRef? FindSeries(Guid id);

    /// <summary>Pliki odcinków ze wszystkich seriali, razem z wersjami pobocznymi.</summary>
    IReadOnlyList<EpisodeRef> ListEpisodes();

    /// <summary>Null, gdy odcinka nie ma, jest wirtualny albo nie należy do serialu.</summary>
    EpisodeRef? FindEpisode(Guid id);

    bool FileExists(EpisodeRef episode);

    SeriesDetails Read(SeriesRef series);

    EpisodeDetails Read(EpisodeRef episode, bool disk = true);

    LibraryStats Count(LibraryInfo info);
}
