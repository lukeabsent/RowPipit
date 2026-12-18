using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RowPipit.Engine.Abstractions;
using RowPipit.Protocol;

namespace RowPipit.Server;

public static class RowPipitEndpoints
{
    private const int MaxRequestBytes = 1024 * 1024;
    private const int MaxResponseBytes = 8 * 1024 * 1024;

    /// <summary>Maps authenticated health and table operations. Register tables first.</summary>
    public static void MapRowPipit(this IEndpointRouteBuilder endpoints, RowPipitServer server,
        string apiKey, int maxPageSize = 1000)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(server);
        if (apiKey is null || apiKey.Length is < 16 or > 256 ||
            apiKey.Any(c => !char.IsAsciiLetterOrDigit(c) && !"._~+/-=".Contains(c)))
            throw new ArgumentException("Supply a random bearer token of 16 to 256 characters.", nameof(apiKey));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPageSize, 100_000);
        server.Seal();
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes("Bearer " + apiKey));
        var slots = new SemaphoreSlim(128, 128);

        IResult? Authorize(HttpContext context)
        {
            context.Response.Headers.CacheControl = "no-store";
            var ip = context.Connection.RemoteIpAddress;
            if (!context.Request.IsHttps && (ip is null || !IPAddress.IsLoopback(ip)))
                return Error(403, "https_required", "Use HTTPS outside loopback.");
            var header = context.Request.Headers.Authorization.ToString();
            if (CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(Encoding.UTF8.GetBytes(header))))
                return null;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return Error(401, "unauthorized", "A valid API key is required.");
        }

        endpoints.MapGet("/v1/health", (HttpContext ctx) =>
            Authorize(ctx) ?? Results.Json(new { status = "ready" }));

        endpoints.MapPost("/v1/tables/{name}/{operation}", (HttpContext ctx, string name, string operation) =>
            Execute(ctx, name, operation, objects: false));
        endpoints.MapPost("/v1/objects/{name}/{operation}", (HttpContext ctx, string name, string operation) =>
            Execute(ctx, name, operation, objects: true));

        async Task<IResult> Execute(HttpContext ctx, string name, string operation, bool objects)
        {
            if (Authorize(ctx) is { } rejection) return rejection;
            if (!slots.Wait(0)) return Error(429, "busy", "Too many concurrent requests.");
            try
            {
                var dataset = server.Resolve(name, objects);
                using var input = await ReadAsync(ctx.Request, ctx.RequestAborted);
                var result = await dataset.ExecuteAsync(operation, input.RootElement, maxPageSize, ctx.RequestAborted);
                using var output = new BoundedResponse();
                JsonSerializer.Serialize(output, result, Wire.Json);
                return Results.Bytes(output.GetBuffer().AsMemory(0, (int)output.Length), "application/json");
            }
            catch (RequestError e) { return Error(e.Status, e.Code, e.Message); }
            catch (EngineMutationConflictException)
            {
                return Error(409, "duplicate_key", "A primary or unique key is already in use.");
            }
            catch (BadHttpRequestException e) { return Error(e.StatusCode, "bad_request", "Invalid HTTP request."); }
            catch (Exception e) when (e is ArgumentException or JsonException or FormatException or OverflowException)
            {
                return Error(400, "bad_request", "Invalid JSON, key, row or query.");
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { throw; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return Error(503, "unavailable", "Table unavailable. Check the server and verify any pending write.");
            }
            finally { slots.Release(); }
        }
    }

    private static IResult Error(int status, string code, string message)
        => Results.Json(new ErrorResponse(code, message), Wire.Json, statusCode: status);

    private static async Task<JsonDocument> ReadAsync(HttpRequest request, CancellationToken token)
    {
        if (!request.HasJsonContentType()) throw new RequestError(415, "content_type", "Expected JSON.");
        if (request.ContentLength > MaxRequestBytes) throw TooLarge();
        using var body = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var count = await request.Body.ReadAsync(buffer, token);
            if (count == 0) break;
            if (body.Length + count > MaxRequestBytes) throw TooLarge();
            body.Write(buffer, 0, count);
        }
        var json = JsonDocument.Parse(body.GetBuffer().AsMemory(0, (int)body.Length),
            new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        if (json.RootElement.ValueKind == JsonValueKind.Object) return json;
        json.Dispose();
        throw new JsonException();
    }

    private static RequestError TooLarge() => new(413, "request_limit", "Request exceeds 1 MiB.");

    private sealed class BoundedResponse : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }

        private void Check(int length)
        {
            if (Length + length > MaxResponseBytes)
                throw new RequestError(422, "response_limit", "Response exceeds 8 MiB. Select fewer rows or columns.");
        }
    }
}
