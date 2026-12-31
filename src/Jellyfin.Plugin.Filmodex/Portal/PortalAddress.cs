namespace Jellyfin.Plugin.Filmodex.Portal;

public static class PortalAddress
{
    /// <summary>Zwraca adres bez końcowego ukośnika albo null, gdy nie jest to zwykły adres http lub https.</summary>
    public static string? Normalize(string? input)
        => Uri.TryCreate(input?.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
                ? uri.GetLeftPart(UriPartial.Path).TrimEnd('/') : null;
}

/// <summary>
/// Zgody administratora na słabsze połączenie. Każda dotyczy jednego schematu, hosta i portu, więc pod innym adresem nie działa.
/// </summary>
/// <param name="Http">Adres, z którym wolno rozmawiać bez szyfrowania.</param>
/// <param name="Certificate">Adres, którego certyfikatu nie sprawdzamy.</param>
public sealed record PortalConsent(string? Http, string? Certificate)
{
    public static PortalConsent None { get; } = new(null, null);

    /// <summary>Zapamiętuje tylko zgodę, która pod tym adresem coś zmienia.</summary>
    public static PortalConsent For(string url, bool http, bool certificate)
    {
        var uri = new Uri(url);
        var secure = uri.Scheme == Uri.UriSchemeHttps;
        return new(http && !secure && !uri.IsLoopback ? Origin(uri) : null, certificate && secure ? Origin(uri) : null);
    }

    /// <summary>HTTPS i ten sam komputer nie potrzebują zgody.</summary>
    public bool Permits(Uri uri) => uri.Scheme == Uri.UriSchemeHttps || uri.IsLoopback || Http == Origin(uri);

    public bool SkipsCertificate(Uri uri) => Certificate is not null && Certificate == Origin(uri);

    /// <summary>Czy ktoś po drodze mógłby odczytać to, co przychodzi z tego adresu.</summary>
    public bool Exposes(Uri uri) => (uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback) || SkipsCertificate(uri);

    private static string Origin(Uri uri) => uri.GetLeftPart(UriPartial.Authority);
}
