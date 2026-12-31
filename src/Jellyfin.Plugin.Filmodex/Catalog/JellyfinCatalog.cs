using System.Globalization;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Filmodex.Portal;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Filmodex.Catalog;

public sealed partial class JellyfinCatalog(ILibraryManager library) : ICatalog
{
    private const int MaxPeople = 50;

    public bool IsScanRunning => library.IsScanRunning;

    public IReadOnlyList<LibraryInfo> GetLibraries() =>
        [.. library.GetVirtualFolders()
            .Where(f => f.CollectionType is null or CollectionTypeOptions.movies or CollectionTypeOptions.mixed or CollectionTypeOptions.tvshows)
            .Select(f => new LibraryInfo(string.IsNullOrEmpty(f.ItemId) ? null : f.ItemId, f.Name, f.Locations, f.CollectionType switch
            {
                CollectionTypeOptions.movies => LibraryKind.Movies,
                CollectionTypeOptions.tvshows => LibraryKind.Shows,
                _ => LibraryKind.Mixed
            }))];

    public IReadOnlyList<MovieRef> ListMovies()
    {
        // IncludeOwnedItems: bez tego Jellyfin ukrywa wersje poboczne.
        var query = new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Movie], Recursive = true, IncludeOwnedItems = true };
        return
        [
            .. library.GetItemList(query).OfType<Movie>()
                .Where(m => m.ExtraType is null && !m.IsVirtualItem)
                .Select(m => new MovieRef(
                    m.Id,
                    m.PrimaryVersionId ?? m.Id,
                    [.. library.GetCollectionFolders(m).Select(f => f.Id.ToString("N", CultureInfo.InvariantCulture))],
                    m.Name ?? string.Empty,
                    m.ProductionYear,
                    ItemMapper.ProviderIds(m.ProviderIds),
                    m))
        ];
    }

    public bool FileExists(MovieRef movie)
    {
        var item = (Movie)movie.Handle!;

        // Płyty DVD/Blu-ray są folderami.
        return !item.IsFileProtocol || File.Exists(item.Path) || Directory.Exists(item.Path);
    }

    public MovieDetails Read(MovieRef movie, bool disk) => ReadCommon((Movie)movie.Handle!, media: true, descriptive: true, disk);

    private MovieDetails ReadCommon(BaseItem item, bool media, bool descriptive, bool disk = false)
    {
        IReadOnlyList<MediaStream> streams = media ? item.GetMediaStreams() : [];
        var video = streams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        var cover = descriptive ? item.GetImageInfo(ImageType.Primary, 0) : null;
        return new MovieDetails
        {
            OriginalTitle = item.OriginalTitle,
            // Szuka ustawień w serialu i bibliotece, więc dla tysięcy odcinków, które tego pola nie mają, trwałoby zbyt długo.
            Language = descriptive ? item.GetPreferredMetadataLanguage() : null,
            Width = video?.Width,
            Height = video?.Height,
            VideoRange = video?.VideoRangeType.ToString(),
            VideoCodec = video?.Codec,
            Audio = [.. streams.Where(s => s.Type == MediaStreamType.Audio).Select(s => new AudioPayload(Language(s), ItemMapper.Text(s.Codec), s.Channels))],
            Subtitles = [.. streams.Where(s => s.Type == MediaStreamType.Subtitle).Select(s => new SubtitlePayload(Language(s), ItemMapper.Text(s.Codec)))],
            Cover = cover is { IsLocalFile: true } ? new CoverSource(cover.Path, cover.DateModified) : null,
            Overview = item.Overview,
            Genres = item.Genres ?? [],
            Countries = item.ProductionLocations ?? [],
            People = !descriptive ? [] : [.. library.GetPeople(item)
                .Where(p => p.Type is PersonKind.Actor or PersonKind.Director && !string.IsNullOrWhiteSpace(p.Name))
                .Take(MaxPeople)
                .Select(p => p.Type == PersonKind.Director
                    ? new PersonPayload(p.Name, "director", null)
                    : new PersonPayload(p.Name, "actor", ItemMapper.Text(p.Role)))],
            RuntimeTicks = item.RunTimeTicks,
            AgeRating = item.OfficialRating,
            CommunityRating = item.CommunityRating,
            Added = item.DateCreated,
            File = media && item is Video file ? Facts(file, video, disk) : null
        };
    }

    /// <summary>Wszystko z bazy Jellyfina. Z dysku tylko obecny rozmiar, zaraz po sprawdzeniu, czy plik istnieje.</summary>
    private static FileFacts Facts(Video item, MediaStream? video, bool disk)
    {
        var disc = item.VideoType is VideoType.Dvd or VideoType.BluRay;
        return new FileFacts
        {
            Size = item.Size,
            SizeOnDisk = !disk || disc || item.IsShortcut || !item.IsFileProtocol ? null : SizeOnDisk(item.Path),
            RuntimeTicks = item.RunTimeTicks,
            Bitrate = item.TotalBitrate,
            Container = item.Container,
            VideoBitrate = video?.BitRate,
            FrameRate = video?.ReferenceFrameRate,
            BitDepth = video?.BitDepth,
            HasVideo = video is not null,
            IsDisc = disc,
            IsLink = item.IsShortcut || !item.IsFileProtocol
        };
    }

    private static long? SizeOnDisk(string path)
    {
        try
        {
            var file = new FileInfo(path);

            // Dla dowiązania liczy się rozmiar pliku, na który wskazuje, tak jak w Jellyfinie.
            var target = file.LinkTarget is null ? file : file.ResolveLinkTarget(true) as FileInfo;
            return target is { Exists: true } ? target.Length : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? Language(MediaStream stream) => stream.Language is null or "und" ? null : ItemMapper.Text(stream.Language);
}
