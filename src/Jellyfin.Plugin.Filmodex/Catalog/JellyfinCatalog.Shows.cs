using System.Globalization;
using Jellyfin.Data.Enums;
using Jellyfin.Extensions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;

namespace Jellyfin.Plugin.Filmodex.Catalog;

/// <summary>Seriale i odcinki. Listy trzymają tylko to, co potrzebne do porównania, a nie obiekty Jellyfina.</summary>
public sealed partial class JellyfinCatalog
{
    public IReadOnlyList<SeriesRef> ListSeries()
        => [.. library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Series], Recursive = true }).OfType<Series>().Select(Ref)];

    public SeriesRef? FindSeries(Guid id) => library.GetItemById(id) is Series series ? Ref(series) : null;

    // Jedno zapytanie o 20 000 odcinków trwa 3 s, a 500 zapytań o pojedyncze seriale ponad minutę.
    public IReadOnlyList<EpisodeRef> ListEpisodes()
        => [.. library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Episode], Recursive = true, IncludeOwnedItems = true })
            .OfType<Episode>()
            .Select(Ref)
            .OfType<EpisodeRef>()];

    public EpisodeRef? FindEpisode(Guid id) => library.GetItemById(id) is Episode episode ? Ref(episode) : null;

    public bool FileExists(EpisodeRef episode) => File.Exists(episode.Path) || Directory.Exists(episode.Path);

    public SeriesDetails Read(SeriesRef series)
    {
        var item = library.GetItemById(series.Id) as Series ?? throw new InvalidOperationException();
        return new SeriesDetails
        {
            Title = item.Name ?? string.Empty,
            Year = item.ProductionYear,
            EndYear = Date(item.EndDate)?.Year,
            Status = item.Status?.ToString(),
            DisplayOrder = item.DisplayOrder,
            ProviderIds = ItemMapper.ProviderIds(item.ProviderIds),
            Common = ReadCommon(item, media: false, descriptive: true)
        };
    }

    public EpisodeDetails Read(EpisodeRef episode, bool disk)
    {
        var item = library.GetItemById(episode.VersionId) as Episode ?? throw new InvalidOperationException();
        return new EpisodeDetails
        {
            Title = item.Name,
            Path = item.Path,
            SeriesTitle = episode.SeriesTitle,
            Season = item.ParentIndexNumber,
            Number = item.IndexNumber,
            NumberEnd = item.IndexNumberEnd,
            AirDate = Date(item.PremiereDate),
            ProviderIds = ItemMapper.ProviderIds(item.ProviderIds),
            Media = ReadCommon(item, media: true, descriptive: false, disk)
        };
    }

    public LibraryStats Count(LibraryInfo info)
    {
        var parent = Guid.Parse(info.Key!, CultureInfo.InvariantCulture);
        InternalItemsQuery Query(BaseItemKind kind) => new() { IncludeItemTypes = [kind], ParentId = parent, Recursive = true, IsVirtualItem = false };
        var movies = info.Kind == LibraryKind.Shows ? 0 : library.GetCount(Query(BaseItemKind.Movie));
        if (info.Kind == LibraryKind.Movies)
        {
            return new LibraryStats(movies, 0, 0, 0, 0);
        }

        var series = library.GetItemList(Query(BaseItemKind.Series));
        var episodes = library.GetCount(Query(BaseItemKind.Episode));
        var inSeries = 0;
        if (series.Count > 0)
        {
            var query = Query(BaseItemKind.Episode);
            query.ParentId = Guid.Empty;
            query.AncestorIds = [.. series.Select(s => s.Id)];
            inSeries = library.GetCount(query);
        }

        return new LibraryStats(movies, series.Count, episodes, Math.Max(0, episodes - inSeries), series.Count(s => !ItemMapper.ProviderIds(s.ProviderIds).HasAny));
    }

    /// <summary>
    /// Jellyfin zapisuje datę z NFO jako północ UTC, a datę z TMDB i z nazwy pliku jako północ lokalną przeliczoną na UTC.
    /// Bez rozróżnienia data z TMDB wychodziłaby w Polsce o dzień wcześniejsza.
    /// </summary>
    public static DateOnly? Date(DateTime? value)
        => value is not { } date ? null : DateOnly.FromDateTime(date.TimeOfDay == TimeSpan.Zero ? date : DateTime.SpecifyKind(date, DateTimeKind.Utc).ToLocalTime());

    private SeriesRef Ref(Series series) => new(
        series.Id,
        [.. library.GetCollectionFolders(series).Select(f => f.Id.ToString("N", CultureInfo.InvariantCulture))],
        series.Name ?? string.Empty,
        series.Path);

    private static EpisodeRef? Ref(Episode episode)
        => episode.ExtraType is not null || episode.IsVirtualItem || episode.SeriesId.IsEmpty() || string.IsNullOrEmpty(episode.Path)
            ? null
            : new EpisodeRef(episode.Id, episode.SeriesId, episode.Path, episode.DateLastSaved.Ticks);
}
