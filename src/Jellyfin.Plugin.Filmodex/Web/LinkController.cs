using System.Net;
using Jellyfin.Plugin.Filmodex.Catalog;
using Jellyfin.Plugin.Filmodex.Links;
using Jellyfin.Plugin.Filmodex.Portal;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Filmodex.Web;

public sealed record CheckRequest(string? Ticket);

/// <summary>Strona łączenia konta dla zwykłego użytkownika. Osobę wskazuje wyłącznie jej sesja Jellyfina.</summary>
[ApiController]
[Route("Filmodex/polacz")]
public class LinkController(LinkEngine engine, LinkSessions pageSessions, IWatchSource users, IAuthorizationContext authorization) : UserPageController(users)
{
    [HttpGet]
    [AllowAnonymous]
    public ActionResult Page() => UserPage("polacz", "strona");

    [HttpGet("stan")]
    [Authorize]
    public ActionResult<OwnLinkView> State() => SessionUser() is { } user ? engine.Own(user) : StatusCode((int)HttpStatusCode.Forbidden);

    [HttpPost("kod")]
    [Authorize]
    public async Task<ActionResult> Code()
    {
        if (SessionUser() is not { } user)
        {
            return StatusCode((int)HttpStatusCode.Forbidden);
        }

        // Tymczasowa sesja z Szybkiego połączenia kończy się tutaj, także gdy strona zniknie przed odpowiedzią.
        var session = await authorization.GetAuthorizationInfo(HttpContext).ConfigureAwait(false);
        try
        {
            return await LinkResults.Run(() => engine.CreateCodeAsync(user, HttpContext.RequestAborted)).ConfigureAwait(false);
        }
        finally
        {
            await pageSessions.CloseAsync(session.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Bez sesji: losowy bilet pozwala sprawdzić tylko jeden kod i nie mówi, czyj on jest.</summary>
    [HttpPost("sprawdz")]
    [AllowAnonymous]
    public Task<ActionResult> Check([FromBody] CheckRequest request, CancellationToken ct) => LinkResults.Run(() => engine.CheckCodeAsync(request.Ticket, ct));
}

public sealed record ConnectAccountRequest(Guid UserId, string? AccountRef);

public sealed record DisconnectAccountRequest(string? LinkId);

/// <summary>Powiązania kont na stronie ustawień, tylko dla administratora.</summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Filmodex/Links")]
public class LinkAdminController(LinkEngine engine, FavoriteEngine favorites) : ControllerBase
{
    [HttpGet]
    public ActionResult<LinksView> Links() => Current();

    [HttpPost("Refresh")]
    public Task<ActionResult> Refresh(CancellationToken ct) => View(() => engine.RefreshNamesAsync(ct));

    [HttpGet("Accounts")]
    public Task<ActionResult> Accounts(CancellationToken ct) => LinkResults.Run(() => engine.AccountsAsync(ct));

    [HttpPost("Connect")]
    public Task<ActionResult> Connect([FromBody] ConnectAccountRequest request, CancellationToken ct)
        => View(() => engine.ConnectAsync(request.UserId, request.AccountRef, ct));

    [HttpPost("Disconnect")]
    public Task<ActionResult> Disconnect([FromBody] DisconnectAccountRequest request, CancellationToken ct)
        => View(() => engine.DisconnectAsync(request.LinkId, ct));

    private Task<ActionResult> View(Func<Task> action) => LinkResults.Run(async () =>
    {
        await action().ConfigureAwait(false);
        return Current();
    });

    private LinksView Current()
    {
        var view = engine.View();
        return view.Enabled ? view with { FavoritesError = favorites.Error } : view;
    }
}

internal static class LinkResults
{
    public static async Task<ActionResult> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return new OkObjectResult(await action().ConfigureAwait(false));
        }
        catch (PortalException ex)
        {
            // 401 i 403 z portalu oznaczałyby dla przeglądarki wylogowanie z Jellyfina.
            var status = ex.Status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.TooManyRequests ? ex.Status.Value : HttpStatusCode.BadGateway;
            return new ObjectResult(new { error = ex.Code }) { StatusCode = (int)status };
        }
    }
}
