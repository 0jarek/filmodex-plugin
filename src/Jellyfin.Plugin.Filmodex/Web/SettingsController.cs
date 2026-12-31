using System.Net;
using Jellyfin.Plugin.Filmodex.Portal;
using Jellyfin.Plugin.Filmodex.Sync;
using MediaBrowser.Common;
using MediaBrowser.Common.Api;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Filmodex.Web;

public sealed record ConnectRequest(string? PortalUrl, string? Code, string? Name, bool AllowHttp = false, bool SkipCertificate = false);

public sealed record AddressRequest(string? PortalUrl, bool AllowHttp = false, bool SkipCertificate = false);

public sealed record LibrariesRequest(IReadOnlyList<string>? Selected);

/// <summary>API strony ustawień, tylko dla administratora. Sekretu ani klucza nie zwraca żadna metoda.</summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Filmodex")]
public class SettingsController(SyncEngine engine, ITaskManager tasks, IApplicationHost host) : ControllerBase
{
    [HttpGet("Status")]
    public ActionResult<SyncView> Status() => engine.View;

    [HttpPost("Refresh")]
    public Task<ActionResult> Refresh(CancellationToken ct) => Run(() => engine.RefreshLibrariesAsync(ct));

    [HttpPost("Connect")]
    public Task<ActionResult> Connect([FromBody] ConnectRequest request, CancellationToken ct)
        => Run(() => engine.RegisterAsync(request.PortalUrl, request.Code, request.Name, host.ApplicationVersionString, ct, request.AllowHttp, request.SkipCertificate));

    [HttpPost("Address")]
    public Task<ActionResult> Address([FromBody] AddressRequest request, CancellationToken ct)
        => Run(() => engine.SaveAddressAsync(request.PortalUrl, request.AllowHttp, request.SkipCertificate, ct));

    [HttpPost("Libraries")]
    public Task<ActionResult> Libraries([FromBody] LibrariesRequest request, CancellationToken ct)
        => Run(() => engine.SelectLibrariesAsync(request.Selected ?? [], ct));

    [HttpPost("Libraries/{id}/ConfirmEmpty")]
    public Task<ActionResult> ConfirmEmpty(string id, CancellationToken ct) => Run(() => engine.ConfirmEmptyAsync(id, ct));

    [HttpPost("Libraries/{id}/ConfirmSeries")]
    public Task<ActionResult> ConfirmSeries(string id, CancellationToken ct) => Run(() => engine.ConfirmSeriesAsync(id, ct));

    [HttpPost("Check")]
    public Task<ActionResult> Check(CancellationToken ct) => Run(() => engine.CheckStatusAsync(ct));

    [HttpPost("Sync")]
    public ActionResult<SyncView> Sync()
    {
        engine.RequestFullSync();
        tasks.QueueIfNotRunning<FullSyncTask>();
        return engine.View;
    }

    [HttpPost("RotateSecret")]
    public Task<ActionResult> RotateSecret(CancellationToken ct) => Run(() => engine.RotateSecretAsync(ct));

    [HttpPost("Disconnect")]
    public Task<ActionResult> Disconnect(CancellationToken ct) => Run(() => engine.DisconnectAsync(ct));

    private async Task<ActionResult> Run(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return Ok(engine.View);
        }
        catch (PortalException ex)
        {
            // 401 i 403 z portalu oznaczałyby dla przeglądarki wylogowanie z Jellyfina.
            return StatusCode((int)(ex.Status == HttpStatusCode.BadRequest ? HttpStatusCode.BadRequest : HttpStatusCode.BadGateway), new { error = ex.Code });
        }
    }
}
