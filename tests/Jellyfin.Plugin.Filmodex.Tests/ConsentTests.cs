using Xunit;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Filmodex.Atrapa;
using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Filmodex.Tests;

/// <summary>Zgody administratora na http:// i na niesprawdzony certyfikat.</summary>
public class ConsentTests
{
    /// <summary>Ta sama atrapa pod nazwą, której plugin nie uważa za ten sam komputer.</summary>
    private static string Outside(Rig rig) => rig.Url.Replace("127.0.0.1", "portal.localhost", StringComparison.Ordinal);

    /// <summary>Ten sam portal po HTTPS z certyfikatem, któremu system nie ufa.</summary>
    private static async Task<(WebApplication App, string Url)> SecureAsync(FakePortal portal, string name = "localhost", int from = -1, int to = 1)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(from), DateTimeOffset.UtcNow.AddDays(to));
        var app = portal.Build("http://127.0.0.1:0", b => b.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate))));
        await app.StartAsync();
        var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First(a => a.StartsWith("https", StringComparison.Ordinal));
        return (app, url.Replace("127.0.0.1", "localhost", StringComparison.Ordinal));
    }

    private static async Task<string> CodeAsync(Func<Task> action) => (await Assert.ThrowsAsync<PortalException>(action)).Code;

    [Theory]
    [InlineData("http://portal.example", "http://portal.example/filmy", true)]
    [InlineData("http://portal.example", "http://PORTAL.example:80", true)]
    [InlineData("http://portal.example", "http://portal.example:8080", false)]
    [InlineData("http://portal.example", "http://inny.example", false)]
    [InlineData("https://portal.example", "http://portal.example", false)]
    [InlineData("http://portal.example", "https://portal.example", true)]
    [InlineData("https://portal.example", "http://localhost:8080", true)]
    public void Zgoda_na_http_dotyczy_schematu_hosta_i_portu(string given, string asked, bool permitted)
    {
        var consent = PortalConsent.For(given, true, true);
        Assert.Equal(permitted, consent.Permits(new Uri(asked)));
        Assert.Equal(given.StartsWith("https", StringComparison.Ordinal) && asked.StartsWith("https", StringComparison.Ordinal), consent.SkipsCertificate(new Uri(asked)));
    }

    [Fact]
    public void Zgoda_na_certyfikat_nie_przechodzi_na_inny_host_ani_port()
    {
        var consent = PortalConsent.For("https://portal.example", false, true);
        Assert.True(consent.SkipsCertificate(new Uri("https://portal.example/api")));
        Assert.False(consent.SkipsCertificate(new Uri("https://portal.example:8443")));
        Assert.False(consent.SkipsCertificate(new Uri("https://inny.example")));
    }

    [Fact]
    public async Task Bez_zgody_na_http_nic_nie_wychodzi_a_ze_zgoda_dziala()
    {
        await using var rig = await Rig.CreateAsync(connect: false);
        Assert.Equal("http_consent", await CodeAsync(() => rig.Engine.RegisterAsync(Outside(rig), "KOD-1", "Test", "12.4.0", default)));
        Assert.Equal("http_consent", await CodeAsync(() => rig.Engine.RegisterAsync(Outside(rig), "KOD-1", "Test", "12.4.0", default, skipCertificate: true)));
        Assert.Empty(rig.Portal.Requests);
        Assert.False(rig.Engine.View.Connected);

        await rig.Engine.RegisterAsync(Outside(rig), "KOD-1", "Test", "12.4.0", default, allowHttp: true);
        await rig.SyncedAsync();
        Assert.Equal(["Pierwszy"], rig.Titles());
        Assert.True(rig.Engine.View is { AllowHttp: true, SkipCertificate: false, SecretExposed: true });

        // Zgoda przetrwa restart, a log mówi o niej raz.
        rig.Log.Lines.Clear();
        rig.Start();
        await rig.Engine.CheckStatusAsync(default);
        await rig.TickAsync();
        Assert.True(rig.Engine.View is { AllowHttp: true, ConnectionError: null });
        Assert.Single(rig.Log.Lines, l => l.Contains("nie jest szyfrowane", StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Log.Lines, l => l.Contains(rig.Store.Secrets.Secret!, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cofniecie_zgody_na_http_zatrzymuje_wysylanie_a_ponowna_je_wznawia()
    {
        await using var rig = await Rig.CreateAsync(connect: false);
        await rig.Engine.RegisterAsync(Outside(rig), "KOD-1", "Test", "12.4.0", default, allowHttp: true);
        await rig.SyncedAsync();
        await rig.Engine.SaveAddressAsync(Outside(rig), false, false, default);
        var before = rig.Portal.Requests.Count;
        rig.AddMovie("Drugi", rig.Catalog.Libraries[0]);

        for (var i = 0; i < 2; i++)
        {
            Assert.True(rig.Engine.View is { Connected: true, AllowHttp: false, ConnectionError.Code: "http_consent" });
            Assert.Null(rig.Engine.Portal.Credentials);
            rig.Engine.RequestFullDiff();
            await rig.TickAsync();
            await rig.Engine.CheckStatusAsync(default);
            Assert.Equal(FullSyncResult.NotActive, await rig.Engine.RunFullSyncAsync(new Progress<double>(), default));
            Assert.Equal("http_consent", await CodeAsync(() => rig.Engine.RotateSecretAsync(default)));
            Assert.Equal(before, rig.Portal.Requests.Count);

            // Tak samo po restarcie.
            rig.Start();
        }

        await rig.Engine.SaveAddressAsync(Outside(rig), true, false, default);
        Assert.Null(rig.Engine.View.ConnectionError);
        rig.Engine.RequestFullDiff();
        await rig.TickAsync();
        Assert.Equal(["Drugi", "Pierwszy"], rig.Titles());
    }

    [Theory]
    [InlineData("localhost", -1, 1)]
    [InlineData("localhost", -10, -1)]
    [InlineData("inna.example", -1, 1)]
    public async Task Zly_certyfikat_przechodzi_tylko_ze_zgoda(string name, int from, int to)
    {
        await using var rig = await Rig.CreateAsync(connect: false);
        var (app, url) = await SecureAsync(rig.Portal, name, from, to);
        await using var _ = app;
        Assert.Equal("tls_error", await CodeAsync(() => rig.Engine.RegisterAsync(url, "KOD-1", "Test", "12.4.0", default)));
        Assert.Equal("tls_error", await CodeAsync(() => rig.Engine.RegisterAsync(url, "KOD-1", "Test", "12.4.0", default, allowHttp: true)));
        Assert.Empty(rig.Portal.Requests);

        await rig.Engine.RegisterAsync(url, "KOD-1", "Test", "12.4.0", default, skipCertificate: true);
        await rig.SyncedAsync();
        Assert.Equal(["Pierwszy"], rig.Titles());
        Assert.True(rig.Engine.View is { AllowHttp: false, SkipCertificate: true, SecretExposed: true });

        // Po cofnięciu zgody nie zostaje w użyciu żadne połączenie otwarte bez sprawdzenia.
        await rig.Engine.SaveAddressAsync(url, false, false, default);
        var before = rig.Portal.Requests.Count;
        await rig.Engine.CheckStatusAsync(default);
        await rig.TickAsync();
        Assert.Equal("tls_error", rig.Engine.View.ConnectionError?.Code);
        Assert.Equal(before, rig.Portal.Requests.Count);
    }

    [Fact]
    public async Task Zmiana_adresu_nie_wymaga_rejestracji_ale_kasuje_zgode()
    {
        await using var rig = await Rig.CreateAsync(connect: false);
        await rig.Engine.RegisterAsync(Outside(rig), "KOD-1", "Test", "12.4.0", default, allowHttp: true);
        await rig.SyncedAsync();
        var (secret, instance) = (rig.Store.Secrets.Secret, rig.Store.Secrets.InstanceId);
        var (app, url) = await SecureAsync(rig.Portal);
        await using var _ = app;

        // Nieudana próba niczego nie zmienia.
        Assert.Equal("tls_error", await CodeAsync(() => rig.Engine.SaveAddressAsync(url, false, false, default)));
        Assert.Equal("http_consent", await CodeAsync(() => rig.Engine.SaveAddressAsync("http://inny.localhost:1", false, false, default)));
        Assert.Equal("unreachable", await CodeAsync(() => rig.Engine.SaveAddressAsync("http://inny.localhost:1", true, false, default)));
        Assert.Equal("invalid_url", await CodeAsync(() => rig.Engine.SaveAddressAsync("portal", true, true, default)));
        Assert.True(rig.Engine.View is { AllowHttp: true, SkipCertificate: false } view && view.PortalUrl == Outside(rig));
        await rig.Engine.CheckStatusAsync(default);
        Assert.Null(rig.Engine.View.ConnectionError);

        await rig.Engine.SaveAddressAsync(url, false, true, default);
        Assert.True(rig.Engine.View is { AllowHttp: false, SkipCertificate: true, State: "active", ConnectionError: null });

        // Bezpieczny adres: zgody znikają, a sekret z otwartego połączenia czeka na wymianę.
        await rig.Engine.SaveAddressAsync(rig.Url, true, true, default);
        Assert.True(rig.Engine.View is { AllowHttp: false, SkipCertificate: false, SecretExposed: true, State: "active" });
        Assert.Equal((secret, instance), (rig.Store.Secrets.Secret, rig.Store.Secrets.InstanceId));
        Assert.Equal(["Pierwszy"], rig.Titles());
        Assert.Single(rig.Sent("/register"));

        await rig.Engine.RotateSecretAsync(default);
        Assert.False(rig.Engine.View.SecretExposed);
        Assert.NotEqual(secret, rig.Store.Secrets.Secret);
    }

    [Fact]
    public async Task Przekierowanie_z_https_na_http_nie_jest_wykonywane_mimo_zgod()
    {
        await using var rig = await Rig.CreateAsync();
        var (app, url) = await SecureAsync(rig.Portal);
        await using var _ = app;
        rig.Portal.Faults.Add(new Fault("GET", "/status", "status", 302));
        Assert.Equal("redirect", await CodeAsync(() => rig.Engine.SaveAddressAsync(url, true, true, default)));
        Assert.Equal(rig.Url, rig.Engine.View.PortalUrl);
    }

    [Fact]
    public async Task Wymiana_sekretu_otwartym_polaczeniem_zostawia_ostrzezenie_a_odlaczenie_kasuje_zgody()
    {
        await using var rig = await Rig.CreateAsync();
        Assert.False(rig.Engine.View.SecretExposed);
        await rig.Engine.SaveAddressAsync(Outside(rig), true, false, default);
        Assert.False(rig.Engine.View.SecretExposed);
        await rig.Engine.RotateSecretAsync(default);
        Assert.True(rig.Engine.View.SecretExposed);
        await rig.Engine.DisconnectAsync(default);
        Assert.True(rig.Engine.View is { Connected: false, AllowHttp: false, SecretExposed: false });
        Assert.Null(rig.Store.Secrets.HttpConsent);
    }
}
