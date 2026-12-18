using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using RowPipit.Protocol;

namespace RowPipit.Client;

/// <summary>A non-success response from a RowPipit server.</summary>
public sealed class RowPipitException(HttpStatusCode statusCode, string code, string message) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

/// <summary>A reusable connection to a RowPipit server. Share one client across concurrent requests.</summary>
public sealed class RowPipitClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _baseAddress;
    private readonly AuthenticationHeaderValue _authorization;
    private readonly bool _ownsHttp;
    private bool _disposed;

    /// <summary>Uses the caller's HTTP client, base address, handler and timeout. The caller retains ownership.</summary>
    public RowPipitClient(HttpClient http, string apiKey) : this(http, apiKey, false) { }

    private RowPipitClient(HttpClient http, string apiKey, bool ownsHttp)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        var address = http.BaseAddress ?? throw new ArgumentException("Set HttpClient.BaseAddress.", nameof(http));
        if (address.Scheme is not ("https" or "http") || address.UserInfo.Length != 0 ||
            address.Query.Length != 0 || address.Fragment.Length != 0)
            throw new ArgumentException("Use an HTTP(S) server address without credentials, query or fragment.", nameof(http));
        if (address.Scheme == "http" && !address.IsLoopback)
            throw new ArgumentException("Use HTTPS for connections outside loopback.", nameof(http));

        _baseAddress = new Uri(address.AbsoluteUri.TrimEnd('/') + "/");
        _authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        _http = http;
        _ownsHttp = ownsHttp;
    }

    /// <summary>Creates an HTTP client and checks the server's readiness before returning it.</summary>
    public static async Task<RowPipitClient> ConnectAsync(string baseAddress, string apiKey,
        CancellationToken cancellationToken = default)
    {
        var address = new Uri(baseAddress, UriKind.Absolute);
        var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
        try
        {
            http.BaseAddress = address;
            http.Timeout = TimeSpan.FromSeconds(30);
            var client = new RowPipitClient(http, apiKey, true);
            var health = await client.SendAsync<JsonElement>("v1/health", null, cancellationToken).ConfigureAwait(false);
            if (health.ValueKind != JsonValueKind.Object || !health.TryGetProperty("status", out var status)
                || status.ValueKind != JsonValueKind.String || !status.ValueEquals("ready"))
                throw new InvalidDataException("The endpoint did not report a ready RowPipit server.");
            return client;
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    /// <summary>Creates a typed query root for an existing server table. No network call is made.</summary>
    public RemoteTable<T> Table<T>(string name) where T : class
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Wire.ValidateName(name);
        return new RemoteTable<T>(this, $"v1/tables/{Uri.EscapeDataString(name)}/");
    }

    internal async Task<T?> SendAsync<T>(string path, object? body, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post,
            new Uri(_baseAddress, path));
        request.Headers.Authorization = _authorization;
        if (body is not null)
            request.Content = JsonContent.Create(body, body.GetType(), options: Wire.Json);

        // Do not retry mutations. A lost response may follow a committed write.
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            ErrorResponse? error = null;
            try
            {
                error = await response.Content.ReadFromJsonAsync<ErrorResponse>(Wire.Json, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (JsonException) { /* An intermediary may return an HTML or empty error response. */ }
            throw new RowPipitException(response.StatusCode, error?.Code ?? "http_error",
                error?.Message ?? $"RowPipit request failed with HTTP {(int)response.StatusCode}.");
        }
        return await response.Content.ReadFromJsonAsync<T>(Wire.Json, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _disposed = true;
        if (_ownsHttp) _http.Dispose();
    }
}
