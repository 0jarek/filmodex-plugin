using Xunit;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Filmodex.Atrapa;
using Jellyfin.Plugin.Filmodex.Portal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Filmodex.Tests;

public class PortalTests
{
    [Fact]
    public void Podpis_zgadza_sie_z_wektorem_z_protokolu()
    {
        var body = """{"runId":"11111111-2222-4333-8444-555555555555","revision":10}"""u8;
        var secret = Convert.FromBase64String("AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=");
        Assert.Equal("4b57c041c30b8c5eb3feb0e6d7470662b908b73e17dd6cbb85ee6130837e6625", RequestSigner.Hash(body));
        Assert.Equal(
            "8612ac48f89eb8121d141daf6ecf9e2e70ea0cb2e31fe518fd07740923be0a46",
            RequestSigner.Sign(secret, "POST", "/api/plugin/v1/sync/runs", "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee", 1798243200, "00112233445566778899aabbccddeeff", body));
    }

    [Theory]
    [InlineData("https://portal.example/", "https://portal.example")]
    [InlineData("https://portal.example/filmy/", "https://portal.example/filmy")]
    [InlineData("http://localhost:8080", "http://localhost:8080")]
    [InlineData("http://portal.example/", "http://portal.example")]
    [InlineData("https://portal.example/?a=1", null)]
    [InlineData("https://user:pass@portal.example", null)]
    [InlineData("ftp://portal.example", null)]
    [InlineData("portal.example", null)]
    [InlineData(null, null)]
    public void Adres_portalu_to_http_albo_https_bez_dodatkow(string? input, string? expected) => Assert.Equal(expected, PortalAddress.Normalize(input));

    [Fact]
    public async Task Ponowienie_ma_te_sama_tresc_ale_nowy_nonce_i_podpis()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SyncedAsync();
        rig.AddMovie("Drugi", rig.Catalog.Libraries[0]);
        rig.Portal.Faults.Add(new Fault("POST", "/sync/changes", "drop_after"));
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();

        var sent = rig.Sent("/sync/changes");
        Assert.Equal(2, sent.Count);
        Assert.Equal(sent[0].BodyText, sent[1].BodyText);
        Assert.NotEqual(sent[0].Headers["X-Nonce"], sent[1].Headers["X-Nonce"]);
        Assert.NotEqual(sent[0].Headers["X-Signature"], sent[1].Headers["X-Signature"]);
        Assert.Equal(["Drugi", "Pierwszy"], rig.Titles());
    }

    [Fact]
    public async Task Przekierowanie_nie_jest_wykonywane()
    {
        await using var rig = await Rig.CreateAsync(connect: false);
        rig.Portal.Faults.Add(new Fault("POST", "/register", "status", 302));
        var error = await Assert.ThrowsAsync<PortalException>(() => rig.Engine.RegisterAsync(rig.Url, "KOD-1", "Test", "12.4.0", default));
        Assert.Equal("redirect", error.Code);
        Assert.False(rig.Engine.View.Connected);
    }

    [Fact]
    public async Task Retry_After_jest_uwzgledniany()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Portal.Faults.Add(new Fault("GET", "/status", "status", 429, RetryAfter: 1));
        var started = Environment.TickCount64;
        await rig.Engine.CheckStatusAsync(default);
        Assert.InRange(Environment.TickCount64 - started, 950, 10000);
        Assert.Null(rig.Engine.View.ConnectionError);
    }

    [Fact]
    public async Task Rotacja_przechodzi_na_nowy_sekret()
    {
        await using var rig = await Rig.CreateAsync();
        var old = rig.Store.Secrets.Secret;
        await rig.Engine.RotateSecretAsync(default);
        Assert.NotEqual(old, rig.Store.Secrets.Secret);
        Assert.Null(rig.Store.Secrets.PendingSecret);
        Assert.Equal(rig.Portal.SecretBase64, rig.Store.Secrets.Secret);
    }

    [Fact]
    public async Task Zgubiona_lub_przeterminowana_rotacja_nie_odcina_instancji()
    {
        await using var rig = await Rig.CreateAsync();
        var old = rig.Store.Secrets.Secret;
        rig.Portal.Faults.Add(new Fault("POST", "/secret/rotate", "drop_after", Times: 3));
        await Assert.ThrowsAsync<PortalException>(() => rig.Engine.RotateSecretAsync(default));
        await rig.Engine.CheckStatusAsync(default);
        Assert.Null(rig.Engine.View.ConnectionError);

        rig.Store.Secrets.PendingSecret = Convert.ToBase64String(new byte[32]);
        await rig.Engine.CheckStatusAsync(default);
        Assert.Null(rig.Engine.View.ConnectionError);
        Assert.Equal(old, rig.Store.Secrets.Secret);
        Assert.Null(rig.Store.Secrets.PendingSecret);
    }

    [Fact]
    public void Sekrety_i_stan_maja_prawa_tylko_dla_wlasciciela()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var folder = Path.Combine(Directory.CreateTempSubdirectory("filmodex-test-").FullName, "dane");
        _ = new Storage.PluginStore(folder);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(folder, "sekrety.json")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(folder, "stan.json")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
        Directory.Delete(Path.GetDirectoryName(folder)!, recursive: true);
    }
}
