using Filmodex.Atrapa;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Sync;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Filmodex.Tests;

/// <summary>Udany kontakt kończy przerwę po niedostępności portalu, ale żadnej innej.</summary>
public class OutageTests
{
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(10);

    private static async Task<(Rig Rig, LibraryInfo Library)> CreateAsync()
    {
        var rig = await Rig.CreateAsync(new SyncOptions { Quiet = TimeSpan.Zero, BackoffBase = Long, FolderCheckInterval = TimeSpan.Zero, JobPoll = TimeSpan.FromMilliseconds(5) });
        rig.Portal.WaitSeconds = 0;
        (rig.Portal.Links.Enabled, rig.Portal.Links.FavoritesEnabled) = (true, true);
        rig.LinkOptions = rig.LinkOptions with { BackoffBase = Long };
        rig.FavoriteOptions = rig.FavoriteOptions with { BackoffBase = Long };
        rig.Start();
        var (library, _) = await rig.SyncedAsync();
        await rig.TickAsync();
        return (rig, library);
    }

    private static async Task ChangeAsync(Rig rig, LibraryInfo library, string title)
    {
        rig.Engine.MarkDirty(rig.AddMovie(title, library).VersionId);
        await rig.TickAsync();
    }

    /// <summary>Portal nie odpowiada, a administrator kilka razy klika „Sprawdź połączenie”.</summary>
    private static async Task FailAsync(Rig rig, int times = 5)
    {
        rig.Portal.Faults.Add(new Fault("GET", "/status", "drop_before", Times: 1000));
        for (var i = 0; i < times; i++)
        {
            await rig.Engine.CheckStatusAsync(default);
        }

        Assert.NotNull(rig.Engine.View.ConnectionError);
        rig.Portal.Faults.Clear();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Zmiany_wychodza_od_razu_po_powrocie_portalu(bool full)
    {
        var (rig, library) = await CreateAsync();
        await using var _ = rig;
        await FailAsync(rig);
        await ChangeAsync(rig, library, "W trakcie awarii");
        Assert.Equal(["Pierwszy"], rig.Titles());

        if (full)
        {
            Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        }
        else
        {
            await rig.Engine.CheckStatusAsync(default);
        }

        await ChangeAsync(rig, library, "Po awarii");
        Assert.Equal(["Pierwszy", "Po awarii", "W trakcie awarii"], rig.Titles());
    }

    /// <summary>Portal działa, ale nie ma gdzie zapisać okładek: odpowiada 503 i na razie o nie nie prosi.</summary>
    [Fact]
    public async Task Okladka_wraca_gdy_portal_znow_ma_gdzie_ja_zapisac()
    {
        await using var rig = await Rig.CreateAsync(new SyncOptions { Quiet = TimeSpan.Zero, BackoffBase = Long, JobPoll = TimeSpan.FromMilliseconds(5) });
        var path = Path.Combine(rig.Folder, "okladka.jpg");
        File.WriteAllBytes(path, [0xFF, 0xD8, 0xFF, 1, 2, 3]);
        rig.Catalog.Details[rig.AddMovie("Film", rig.AddLibrary("Filmy")).VersionId] = new MovieDetails { Cover = new CoverSource(path, DateTime.UtcNow) };
        rig.Portal.Faults.Add(new Fault("PUT", "/covers/", "status", 503, Times: 1000, Code: "pictures_unavailable"));
        await rig.SelectAllAsync();
        await rig.FullAsync();

        // Lista jest już w portalu, więc nie trzeba jej wysyłać drugi raz.
        Assert.False(rig.Store.State.FullSyncNeeded);
        Assert.All(rig.Sent("/covers/", "PUT"), r => Assert.Equal(503, r.Status));
        Assert.NotEmpty(rig.Sent("/covers/", "PUT"));
        Assert.Equal("pictures_unavailable", rig.Engine.View.ConnectionError?.Code);

        // Po następnym sprawdzeniu połączenia zwykłe zmiany idą dalej, bez kolejnych prób z okładką.
        rig.Portal.PicturesDown = true;
        rig.Portal.Requests.Clear();
        await rig.Engine.CheckStatusAsync(default);
        await ChangeAsync(rig, rig.Catalog.Libraries[0], "Bez okładek");
        await rig.PollAsync();
        Assert.Equal(["Bez okładek", "Film"], rig.Titles());
        Assert.Empty(rig.Sent("/covers/", "PUT"));
        Assert.Null(rig.Engine.View.ConnectionError);

        rig.Portal.PicturesDown = false;
        rig.Portal.Faults.Clear();
        await rig.PollAsync();
        Assert.Equal([204], rig.Sent("/covers/", "PUT").Select(r => r.Status));
    }

    [Fact]
    public async Task Bez_udanego_kontaktu_przerwa_trwa()
    {
        var (rig, library) = await CreateAsync();
        await using var _ = rig;
        await FailAsync(rig);
        rig.Portal.Requests.Clear();
        await ChangeAsync(rig, library, "Drugi");
        Assert.Empty(rig.Portal.Requests);
    }

    [Theory]
    [InlineData(429, 120)]
    [InlineData(503, 120)]
    [InlineData(503, 3600)]
    [InlineData(401, null)]
    [InlineData(403, null)]
    [InlineData(400, null, "/libraries")]
    [InlineData(422, null, "/libraries")]
    public async Task Udany_kontakt_nie_skraca_przerwy_o_ktora_prosi_portal(int status, int? retryAfter, string path = "/sync/changes")
    {
        var (rig, library) = await CreateAsync();
        await using var _ = rig;
        rig.Portal.Faults.Add(new Fault(path == "/libraries" ? "PUT" : "POST", path, "status", status, Times: 3, RetryAfter: retryAfter));
        if (path == "/libraries")
        {
            // Nowa nazwa biblioteki wychodzi razem ze zmianami.
            rig.Catalog.Libraries[0] = library with { Name = "Nowa nazwa" };
        }

        await ChangeAsync(rig, library, "Drugi");
        Assert.Contains(rig.Portal.Requests, r => r.Status == status);
        rig.Portal.Faults.Clear();
        rig.Portal.Requests.Clear();
        await rig.Engine.CheckStatusAsync(default);

        // Późniejsza awaria i powrót też jej nie skracają.
        await FailAsync(rig, 1);
        await rig.Engine.CheckStatusAsync(default);
        Assert.Null(rig.Engine.View.ConnectionError);
        await ChangeAsync(rig, library, "Trzeci");
        Assert.Empty(rig.Sent("/sync/changes"));
        Assert.Equal(["Pierwszy"], rig.Titles());
    }

    [Theory]
    [InlineData(503, null, true)]
    [InlineData(503, 120, false)]
    [InlineData(403, null, false)]
    [InlineData(400, null, false)]
    public async Task Historia_i_ulubione_ruszaja_razem_z_portalem(int status, int? retryAfter, bool resumes)
    {
        var (rig, library) = await CreateAsync();
        await using var _ = rig;
        var user = rig.Watch.Add("Jellyfinowicz");
        rig.Portal.Links.Accounts["a0000000-0000-4000-8000-000000000001"] = "Portalowicz";
        await rig.Links.ConnectAsync(user, "a0000000-0000-4000-8000-000000000001", default);
        await rig.Engine.CheckStatusAsync(default);
        await rig.Links.TickAsync(default);
        await rig.Favorites.TickAsync(default);

        rig.Portal.Faults.Add(new Fault("PUT", "/history", "status", status, Times: 3, RetryAfter: retryAfter));
        rig.Portal.Faults.Add(new Fault("POST", "/history", "status", status, Times: 3, RetryAfter: retryAfter));
        rig.Portal.Faults.Add(new Fault("PUT", "/favorites", "status", status, Times: 3, RetryAfter: retryAfter));
        rig.Portal.Faults.Add(new Fault("POST", "/favorites", "status", status, Times: 3, RetryAfter: retryAfter));
        var movie = rig.Catalog.Movies[0].VersionId;
        rig.Watch.Set(user, movie, true, 0, DateTimeOffset.UtcNow);
        rig.Links.Saved(user, movie, UserDataSaveReason.PlaybackFinished, true, 0);
        rig.Hearts.Set(user, movie, true);
        await rig.Links.TickAsync(default);
        await rig.Favorites.TickAsync(default);
        rig.Portal.Faults.Clear();
        rig.Portal.Requests.Clear();
        await rig.Links.TickAsync(default);
        await rig.Favorites.TickAsync(default);
        Assert.Empty(rig.Portal.Requests);

        await rig.Engine.CheckStatusAsync(default);
        await rig.Links.TickAsync(default);
        await rig.Favorites.TickAsync(default);
        Assert.Equal(resumes, rig.Sent("/history").Count > 0);
        Assert.Equal(resumes, rig.Sent("/favorites").Count > 0);
        Assert.NotNull(library);
    }
}
