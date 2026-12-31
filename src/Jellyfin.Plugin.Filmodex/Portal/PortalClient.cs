using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Jellyfin.Plugin.Filmodex.Portal;

public sealed record PortalCredentials(string PortalUrl, string InstanceId, byte[] Secret);

/// <summary>
/// Klient API portalu: podpisuje, ponawia i tłumaczy błędy na <see cref="PortalException"/>.
/// Ponowienie wysyła te same bajty treści, ale z nowym czasem, nonce i podpisem.
/// </summary>
public sealed class PortalClient : IDisposable
{
    public const string ApiPath = "/api/plugin/v1";
    private const int MaxResponseBytes = 1024 * 1024;

    private readonly HttpClient _http;

    // Osobne połączenia: po cofnięciu zgody żadne otwarte bez sprawdzenia nie zostaje w użyciu.
    private readonly HttpClient _unverified;
    private readonly PortalClientOptions _options;

    private readonly string? _jellyfinVersion;

    public PortalClient(PortalClientOptions? options = null, string? jellyfinVersion = null)
    {
        _jellyfinVersion = jellyfinVersion;
        _options = options ?? new PortalClientOptions();

        _http = Create(new SocketsHttpHandler());
        _unverified = Create(new SocketsHttpHandler
        {
#pragma warning disable CA5359 // Tylko za zgodą administratora i tylko dla adresu z tej zgody.
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true }
#pragma warning restore CA5359
        });
    }

    /// <summary>Zgody na słabsze połączenie. Obowiązują od następnego żądania, także w trwającym ponawianiu.</summary>
    public PortalConsent Consent { get => _consent; set => _consent = value; }

    private volatile PortalConsent _consent = PortalConsent.None;

    /// <summary>Jedyne żądanie bez podpisu. Bez ponowień, bo kod jest jednorazowy.</summary>
    public async Task<RegisterResponse> RegisterAsync(string portalUrl, RegisterRequest request, CancellationToken ct)
    {
        var body = await SendOnceAsync(portalUrl, null, HttpMethod.Post, "/register", Wire.Bytes(request), "application/json", ct).ConfigureAwait(false);
        return Parse<RegisterResponse>(body);
    }

    public async Task<T> SendAsync<T>(PortalCredentials credentials, HttpMethod method, string path, byte[]? body, CancellationToken ct, int? attempts = null)
        => Parse<T>(await SendAsync(credentials, method, path, body, "application/json", ct, attempts).ConfigureAwait(false));

    public async Task<byte[]> SendAsync(PortalCredentials credentials, HttpMethod method, string path, byte[]? body, string contentType, CancellationToken ct, int? attempts = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SendOnceAsync(credentials.PortalUrl, credentials, method, path, body, contentType, ct).ConfigureAwait(false);
            }
            catch (PortalException ex) when (ex.IsTransient && ex.Code != PortalException.HttpConsent && attempt < (attempts ?? _options.Attempts) && (ex.RetryAfter ?? TimeSpan.Zero) <= _options.MaxInlineWait)
            {
                var delay = _options.RetryBase * Math.Pow(2, attempt - 1) * (0.5 + Random.Shared.NextDouble());
                if (ex.RetryAfter is { } wait && wait > delay)
                {
                    delay = wait;
                }

                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _unverified.Dispose();
    }

    /// <summary>Bez przekierowań: podpisane żądanie nie może trafić na inny host ani z https na http.</summary>
    private HttpClient Create(SocketsHttpHandler handler)
    {
        (handler.AllowAutoRedirect, handler.UseCookies, handler.ConnectTimeout) = (false, false, TimeSpan.FromSeconds(15));
        var http = new HttpClient(handler) { Timeout = _options.Timeout, MaxResponseContentBufferSize = MaxResponseBytes };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"JellyfinPlugin/{AppInfo.Version}");
        return http;
    }

    private async Task<byte[]> SendOnceAsync(string portalUrl, PortalCredentials? credentials, HttpMethod method, string path, byte[]? body, string contentType, CancellationToken ct)
    {
        var uri = new Uri(portalUrl + ApiPath + path);
        var consent = _consent;
        if (!consent.Permits(uri))
        {
            throw new PortalException(PortalException.HttpConsent);
        }

        using var request = new HttpRequestMessage(method, uri);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }

        if (credentials is not null)
        {
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            request.Headers.Add("X-Instance-Id", credentials.InstanceId);
            request.Headers.Add("X-Timestamp", timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
            request.Headers.Add("X-Nonce", nonce);
            if (path == "/status")
            {
                // Tylko do wyświetlania w portalu, dlatego poza podpisem.
                AddVersion(request, "X-Plugin-Version", AppInfo.Version);
                AddVersion(request, "X-Jellyfin-Version", _jellyfinVersion);
            }

            request.Headers.Add("X-Signature", RequestSigner.Sign(credentials.Secret, method.Method, uri.PathAndQuery, credentials.InstanceId, timestamp, nonce, body));
        }

        HttpResponseMessage response;
        try
        {
            response = await (consent.SkipsCertificate(uri) ? _unverified : _http).SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PortalException("timeout");
        }
        catch (HttpRequestException ex)
        {
            throw new PortalException(ex.HttpRequestError == HttpRequestError.SecureConnectionError ? "tls_error" : "unreachable");
        }

        using (response)
        {
            var content = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return content;
            }

            var status = (int)response.StatusCode;
            var retryAfter = response.Headers.RetryAfter is { } r ? r.Delta ?? (r.Date - DateTimeOffset.UtcNow) : null;
            var skew = response.Headers.Date is { } date ? DateTimeOffset.UtcNow - date : (TimeSpan?)null;
            throw new PortalException(status is >= 300 and < 400 ? "redirect" : ErrorCode(content, status), response.StatusCode, retryAfter, skew);
        }
    }

    private static void AddVersion(HttpRequestMessage request, string name, string? value)
    {
        if (value is { Length: > 0 and <= 32 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+'))
        {
            request.Headers.Add(name, value);
        }
    }

    /// <summary>Kod błędu z odpowiedzi trafia do logu i na stronę, więc przepuszczamy tylko proste identyfikatory.</summary>
    private static string ErrorCode(byte[] content, int status)
    {
        try
        {
            using var json = JsonDocument.Parse(content);
            if (json.RootElement.GetProperty("error").GetProperty("code").GetString() is { Length: > 0 and <= 64 } code
                && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            {
                return code;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
        }

        return "http_" + status;
    }

    private static T Parse<T>(byte[] content)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(content, Wire.Json) ?? throw new PortalException("bad_response", HttpStatusCode.BadGateway);
        }
        catch (JsonException)
        {
            throw new PortalException("bad_response", HttpStatusCode.BadGateway);
        }
    }
}

public sealed record PortalClientOptions
{
    public int Attempts { get; init; } = 5;

    public TimeSpan RetryBase { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxInlineWait { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(100);
}
