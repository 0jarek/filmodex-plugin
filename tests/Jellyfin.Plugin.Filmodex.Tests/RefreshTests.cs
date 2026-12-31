using Filmodex.Atrapa;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Sync;
using Xunit;

namespace Jellyfin.Plugin.Filmodex.Tests;

/// <summary>refreshCopies: ponowne wysłanie kopii na prośbę portalu.</summary>
public class RefreshTests
{
    private static SyncOptions Options(TimeSpan? retry = null, TimeSpan? status = null) => new()
    {
        Quiet = TimeSpan.Zero,
        BackoffBase = TimeSpan.Zero,
        FolderCheckInterval = TimeSpan.Zero,
        JobPoll = TimeSpan.FromMilliseconds(5),
        RefreshRetry = retry ?? TimeSpan.FromHours(1),
        StatusInterval = status ?? TimeSpan.FromMinutes(15)
    };

    /// <summary>Silnik po pełnej synchronizacji i pierwszym kroku, bez zaległych zmian.</summary>
    private static async Task<(Rig Rig, LibraryInfo Library, MovieRef Movie, string CopyId)> ReadyAsync(SyncOptions? options = null)
    {
        var rig = await Rig.CreateAsync(options ?? Options());
        var (library, movie) = await rig.SyncedAsync();
        await rig.TickAsync();
        Assert.Empty(rig.Sent("/sync/changes"));
        return (rig, library, movie, rig.CopyId(library, movie));
    }

    [Fact]
    public async Task Prosba_wysyla_niezmieniona_kopie_jeden_raz_i_zwyklym_endpointem()
    {
        var (rig, library, _, id) = await ReadyAsync();
        await using var _ = rig;
        rig.AddMovie("Drugi", library);
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        rig.Portal.Requests.Clear();
        var before = rig.Portal.Copies[id].Revision;
        var runs = rig.Sent("/sync/runs").Count;

        rig.Portal.RefreshCopies.Add(id);
        await rig.PollAsync();
        var request = Assert.Single(rig.Sent("/sync/changes"));
        Assert.Equal(id, Assert.Single(Rig.Json(request)["upserts"]!.AsArray())!["copyId"]!.GetValue<string>());
        Assert.Empty(Rig.Json(request)["removedCopyIds"]!.AsArray());
        Assert.True(rig.Portal.Copies[id].Revision > before);
        Assert.Empty(rig.Portal.RefreshCopies);
        Assert.Equal(runs, rig.Sent("/sync/runs").Count);
        await rig.PollAsync();
        Assert.Single(rig.Sent("/sync/changes"));
    }

    [Fact]
    public async Task Dane_sa_czytane_od_nowa_a_pola_tylko_z_zakresu()
    {
        await using var rig = await Rig.CreateAsync(Options());
        rig.Portal.Fields = ["descriptions"];
        var (library, movie) = await rig.SyncedAsync();
        await rig.TickAsync();

        // Zmiana, o której Jellyfin nie powiadomił.
        rig.Catalog.Details[movie.VersionId] = new MovieDetails { Overview = "Nowy opis", Genres = ["Dramat"], Audio = [new AudioPayload("pol", "eac3", 6)] };
        rig.Portal.RefreshCopies.Add(rig.CopyId(library, movie));
        await rig.PollAsync();
        var item = rig.Portal.Copies.Values.Single().Item;
        Assert.Equal("Nowy opis", item["extended"]!["overview"]!.GetValue<string>());
        Assert.Null(item["extended"]!["genres"]);
        Assert.Equal("eac3", item["technical"]!["audio"]![0]!["codec"]!.GetValue<string>());
    }

    [Fact]
    public async Task Okladka_jest_czytana_od_nowa_nawet_gdy_plik_wyglada_na_niezmieniony()
    {
        await using var rig = await Rig.CreateAsync(Options());
        var (movie, path, sha) = await rig.WithCoverAsync();
        await rig.TickAsync();
        var time = File.GetLastWriteTimeUtc(path);
        byte[] changed = [0xFF, 0xD8, 0xFF, 9, 9, 9];
        File.WriteAllBytes(path, changed);
        File.SetLastWriteTimeUtc(path, time);
        rig.Portal.RefreshCopies.Add(rig.Portal.Copies.Keys.Single());
        await rig.PollAsync();
        var now = rig.Portal.Copies.Values.Single().Item["coverSha256"]!.GetValue<string>();
        Assert.NotEqual(sha, now);
        Assert.Equal(RequestSigner.Hash(changed), now);
        Assert.Contains(rig.Sent("/covers/" + now, "PUT"), r => r.Status == 204);
    }

    [Fact]
    public async Task Powtarzana_prosba_daje_najwyzej_dwie_wysylki()
    {
        var (rig, _, _, id) = await ReadyAsync(Options(retry: TimeSpan.FromMilliseconds(300)));
        await using var _1 = rig;
        rig.Portal.KeepRefresh = true;
        rig.Portal.RefreshCopies.Add(id);
        await rig.PollAsync();
        await rig.PollAsync();
        Assert.Single(rig.Sent("/sync/changes"));
        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(350);
            await rig.PollAsync();
        }

        Assert.Equal(2, rig.Sent("/sync/changes").Count);
    }

    [Fact]
    public async Task Nowa_prosba_po_zdjeciu_poprzedniej_dziala_ale_z_odstepem()
    {
        var (rig, _, _, id) = await ReadyAsync(Options(status: TimeSpan.FromMilliseconds(400)));
        await using var _1 = rig;
        rig.Portal.RefreshCopies.Add(id);
        await rig.PollAsync();
        rig.Portal.RefreshCopies.Add(id);
        await rig.PollAsync();
        Assert.Single(rig.Sent("/sync/changes"));
        await Task.Delay(450);
        await rig.PollAsync();
        Assert.Equal(2, rig.Sent("/sync/changes").Count);
        Assert.Empty(rig.Portal.RefreshCopies);
    }

    [Fact]
    public async Task Nieznane_kopie_i_odznaczone_biblioteki_sa_pomijane()
    {
        var (rig, library, movie, id) = await ReadyAsync();
        await using var _ = rig;
        rig.Portal.RefreshCopies.UnionWith([new string('a', 64), "../../etc/passwd", ""]);
        await rig.PollAsync();
        Assert.Empty(rig.Sent("/sync/changes"));

        await rig.Engine.SelectLibrariesAsync([], default);
        await rig.TickAsync();
        rig.Portal.RefreshCopies.Add(id);
        await rig.PollAsync();
        Assert.Empty(rig.Sent("/sync/changes"));
        Assert.Empty(rig.Portal.Copies);
    }

    [Fact]
    public async Task Usuniety_film_jest_zglaszany_jako_usuniety()
    {
        var (rig, _, movie, id) = await ReadyAsync();
        await using var _1 = rig;
        rig.Catalog.Movies.Remove(movie);
        rig.Portal.RefreshCopies.Add(id);
        await rig.PollAsync();
        Assert.Equal(id, Rig.Json(Assert.Single(rig.Sent("/sync/changes")))["removedCopyIds"]![0]!.GetValue<string>());
        Assert.Empty(rig.Portal.Copies);
    }

    [Fact]
    public async Task Duch_jest_zglaszany_jako_usuniety()
    {
        var (rig, _, movie, id) = await ReadyAsync();
        await using var _1 = rig;
        rig.Catalog.MissingFiles.Add(movie.VersionId);
        rig.Portal.RefreshCopies.Add(id);
        await rig.PollAsync();
        Assert.Empty(rig.Portal.Copies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Znikniecie_dysku_nie_usuwa_i_odklada_prosbe(bool jellyfinForgot)
    {
        var (rig, library, movie, id) = await ReadyAsync();
        await using var _ = rig;
        var folder = library.Locations[0];
        Directory.Move(folder, folder + "-x");
        if (jellyfinForgot)
        {
            rig.Catalog.Movies.Remove(movie);
        }

        rig.Portal.RefreshCopies.Add(id);
        await rig.PollAsync();
        Assert.Empty(rig.Sent("/sync/changes"));
        Assert.Single(rig.Portal.Copies);

        Directory.Move(folder + "-x", folder);
        if (jellyfinForgot)
        {
            rig.Catalog.Movies.Add(movie);
        }

        await rig.PollAsync();
        Assert.Single(rig.Sent("/sync/changes"));
        Assert.Empty(rig.Portal.RefreshCopies);
    }

    [Fact]
    public async Task Okladka_obok_filmu_przetrwa_odlaczenie_dysku()
    {
        await using var rig = await Rig.CreateAsync(Options());
        var (movie, path, sha) = await rig.WithCoverAsync();
        var folder = rig.Catalog.Libraries[0].Locations[0];
        string? Cover() => rig.Portal.Copies.Values.Single().Item["coverSha256"]?.GetValue<string>();

        Directory.Move(folder, folder + "-x");
        File.Move(path, path + "-x");
        Assert.Equal(FullSyncResult.Incomplete, await rig.FullAsync());
        Assert.Equal(sha, Cover());

        // Dysk jest, a okładki nie ma: administrator ją usunął.
        Directory.Move(folder + "-x", folder);
        await rig.FullAsync();
        Assert.Null(Cover());
    }

    [Fact]
    public async Task Awaria_portalu_ponawia_te_sama_tresc_bez_dodatkowej_wysylki()
    {
        var (rig, _, _, id) = await ReadyAsync();
        await using var _1 = rig;
        rig.Portal.Faults.Add(new Fault("POST", "/sync/changes", "drop_after"));
        rig.Portal.RefreshCopies.Add(id);
        await rig.PollAsync();
        await rig.PollAsync();
        Assert.Single(rig.Sent("/sync/changes").Select(r => r.BodyText).Distinct());
        Assert.Empty(rig.Portal.RefreshCopies);
    }

    [Fact]
    public async Task Nieczytelny_film_nie_wywoluje_petli()
    {
        var (rig, _, movie, id) = await ReadyAsync();
        await using var _1 = rig;
        var reads = 0;
        rig.Catalog.Unreadable.Add(movie.VersionId);
        rig.Catalog.OnRead = _ => reads++;
        rig.Portal.RefreshCopies.Add(id);
        await rig.PollAsync();
        await rig.PollAsync();
        Assert.Equal(1, reads);
        Assert.Single(rig.Portal.Copies);
    }

    [Fact]
    public async Task Trwajacy_skan_i_stary_portal_odkladaja_prosbe()
    {
        var (rig, _, _, id) = await ReadyAsync();
        await using var _1 = rig;
        rig.Portal.RefreshCopies.Add(id);
        rig.Catalog.IsScanRunning = true;
        await rig.PollAsync();
        Assert.Empty(rig.Sent("/sync/changes"));
        rig.Catalog.IsScanRunning = false;
        rig.Portal.Stage3 = false;
        await rig.PollAsync();
        await rig.PollAsync();
        Assert.Single(rig.Sent("/sync/changes"));
        Assert.Single(rig.Portal.RefreshCopies);
    }

    [Fact]
    public async Task Przyjmuje_najwyzej_sto_pozycji_naraz()
    {
        await using var rig = await Rig.CreateAsync(Options());
        var library = rig.AddLibrary("Filmy");
        for (var i = 0; i < 130; i++)
        {
            rig.AddMovie("Film " + i, library, tmdb: (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        await rig.SelectAllAsync();
        await rig.FullAsync();
        await rig.TickAsync();
        rig.Portal.RefreshCopies.UnionWith(rig.Portal.Copies.Keys);
        await rig.PollAsync();
        Assert.Equal([100, 30], rig.Sent("/sync/changes").Select(r => Rig.Json(r)["upserts"]!.AsArray().Count));
        Assert.Empty(rig.Portal.RefreshCopies);
    }
}
