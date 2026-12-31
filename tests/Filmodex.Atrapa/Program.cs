using System.Net;
using System.Security.Cryptography.X509Certificates;
using Filmodex.Atrapa;
using Microsoft.AspNetCore.Hosting;

// Drugi argument to certyfikat PFX bez hasła: atrapa słucha wtedy także po HTTPS na porcie 9443.
var portal = new FakePortal();
await using var app = portal.Build(args.Length > 0 ? args[0] : "http://127.0.0.1:9099", args.Length < 2 ? null : builder =>
    builder.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(k =>
    {
        k.Listen(IPAddress.Any, 9099);
        k.Listen(IPAddress.Any, 9443, l => l.UseHttps(X509CertificateLoader.LoadPkcs12FromFile(args[1], null)));
    }));
await app.RunAsync();
