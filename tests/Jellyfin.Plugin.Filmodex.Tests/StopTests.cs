using Filmodex.Atrapa;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Sync;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Jellyfin.Plugin.Filmodex.Tests;

/// <summary>Zatrzymanie zadania w Jellyfinie trzyma do następnego terminu albo ręcznego startu, także przez restart.</summary>
public class StopTests
{
    private static readonly SyncOptions Options = new()
    {
        Quiet = TimeSpan.Zero,
        BackoffBase = TimeSpan.Zero,
        FolderCheckInterval = TimeSpan.Zero,
        JobPoll = TimeSpan.FromMilliseconds(5),
        CompareRetry = TimeSpan.Zero,
        ConflictInterval = TimeSpan.Zero
    };

    private static readonly ServerLanguage English = new(() => null);

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationTokenSource Stopping { get; } = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => Stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => Stopping.Cancel();
    }

    private static async Task<Rig> CreateAsync(bool first, bool compare = true, SyncOptions? options = null)
    {
        var rig = await Rig.CreateAsync(options ?? Options, portal: new FakePortal { Initialization = first ? "importing" : null, Compare = compare });
        var library = rig.AddLibrary("Filmy");
        rig.AddMovie("Pierwszy", library);
        rig.AddMovie("Drugi", library);
        await rig.SelectAllAsync();
        if (!first)
        {
            Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
            await rig.TickAsync();
            rig.Portal.Requests.Clear();
            rig.Engine.RequestFullSync();
        }

        return rig;
    }

    private static int Runs(Rig rig) => rig.Sent("/sync/runs").Count(r => r.Path.EndsWith("/runs", StringComparison.Ordinal));

    /// <summary>Zadanie z Jellyfina, zatrzymane przyciskiem przy czytaniu pierwszego filmu.</summary>
    private static async Task StopAsync(Rig rig, Lifetime? lifetime = null, bool shutdown = false)
    {
        lifetime ??= new Lifetime();
        using var stop = new CancellationTokenSource();
        rig.Catalog.OnRead = _ =>
        {
            if (shutdown)
            {
                lifetime.StopApplication();
            }

            stop.Cancel();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FullSyncTask(rig.Engine, lifetime, English).ExecuteAsync(new Progress<double>(), stop.Token));
        rig.Catalog.OnRead = null;
    }

    private static async Task TicksAsync(Rig rig, int count = 5)
    {
        for (var i = 0; i < count; i++)
        {
            await rig.Engine.CheckStatusAsync(default);
            await rig.TickAsync();
        }
    }

    /// <summary>Kroki pętli i zadanie, dopóki plugin o nie prosi.</summary>
    private static async Task DrainAsync(Rig rig)
    {
        for (var i = 0; i < 6; i++)
        {
            var before = rig.FullRequests;
            await rig.TickAsync();
            if (rig.FullRequests > before)
            {
                await rig.FullAsync();
            }
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Petla_obudzona_koncem_przebiegu_nie_prosi_o_nowy(bool first, bool compare)
    {
        await using var rig = await CreateAsync(first, compare);
        using var stop = new CancellationTokenSource();
        using var end = new CancellationTokenSource();
        rig.Catalog.OnRead = _ => stop.Cancel();

        // Jak w Jellyfinie: pętla śpi w trakcie przebiegu i rusza, gdy tylko przebieg ją obudzi.
        await rig.TickAsync();
        var asked = rig.FullRequests;
        while (await WokenAsync(rig))
        {
        }

        var run = rig.Engine.RunFullSyncAsync(new Progress<double>(), stop.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await rig.TickAsync();
        Assert.Equal(asked, rig.FullRequests);
    }

    private static async Task<bool> WokenAsync(Rig rig)
    {
        using var limit = new CancellationTokenSource(20);
        try
        {
            await rig.Engine.WaitForWorkAsync(TimeSpan.FromMinutes(1), limit.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Zatrzymanie_trzyma_takze_po_restarcie(bool first)
    {
        await using var rig = await CreateAsync(first);
        await StopAsync(rig);
        await TicksAsync(rig);
        rig.Start();
        await TicksAsync(rig);
        Assert.Equal(0, rig.FullRequests);
        Assert.Equal(1, Runs(rig));
        Assert.True(rig.Engine.View.Stopped);
        Assert.Equal(first ? "stopped" : null, rig.Engine.View.Import?.Stage);
    }

    [Fact]
    public async Task Po_dobie_rusza_samo()
    {
        await using var rig = await CreateAsync(first: true);
        await StopAsync(rig);
        Assert.InRange(rig.Store.State.StoppedUntil!.Value, DateTimeOffset.UtcNow.AddHours(23), DateTimeOffset.UtcNow.AddHours(25));
        rig.Store.State.StoppedUntil = DateTimeOffset.UtcNow.AddSeconds(-1);
        await DrainAsync(rig);
        Assert.Equal(["Drugi", "Pierwszy"], rig.Titles());
    }

    [Fact]
    public async Task Zatrzymanie_przy_okladkach_pierwszego_importu_wstrzymuje_okladki()
    {
        await using var rig = await Rig.CreateAsync(Options, portal: new FakePortal { Initialization = "importing", HoldImport = true });
        var library = rig.AddLibrary("Filmy");
        for (byte i = 1; i <= 20; i++)
        {
            var path = Path.Combine(rig.Folder, $"okladka{i}.jpg");
            File.WriteAllBytes(path, [0xFF, 0xD8, 0xFF, 1, 2, i]);
            rig.Catalog.Details[rig.AddMovie("Film " + i, library).VersionId] = new MovieDetails { Cover = new CoverSource(path, DateTime.UtcNow) };
        }

        await rig.SelectAllAsync();
        rig.Portal.Faults.Add(new Fault("PUT", "/covers/", "delay_ms", 200, Times: 100));
        using var stop = new CancellationTokenSource();
        var run = new FullSyncTask(rig.Engine, new Lifetime(), English).ExecuteAsync(new Progress<double>(), stop.Token);
        while (rig.Sent("/covers/", "PUT").Count == 0)
        {
            await Task.Delay(5);
        }

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await Task.Delay(400);
        rig.Portal.Faults.Clear();
        rig.Portal.Requests.Clear();
        await TicksAsync(rig);
        rig.Start();
        await TicksAsync(rig);
        Assert.Equal(0, rig.FullRequests);
        Assert.Empty(rig.Sent("/covers/", "PUT"));

        await rig.FullAsync();
        await TicksAsync(rig);
        Assert.NotEmpty(rig.Sent("/covers/", "PUT"));
    }

    [Fact]
    public async Task Zatrzymanie_zadania_ktore_czeka_na_swoja_kolej_tez_trzyma()
    {
        await using var rig = await CreateAsync(first: true);
        rig.Portal.Faults.Add(new Fault("GET", "/status", "delay_ms", 300));
        var step = rig.Engine.CheckStatusAsync(default);
        await Task.Delay(50);
        using var stop = new CancellationTokenSource();
        var run = new FullSyncTask(rig.Engine, new Lifetime(), English).ExecuteAsync(new Progress<double>(), stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await step;
        await TicksAsync(rig);
        Assert.Equal(0, rig.FullRequests);
        Assert.Equal(0, Runs(rig));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Przycisk_i_nastepny_termin_dzialaja_po_zatrzymaniu(bool button)
    {
        await using var rig = await CreateAsync(first: true);
        await StopAsync(rig);
        if (button)
        {
            rig.Engine.RequestFullSync();
            await rig.TickAsync();
            Assert.Equal(1, rig.FullRequests);
        }

        Assert.Equal(FullSyncResult.Completed, await rig.FullAsync());
        Assert.Equal(["Drugi", "Pierwszy"], rig.Titles());
        Assert.False(rig.Store.State.FullSyncNeeded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nowa_prosba_portalu_dziala_po_zatrzymaniu(bool compare)
    {
        await using var rig = await CreateAsync(first: false, compare);
        await StopAsync(rig);
        rig.Portal.FullSync = Guid.NewGuid().ToString();
        await rig.Engine.CheckStatusAsync(default);
        await DrainAsync(rig);
        Assert.Equal(2, Runs(rig));
        Assert.Null(rig.Portal.FullSync);
    }

    [Fact]
    public async Task Zatrzymany_przebieg_z_prosby_portalu_nie_wraca_z_tym_samym_numerem()
    {
        await using var rig = await CreateAsync(first: false);
        rig.Portal.FullSync = Guid.NewGuid().ToString();
        await rig.Engine.CheckStatusAsync(default);
        await StopAsync(rig);
        await TicksAsync(rig);
        rig.Start();
        await TicksAsync(rig);
        Assert.Equal(0, rig.FullRequests);
    }

    [Fact]
    public async Task Reczny_start_po_zatrzymaniu_ponawia_sie_sam_po_awarii_portalu()
    {
        await using var rig = await CreateAsync(first: true);
        await StopAsync(rig);
        rig.Portal.Faults.Add(new Fault("POST", "/batches", "drop_before", Times: 3));
        Assert.Equal(FullSyncResult.Failed, await rig.FullAsync());
        rig.Portal.Faults.Clear();
        await DrainAsync(rig);
        Assert.Equal(["Drugi", "Pierwszy"], rig.Titles());
    }

    [Fact]
    public async Task Zamkniecie_Jellyfina_nie_jest_zatrzymaniem()
    {
        await using var rig = await CreateAsync(first: true);
        await StopAsync(rig, shutdown: true);
        rig.Start();
        await rig.TickAsync();
        Assert.Equal(1, rig.FullRequests);
    }

    [Fact]
    public async Task Zatrzymane_porownanie_nie_wraca()
    {
        await using var rig = await CreateAsync(first: false);
        await rig.FullAsync();
        var requests = rig.FullRequests;
        using var stop = new CancellationTokenSource();
        rig.Portal.Faults.Add(new Fault("POST", "/sync/compare", "delay_ms", 300));
        var run = new FullSyncTask(rig.Engine, new Lifetime(), English).ExecuteAsync(new Progress<double>(), stop.Token);
        stop.CancelAfter(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await TicksAsync(rig);
        rig.Start();
        await TicksAsync(rig);
        Assert.Equal(requests, rig.FullRequests);
    }
}
