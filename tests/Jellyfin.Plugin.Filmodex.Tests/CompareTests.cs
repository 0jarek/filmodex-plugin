using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Filmodex.Atrapa;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Sync;
using Xunit;

namespace Jellyfin.Plugin.Filmodex.Tests;

/// <summary>Porównanie sumami kontrolnymi i wymuszona pełna lista.</summary>
public class CompareTests
{
    private static readonly SyncOptions Options = new()
    {
        Quiet = TimeSpan.Zero,
        BackoffBase = TimeSpan.Zero,
        FolderCheckInterval = TimeSpan.Zero,
        JobPoll = TimeSpan.FromMilliseconds(5),
        JobWait = TimeSpan.FromMilliseconds(20),
        CompareRetry = TimeSpan.Zero,
        ConflictInterval = TimeSpan.Zero
    };

    private sealed record Library(Rig Rig, LibraryInfo Movies, LibraryInfo Shows, List<MovieRef> Films, SeriesRef Series, List<EpisodeRef> Episodes) : IAsyncDisposable
    {
        public string Id(MovieRef movie) => Rig.CopyId(Movies, movie);

        public string Id(EpisodeRef episode) => Rig.CopyId(Shows, episode.VersionId);

        public ValueTask DisposeAsync() => Rig.DisposeAsync();
    }

    /// <summary>Trzy filmy i serial z trzema odcinkami, wszystko już w portalu, bez zaległych zmian.</summary>
    private static async Task<Library> ReadyAsync(SyncOptions? options = null, bool compare = true)
    {
        var rig = await Rig.CreateAsync(options ?? Options, portal: new FakePortal { ItemTypes = ["movie", "series", "episode"], Compare = compare });
        var movies = rig.AddLibrary("Filmy");
        var shows = rig.AddLibrary("Seriale", LibraryKind.Shows);
        var films = Enumerable.Range(1, 3).Select(i => rig.AddMovie("Film " + i, movies)).ToList();
        var (series, episodes) = rig.AddSeries("Serial", shows);
        await rig.SelectAllAsync();
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        await rig.TickAsync();
        rig.Portal.Requests.Clear();
        return new Library(rig, movies, shows, films, series, episodes);
    }

    private static int Runs(Rig rig) => rig.Sent("/sync/runs").Count(r => r.Path.EndsWith("/runs", StringComparison.Ordinal));

    private static List<string> Upserts(Rig rig) => [.. rig.Sent("/sync/changes").SelectMany(r => Rig.Json(r)["upserts"]!.AsArray()).Select(i => i!["copyId"]!.GetValue<string>())];

    private static List<string> Removed(Rig rig) => [.. rig.Sent("/sync/changes").SelectMany(r => Rig.Json(r)["removedCopyIds"]!.AsArray()).Select(i => i!.GetValue<string>())];

    /// <summary>Kroki pętli i zadanie z harmonogramu, dopóki plugin o nie prosi.</summary>
    private static async Task DrainAsync(Rig rig, int limit = 10)
    {
        for (var i = 0; i < limit; i++)
        {
            var before = rig.FullRequests;
            await rig.TickAsync();
            if (rig.FullRequests > before)
            {
                await rig.FullAsync();
            }
        }
    }

    private static void AssertSame(Rig rig)
    {
        Assert.Equal(rig.Store.State.Copies.Keys.Order(), rig.Portal.Copies.Keys.Order());
        Assert.All(rig.Portal.Copies, c => Assert.Equal(rig.Store.State.Copies[c.Key].Check, c.Value.Check));
    }

    [Fact]
    public async Task Zgodna_lista_nie_wysyla_zadnej_pozycji()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Equal(0, Runs(rig));
        Assert.Empty(rig.Sent("/sync/changes"));
        Assert.Single(rig.Sent("/libraries", "PUT"));
        Assert.Single(rig.Sent("/sync/compare"));
        Assert.Equal(1, rig.Portal.Confirmed);
        Assert.Equal(("same", 0), (rig.Engine.View.LastCompare!.Result, rig.Engine.View.LastCompare.Count));
        Assert.False(rig.Store.State.CompareNeeded);
    }

    [Fact]
    public async Task Suma_to_skrot_tresci_bez_pola_check_i_wspolna_wedlug_protokolu()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        rig.Engine.RequestFullSync();
        await rig.FullAsync();
        var items = rig.Sent("/batches").SelectMany(r => Rig.Json(r)["items"]!.AsArray()).ToList();
        Assert.Equal(7, items.Count);
        foreach (var item in items)
        {
            var copy = item!.DeepClone().AsObject();
            var check = copy["check"]!.GetValue<string>();
            copy.Remove("check");
            Assert.Equal(RequestSigner.Hash(Wire.Bytes(copy))[..32], check);
        }

        await rig.FullAsync();
        var text = string.Concat(items.OrderBy(i => i!["copyId"]!.GetValue<string>(), StringComparer.Ordinal).Select(i => $"{i!["copyId"]}:{i["check"]}\n"));
        var request = Rig.Json(Assert.Single(rig.Sent("/sync/compare")));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))), request["total"]!.GetValue<string>());
        Assert.Equal(7, request["count"]!.GetValue<int>());
        Assert.Null(request["partial"]);
    }

    [Fact]
    public async Task Sama_data_dodania_nie_wysyla_nic_od_razu_ale_wychodzi_przy_porownaniu()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        var date = new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        rig.Catalog.Details[all.Films[0].VersionId] = new MovieDetails { Added = date };
        var episode = all.Episodes[1] with { Stamp = all.Episodes[1].Stamp + 1 };
        rig.Catalog.Episodes[1] = episode;
        rig.Catalog.EpisodeDetails[episode.VersionId] = rig.Catalog.EpisodeDetails[episode.VersionId] with { Media = new MovieDetails { Added = date } };
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        Assert.Empty(rig.Sent("/sync/changes"));

        // Zwykłe porównanie zapamiętało już nową datę zapisu odcinka, a różnica nie mogła przez to zginąć.
        Assert.Equal(episode.Stamp, rig.Store.State.Copies[all.Id(episode)].Stamp);
        rig.Start();
        await rig.FullAsync();
        Assert.Equal(new[] { all.Id(all.Films[0]), all.Id(episode) }.Order(), Upserts(rig).Order());
        Assert.Equal(("sent", 2), (rig.Engine.View.LastCompare!.Result, rig.Engine.View.LastCompare.Count));
        Assert.Equal(1, rig.Portal.Confirmed);
        Assert.Equal(0, Runs(rig));
        AssertSame(rig);
    }

    [Theory]
    [InlineData("portal_brak")]
    [InlineData("portal_nadmiar")]
    [InlineData("jellyfin_brak")]
    [InlineData("jellyfin_nadmiar")]
    [InlineData("zla_suma")]
    [InlineData("brak_sumy")]
    [InlineData("serial_brak")]
    public async Task Pojedyncza_roznica_wychodzi_zwykla_kolejka(string kind)
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        var id = all.Id(all.Films[0]);
        var alien = new string('a', 64);
        var removed = false;
        switch (kind)
        {
            case "portal_brak":
                rig.Portal.Copies.Remove(id);
                break;
            case "portal_nadmiar":
                rig.Portal.Copies[alien] = new CopyRow { LibraryId = rig.Portal.Copies[id].LibraryId, Revision = 1, Item = rig.Portal.Copies[id].Item.DeepClone().AsObject(), Check = new string('1', 32) };
                (id, removed) = (alien, true);
                break;
            case "jellyfin_brak":
                rig.Catalog.Movies.Remove(all.Films[0]);
                removed = true;
                break;
            case "jellyfin_nadmiar":
                id = all.Id(rig.AddMovie("Nowy", all.Movies));
                break;
            case "zla_suma":
                rig.Portal.Copies[id].Check = "to nie jest suma";
                break;
            case "brak_sumy":
                id = all.Id(all.Episodes[0]);
                rig.Portal.Copies[id].Check = null;
                break;
            case "serial_brak":
                id = rig.CopyId(all.Shows, all.Series.Id);
                rig.Portal.Copies.Remove(id);
                break;
        }

        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Equal(id, Assert.Single(removed ? Removed(rig) : Upserts(rig)));
        Assert.Empty(removed ? Upserts(rig) : Removed(rig));
        Assert.Equal(0, Runs(rig));
        Assert.Equal(1, rig.Portal.Confirmed);
        AssertSame(rig);
        rig.Portal.Requests.Clear();
        await rig.FullAsync();
        Assert.Empty(rig.Sent("/sync/changes"));
    }

    [Fact]
    public async Task Portal_ze_starej_kopii_dostaje_tylko_roznice_od_razu()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        var old = rig.Portal.Copies.ToDictionary();
        rig.Catalog.Movies.Remove(all.Films[0]);
        var added = rig.AddMovie("Nowy", all.Movies);
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();

        rig.Portal.Copies.Clear();
        foreach (var (id, row) in old)
        {
            rig.Portal.Copies[id] = row;
        }

        rig.Portal.LastRevision += 1_000_000;
        rig.Portal.Requests.Clear();
        await rig.Engine.CheckStatusAsync(default);
        Assert.False(rig.Store.State.FullSyncNeeded);
        await DrainAsync(rig);
        Assert.Equal(0, Runs(rig));
        Assert.Equal(all.Id(added), Assert.Single(Upserts(rig)));
        Assert.Equal(all.Id(all.Films[0]), Assert.Single(Removed(rig)));
        AssertSame(rig);
    }

    [Fact]
    public async Task Plugin_po_utracie_zapamietanych_kopii_niczego_nie_wysyla_drugi_raz()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        rig.Store.State.Copies.Clear();
        rig.Portal.LastRevision += 5;
        await rig.FullAsync();
        Assert.Empty(rig.Sent("/sync/changes"));
        Assert.Equal(0, Runs(rig));
        AssertSame(rig);
    }

    [Fact]
    public async Task Odlaczony_dysk_to_nie_roznica_i_niczego_nie_potwierdza()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        var file = Path.Combine(all.Movies.Locations[0], "plik");
        File.Delete(file);
        rig.Catalog.Movies.Clear();
        rig.Catalog.EpisodeDetails[all.Episodes[0].VersionId] = rig.Catalog.EpisodeDetails[all.Episodes[0].VersionId] with { Number = 9 };
        rig.Catalog.Episodes[0] = all.Episodes[0] with { Stamp = all.Episodes[0].Stamp + 1 };
        Assert.Equal(FullSyncResult.Incomplete, await rig.FullAsync());

        // Zmiana z czytelnej biblioteki wychodzi, kopie z odłączonego dysku zostają.
        Assert.Equal(all.Id(all.Episodes[0]), Assert.Single(Upserts(rig)));
        Assert.Empty(Removed(rig));
        Assert.Equal(7, rig.Portal.Copies.Count);
        Assert.Equal(0, rig.Portal.Confirmed);
        Assert.All(rig.Sent("/sync/compare").Where(r => r.Path.EndsWith("compare", StringComparison.Ordinal)), r => Assert.True(Rig.Json(r)["partial"]!.GetValue<bool>()));
        Assert.Equal("partial", rig.Engine.View.LastCompare!.Result);
        Assert.Equal(0, Runs(rig));

        File.WriteAllText(file, "x");
        rig.Catalog.Movies.AddRange(all.Films);
        await rig.FullAsync();
        Assert.Equal(1, rig.Portal.Confirmed);
    }

    [Fact]
    public async Task Kopia_znana_tylko_portalowi_zostaje_dopoki_cos_jest_nieczytelne()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        var alien = new string('b', 64);
        rig.Portal.Copies[alien] = new CopyRow { LibraryId = rig.Portal.Copies.Values.First().LibraryId, Revision = 1, Item = new JsonObject { ["type"] = "movie", ["title"] = "Obcy" } };
        rig.Catalog.Unreadable.Add(all.Films[0].VersionId);
        Assert.Equal(FullSyncResult.Incomplete, await rig.FullAsync());
        Assert.Empty(rig.Sent("/sync/changes"));
        Assert.Equal(0, Runs(rig));
        rig.Catalog.Unreadable.Clear();
        await rig.FullAsync();
        Assert.Equal(alien, Assert.Single(Removed(rig)));
        AssertSame(rig);
    }

    [Fact]
    public async Task Nieczytelny_folder_serialu_nie_usuwa_odcinkow()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        rig.Catalog.Episodes.RemoveAt(0);
        var season = Path.Combine(all.Series.Folder!, "Sezon 1");
        File.CreateSymbolicLink(Path.Combine(season, "dysk"), "/nie/ma/takiego/miejsca");
        await rig.FullAsync();
        Assert.Empty(rig.Sent("/sync/changes"));
        Assert.Equal(0, rig.Portal.Confirmed);
        File.Delete(Path.Combine(season, "dysk"));
        await rig.FullAsync();
        Assert.Equal(all.Id(all.Episodes[0]), Assert.Single(Removed(rig)));
    }

    [Fact]
    public async Task W_trakcie_skanu_porownanie_czeka_i_rusza_samo()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        rig.Catalog.IsScanRunning = true;
        rig.Catalog.Movies.Clear();
        Assert.Equal(FullSyncResult.Postponed, await rig.FullAsync());
        await DrainAsync(rig);
        Assert.Empty(rig.Sent("/sync/compare"));
        Assert.Empty(rig.Sent("/sync/changes"));
        rig.Catalog.Movies.AddRange(all.Films);
        rig.Catalog.IsScanRunning = false;
        await DrainAsync(rig);
        Assert.Equal(1, rig.Portal.Confirmed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Odrzucona_pozycja_wychodzi_raz_a_potem_sumy_sie_zgadzaja(bool known)
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        rig.Portal.Skip = ("Zły", "missing_title");
        MovieRef bad;
        if (known)
        {
            bad = all.Films[0] with { Title = "Zły" };
            rig.Replace(all.Films[0], bad);
        }
        else
        {
            bad = rig.AddMovie("Zły", all.Movies);
        }

        await rig.FullAsync();
        Assert.Equal(all.Id(bad), Assert.Single(Upserts(rig)));
        Assert.Equal(1, rig.Portal.Confirmed);
        Assert.Equal(1, rig.Engine.View.RejectedCount);
        Assert.Equal(known ? "" : "-", rig.Store.State.Copies[all.Id(bad)].Seen);
        rig.Start();
        for (var day = 0; day < 8; day++)
        {
            await rig.FullAsync();
        }

        Assert.Single(Upserts(rig));
        Assert.Equal(0, Runs(rig));
        Assert.Equal(9, rig.Portal.Confirmed);

        // Nowa wersja portalu przyjmuje taką treść i sama o nią prosi.
        rig.Portal.Skip = null;
        rig.Portal.RefreshCopies.Add(all.Id(bad));
        await rig.PollAsync();
        Assert.Equal(2, Upserts(rig).Count);
        Assert.NotNull(rig.Portal.Copies[all.Id(bad)].Check);
        await rig.FullAsync();
        Assert.Equal(10, rig.Portal.Confirmed);
        Assert.Equal(0, rig.Engine.View.RejectedCount);
        AssertSame(rig);
    }

    [Fact]
    public async Task Odrzucona_pozycja_wychodzi_znowu_po_zmianie_tresci()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        rig.Portal.Skip = ("Zły", "missing_title");
        var bad = rig.AddMovie("Zły", all.Movies);
        await rig.FullAsync();
        var good = bad with { Title = "Dobry" };
        rig.Replace(bad, good);
        await rig.FullAsync();
        Assert.Equal(2, Upserts(rig).Count);
        Assert.Null(rig.Store.State.Copies[all.Id(good)].Seen);
        AssertSame(rig);
    }

    [Fact]
    public async Task Odrzucenie_liczy_sie_dopiero_po_zadaniu_tej_partii()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        rig.Portal.Skip = ("Zły", "missing_title");
        var bad = rig.AddMovie("Zły", all.Movies);

        // Wynik zadania partii zmian nie przychodzi, więc porównanie nie może niczego rozstrzygnąć.
        rig.Portal.Faults.Add(new Fault("GET", "/sync/jobs/", "status", 500, Times: 3, Skip: 1));
        await rig.FullAsync();
        Assert.Single(Upserts(rig));
        Assert.Null(rig.Store.State.Copies[all.Id(bad)].Seen);
        Assert.True(rig.Store.State.CompareNeeded);
        await DrainAsync(rig);
        Assert.Equal("-", rig.Store.State.Copies[all.Id(bad)].Seen);
        Assert.Equal(1, rig.Portal.Confirmed);
    }

    [Fact]
    public async Task Partia_odrzucona_w_calosci_wychodzi_jeszcze_raz_i_koniec()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        rig.Portal.Faults.Add(new Fault("POST", "/sync/changes", "status", 422, Times: 2));
        var bad = rig.AddMovie("Nowy", all.Movies);
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        for (var day = 0; day < 4; day++)
        {
            await rig.FullAsync();
        }

        Assert.Equal(2, Upserts(rig).Count);
        Assert.Equal(0, Runs(rig));
        Assert.Equal("-", rig.Store.State.Copies[all.Id(bad)].Seen);
        Assert.Equal(4, rig.Portal.Confirmed);
    }

    [Fact]
    public async Task Zajety_portal_oznacza_ponowienie_a_nie_pelny_przebieg()
    {
        await using var all = await ReadyAsync(Options with { CompareRetry = TimeSpan.FromMinutes(5) });
        var rig = all.Rig;
        rig.Portal.Faults.Add(new Fault("POST", "/sync/compare", "status", 409, Code: "busy"));
        Assert.Equal(FullSyncResult.Postponed, await rig.FullAsync());
        Assert.False(rig.Store.State.FullSyncNeeded);
        Assert.Null(rig.Engine.View.SyncError);
        Assert.True(rig.Store.State.CompareNeeded);

        // Przed upływem pięciu minut plugin nie ponawia, a zwykłe zmiany wychodzą.
        rig.AddMovie("Nowy", all.Movies);
        rig.Engine.RequestFullDiff();
        await DrainAsync(rig);
        Assert.Single(rig.Sent("/sync/compare"));
        Assert.Single(Upserts(rig));
        await rig.FullAsync();
        Assert.Equal(1, rig.Portal.Confirmed);
        Assert.Equal(0, Runs(rig));
    }

    [Fact]
    public async Task Po_godzinie_zajetosci_porownanie_czeka_na_nastepny_termin()
    {
        await using var all = await ReadyAsync(Options with { CompareGiveUp = TimeSpan.FromMilliseconds(100) });
        var rig = all.Rig;
        rig.Portal.JobsStuck = true;
        await rig.FullAsync();
        Assert.True(rig.Store.State.CompareNeeded);
        await Task.Delay(120);
        await rig.FullAsync();
        Assert.False(rig.Store.State.CompareNeeded);
        rig.Portal.Requests.Clear();
        await DrainAsync(rig);
        Assert.Empty(rig.Sent("/sync/compare"));
        Assert.Equal(0, Runs(rig));
        rig.Portal.JobsStuck = false;
        await rig.FullAsync();
        Assert.Equal(1, rig.Portal.Confirmed);
    }

    [Theory]
    [InlineData("drop_before")]
    [InlineData("drop_after")]
    [InlineData("status")]
    public async Task Przerwanie_na_kazdym_kroku_konczy_sie_ta_sama_lista(string action)
    {
        // Kolejne przebiegi psują pierwsze, drugie, trzecie... żądanie porównania, a potem Jellyfin startuje od nowa.
        var interrupted = 0;
        for (var step = 0; step < 40; step++)
        {
            await using var all = await ReadyAsync();
            var rig = all.Rig;
            rig.Catalog.Movies.Remove(all.Films[0]);
            rig.Replace(all.Films[1], all.Films[1] with { Title = "Zmieniony" });
            rig.Portal.Copies[all.Id(all.Episodes[0])].Check = null;
            rig.Portal.Faults.Add(new Fault("", "", action, 500, Times: 3, Skip: step) { Method = "POST" });
            rig.Portal.Faults.Add(new Fault("PUT", "", action, 500, Times: 3, Skip: step));
            rig.Portal.Faults.Add(new Fault("GET", "", action, 500, Times: 3, Skip: step));
            await rig.FullAsync();
            var hit = rig.Portal.Requests.Any(r => r.Status is 0 or 500) || rig.Portal.Faults.Any(f => f.Times < 3) || rig.Engine.View.ConnectionError is not null;
            rig.Portal.Faults.Clear();
            rig.Start();
            await rig.Engine.CheckStatusAsync(default);
            await DrainAsync(rig);
            Assert.False(rig.Store.State.CompareNeeded);
            Assert.Null(rig.Store.State.Outbox);
            AssertSame(rig);
            Assert.Equal(6, rig.Portal.Copies.Count);
            Assert.Equal(0, Runs(rig));
            Assert.True(rig.Portal.Confirmed > 0);
            if (!hit)
            {
                break;
            }

            interrupted++;
        }

        Assert.InRange(interrupted, 4, 39);
    }

    [Fact]
    public async Task Starszy_portal_dostaje_codziennie_pelna_liste_bez_sum()
    {
        await using var all = await ReadyAsync(compare: false);
        var rig = all.Rig;
        await rig.FullAsync();
        Assert.Equal(1, Runs(rig));
        Assert.Empty(rig.Sent("/sync/compare"));
        Assert.DoesNotContain(rig.Portal.Requests, r => r.BodyText.Contains("\"check\"", StringComparison.Ordinal));
        Assert.Null(rig.Engine.View.LastCompare);
    }

    [Fact]
    public async Task Portal_bez_adresow_porownania_dostaje_pelna_liste()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        rig.Portal.Faults.Add(new Fault("POST", "/sync/compare", "status", 404));
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Equal(1, Runs(rig));
        Assert.Null(rig.Engine.View.SyncError);
    }

    [Fact]
    public async Task Portal_ktory_zaczyna_porownywac_dostaje_sumy_raz()
    {
        await using var all = await ReadyAsync(compare: false);
        var rig = all.Rig;
        rig.Portal.Compare = true;
        await rig.FullAsync();
        Assert.Equal(7, Upserts(rig).Count);
        AssertSame(rig);
        await rig.FullAsync();
        Assert.Equal(7, Upserts(rig).Count);
        Assert.Equal(2, rig.Portal.Confirmed);
    }

    [Fact]
    public async Task Stan_z_0_7_0_daje_jeden_pelny_przebieg_a_potem_samo_porownanie()
    {
        await using var all = await ReadyAsync(compare: false);
        var rig = all.Rig;
        foreach (var copy in rig.Store.State.Copies.Values)
        {
            copy.Check = null;
        }

        rig.Store.State.CheckVersion = null;
        rig.Store.SaveState();
        rig.Portal.Compare = true;
        rig.Start();
        await DrainAsync(rig);
        Assert.Empty(Upserts(rig));
        Assert.Equal(0, Runs(rig));
        await rig.FullAsync();
        Assert.Equal(1, Runs(rig));
        await rig.FullAsync();
        Assert.Equal(1, Runs(rig));
        Assert.Equal(1, rig.Portal.Confirmed);
    }

    [Fact]
    public async Task Szczegoly_odcinka_sa_czytane_najpozniej_w_siodmym_porownaniu()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        for (var i = 4; i <= 60; i++)
        {
            rig.AddEpisode(all.Series, i);
        }

        await rig.FullAsync();
        foreach (var episode in rig.Catalog.Episodes)
        {
            // Zmiana, o której data zapisu w Jellyfinie nic nie mówi.
            rig.Catalog.EpisodeDetails[episode.VersionId] = rig.Catalog.EpisodeDetails[episode.VersionId] with { Season = 5 };
        }

        rig.Portal.Requests.Clear();
        rig.Catalog.EpisodeReads = 0;
        await rig.FullAsync();
        Assert.InRange(rig.Catalog.EpisodeReads, 1, 50);
        for (var term = 1; term < 7; term++)
        {
            rig.Start();
            await rig.FullAsync();
        }

        Assert.Equal(60, Upserts(rig).Distinct().Count());
        Assert.All(rig.Portal.Copies.Values.Where(c => c.Item["type"]!.GetValue<string>() == "episode"), c => Assert.Equal(5, c.Item["seasonNumber"]!.GetValue<int>()));
    }

    [Fact]
    public async Task Po_aktualizacji_pluginu_czyta_wszystko_raz_a_wysyla_tylko_roznice()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        await rig.FullAsync();
        rig.Store.State.CheckVersion = "0.7.9";
        rig.Catalog.EpisodeDetails[all.Episodes[2].VersionId] = rig.Catalog.EpisodeDetails[all.Episodes[2].VersionId] with { Number = 33 };
        rig.Catalog.EpisodeReads = 0;
        await rig.FullAsync();
        Assert.Equal(all.Id(all.Episodes[2]), Assert.Single(Upserts(rig)));
        Assert.Equal(4, rig.Catalog.EpisodeReads);
    }

    [Fact]
    public async Task Za_duzo_roznic_to_jeden_pelny_przebieg()
    {
        await using var all = await ReadyAsync(Options with { MaxDifferences = 2 });
        var rig = all.Rig;
        foreach (var row in rig.Portal.Copies.Values)
        {
            row.Check = null;
        }

        await rig.FullAsync();
        Assert.Equal(1, Runs(rig));
        Assert.Empty(rig.Sent("/sync/changes"));
        AssertSame(rig);
    }

    [Fact]
    public async Task Trwala_niezgodnosc_to_jeden_pelny_przebieg_na_dobe()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        var id = all.Id(all.Films[0]);
        for (var day = 0; day < 3; day++)
        {
            // Portal potwierdza zmianę, ale zostawia starą sumę.
            rig.Portal.Copies[id].Check = new string('0', 32);
            rig.Portal.Copies[id].Revision = long.MaxValue;
            await rig.FullAsync();
        }

        Assert.Equal(1, Runs(rig));
        Assert.Equal("mismatch", rig.Engine.View.LastCompare!.Result);
        Assert.False(rig.Store.State.FullSyncNeeded);
        await DrainAsync(rig);
        Assert.Equal(1, Runs(rig));
    }

    // ---------- pełna lista ----------

    [Fact]
    public async Task Przycisk_wysyla_wszystko_takze_gdy_sumy_sie_zgadzaja()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        rig.Engine.RequestFullSync();
        await rig.FullAsync();
        Assert.Equal(1, Runs(rig));
        Assert.Empty(rig.Sent("/sync/compare"));
        await DrainAsync(rig);
        Assert.Equal(1, Runs(rig));
    }

    [Fact]
    public async Task Przycisk_w_trakcie_porownania_uruchamia_po_nim_pelna_liste()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        rig.Catalog.OnRead = _ => rig.Engine.RequestFullSync();
        await rig.FullAsync();
        rig.Catalog.OnRead = null;
        Assert.Equal(0, Runs(rig));
        await DrainAsync(rig);
        Assert.Equal(1, Runs(rig));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Prosba_portalu_o_pelna_liste_wykonuje_sie_raz_na_numer(bool compare)
    {
        await using var all = await ReadyAsync(compare: compare);
        var rig = all.Rig;
        var number = Guid.NewGuid().ToString();
        rig.Portal.FullSync = number;
        await rig.Engine.CheckStatusAsync(default);
        await DrainAsync(rig);
        Assert.Equal(1, Runs(rig));
        Assert.Null(rig.Portal.FullSync);
        rig.Portal.FullSync = number;
        await rig.Engine.CheckStatusAsync(default);
        rig.Start();
        await rig.Engine.CheckStatusAsync(default);
        await DrainAsync(rig);
        Assert.Equal(1, Runs(rig));
    }

    [Fact]
    public async Task Prosba_przetrwa_restart_w_srodku_przebiegu()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        rig.Portal.FullSync = Guid.NewGuid().ToString();
        rig.Portal.Faults.Add(new Fault("POST", "/complete", "drop_before", Times: 3));
        await rig.Engine.CheckStatusAsync(default);
        await rig.FullAsync();
        Assert.Null(rig.Store.State.FullSyncDone);
        rig.Portal.Faults.Clear();
        rig.Start();
        await rig.Engine.CheckStatusAsync(default);
        await DrainAsync(rig);
        Assert.Equal(2, Runs(rig));
        Assert.Equal(2, rig.Portal.Replaced);
        Assert.Null(rig.Portal.FullSync);
    }

    [Fact]
    public async Task Nowy_numer_w_trakcie_przebiegu_to_jeszcze_jeden_przebieg_a_czeste_prosby_czekaja()
    {
        await using var all = await ReadyAsync(Options with { FullSyncInterval = TimeSpan.FromSeconds(1) });
        var rig = all.Rig;
        rig.Portal.FullSync = Guid.NewGuid().ToString();
        rig.Catalog.OnRead = _ => rig.Portal.FullSync = "11111111-1111-1111-1111-111111111111";
        await rig.Engine.CheckStatusAsync(default);
        await DrainAsync(rig, 1);
        rig.Catalog.OnRead = null;
        Assert.Equal(1, Runs(rig));
        Assert.True(rig.Store.State.FullSyncNeeded);
        await DrainAsync(rig);
        Assert.Equal(1, Runs(rig));
        await Task.Delay(1100);
        await DrainAsync(rig);
        Assert.Equal(2, Runs(rig));
        Assert.Null(rig.Portal.FullSync);
    }

    [Fact]
    public async Task Prosba_przy_nieczytelnym_folderze_konczy_sie_partial_i_wraca_po_naprawie()
    {
        await using var all = await ReadyAsync();
        var rig = all.Rig;
        var file = Path.Combine(all.Movies.Locations[0], "plik");
        File.Delete(file);
        rig.Catalog.Movies.Clear();
        var last = rig.Engine.View.LastFullSync;
        rig.Portal.FullSync = Guid.NewGuid().ToString();
        await rig.Engine.CheckStatusAsync(default);
        await DrainAsync(rig);
        Assert.Equal(1, Runs(rig));
        Assert.True(Rig.Json(Assert.Single(rig.Sent("/complete")))["partial"]!.GetValue<bool>());
        Assert.Equal(7, rig.Portal.Copies.Count);
        Assert.Equal(last, rig.Engine.View.LastFullSync);
        Assert.Null(rig.Store.State.FullSyncDone);
        Assert.NotNull(rig.Portal.FullSync);
        Assert.False(rig.Engine.View.ImportedPartly);

        // Codzienny termin przy odłączonym dysku nie wysyła całej listy w kółko.
        await rig.FullAsync();
        Assert.Equal(1, Runs(rig));

        File.WriteAllText(file, "x");
        rig.Catalog.Movies.AddRange(all.Films);
        await DrainAsync(rig);
        Assert.Equal(2, Runs(rig));
        Assert.Null(rig.Portal.FullSync);
        Assert.NotNull(rig.Store.State.FullSyncDone);
    }

    [Fact]
    public async Task Starszy_portal_nie_dostaje_partial_poza_pierwszym_importem()
    {
        await using var all = await ReadyAsync(compare: false);
        var rig = all.Rig;
        File.Delete(Path.Combine(all.Movies.Locations[0], "plik"));
        rig.Catalog.Movies.Clear();
        await rig.FullAsync();
        Assert.Empty(rig.Sent("/complete"));
        Assert.Equal(7, rig.Portal.Copies.Count);
    }

    [Theory]
    [InlineData("nie-numer")]
    [InlineData("")]
    public async Task Zly_numer_jest_pomijany(string value)
    {
        await using var all = await ReadyAsync();
        all.Rig.Portal.FullSync = value;
        await all.Rig.Engine.CheckStatusAsync(default);
        await DrainAsync(all.Rig);
        Assert.Equal(0, Runs(all.Rig));
    }

    [Fact]
    public async Task Bez_wybranych_bibliotek_nic_nie_wychodzi()
    {
        await using var rig = await Rig.CreateAsync(Options, portal: new FakePortal { Compare = true, Initialization = "complete" });
        rig.AddMovie("Film", rig.AddLibrary("Filmy"));
        rig.Portal.LastRevision = 50;
        await rig.Engine.CheckStatusAsync(default);
        await rig.FullAsync();
        await DrainAsync(rig);
        Assert.Empty(rig.Sent("/libraries", "PUT"));
        Assert.Empty(rig.Sent("/sync/"));
    }
}
