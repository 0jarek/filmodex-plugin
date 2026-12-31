using Xunit;
using System.Security.Cryptography;
using Filmodex.Atrapa;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Sync;

namespace Jellyfin.Plugin.Filmodex.Tests;

public class SyncTests
{
    [Fact]
    public async Task Domyslnie_zadna_biblioteka_nie_jest_wysylana()
    {
        await using var rig = await Rig.CreateAsync();
        rig.AddMovie("Film", rig.AddLibrary("Filmy"));
        await rig.Engine.RefreshLibrariesAsync(default);
        Assert.False(Assert.Single(rig.Engine.View.Libraries).Selected);
        await rig.FullAsync();
        Assert.Empty(rig.Portal.Copies);
        Assert.Empty(rig.Portal.Libraries);
    }

    [Fact]
    public async Task Pelna_synchronizacja_wysyla_wersje_i_usuwa_brakujace()
    {
        await using var rig = await Rig.CreateAsync();
        var (library, movie) = await rig.SyncedAsync();
        rig.AddMovie("Pierwszy", library, group: movie.VersionId);
        rig.AddMovie("Bez ID", library, tmdb: null);
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Equal(["Bez ID", "Pierwszy", "Pierwszy"], rig.Titles());
        Assert.Equal(1, rig.Engine.View.WithoutIdCount);

        rig.Catalog.Movies.Remove(movie);
        await rig.FullAsync();
        Assert.Equal(["Bez ID", "Pierwszy"], rig.Titles());
        Assert.False(rig.Engine.View.FullSyncNeeded);
    }

    [Fact]
    public async Task Duza_biblioteka_idzie_w_partiach_po_200()
    {
        await using var rig = await Rig.CreateAsync();
        var library = rig.AddLibrary("Filmy");
        for (var i = 0; i < 450; i++)
        {
            rig.AddMovie("Film " + i, library);
        }

        await rig.SelectAllAsync();
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Equal([0, 1, 2], rig.Sent("/batches").Select(r => Rig.Json(r)["sequence"]!.GetValue<int>()));
        Assert.Equal(450, rig.Portal.Copies.Count);
    }

    [Fact]
    public async Task Partia_miesci_sie_w_2_MiB()
    {
        await using var rig = await Rig.CreateAsync(portal: new FakePortal { Fields = ["descriptions"] });
        var library = rig.AddLibrary("Filmy");
        for (var i = 0; i < 100; i++)
        {
            rig.Catalog.Details[rig.AddMovie("Film " + i, library).VersionId] = new MovieDetails { Overview = new string('ż', 30000) };
        }

        await rig.SelectAllAsync();
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Equal(100, rig.Portal.Copies.Count);
        Assert.All(rig.Sent("/batches"), r => Assert.Equal(202, r.Status));
        Assert.True(rig.Sent("/batches").Count > 2);
    }

    [Fact]
    public async Task Zbyt_duza_partia_jest_dzielona()
    {
        await using var rig = await Rig.CreateAsync();
        var library = rig.AddLibrary("Filmy");
        for (var i = 0; i < 10; i++)
        {
            rig.AddMovie("Film " + i, library);
        }

        await rig.SelectAllAsync();
        rig.Portal.Faults.Add(new Fault("POST", "/batches", "status", 413));
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Equal(10, rig.Portal.Copies.Count);

        for (var i = 0; i < 5; i++)
        {
            rig.AddMovie("Nowy " + i, library);
        }

        rig.Portal.Faults.Add(new Fault("POST", "/sync/changes", "status", 413));
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        await rig.TickAsync();
        Assert.Equal(15, rig.Portal.Copies.Count);
        Assert.Null(rig.Engine.View.SyncError);
    }

    [Fact]
    public async Task Zerwane_polaczenie_w_przebiegu_ponawia_ten_sam_numer_partii()
    {
        await using var rig = await Rig.CreateAsync();
        rig.AddMovie("Film", rig.AddLibrary("Filmy"));
        await rig.SelectAllAsync();
        rig.Portal.Faults.Add(new Fault("POST", "/batches", "drop_after"));
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        var sent = rig.Sent("/batches");
        Assert.Equal(2, sent.Count);
        Assert.Equal((sent[0].Path, sent[0].BodyText), (sent[1].Path, sent[1].BodyText));
    }

    [Fact]
    public async Task Przerwany_przebieg_nie_wysyla_complete_a_nastepny_ma_nowy_runId()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SyncedAsync();
        rig.Portal.Requests.Clear();
        using var cancel = new CancellationTokenSource();
        rig.Catalog.OnRead = _ => cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Engine.RunFullSyncAsync(new Progress<double>(), cancel.Token, shutdown: () => true));
        Assert.Empty(rig.Sent("/complete"));
        Assert.Single(rig.Portal.Copies);

        rig.Catalog.OnRead = null;
        rig.Start();
        await rig.TickAsync();
        Assert.Equal(1, rig.FullRequests);
        await rig.FullAsync();
        var runs = rig.Sent("/sync/runs").Where(r => r.Path.EndsWith("/runs", StringComparison.Ordinal)).Select(r => Rig.Json(r)["runId"]!.GetValue<string>()).ToList();
        Assert.Equal(2, runs.Distinct().Count());
        Assert.Single(rig.Sent("/complete"));
    }

    [Fact]
    public async Task Awaria_portalu_w_przebiegu_nie_wysyla_complete()
    {
        await using var rig = await Rig.CreateAsync();
        rig.AddMovie("Film", rig.AddLibrary("Filmy"));
        await rig.SelectAllAsync();
        rig.Portal.Faults.Add(new Fault("POST", "/batches", "status", 503, Times: 3));
        Assert.Equal(FullSyncResult.Failed, await rig.FullAsync());
        Assert.Empty(rig.Sent("/complete"));
        Assert.True(rig.Engine.View.FullSyncNeeded);
        Assert.Equal("fault_503", rig.Engine.View.ConnectionError!.Code);
    }

    [Fact]
    public async Task Zmiany_przyrostowe_dodaja_poprawiaja_i_usuwaja()
    {
        await using var rig = await Rig.CreateAsync();
        var (library, movie) = await rig.SyncedAsync();
        var copyId = rig.CopyId(library, movie);

        var added = rig.AddMovie("Drugi", library);
        rig.Engine.MarkDirty(added.VersionId);
        rig.Replace(movie, movie with { Title = "Poprawiony" });
        rig.Engine.MarkDirty(movie.VersionId);
        rig.Engine.MarkDirty(movie.VersionId);
        rig.Start();
        await rig.TickAsync();
        Assert.Equal(["Drugi", "Poprawiony"], rig.Titles());
        Assert.Single(rig.Sent("/sync/changes"));

        rig.Catalog.Movies.RemoveAt(0);
        rig.Engine.MarkDirty(movie.VersionId);
        await rig.TickAsync();
        Assert.Equal(["Drugi"], rig.Titles());
        Assert.Equal(copyId, Rig.Json(rig.Sent("/sync/changes")[^1])["removedCopyIds"]![0]!.GetValue<string>());

        rig.Portal.Requests.Clear();
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        Assert.Empty(rig.Sent("/sync/changes"));
    }

    [Fact]
    public async Task Film_ktory_dostal_id_idzie_ponownie_z_tym_samym_copyId()
    {
        await using var rig = await Rig.CreateAsync();
        var library = rig.AddLibrary("Filmy");
        var movie = rig.AddMovie("Bez ID", library, tmdb: null);
        await rig.SelectAllAsync();
        await rig.FullAsync();
        var copyId = Assert.Single(rig.Portal.Copies).Key;

        rig.Replace(movie, movie with { ProviderIds = new(null, "808", null) });
        rig.Engine.MarkDirty(movie.VersionId);
        await rig.TickAsync();
        var copy = Assert.Single(rig.Portal.Copies);
        Assert.Equal(copyId, copy.Key);
        Assert.Equal("808", copy.Value.Item["providerIds"]!["tmdb"]!.GetValue<string>());
        Assert.Equal(0, rig.Engine.View.WithoutIdCount);
    }

    [Fact]
    public async Task Usunieta_wersja_poboczna_znika_bez_wlasnego_zdarzenia()
    {
        await using var rig = await Rig.CreateAsync();
        var (library, movie) = await rig.SyncedAsync();
        var version = rig.AddMovie("Pierwszy", library, group: movie.VersionId);
        rig.Engine.MarkDirty(movie.VersionId);
        await rig.TickAsync();
        Assert.Equal(2, rig.Portal.Copies.Count);

        rig.Catalog.Movies.Remove(version);
        rig.Engine.MarkDirty(movie.VersionId);
        await rig.TickAsync();
        Assert.Equal(rig.CopyId(library, movie), Assert.Single(rig.Portal.Copies).Key);
    }

    [Fact]
    public async Task Duch_po_usunietym_pliku_jest_zglaszany_jako_usuniety()
    {
        await using var rig = await Rig.CreateAsync();
        var (_, movie) = await rig.SyncedAsync();
        rig.Catalog.MissingFiles.Add(movie.VersionId);
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        Assert.Empty(rig.Portal.Copies);
        Assert.Equal(1, rig.Engine.View.GhostCount);
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Empty(rig.Portal.Copies);
    }

    [Fact]
    public async Task Zmiana_wersji_glownej_nie_zmienia_copyId()
    {
        await using var rig = await Rig.CreateAsync();
        var (library, movie) = await rig.SyncedAsync();
        var before = rig.Portal.Copies.Keys.Single();
        rig.Replace(movie, movie with { GroupId = Guid.NewGuid() });
        await rig.FullAsync();
        Assert.Equal(before, rig.Portal.Copies.Keys.Single());
        Assert.Equal(before, rig.CopyId(library, movie));
        Assert.Matches("^[0-9a-f]{64}$", before);
    }

    [Theory]
    [InlineData("pusty", "empty")]
    [InlineData("brak", "unreadable")]
    public async Task Niedostepny_folder_wstrzymuje_usuwanie_i_complete(string failure, string reason)
    {
        await using var rig = await Rig.CreateAsync();
        var (library, movie) = await rig.SyncedAsync();
        var other = rig.AddLibrary("Inne");
        var otherMovie = rig.AddMovie("Inny", other);
        await rig.SelectAllAsync();
        await rig.TickAsync();
        Assert.Equal(["Inny", "Pierwszy"], rig.Titles());
        rig.Portal.Requests.Clear();

        var folder = library.Locations[0];
        File.Delete(Path.Combine(folder, "plik"));
        if (failure == "brak")
        {
            Directory.Delete(folder);
        }

        // Jellyfin traci oba filmy, ale tylko brak w czytelnej bibliotece jest wiarygodny.
        rig.Catalog.Movies.Clear();
        rig.Engine.MarkDirty(movie.VersionId);
        rig.Engine.MarkDirty(otherMovie.VersionId);
        await rig.TickAsync();
        Assert.Equal(["Pierwszy"], rig.Titles());

        Assert.Equal(FullSyncResult.Incomplete, await rig.FullAsync());
        Assert.Empty(rig.Sent("/complete"));
        Assert.Equal(["Pierwszy"], rig.Titles());
        Assert.Equal("folders_blocked", rig.Engine.View.SyncError!.Code);
        var view = rig.Engine.View.Libraries.Single(l => l.Name == "Filmy");
        Assert.Equal((reason, reason == "empty"), (view.BlockedReason, view.CanConfirmEmpty));

        // Póki dysku nie ma, nie zaczynamy przebiegów w kółko.
        await rig.TickAsync();
        Assert.Equal(0, rig.FullRequests);

        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "plik"), "x");
        await rig.TickAsync();
        Assert.Equal(1, rig.FullRequests);
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Null(rig.Engine.View.SyncError);
    }

    [Fact]
    public async Task Folder_ktory_znika_w_trakcie_przebiegu_blokuje_complete()
    {
        await using var rig = await Rig.CreateAsync();
        var (library, _) = await rig.SyncedAsync();
        rig.Portal.Requests.Clear();
        rig.Catalog.OnRead = _ => File.Delete(Path.Combine(library.Locations[0], "plik"));
        Assert.Equal(FullSyncResult.Incomplete, await rig.FullAsync());
        Assert.Empty(rig.Sent("/complete"));
    }

    [Fact]
    public async Task Potwierdzona_pustka_odblokowuje_usuwanie_ale_tylko_raz()
    {
        await using var rig = await Rig.CreateAsync();
        var (library, movie) = await rig.SyncedAsync();
        var file = Path.Combine(library.Locations[0], "plik");
        var id = rig.Engine.View.Libraries.Single().Id;
        File.Delete(file);
        rig.Catalog.MissingFiles.Add(movie.VersionId);
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        Assert.Single(rig.Portal.Copies);

        await rig.Engine.ConfirmEmptyAsync(id, default);
        await rig.TickAsync();
        Assert.Empty(rig.Portal.Copies);
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());

        File.WriteAllText(file, "x");
        rig.Catalog.MissingFiles.Clear();
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        Assert.Single(rig.Portal.Copies);
        File.Delete(file);
        await rig.Engine.RefreshLibrariesAsync(default);
        Assert.Equal("empty", rig.Engine.View.Libraries.Single().BlockedReason);
    }

    [Fact]
    public async Task Nieczytelny_film_blokuje_complete_i_nie_ujawnia_sciezki()
    {
        await using var rig = await Rig.CreateAsync();
        var (_, movie) = await rig.SyncedAsync();
        rig.Catalog.Unreadable.Add(movie.VersionId);
        rig.Portal.Requests.Clear();
        Assert.Equal(FullSyncResult.Incomplete, await rig.FullAsync());
        Assert.Empty(rig.Sent("/complete"));
        Assert.Single(rig.Portal.Copies);
        Assert.DoesNotContain(rig.Log.Lines, l => l.Contains("tajna", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_w_trakcie_wysylania_nie_gubi_zmian_i_wysyla_te_sama_tresc()
    {
        await using var rig = await Rig.CreateAsync();
        var (library, _) = await rig.SyncedAsync();
        var added = rig.AddMovie("Drugi", library);
        rig.Portal.Requests.Clear();
        rig.Portal.Faults.Add(new Fault("POST", "/sync/changes", "drop_after", Times: 3));
        rig.Engine.MarkDirty(added.VersionId);
        await rig.TickAsync();
        Assert.NotNull(rig.Store.State.Outbox);

        // Tytuł zmienia się przed restartem: stara partia i tak musi iść bez zmian, a poprawka po niej.
        rig.Replace(added, added with { Title = "Drugi poprawiony" });
        rig.Start();
        await rig.TickAsync();
        var sent = rig.Sent("/sync/changes");
        Assert.Equal(5, sent.Count);
        Assert.Single(sent.Take(4).Select(r => r.BodyText).Distinct());
        Assert.NotEqual(sent[0].BodyText, sent[4].BodyText);
        Assert.Equal(["Drugi poprawiony", "Pierwszy"], rig.Titles());
        Assert.Null(rig.Store.State.Outbox);
    }

    [Fact]
    public async Task Zmiany_z_czasu_wylaczenia_sa_wykrywane_po_starcie()
    {
        await using var rig = await Rig.CreateAsync();
        var (library, _) = await rig.SyncedAsync();
        rig.AddMovie("Drugi", library);
        rig.Start();
        await rig.TickAsync();
        Assert.Equal(["Drugi", "Pierwszy"], rig.Titles());
    }

    [Fact]
    public async Task Po_utracie_licznika_rewizja_rusza_od_lastRevision()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SyncedAsync();
        File.Delete(Path.Combine(rig.DataFolder, "stan.json"));
        rig.Portal.LastRevision = 5000;
        rig.Start();
        Assert.Equal(0, rig.Store.State.Revision);
        await rig.SelectAllAsync();
        rig.Portal.Requests.Clear();
        await rig.TickAsync();
        Assert.Equal(1, rig.FullRequests);
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.All(rig.Sent("/libraries", "PUT").Concat(rig.Sent("/sync/runs").Where(r => r.Path.EndsWith("/runs", StringComparison.Ordinal))), r => Assert.True(Rig.Json(r)["revision"]!.GetValue<long>() > 5000));
        Assert.Equal(["Pierwszy"], rig.Titles());
    }

    [Fact]
    public async Task Utrata_klucza_copyId_wymusza_pelna_synchronizacje()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SyncedAsync();
        var old = rig.Portal.Copies.Keys.Single();
        var secrets = rig.Store.Secrets;
        secrets.CopyIdKey = null;
        rig.Store.SaveSecrets();
        rig.Start();
        await rig.TickAsync();
        Assert.Equal(1, rig.FullRequests);
        await rig.FullAsync();
        Assert.NotEqual(old, Assert.Single(rig.Portal.Copies).Key);
    }

    [Fact]
    public async Task Uszkodzony_plik_stanu_nie_zatrzymuje_pluginu()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SyncedAsync();
        File.WriteAllText(Path.Combine(rig.DataFolder, "stan.json"), "{\"revision\": 1");
        rig.Start();
        Assert.True(rig.Store.State.FullSyncNeeded);
        Assert.True(File.Exists(Path.Combine(rig.DataFolder, "stan.json.uszkodzony")));
    }

    [Fact]
    public async Task Odznaczenie_biblioteki_usuwa_ja_z_listy_a_libraryId_zostaje()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SyncedAsync();
        var id = rig.Engine.View.Libraries.Single().Id;
        await rig.Engine.SelectLibrariesAsync([], default);
        await rig.TickAsync();
        Assert.Empty(rig.Portal.Libraries);
        Assert.Empty(rig.Portal.Copies);

        await rig.Engine.SelectLibrariesAsync([id], default);
        await rig.TickAsync();
        Assert.Equal([id], rig.Portal.Libraries.Keys);
        Assert.Equal(["Pierwszy"], rig.Titles());
    }

    [Fact]
    public async Task Zmiana_nazwy_biblioteki_zachowuje_libraryId_i_wybor()
    {
        await using var rig = await Rig.CreateAsync();
        var (library, movie) = await rig.SyncedAsync();
        var copyId = rig.Portal.Copies.Keys.Single();
        var id = rig.Engine.View.Libraries.Single().Id;

        // Chwilę po zmianie nazwy Jellyfin nie zna jeszcze ID biblioteki.
        rig.Catalog.Libraries[0] = library with { Name = "Nowa", Key = null };
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        Assert.Single(rig.Portal.Copies);

        rig.Catalog.Libraries[0] = library with { Name = "Nowa", Key = "nowyklucz" };
        rig.Replace(movie, movie with { LibraryKeys = ["nowyklucz"] });
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        Assert.Equal((id, "Nowa"), rig.Portal.Libraries.Select(l => (l.Key, l.Value)).Single());
        Assert.Equal(copyId, rig.Portal.Copies.Keys.Single());
    }

    [Fact]
    public async Task Folder_w_dwoch_bibliotekach_daje_dwie_kopie()
    {
        await using var rig = await Rig.CreateAsync();
        var a = rig.AddLibrary("A");
        var b = rig.AddLibrary("B");
        var movie = rig.AddMovie("Wspolny", a);
        rig.Replace(movie, movie with { LibraryKeys = [a.Key!, b.Key!] });
        await rig.SelectAllAsync();
        await rig.FullAsync();
        Assert.Equal(2, rig.Portal.Copies.Count);

        await rig.Engine.SelectLibrariesAsync([rig.Engine.View.Libraries.Single(l => l.Name == "B").Id], default);
        await rig.TickAsync();
        Assert.Equal(rig.CopyId(b, movie), Assert.Single(rig.Portal.Copies).Key);
    }

    [Fact]
    public async Task Oczekujaca_instancja_pyta_tylko_o_status()
    {
        await using var rig = await Rig.CreateAsync(portal: new FakePortal { InitialStatus = "pending" });
        rig.AddMovie("Film", rig.AddLibrary("Filmy"));
        await rig.SelectAllAsync();
        await rig.TickAsync();
        await rig.TickAsync();
        Assert.Equal(FullSyncResult.NotActive, await rig.FullAsync());
        Assert.All(rig.Portal.Requests.Skip(1), r => Assert.EndsWith("/status", r.Path));
        Assert.Equal("pending", rig.Engine.View.State);

        rig.Portal.Status = "active";
        await rig.Engine.CheckStatusAsync(default);
        await rig.TickAsync();
        Assert.Equal(1, rig.FullRequests);
    }

    [Fact]
    public async Task Zablokowana_instancja_wstrzymuje_wysylke_i_zachowuje_zmiany()
    {
        await using var rig = await Rig.CreateAsync();
        var (library, _) = await rig.SyncedAsync();
        rig.Portal.Status = "blocked";
        rig.AddMovie("Drugi", library);
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        rig.Portal.Requests.Clear();
        await rig.TickAsync();
        await rig.TickAsync();
        Assert.All(rig.Portal.Requests, r => Assert.EndsWith("/status", r.Path));
        Assert.Single(rig.Portal.Requests);
        Assert.NotNull(rig.Store.State.Outbox);
    }

    [Fact]
    public async Task Blad_401_nie_jest_ponawiany_w_petli()
    {
        await using var rig = await Rig.CreateAsync();
        var (library, _) = await rig.SyncedAsync();
        rig.Portal.Faults.Add(new Fault("POST", "/sync/changes", "status", 401, Times: 10));
        rig.AddMovie("Drugi", library);
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        await rig.TickAsync();
        await rig.TickAsync();
        Assert.Single(rig.Sent("/sync/changes"));
        Assert.Equal("fault_401", rig.Engine.View.ConnectionError!.Code);
        Assert.NotNull(rig.Engine.View.ConnectionError.ClockSkewSeconds);
    }

    [Fact]
    public async Task Konflikt_wymusza_pelna_synchronizacje_najwyzej_raz_na_godzine()
    {
        await using var rig = await Rig.CreateAsync();
        var (library, _) = await rig.SyncedAsync();
        rig.Portal.Faults.Add(new Fault("POST", "/sync/changes", "status", 409));
        rig.AddMovie("Drugi", library);
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        await rig.TickAsync();
        Assert.Equal(1, rig.FullRequests);

        rig.Portal.Faults.Add(new Fault("POST", "/batches", "status", 409));
        Assert.Equal(FullSyncResult.Failed, await rig.FullAsync());
        await rig.TickAsync();
        await rig.TickAsync();
        Assert.Equal(1, rig.FullRequests);
        Assert.InRange(rig.Store.State.AutoFullNotBefore!.Value, DateTimeOffset.UtcNow.AddMinutes(55), DateTimeOffset.UtcNow.AddMinutes(61));
    }

    [Fact]
    public async Task Nieudane_zadanie_w_portalu_wymusza_pelna_synchronizacje()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SyncedAsync();
        var last = rig.Engine.View.LastFullSync;
        rig.Portal.FailRuns = true;
        Assert.Equal(FullSyncResult.Failed, await rig.FullAsync());
        Assert.True(rig.Engine.View.FullSyncNeeded);
        Assert.Equal("incomplete_run", rig.Engine.View.SyncError!.Code);
        Assert.Equal(last, rig.Engine.View.LastFullSync);

        // Pierwsze powtórzenie od razu, następne dopiero po godzinie.
        await rig.TickAsync();
        Assert.Equal(1, rig.FullRequests);
        await rig.FullAsync();
        await rig.TickAsync();
        await rig.TickAsync();
        Assert.Equal(1, rig.FullRequests);

        rig.Portal.FailRuns = false;
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Null(rig.Engine.View.SyncError);
    }

    [Fact]
    public async Task Sukces_jest_dopiero_po_wyniku_zadania_takze_po_restarcie()
    {
        await using var rig = await Rig.CreateAsync(new SyncOptions { Quiet = TimeSpan.Zero, RunCheckInterval = TimeSpan.Zero, JobWait = TimeSpan.Zero });
        rig.AddMovie("Film", rig.AddLibrary("Filmy"));
        await rig.SelectAllAsync();
        rig.Portal.JobsStuck = true;
        Assert.Equal(FullSyncResult.Processing, await rig.FullAsync());
        Assert.True(rig.Engine.View.PortalProcessing);
        Assert.Null(rig.Engine.View.LastFullSync);

        rig.Start();
        await rig.TickAsync();
        Assert.Null(rig.Engine.View.LastFullSync);
        rig.Portal.JobsStuck = false;
        await rig.TickAsync();
        Assert.NotNull(rig.Engine.View.LastFullSync);
        Assert.False(rig.Engine.View.PortalProcessing);
        Assert.Equal(0, rig.FullRequests);
        Assert.Single(rig.Sent("/complete"));
    }

    [Theory]
    [InlineData("missing_title", false)]
    [InlineData("invalid_copy_id", true)]
    public async Task Pominiete_pozycje_i_wstrzymane_usuwanie_sa_widoczne(string reason, bool removalSkipped)
    {
        await using var rig = await Rig.CreateAsync();
        var (library, movie) = await rig.SyncedAsync();
        rig.AddMovie("Zly", library);
        rig.Catalog.Movies.Remove(movie);
        rig.Portal.Skip = ("Zly", reason);
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Equal((1, removalSkipped), (rig.Engine.View.SkippedCount, rig.Engine.View.RemovalSkipped));
        Assert.Equal(removalSkipped ? 1 : 0, rig.Portal.Copies.Count);
        await rig.TickAsync();
        Assert.Equal(0, rig.FullRequests);

        rig.Portal.Skip = null;
        await rig.FullAsync();
        Assert.Equal((0, false), (rig.Engine.View.SkippedCount, rig.Engine.View.RemovalSkipped));
    }

    [Theory]
    [InlineData("PUT", "/libraries")]
    [InlineData("POST", "/complete")]
    public async Task Ponowienie_listy_bibliotek_i_complete_ma_te_same_bajty(string method, string path)
    {
        await using var rig = await Rig.CreateAsync();
        rig.AddMovie("Film", rig.AddLibrary("Filmy"));
        await rig.SelectAllAsync();
        rig.Portal.Faults.Add(new Fault(method, path, "drop_after"));
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        var sent = rig.Sent(path, method);
        Assert.Equal([202, 202], sent.Select(r => r.Status));
        Assert.Equal((sent[0].Path, sent[0].BodyText), (sent[1].Path, sent[1].BodyText));
    }

    [Fact]
    public async Task Portal_bez_zmian_i_okladek_nie_wywoluje_petli()
    {
        await using var rig = await Rig.CreateAsync(portal: new FakePortal { Stage3 = false });
        var library = rig.AddLibrary("Filmy");
        var movie = rig.AddMovie("Film", library);
        var path = Path.Combine(rig.Folder, "okladka.jpg");
        File.WriteAllBytes(path, [0xFF, 0xD8, 0xFF, 1]);
        rig.Catalog.Details[movie.VersionId] = new MovieDetails { Cover = new CoverSource(path, DateTime.UtcNow) };
        await rig.SelectAllAsync();
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        for (var i = 0; i < 5; i++)
        {
            rig.Engine.MarkDirty(rig.AddMovie("Nowy " + i, library).VersionId);
            await rig.Engine.CheckStatusAsync(default);
            await rig.TickAsync();
        }

        Assert.Equal(0, rig.FullRequests);
        Assert.Single(rig.Sent("/sync/changes"));
        Assert.Single(rig.Sent("/covers/", "PUT"));
        Assert.Null(rig.Engine.View.SyncError);
        Assert.Null(rig.Engine.View.ConnectionError);
        Assert.True(rig.Engine.View.ChangesPaused);

        // Nowo wybrana biblioteka nie czeka do nocy: jedna pełna synchronizacja.
        rig.AddMovie("Z drugiej", rig.AddLibrary("Druga"));
        await rig.SelectAllAsync();
        await rig.TickAsync();
        await rig.TickAsync();
        Assert.Equal(1, rig.FullRequests);
        await rig.FullAsync();
        Assert.Equal(7, rig.Portal.Copies.Count);
        await rig.TickAsync();
        await rig.TickAsync();
        Assert.Equal(1, rig.FullRequests);
    }

    [Fact]
    public async Task Zmiany_ruszaja_gdy_portal_zacznie_je_obslugiwac()
    {
        await using var rig = await Rig.CreateAsync(new SyncOptions { Quiet = TimeSpan.Zero, UnsupportedRetry = TimeSpan.FromMilliseconds(300), JobPoll = TimeSpan.FromMilliseconds(5) }, portal: new FakePortal { Stage3 = false });
        var (library, _) = await rig.SyncedAsync();
        rig.Engine.MarkDirty(rig.AddMovie("Drugi", library).VersionId);
        await rig.TickAsync();
        Assert.Single(rig.Portal.Copies);
        rig.Portal.Stage3 = true;
        await Task.Delay(350);
        await rig.TickAsync();
        Assert.Equal(["Drugi", "Pierwszy"], rig.Titles());
        Assert.False(rig.Engine.View.ChangesPaused);
    }

    [Fact]
    public async Task Lista_bibliotek_jest_widoczna_od_razu_po_restarcie()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SyncedAsync();
        rig.Start();
        Assert.True(Assert.Single(rig.Engine.View.Libraries).Selected);
    }

    [Fact]
    public async Task Bardzo_dlugie_nazwy_mieszcza_sie_w_limitach_portalu()
    {
        await using var rig = await Rig.CreateAsync();
        var library = rig.AddLibrary("Filmy");
        rig.Catalog.Libraries[0] = library with { Name = new string('b', 300) };
        rig.AddMovie(new string('t', 499) + "\U0001F600", library);
        await rig.SelectAllAsync();
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Equal(new string('t', 499), Assert.Single(rig.Titles()));
        Assert.Equal(200, rig.Portal.Libraries.Values.Single().Length);
    }

    [Fact]
    public async Task Odrzucona_tresc_nie_jest_wysylana_w_kolko()
    {
        await using var rig = await Rig.CreateAsync();
        var (library, _) = await rig.SyncedAsync();
        var bad = rig.AddMovie("Zly", library);
        rig.Portal.Faults.Add(new Fault("POST", "/sync/changes", "status", 422));
        for (var i = 0; i < 3; i++)
        {
            rig.Engine.RequestFullDiff();
            await rig.TickAsync();
        }

        Assert.Single(rig.Sent("/sync/changes"));
        Assert.Equal(1, rig.Engine.View.RejectedCount);

        rig.Replace(bad, bad with { Title = "Dobry" });
        rig.Engine.MarkDirty(bad.VersionId);
        await rig.TickAsync();
        Assert.Equal(["Dobry", "Pierwszy"], rig.Titles());
        Assert.Equal(0, rig.Engine.View.RejectedCount);
    }

    [Fact]
    public async Task Zmiana_pol_w_portalu_wymaga_pelnej_synchronizacji()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SyncedAsync();
        rig.Portal.Fields = ["genres"];
        await rig.Engine.CheckStatusAsync(default);
        await rig.TickAsync();
        Assert.Equal(1, rig.FullRequests);
        await rig.FullAsync();
        Assert.NotNull(rig.Portal.Copies.Values.Single().Item["extended"]);
    }

    [Fact]
    public async Task Przepelniona_kolejka_planuje_pelna_synchronizacje()
    {
        await using var rig = await Rig.CreateAsync(new SyncOptions { Quiet = TimeSpan.Zero, MaxDirty = 10, JobPoll = TimeSpan.FromMilliseconds(5) });
        await rig.SyncedAsync();
        for (var i = 0; i < 50; i++)
        {
            rig.Engine.MarkDirty(Guid.NewGuid());
        }

        await rig.TickAsync();
        Assert.Equal(1, rig.FullRequests);
        Assert.True(rig.Store.State.FullSyncNeeded);
    }

    [Fact]
    public async Task Zmiany_czekaja_na_cisze_i_na_koniec_skanu()
    {
        await using var rig = await Rig.CreateAsync(new SyncOptions { Quiet = TimeSpan.FromMilliseconds(300), JobPoll = TimeSpan.FromMilliseconds(5) });
        var (library, _) = await rig.SyncedAsync();
        rig.Engine.MarkDirty(rig.AddMovie("Drugi", library).VersionId);
        await rig.TickAsync();
        Assert.Empty(rig.Sent("/sync/changes"));
        rig.Catalog.IsScanRunning = true;
        await Task.Delay(350);
        await rig.TickAsync();
        Assert.Empty(rig.Sent("/sync/changes"));
        rig.Catalog.IsScanRunning = false;
        await rig.TickAsync();
        Assert.Single(rig.Sent("/sync/changes"));
    }

    [Fact]
    public async Task Zmiana_wyboru_bibliotek_przerywa_trwajacy_przebieg()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SyncedAsync();
        rig.Portal.Requests.Clear();
        rig.Portal.Faults.Add(new Fault("POST", "/batches", "delay_ms", 5000));
        var run = rig.FullAsync();
        while (rig.Sent("/sync/runs").Count == 0)
        {
            await Task.Delay(10);
        }

        await rig.Engine.SelectLibrariesAsync([], default);
        Assert.Equal(FullSyncResult.Interrupted, await run);
        Assert.Empty(rig.Sent("/complete"));
        Assert.True(rig.Engine.View.FullSyncNeeded);
    }

    [Fact]
    public async Task Okladka_idzie_tylko_na_prosbe_i_ma_zgodny_skrot()
    {
        await using var rig = await Rig.CreateAsync();
        var library = rig.AddLibrary("Filmy");
        var movie = rig.AddMovie("Film", library);
        var path = Path.Combine(rig.Folder, "okladka.png");
        byte[] image = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        File.WriteAllBytes(path, image);
        rig.Catalog.Details[movie.VersionId] = new MovieDetails { Cover = new CoverSource(path, DateTime.UtcNow) };
        await rig.SelectAllAsync();
        await rig.FullAsync();
        var sent = Assert.Single(rig.Sent("/covers/", "PUT"));
        Assert.Equal((204, "image/png"), (sent.Status, sent.Headers["Content-Type"]));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(image)), sent.BodyText);

        await rig.FullAsync();
        Assert.Single(rig.Sent("/covers/", "PUT"));

        File.WriteAllBytes(path, [.. image, 9]);
        rig.Engine.MarkDirty(movie.VersionId);
        await rig.TickAsync();
        Assert.Equal(2, rig.Sent("/covers/", "PUT").Count(r => r.Status == 204));
        Assert.Equal(0, rig.Converter.Calls);
    }

    [Fact]
    public async Task Za_duza_okladka_jest_zmniejszana_przed_policzeniem_skrotu()
    {
        await using var rig = await Rig.CreateAsync();
        var movie = rig.AddMovie("Film", rig.AddLibrary("Filmy"));
        var path = Path.Combine(rig.Folder, "wielka.jpg");
        File.WriteAllBytes(path, [0xFF, 0xD8, 0xFF, .. new byte[6 * 1024 * 1024]]);
        rig.Catalog.Details[movie.VersionId] = new MovieDetails { Cover = new CoverSource(path, DateTime.UtcNow) };
        await rig.SelectAllAsync();
        await rig.FullAsync();
        var expected = Convert.ToHexStringLower(SHA256.HashData(rig.Converter.Output));
        Assert.Equal(expected, rig.Portal.Copies.Values.Single().Item["coverSha256"]!.GetValue<string>());
        Assert.Equal((204, expected), rig.Sent("/covers/", "PUT").Select(r => (r.Status, r.BodyText)).Single());

        rig.Start();
        await rig.FullAsync();
        Assert.Equal(1, rig.Converter.Calls);
    }

    [Fact]
    public async Task Okladka_chwilowo_niechciana_idzie_gdy_portal_znow_poprosi()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.WithCoverAsync(new Fault("PUT", "/covers/", "status", 422, Code: "cover_not_requested"));
        Assert.Equal([422], rig.Sent("/covers/", "PUT").Select(r => r.Status));
        await rig.PollAsync();
        Assert.Equal([422, 204], rig.Sent("/covers/", "PUT").Select(r => r.Status));
    }

    [Fact]
    public async Task Powtarzane_cover_not_requested_nie_tworzy_petli()
    {
        await using var rig = await Rig.CreateAsync(new SyncOptions { Quiet = TimeSpan.Zero, StatusInterval = TimeSpan.FromMilliseconds(1500), JobPoll = TimeSpan.FromMilliseconds(5) });
        await rig.WithCoverAsync(new Fault("PUT", "/covers/", "status", 422, Times: 2, Code: "cover_not_requested"));
        for (var i = 0; i < 10; i++)
        {
            await rig.PollAsync();
        }

        Assert.Equal(2, rig.Sent("/covers/", "PUT").Count);

        // Odstęp minął, a portal nadal prosi: okładka nie przepadła.
        await Task.Delay(1600);
        await rig.PollAsync();
        Assert.Equal([422, 422, 204], rig.Sent("/covers/", "PUT").Select(r => r.Status));
    }

    [Fact]
    public async Task Portal_ktory_przyjmuje_okladke_i_dalej_o_nia_prosi_nie_tworzy_petli()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.WithCoverAsync(new Fault("PUT", "/covers/", "status", 204, Times: 1000));
        Assert.Single(rig.Sent("/covers/", "PUT"));
    }

    [Fact]
    public async Task Invalid_cover_jest_odrzucony_na_stale_az_do_zmiany_pliku()
    {
        await using var rig = await Rig.CreateAsync();
        var (movie, path, _) = await rig.WithCoverAsync(new Fault("PUT", "/covers/", "status", 422, Code: "invalid_cover"));
        await rig.PollAsync();
        rig.Start();
        await rig.PollAsync();
        await rig.FullAsync();
        Assert.Single(rig.Sent("/covers/", "PUT"));

        File.WriteAllBytes(path, [0xFF, 0xD8, 0xFF, 9, 9, 9, 9]);
        rig.Engine.MarkDirty(movie.VersionId);
        await rig.TickAsync();
        Assert.Equal([422, 204], rig.Sent("/covers/", "PUT").Select(r => r.Status));
    }

    [Fact]
    public async Task Niezgodny_skrot_jest_liczony_od_nowa_i_ponawiany_raz()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.WithCoverAsync(new Fault("PUT", "/covers/", "status", 422, Times: 1000, Code: "cover_hash_mismatch"));
        for (var i = 0; i < 5; i++)
        {
            await rig.PollAsync();
        }

        Assert.Equal(2, rig.Sent("/covers/", "PUT").Count);
    }

    [Fact]
    public async Task Niezgodny_skrot_po_zmianie_pliku_daje_nowa_okladke()
    {
        await using var rig = await Rig.CreateAsync();
        var path = Path.Combine(rig.Folder, "okladka.jpg");
        rig.Portal.Faults.Add(new Fault("PUT", "/covers/", "status", 422, Code: "cover_hash_mismatch"));
        rig.Portal.OnCover = () => File.WriteAllBytes(path, [0xFF, 0xD8, 0xFF, 7, 7, 7, 7]);
        var (_, _, old) = await rig.WithCoverAsync();
        rig.Portal.OnCover = null;
        await rig.TickAsync();
        await rig.TickAsync();
        var sha = RequestSigner.Hash(File.ReadAllBytes(path));
        Assert.NotEqual(old, sha);
        Assert.Equal(sha, rig.Portal.Copies.Values.Single().Item["coverSha256"]!.GetValue<string>());
        Assert.Equal((204, sha), rig.Sent("/covers/", "PUT").Select(r => (r.Status, r.BodyText)).Last());
    }

    [Theory]
    [InlineData(49, 3000, false, false)]
    [InlineData(50, 50, true, false)]
    [InlineData(10000, 4000, true, false)]
    [InlineData(10001, 1000, true, true)]
    [InlineData(6400, 6400, true, true)]
    [InlineData(20000, 20000, false, false)]
    [InlineData(0, 0, false, false)]
    public async Task Wymiary_okladki_mieszcza_sie_w_limitach(int width, int height, bool sent, bool converted)
    {
        await using var rig = await Rig.CreateAsync();
        rig.Converter.Size = (width, height);
        await rig.WithCoverAsync();
        Assert.Equal(sent ? 1 : 0, rig.Sent("/covers/", "PUT").Count);
        Assert.Equal(sent, rig.Portal.Copies.Values.Single().Item["coverSha256"] is not null);
        Assert.Equal(converted ? 1 : 0, rig.Converter.Calls);
    }

    [Fact]
    public async Task Okladka_za_waska_po_zmniejszeniu_nie_jest_wysylana()
    {
        await using var rig = await Rig.CreateAsync();
        (rig.Converter.Size, rig.Converter.ConvertedSize) = ((12000, 60), (2000, 10));
        await rig.WithCoverAsync();
        Assert.Empty(rig.Sent("/covers/", "PUT"));
    }

    [Fact]
    public async Task Skroty_z_wydania_0_1_0_sa_sprawdzane_wedlug_nowych_limitow()
    {
        await using var rig = await Rig.CreateAsync();
        var (movie, _, old) = await rig.WithCoverAsync();
        rig.Store.Covers[movie.VersionId].Rules = 0;
        rig.Store.SaveCovers();
        rig.Converter.Size = (12000, 8000);
        rig.Converter.Output = [0xFF, 0xD8, 0xFF, 4, 5, 6];
        rig.Start();
        await rig.TickAsync();
        var sha = rig.Portal.Copies.Values.Single().Item["coverSha256"]!.GetValue<string>();
        Assert.NotEqual(old, sha);
        Assert.Equal(1, rig.Converter.Calls);
    }

    [Fact]
    public async Task Nieudana_przerobka_okladki_jest_ponawiana_przy_pelnej_synchronizacji()
    {
        await using var rig = await Rig.CreateAsync();
        var movie = rig.AddMovie("Film", rig.AddLibrary("Filmy"));
        var path = Path.Combine(rig.Folder, "obraz.bmp");
        File.WriteAllBytes(path, [1, 2, 3]);
        rig.Catalog.Details[movie.VersionId] = new MovieDetails { Cover = new CoverSource(path, DateTime.UtcNow) };
        rig.Converter.Fails = true;
        await rig.SelectAllAsync();
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Null(rig.Portal.Copies.Values.Single().Item["coverSha256"]);
        Assert.DoesNotContain(rig.Log.Lines, l => l.Contains("tajna", StringComparison.Ordinal));

        rig.Converter.Fails = false;
        await rig.FullAsync();
        Assert.NotNull(rig.Portal.Copies.Values.Single().Item["coverSha256"]);
        Assert.Single(rig.Sent("/covers/", "PUT"));
    }

    [Fact]
    public async Task Zadanie_nie_zawiera_natywnych_id_ani_sciezek_a_log_sekretow()
    {
        await using var rig = await Rig.CreateAsync(portal: new FakePortal { Fields = [.. ItemMapper.KnownFields] });
        var (library, movie) = await rig.SyncedAsync();
        rig.AddMovie("Drugi", library);
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        await rig.Engine.RotateSecretAsync(default);
        var secrets = rig.Store.Secrets;
        var everything = string.Join('\n', rig.Portal.Requests.Select(r => r.Path + r.BodyText + string.Join('|', r.Headers.Values)));
        foreach (var hidden in new[] { movie.VersionId.ToString("D"), movie.VersionId.ToString("N"), library.Key!, rig.Folder, secrets.CopyIdKey!, secrets.Secret! })
        {
            Assert.DoesNotContain(hidden, everything, StringComparison.OrdinalIgnoreCase);
        }

        var log = string.Join('\n', rig.Log.Lines);
        Assert.NotEmpty(log);
        foreach (var hidden in new[] { "KOD-1", secrets.CopyIdKey!, secrets.Secret!, rig.Folder })
        {
            Assert.DoesNotContain(hidden, log, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Odlaczenie_tuz_po_restarcie_tez_ukrywa_biblioteki()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SyncedAsync();
        rig.Start();
        await rig.Engine.DisconnectAsync(default);
        Assert.Empty(rig.Portal.Libraries);
        Assert.Empty(rig.Portal.Copies);
    }

    [Fact]
    public async Task Odlaczenie_nie_czeka_w_nieskonczonosc_na_portal()
    {
        await using var rig = await Rig.CreateAsync(new SyncOptions { Quiet = TimeSpan.Zero, DisconnectWait = TimeSpan.FromMilliseconds(200), JobPoll = TimeSpan.FromMilliseconds(5) });
        await rig.SyncedAsync();
        rig.Portal.Faults.Add(new Fault("PUT", "/libraries", "delay_ms", 3000));
        var started = Environment.TickCount64;
        await rig.Engine.DisconnectAsync(default);
        Assert.InRange(Environment.TickCount64 - started, 0, 2500);
        Assert.False(rig.Engine.View.Connected);
    }

    [Fact]
    public async Task Odlaczenie_usuwa_sekret_i_ukrywa_biblioteki()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SyncedAsync();
        await rig.Engine.DisconnectAsync(default);
        Assert.Empty(rig.Portal.Libraries);
        Assert.Null(rig.Store.Secrets.Secret);
        Assert.False(rig.Engine.View.Connected);
        Assert.NotNull(rig.Store.Secrets.CopyIdKey);

        // Ponowne połączenie z tą samą instancją zachowuje wybór i identyfikatory.
        rig.Portal.AddCode("KOD-2");
        await rig.Engine.RegisterAsync(rig.Url, "KOD-2", "Test", "12.4.0", default);
        Assert.True(rig.Engine.View.Libraries.Single().Selected);
        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Single(rig.Portal.Copies);

        // Nowa instancja wymaga świadomego wyboru od nowa.
        rig.Portal.InstanceId = Guid.NewGuid().ToString();
        rig.Portal.AddCode("KOD-3");
        await rig.Engine.RegisterAsync(rig.Url, "KOD-3", "Test", "12.4.0", default);
        Assert.False(rig.Engine.View.Libraries.Single().Selected);
    }
}
