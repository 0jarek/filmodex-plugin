using System.Text;
using System.Text.Json.Nodes;
using Filmodex.Atrapa;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Storage;
using Jellyfin.Plugin.Filmodex.Sync;
using Xunit;

namespace Jellyfin.Plugin.Filmodex.Tests;

/// <summary>Seriale i odcinki.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public class ShowsTests
{
    private static readonly List<string> All = ["movie", "series", "episode"];

    /// <summary>Biblioteka seriali po pełnej synchronizacji z portalem, który je przyjmuje.</summary>
    private static async Task<(Rig Rig, LibraryInfo Library, SeriesRef Series, List<EpisodeRef> Episodes)> ReadyAsync(int episodes = 3)
    {
        var rig = await Rig.CreateAsync(portal: new FakePortal { ItemTypes = [.. All] });
        var library = rig.AddLibrary("Seriale", LibraryKind.Shows);
        var (series, list) = rig.AddSeries("Serial", library, episodes);
        await rig.SelectAllAsync();
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        await rig.TickAsync();
        rig.Portal.Requests.Clear();
        (rig.Catalog.MovieLists, rig.Catalog.SeriesLists, rig.Catalog.EpisodeReads, rig.Catalog.SeriesReads) = (0, 0, 0, 0);
        return (rig, library, series, list);
    }

    private static List<string> Types(Recorded request, string list = "upserts") => [.. Rig.Json(request)[list]!.AsArray().Select(i => i!["type"]!.GetValue<string>())];

    private static int Count(Rig rig, string type) => rig.Portal.Copies.Values.Count(c => c.Item["type"]!.GetValue<string>() == type);

    // ---------- postać danych ----------

    [Fact]
    public void Serial_i_odcinek_maja_dokladnie_postac_z_protokolu()
    {
        var common = new MovieDetails { OriginalTitle = "Example", Language = "pl", Overview = "Opis", Genres = ["Dramat"], RuntimeTicks = TimeSpan.FromMinutes(48).Ticks };
        var series = new SeriesDetails { Title = "Serial", Year = 2008, EndYear = 2013, Status = "Ended", DisplayOrder = "aired", ProviderIds = new(null, "1", null), Common = common };
        var expected = JsonNode.Parse("""
            {"copyId":"c","libraryId":"l","type":"series","title":"Serial","originalTitle":"Example","metadataLanguage":"pl","year":2008,"endYear":2013,"status":"ended",
             "displayOrder":null,"providerIds":{"imdb":null,"tmdb":"1","tvdb":null},"coverSha256":"abc","extended":{"overview":"Opis","genres":["Dramat"]}}
            """);
        var actual = JsonNode.Parse(Encoding.UTF8.GetString(Wire.Bytes(ItemMapper.Map(series, "c", "l", "abc", ["descriptions", "genres", "runtime"]))));
        Assert.True(JsonNode.DeepEquals(expected, actual), actual!.ToJsonString());

        var media = new MovieDetails { Width = 1920, Height = 1080, VideoRange = "SDR", VideoCodec = "h264", Audio = [new("pol", "eac3", 6)], RuntimeTicks = common.RuntimeTicks, Overview = "Tajny opis" };
        var episode = new EpisodeDetails { Title = "Tytuł drugi", Path = "/x/S01E02.mkv", SeriesTitle = "Serial", Season = 1, Number = 2, NumberEnd = 3, AirDate = new DateOnly(2008, 1, 27), Media = media };
        expected = JsonNode.Parse("""
            {"copyId":"c","libraryId":"l","type":"episode","seriesCopyId":"s","seasonNumber":1,"episodeNumber":2,"episodeNumberEnd":3,"airDate":"2008-01-27","title":"Tytuł drugi",
             "providerIds":{"imdb":null,"tmdb":null,"tvdb":null},
             "technical":{"width":1920,"height":1080,"videoRange":"SDR","videoCodec":"h264","audio":[{"language":"pol","codec":"eac3","channels":6}],"subtitles":[],"edition":null,
               "file":{"sizeBytes":null,"durationSeconds":null,"bitrate":null,"container":null,"videoBitrate":null,"frameRate":null,"bitDepth":null,"hasVideo":null}},
             "extended":{"runtimeMinutes":48}}
            """);
        actual = JsonNode.Parse(Encoding.UTF8.GetString(Wire.Bytes(ItemMapper.Map(episode, "c", "l", "s", ItemMapper.KnownFields))));
        Assert.True(JsonNode.DeepEquals(expected, actual), actual!.ToJsonString());
    }

    [Theory]
    [InlineData("Serial.S01E02.TAJNY.1080p-GRUPA", "/m/Serial.S01E02.TAJNY.1080p-GRUPA.mkv")]
    [InlineData("Serial S01E02 TAJNY", "/m/Serial.S01E02.TAJNY.1080p-GRUPA.mkv")]
    [InlineData("serial - s01e02", "/m/Serial_S01E02_TAJNY.mkv")]
    [InlineData("[GRUPA] Serial", "/m/[GRUPA] Serial - 02.mkv")]
    [InlineData("Zażółć", "/m/Zaz\u0307o\u0301łc\u0301 02.mkv")]
    [InlineData("SERIAL", "/m/inna-nazwa.mkv")]
    [InlineData("Inny.Serial.S02E05.720p.x264", "/m/plik.mkv")]
    [InlineData("tytul-osadzony.mkv", "/m/plik.mkv")]
    [InlineData("???", "/m/???.mkv")]
    [InlineData("Folder.Z.Odcinkiem", "/m/Folder.Z.Odcinkiem")]
    [InlineData("Tytuł", null)]
    [InlineData("  ", "/m/plik.mkv")]
    public void Tytul_z_nazwy_pliku_nie_wychodzi(string title, string? path) => Assert.Null(ItemMapper.EpisodeTitle(title, path, "Serial"));

    [Theory]
    [InlineData("Pilot", "/m/Serial.S01E01.mkv")]
    [InlineData("Prawdziwy tytuł", "/m/Serial S01E01 Prawdziwy tytuł.mkv")]
    [InlineData("???", "/m/Serial.S01E01.mkv")]
    [InlineData("24 godziny", "/m/Serial.S01E01.mkv")]
    public void Prawdziwy_tytul_zostaje(string title, string path) => Assert.Equal(title, ItemMapper.EpisodeTitle(title, path, "Serial"));

    [Fact]
    public void Numery_poza_zakresem_i_nieznane_wartosci_to_null()
    {
        var episode = ItemMapper.Map(new EpisodeDetails { Season = -1, Number = 100_000, NumberEnd = 5 }, "c", "l", "s", []);
        Assert.Equal((null, null, null, null), (episode.SeasonNumber, episode.EpisodeNumber, episode.EpisodeNumberEnd, episode.Extended));
        Assert.Null(ItemMapper.Map(new EpisodeDetails { Number = 5, NumberEnd = 4 }, "c", "l", "s", []).EpisodeNumberEnd);
        Assert.Equal(0, ItemMapper.Map(new EpisodeDetails { Season = 0 }, "c", "l", "s", []).SeasonNumber);
        var series = ItemMapper.Map(new SeriesDetails { Title = "S", Status = "Cancelled", DisplayOrder = "DVD" }, "c", "l", null, []);
        Assert.Equal((null, "dvd"), (series.Status, series.DisplayOrder));
    }

    [Fact]
    public void Data_z_polnocy_lokalnej_nie_cofa_sie_o_dzien()
    {
        Assert.Equal(new DateOnly(2008, 1, 27), JellyfinCatalog.Date(new DateTime(2008, 1, 27, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(new DateOnly(2008, 7, 27), JellyfinCatalog.Date(new DateTime(2008, 7, 27, 0, 0, 0, DateTimeKind.Local).ToUniversalTime()));
        Assert.Null(JellyfinCatalog.Date(null));
    }

    // ---------- wysyłanie ----------

    [Fact]
    public async Task Pelny_przebieg_wysyla_serial_przed_odcinkami()
    {
        var (rig, library, series, _) = await ReadyAsync();
        await using var _1 = rig;
        await rig.FullAsync();
        var batch = Assert.Single(rig.Sent("/batches"));
        Assert.Equal(["series", "episode", "episode", "episode"], Types(batch, "items"));
        Assert.All(rig.Portal.Copies.Values.Where(c => c.Item["type"]!.GetValue<string>() == "episode"), c => Assert.Equal(rig.CopyId(library, series.Id), c.Item["seriesCopyId"]!.GetValue<string>()));
        Assert.Equal(0, rig.Portal.WaitingForSeries);
        Assert.Equal((3, 1), (rig.Engine.View.CopyCount, rig.Engine.View.SeriesCount));
    }

    [Fact]
    public async Task Serial_bez_odcinkow_nie_wychodzi()
    {
        var (rig, library, _, _) = await ReadyAsync();
        await using var _1 = rig;
        rig.AddSeries("Pusty", library, 0);
        await rig.FullAsync();
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        Assert.Equal(1, Count(rig, "series"));
    }

    [Fact]
    public async Task Stary_portal_dostaje_same_filmy_a_strona_zna_powod()
    {
        await using var rig = await Rig.CreateAsync();
        var shows = rig.AddLibrary("Seriale", LibraryKind.Shows);
        var movies = rig.AddLibrary("Filmy");
        rig.AddSeries("Serial", shows);
        rig.AddMovie("Film", movies);
        await rig.SelectAllAsync();
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Equal(["Film"], rig.Titles());
        Assert.Equal(["Filmy"], rig.Portal.Libraries.Values);
        Assert.False(rig.Engine.View.PortalSeries);

        // Portal zaczyna przyjmować seriale: potrzebna i wystarczająca jest pełna synchronizacja.
        rig.Portal.ItemTypes = [.. All];
        await rig.PollAsync();
        Assert.True(rig.Engine.View.FullSyncNeeded);
        Assert.True(rig.FullRequests > 0);
        await rig.FullAsync();
        Assert.Equal((1, 3, 1), (Count(rig, "series"), Count(rig, "episode"), Count(rig, "movie")));
        Assert.True(rig.Engine.View.PortalSeries);

        // Portal przestaje je przyjmować: filmy zostają.
        rig.Portal.ItemTypes = ["movie", "series"];
        await rig.PollAsync();
        await rig.FullAsync();
        Assert.Equal(["Film"], rig.Titles());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Silnik_nie_wysyla_tytulu_rownego_tytulowi_serialu(bool events)
    {
        var (rig, library, series, _) = await ReadyAsync();
        await using var _1 = rig;
        var episode = rig.AddEpisode(series, 9);
        rig.Catalog.EpisodeDetails[episode.VersionId] = new EpisodeDetails { Title = "Serial", Path = "/x/inna.mkv" };
        if (events)
        {
            rig.Engine.MarkDirty(episode.VersionId, ItemTypes.Episode);
        }
        else
        {
            rig.Engine.RequestFullDiff();
        }

        await rig.TickAsync();
        Assert.Null(rig.Portal.Copies[rig.CopyId(library, episode.VersionId)].Item["title"]);
    }

    // ---------- zmiany ----------

    [Fact]
    public async Task Zmiana_odcinka_czyta_tylko_ten_odcinek()
    {
        var (rig, library, _, episodes) = await ReadyAsync(20);
        await using var _1 = rig;
        rig.Catalog.EpisodeDetails[episodes[4].VersionId] = rig.Catalog.EpisodeDetails[episodes[4].VersionId] with { Title = "Nowy" };
        rig.Engine.MarkDirty(episodes[4].VersionId, ItemTypes.Episode);
        await rig.TickAsync();
        Assert.Equal(["episode"], Types(Assert.Single(rig.Sent("/sync/changes"))));
        Assert.Equal((0, 0, 1, 0), (rig.Catalog.MovieLists, rig.Catalog.SeriesLists, rig.Catalog.EpisodeReads, rig.Catalog.SeriesReads));
        Assert.Equal("Nowy", rig.Portal.Copies[rig.CopyId(library, episodes[4].VersionId)].Item["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task Porownanie_po_skanie_czyta_tylko_zapisane_odcinki()
    {
        var (rig, _, _, episodes) = await ReadyAsync(20);
        await using var _1 = rig;
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        Assert.Equal(0, rig.Catalog.EpisodeReads);
        var changed = episodes[3] with { Stamp = episodes[3].Stamp + 1 };
        rig.Catalog.Episodes[rig.Catalog.Episodes.IndexOf(episodes[3])] = changed;
        for (var i = 0; i < 2; i++)
        {
            rig.Engine.RequestFullDiff();
            await rig.TickAsync();
            Assert.Equal(1, rig.Catalog.EpisodeReads);
        }

        Assert.Empty(rig.Sent("/sync/changes"));
    }

    [Fact]
    public async Task Nowy_serial_ze_zdarzen_idzie_przed_odcinkiem()
    {
        var (rig, library, _, _) = await ReadyAsync();
        await using var _1 = rig;
        var (_, added) = rig.AddSeries("Drugi", library, 1);
        rig.Engine.MarkDirty(added[0].VersionId, ItemTypes.Episode);
        await rig.TickAsync();
        Assert.Equal(["series", "episode"], Types(Assert.Single(rig.Sent("/sync/changes"))));
    }

    [Fact]
    public async Task Zmiana_serialu_nie_czyta_odcinkow()
    {
        var (rig, _, series, _) = await ReadyAsync();
        await using var _1 = rig;
        rig.Catalog.SeriesDetails[series.Id] = new SeriesDetails { Title = "Nowa nazwa" };
        rig.Engine.MarkDirty(series.Id, ItemTypes.Series);
        await rig.TickAsync();
        Assert.Equal(["series"], Types(Assert.Single(rig.Sent("/sync/changes"))));
        Assert.Equal(0, rig.Catalog.EpisodeReads);
    }

    // ---------- usuwanie ----------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Usuniecie_odcinkow_a_z_ostatnim_takze_serialu(bool events)
    {
        var (rig, library, series, episodes) = await ReadyAsync();
        await using var _1 = rig;
        async Task DeleteAsync(EpisodeRef episode)
        {
            File.Delete(episode.Path!);
            rig.Catalog.Episodes.Remove(episode);
            if (events)
            {
                rig.Engine.MarkDirty(episode.VersionId, ItemTypes.Episode);
            }
            else
            {
                rig.Engine.RequestFullDiff();
            }

            await rig.TickAsync();
        }

        await DeleteAsync(episodes[0]);
        Assert.Equal((1, 2), (Count(rig, "series"), Count(rig, "episode")));
        await DeleteAsync(episodes[1]);
        await DeleteAsync(episodes[2]);
        Assert.Empty(rig.Portal.Copies);

        // Serial na końcu listy, choć w Jellyfinie nadal istnieje pusty wpis.
        Assert.Equal([rig.CopyId(library, episodes[2].VersionId), rig.CopyId(library, series.Id)], Rig.Json(rig.Sent("/sync/changes")[^1])["removedCopyIds"]!.AsArray().Select(i => i!.GetValue<string>()));
        Assert.Contains(series, rig.Catalog.Series);
    }

    [Fact]
    public async Task Usuniety_serial_znika_z_odcinkami()
    {
        var (rig, _, series, _) = await ReadyAsync();
        await using var _1 = rig;
        Directory.Delete(series.Folder!, recursive: true);
        rig.Catalog.Series.Clear();
        rig.Catalog.Episodes.Clear();
        rig.Engine.MarkDirty(series.Id, ItemTypes.Series);
        await rig.TickAsync();
        Assert.Empty(rig.Portal.Copies);
    }

    [Fact]
    public async Task Duch_odcinka_jest_usuwany()
    {
        var (rig, _, _, episodes) = await ReadyAsync();
        await using var _1 = rig;
        File.Delete(episodes[0].Path!);
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        Assert.Equal(2, Count(rig, "episode"));
        Assert.Equal(1, rig.Engine.View.GhostCount);
    }

    /// <summary>Jellyfin przy nieczytelnym folderze sezonu kasuje odcinki, a serial zostawia.</summary>
    [Theory]
    [InlineData("sezon", true)]
    [InlineData("sezon", false)]
    [InlineData("serial", true)]
    [InlineData("serial", false)]
    [InlineData("dowiazanie", true)]
    [InlineData("dowiazanie", false)]
    public async Task Nieczytelny_folder_niczego_nie_usuwa(string what, bool events)
    {
        var (rig, _, series, episodes) = await ReadyAsync();
        await using var _1 = rig;
        var season = Path.Combine(series.Folder!, "Sezon 1");
        var target = what == "serial" ? series.Folder! : season;
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (what == "dowiazanie")
        {
            Directory.Move(season, rig.Folder + "/dysk-x");
            Directory.CreateSymbolicLink(season, rig.Folder + "/dysk");
        }
        else
        {
            File.SetUnixFileMode(target, UnixFileMode.None);
        }

        rig.Catalog.Episodes.Clear();
        try
        {
            if (events)
            {
                episodes.ForEach(e => rig.Engine.MarkDirty(e.VersionId, ItemTypes.Episode));
            }
            else
            {
                rig.Engine.RequestFullDiff();
            }

            await rig.TickAsync();
            Assert.Equal((1, 3), (Count(rig, "series"), Count(rig, "episode")));
            Assert.Equal(["Serial"], rig.Engine.View.BlockedSeries);
            Assert.Equal(FullSyncResult.Incomplete, await rig.FullAsync());
            Assert.Empty(rig.Sent("/complete"));
            await rig.TickAsync();
            Assert.Equal((1, 3), (Count(rig, "series"), Count(rig, "episode")));
        }
        finally
        {
            if (what == "dowiazanie")
            {
                Directory.Move(rig.Folder + "/dysk-x", rig.Folder + "/dysk");
            }
            else
            {
                File.SetUnixFileMode(target, mode);
            }
        }

        // Folder wrócił: wstrzymanie mija samo, a prawdziwe usunięcie znów działa.
        rig.Catalog.Episodes.AddRange(episodes);
        await rig.TickAsync();
        await rig.TickAsync();
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Empty(rig.Engine.View.BlockedSeries);
        Assert.Equal(3, Count(rig, "episode"));
    }

    [Fact]
    public async Task Odlaczony_dysk_biblioteki_niczego_nie_usuwa()
    {
        var (rig, library, _, episodes) = await ReadyAsync();
        await using var _1 = rig;
        Directory.Move(library.Locations[0], library.Locations[0] + "-x");
        rig.Catalog.Episodes.Clear();
        rig.Catalog.Series.Clear();
        episodes.ForEach(e => rig.Engine.MarkDirty(e.VersionId, ItemTypes.Episode));
        await rig.TickAsync();
        Assert.Equal(FullSyncResult.Incomplete, await rig.FullAsync());
        Assert.Equal((1, 3), (Count(rig, "series"), Count(rig, "episode")));
    }

    // ---------- wybór bibliotek i aktualizacja ----------

    [Fact]
    public async Task Biblioteka_mieszana_z_poprzedniej_wersji_czeka_na_zgode()
    {
        await using var rig = await Rig.CreateAsync(portal: new FakePortal { ItemTypes = [.. All] });
        var library = rig.AddLibrary("Mieszana", LibraryKind.Mixed);
        var movie = rig.AddMovie("Film", library);
        rig.AddSeries("Serial", library);
        await rig.SelectAllAsync();
        var entry = rig.Store.State.Libraries.Single().Value;

        // Tak wygląda stan zapisany przez 0.1.x.
        (entry.Kind, entry.SeriesConfirmed) = (null, false);
        rig.Store.SaveState();
        rig.Start();
        await rig.FullAsync();
        var id = rig.CopyId(library, movie);
        Assert.Equal(["Film"], rig.Titles());
        Assert.True(rig.Engine.View.Libraries.Single() is { Selected: true, NeedsSeriesConfirm: true });

        // Samo ponowne zapisanie wyboru nie jest zgodą.
        await rig.SelectAllAsync();
        await rig.TickAsync();
        Assert.Equal(0, Count(rig, "series"));

        await rig.Engine.ConfirmSeriesAsync(rig.Engine.View.Libraries.Single().Id, default);
        await rig.TickAsync();
        Assert.Equal((1, 3, 1), (Count(rig, "series"), Count(rig, "episode"), Count(rig, "movie")));
        Assert.Contains(id, rig.Portal.Copies.Keys);
        Assert.False(rig.Engine.View.Libraries.Single().NeedsSeriesConfirm);
    }

    [Fact]
    public async Task Nowe_zaznaczenie_biblioteki_mieszanej_obejmuje_seriale()
    {
        await using var rig = await Rig.CreateAsync(portal: new FakePortal { ItemTypes = [.. All] });
        rig.AddSeries("Serial", rig.AddLibrary("Mieszana", LibraryKind.Mixed));
        await rig.SelectAllAsync();
        Assert.False(rig.Engine.View.Libraries.Single().NeedsSeriesConfirm);
        await rig.FullAsync();
        Assert.Equal(1, Count(rig, "series"));
    }

    [Fact]
    public async Task Biblioteka_zalozona_od_nowa_jako_seriale_traci_wybor()
    {
        await using var rig = await Rig.CreateAsync(portal: new FakePortal { ItemTypes = [.. All] });
        var (library, _) = await rig.SyncedAsync();
        rig.Catalog.Movies.Clear();
        rig.Catalog.Libraries[0] = library with { Kind = LibraryKind.Shows };
        rig.AddSeries("Serial", library);
        await rig.FullAsync();
        Assert.Empty(rig.Portal.Copies);
        Assert.False(rig.Engine.View.Libraries.Single().Selected);
    }

    // ---------- prośby portalu ----------

    [Fact]
    public async Task Prosba_o_serial_i_o_odcinek()
    {
        var (rig, library, series, episodes) = await ReadyAsync();
        await using var _1 = rig;
        rig.Portal.RefreshCopies.Add(rig.CopyId(library, series.Id));
        await rig.PollAsync();
        Assert.Equal(["series"], Types(Assert.Single(rig.Sent("/sync/changes"))));
        rig.Portal.RefreshCopies.Add(rig.CopyId(library, episodes[1].VersionId));
        await rig.PollAsync();
        Assert.Equal(["series", "episode"], Types(rig.Sent("/sync/changes")[^1]));
        await rig.PollAsync();
        Assert.Equal(2, rig.Sent("/sync/changes").Count);
        Assert.Equal((0, 0), (rig.Catalog.MovieLists, rig.Catalog.SeriesLists));
    }

    [Fact]
    public async Task Prosba_o_odcinek_z_nieczytelnego_folderu_czeka()
    {
        await using var rig = await Rig.CreateAsync(
            new SyncOptions { Quiet = TimeSpan.Zero, BackoffBase = TimeSpan.Zero, FolderCheckInterval = TimeSpan.FromMinutes(1), JobPoll = TimeSpan.FromMilliseconds(5) }, portal: new FakePortal { ItemTypes = [.. All] });
        var library = rig.AddLibrary("Seriale", LibraryKind.Shows);
        var (series, episodes) = rig.AddSeries("Serial", library);
        await rig.SelectAllAsync();
        await rig.FullAsync();
        await rig.TickAsync();
        File.SetUnixFileMode(series.Folder!, UnixFileMode.None);
        rig.Portal.RefreshCopies.Add(rig.CopyId(library, episodes[0].VersionId));
        await rig.PollAsync();
        var reads = rig.Catalog.SeriesReads;
        await rig.TickAsync();
        await rig.TickAsync();
        File.SetUnixFileMode(series.Folder!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Equal(reads, rig.Catalog.SeriesReads);
        Assert.Equal(3, Count(rig, "episode"));
    }

    [Fact]
    public async Task Status_podaje_wersje_pluginu_i_Jellyfina()
    {
        var (rig, _, _, _) = await ReadyAsync();
        await using var _1 = rig;
        await rig.PollAsync();
        var request = rig.Sent("/status", "GET")[^1];
        Assert.Equal((AppInfo.Version, "12.4.0"), (request.Headers["X-Plugin-Version"], request.Headers["X-Jellyfin-Version"]));
        await rig.FullAsync();
        Assert.DoesNotContain(rig.Sent("/sync/"), r => r.Headers.ContainsKey("X-Plugin-Version"));
    }
}
