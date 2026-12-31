using System.Net;

namespace Jellyfin.Plugin.Filmodex.Portal;

/// <summary>Błąd rozmowy z portalem. <see cref="Code"/> jest bezpieczny do pokazania i zapisania w logu.</summary>
public sealed class PortalException(string code, HttpStatusCode? status = null, TimeSpan? retryAfter = null, TimeSpan? clockSkew = null)
    : Exception("Portal: " + code)
{
    /// <summary>Adres bez szyfrowania, na który administrator nie wyraził zgody. Nic nie wyszło.</summary>
    public const string HttpConsent = "http_consent";

    public string Code { get; } = code;

    public HttpStatusCode? Status { get; } = status;

    public TimeSpan? RetryAfter { get; } = retryAfter;

    public TimeSpan? ClockSkew { get; } = clockSkew;

    /// <summary>Problem chwilowy: ta sama operacja może się udać później.</summary>
    public bool IsTransient => Status is null or HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)Status >= 500;
}
