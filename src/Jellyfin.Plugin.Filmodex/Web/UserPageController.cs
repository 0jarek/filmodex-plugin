using System.Security.Claims;
using System.Text;
using Jellyfin.Plugin.Filmodex.Catalog;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Filmodex.Web;

/// <summary>Wspólne dla stron zwykłego użytkownika: szablon, nagłówki i rozpoznanie osoby po jej sesji.</summary>
public abstract class UserPageController(IWatchSource users) : ControllerBase
{
    /// <summary>Sama strona nie zawiera danych, więc otwiera się bez logowania.</summary>
    /// <param name="files">Względny adres plików strony, żeby działał także pod podścieżką serwera pośredniczącego.</param>
    protected ActionResult UserPage(string name, string files)
    {
        var path = Request.Path.Value!;
        if (path.EndsWith('/'))
        {
            return Redirect("../" + Uri.EscapeDataString(path.TrimEnd('/').Split('/')[^1]));
        }

        Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'";
        Response.Headers.XFrameOptions = "DENY";
        var html = Read("szablon.html").Replace("{{pliki}}", files, StringComparison.Ordinal).Replace("{{strona}}", name, StringComparison.Ordinal)
            .Replace("<!--TRESC-->", Read(name + ".html"), StringComparison.Ordinal);
        return Text(html, "text/html");
    }

    protected ContentResult Text(string content, string type)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.CacheControl = "no-cache";
        return Content(content, type, Encoding.UTF8);
    }

    protected static string Read(string resource)
    {
        using var reader = new StreamReader(typeof(UserPageController).Assembly.GetManifestResourceStream(resource)!, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>Null dla klucza API, który nie należy do żadnej osoby, oraz dla wyłączonego konta.</summary>
    protected Guid? SessionUser()
        => Guid.TryParse(User.FindFirstValue("Jellyfin-UserId"), out var id) && id != Guid.Empty && users.CanSignIn(id) ? id : null;
}

/// <summary>Skrypty i styl stron użytkownika.</summary>
[ApiController]
[AllowAnonymous]
[Route("Filmodex/strona")]
public class UserFilesController(IWatchSource users) : UserPageController(users)
{
    [HttpGet("strona.css")]
    public ActionResult Style() => Text(Read("strona.css"), "text/css");

    [HttpGet("{name:regex(^(wspolne|polacz)$)}.js")]
    public ActionResult Script(string name) => Text(Read(name.ToLowerInvariant() + ".js"), "text/javascript");
}
