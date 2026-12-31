using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Filmodex.Portal;

namespace Jellyfin.Plugin.Filmodex.Catalog;

/// <summary>Buduje pozycję importu z jawnej listy pól.</summary>
public static partial class ItemMapper
{
    public static readonly IReadOnlyList<string> KnownFields = ["descriptions", "genres", "countries", "people", "runtime", "ageRating", "ratings"];

    private static readonly HashSet<string> KnownRanges =
    [
        "SDR", "HDR10", "HDR10Plus", "HLG", "DOVI", "DOVIWithHDR10", "DOVIWithHLG", "DOVIWithSDR",
        "DOVIWithEL", "DOVIWithHDR10Plus", "DOVIWithELHDR10Plus", "DOVIInvalid"
    ];

    public static ImportItem Map(MovieRef movie, MovieDetails details, string copyId, string libraryId, string? coverSha256, IReadOnlyCollection<string> fields)
        => new(
            copyId,
            libraryId,
            ItemTypes.Movie,
            // Przy braku metadanych Jellyfin bierze tytuł z nazwy pliku. To jedyne pole, w którym wolno ją wysłać.
            Limit(Text(movie.Title), 500) ?? "(brak tytułu)",
            Text(details.OriginalTitle),
            Text(details.Language),
            movie.Year,
            movie.ProviderIds,
            coverSha256,
            Technical(details),
            Extended(details, fields),
            AddedAt(details.Added));

    public static SeriesItem Map(SeriesDetails series, string copyId, string libraryId, string? coverSha256, IReadOnlyCollection<string> fields)
        => new(
            copyId,
            libraryId,
            ItemTypes.Series,
            // Tak samo serial: przy braku metadanych to nazwa jego folderu.
            Limit(Text(series.Title), 500) ?? "(brak tytułu)",
            Text(series.Common.OriginalTitle),
            Text(series.Common.Language),
            series.Year,
            series.EndYear,
            series.Status?.ToLowerInvariant() is "continuing" or "ended" or "unreleased" ? series.Status.ToLowerInvariant() : null,
            series.DisplayOrder?.ToLowerInvariant() is "dvd" or "absolute" ? series.DisplayOrder.ToLowerInvariant() : null,
            series.ProviderIds,
            coverSha256,
            Extended(series.Common, [.. fields.Where(f => f != "runtime")]));

    public static EpisodeItem Map(EpisodeDetails episode, string copyId, string libraryId, string seriesCopyId, IReadOnlyCollection<string> fields)
    {
        var number = InRange(episode.Number, 99_999);
        return new(
            copyId,
            libraryId,
            ItemTypes.Episode,
            seriesCopyId,
            InRange(episode.Season, 9_999),
            number,
            InRange(episode.NumberEnd, 99_999) is { } end && end >= number ? end : null,
            episode.AirDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            EpisodeTitle(episode.Title, episode.Path, episode.SeriesTitle),
            episode.ProviderIds,
            Technical(episode.Media),
            Extended(episode.Media, [.. fields.Where(f => f == "runtime")]),
            AddedAt(episode.Media.Added));
    }

    /// <summary>
    /// Tytuł odcinka albo null, gdy może pochodzić z nazwy pliku. Porównujemy same litery i cyfry, bo Jellyfin czasem zmienia odstępy.
    /// W razie wątpliwości tytuł przepada, a portal pokaże numer odcinka.
    /// </summary>
    public static string? EpisodeTitle(string? title, string? path, string? seriesTitle)
    {
        var text = Text(title);
        if (text is null || path is null || ReleaseName().IsMatch(text))
        {
            return null;
        }

        var letters = Letters(text);
        var file = Path.GetFileName(path);
        return letters == Letters(seriesTitle ?? string.Empty)
            || Letters(file).StartsWith(letters, StringComparison.Ordinal) && (letters.Length > 0 || file.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                ? null
                : Limit(text, 500);
    }

    private static string Letters(string value)
        => string.Concat(value.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private static int? InRange(int? value, int max) => value >= 0 && value <= max ? value : null;

    private static TechnicalPayload Technical(MovieDetails details) => new(
        details.Width,
        details.Height,
        details.VideoRange is { } range && KnownRanges.Contains(range) ? range : null,
        Text(details.VideoCodec),
        details.Audio,
        details.Subtitles,
        Edition: null,
        File(details.File));

    /// <summary>
    /// Po nieudanym odczycie podmienionego pliku Jellyfin zostawia czas i strumienie poprzedniego, ale rozmiar ma już nowy.
    /// Przepływność z odczytu to zawsze rozmiar podzielony przez czas, więc gdy się nie zgadza, danych z odczytu nie wysyłamy.
    /// </summary>
    public static FilePayload File(FileFacts? file)
    {
        // Rozmiar inny niż na dysku: plik jest właśnie kopiowany albo zmienił się od ostatniego skanu.
        if (file is null || file.IsLink || (file.Size is { } known && file.SizeOnDisk is { } now && now != known))
        {
            return FilePayload.Unknown;
        }

        var (seconds, container, depth) = ((file.RuntimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond, Container(file.Container), Positive(file.BitDepth));
        decimal? rate = file.FrameRate is > 0 and < 1000 ? Math.Round((decimal)file.FrameRate.Value, 3) : null;
        if (file.IsDisc)
        {
            // Jellyfin zna rozmiar, czas i przepływność tylko pierwszych plików płyty.
            return FilePayload.Unknown with { Container = container, FrameRate = rate, BitDepth = depth, HasVideo = file.HasVideo ? true : null };
        }

        // Bardzo stare wpisy Jellyfina mogą nie mieć rozmiaru.
        var size = (file.Size ?? file.SizeOnDisk) is >= 0 and var bytes ? bytes : (long?)null;
        var consistent = size > 0 && seconds > 0 && file.Bitrate is > 0 && Math.Abs((size.Value * 8 / seconds) - file.Bitrate.Value) <= Math.Max(1000, file.Bitrate.Value * 0.01);
        return consistent
            ? new(size, (long)Math.Round(seconds), file.Bitrate, container, Positive(file.VideoBitrate), rate, depth, file.HasVideo ? true : container is null ? null : false)
            : FilePayload.Unknown with { SizeBytes = size };
    }

    private static int? Positive(int? value) => value > 0 ? value : null;

    /// <summary>Nazwa z odczytu pliku, nigdy z jego rozszerzenia. MP4 i MOV mają w Jellyfinie jedną wspólną listę nazw.</summary>
    private static string? Container(string? value)
        => value is null || !ContainerName().IsMatch(value) ? null : value.Split(',') is var names && names.Contains("mp4") ? "mp4" : names[0];

    /// <summary>Przepuszcza tylko poprawne ID z trzech źródeł, więc przypadkowy tekst nie trafi do portalu.</summary>
    public static ProviderIdsPayload ProviderIds(IReadOnlyDictionary<string, string>? ids)
    {
        string? Get(string name) => ids?.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value?.Trim();
        return new(
            Get("Imdb") is { } imdb && ImdbId().IsMatch(imdb) ? imdb : null,
            Get("Tmdb") is { } tmdb && NumericId().IsMatch(tmdb) ? tmdb : null,
            Get("Tvdb") is { } tvdb && NumericId().IsMatch(tvdb) ? tvdb : null);
    }

    /// <summary>Pełne sekundy w UTC. Brak daty i data z przyszłości, np. z pliku NFO, to brak danych.</summary>
    public static DateTimeOffset? AddedAt(DateTime? value)
    {
        if (value is not { } date || date.Year <= 1970)
        {
            return null;
        }

        var utc = date.Kind == DateTimeKind.Local ? date.ToUniversalTime() : DateTime.SpecifyKind(date, DateTimeKind.Utc);
        return utc > DateTime.UtcNow.AddMinutes(5) ? null : DateTimeOffset.FromUnixTimeSeconds(new DateTimeOffset(utc).ToUnixTimeSeconds());
    }

    public static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Skraca tekst do limitu portalu, nie rozcinając znaku zapisanego dwoma jednostkami.</summary>
    public static string? Limit(string? value, int max)
        => value is null || value.Length <= max ? value : value[..(char.IsHighSurrogate(value[max - 1]) ? max - 1 : max)];

    private static Dictionary<string, object?>? Extended(MovieDetails d, IReadOnlyCollection<string> fields)
    {
        var result = new Dictionary<string, object?>();
        void Add(string field, string name, object? value)
        {
            if (fields.Contains(field))
            {
                result[name] = value;
            }
        }

        Add("descriptions", "overview", Text(d.Overview));
        Add("genres", "genres", d.Genres);
        Add("countries", "countries", d.Countries);
        Add("people", "people", d.People);
        Add("runtime", "runtimeMinutes", d.RuntimeTicks is { } ticks ? (int)Math.Round(TimeSpan.FromTicks(ticks).TotalMinutes) : null);
        Add("ageRating", "ageRating", Text(d.AgeRating));
        Add("ratings", "communityRating", d.CommunityRating is { } rating && float.IsFinite(rating) ? Math.Round((decimal)rating, 3) : null);
        return result.Count > 0 ? result : null;
    }

    /// <summary>Ślady nazwy pliku, np. z tytułu osadzonego w pliku, gdy Jellyfin ma z nich korzystać.</summary>
    [GeneratedRegex(@"\bS\d{1,4}[ ._-]?E\d|\b\d{3,4}[pi]\b|\b[xh][ .]?26[45]\b|\.(mkv|mp4|avi|m4v|ts|webm)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseName();

    [GeneratedRegex(@"^[a-z0-9_]{1,20}(,[a-z0-9_]{1,20})*\z")]
    private static partial Regex ContainerName();

    [GeneratedRegex(@"^tt\d{5,12}\z")]
    private static partial Regex ImdbId();

    [GeneratedRegex(@"^\d{1,12}\z")]
    private static partial Regex NumericId();
}
