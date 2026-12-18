using System.Text.Json;
using RowPipit.Protocol;

namespace RowPipit.Server;

internal sealed class RemoteDataset<TRow, TKey>(Table<TRow, TKey> table, Func<TRow, TKey> key)
    : IRemoteDataset where TRow : class where TKey : notnull
{
    private sealed record KeyRequest(TKey Key);
    private sealed record DeleteRequest(TKey Key, string? ExpectedVersion = null);
    private sealed record WriteRequest(TRow Row, string? ExpectedVersion = null);
    private sealed record VersionedRow(TRow Row, string Version);
    private readonly string _incarnation = Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim _gate = new(1, 1);

    // The registry owns this table exclusively. Serialize the version check and
    // mutation together. No network read/write holds a table's semaphore.
    public async ValueTask<object?> ExecuteAsync(string operation, JsonElement request, int maxPageSize,
        CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            return operation switch
            {
                "query" => RemoteQuery.Execute(table.Query(), Decode<QueryRequest>(request), maxPageSize),
                "get" => Get(Decode<KeyRequest>(request).Key),
                "insert" or "upsert" => Write(Decode<WriteRequest>(request), operation == "insert"),
                "delete" => Delete(Decode<DeleteRequest>(request)),
                "checkpoint" when !request.EnumerateObject().Any() => Checkpoint(),
                "checkpoint" => throw new JsonException(),
                _ => throw new RequestError(404, "operation_not_found", "Unknown operation.")
            };
        }
        finally { _gate.Release(); }
    }

    private static T Decode<T>(JsonElement request) where T : class
        => request.Deserialize<T>(Wire.Json) ?? throw new JsonException();

    // Recovered row handles may reuse old numbers. A new incarnation invalidates
    // every token issued by a previous server, including after delete/reinsert.
    private string? Version(TKey id)
        => table.VersionOf(id) is long version ? $"{_incarnation}-{version:x}" : null;

    private VersionedRow? Get(TKey id)
        => table.TryGet(id, out var row) ? new(row, Version(id)!) : null;

    private void CheckVersion(TKey id, string? expected)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (expected is not null && Version(id) != expected)
            throw new RequestError(409, "version_conflict", "The row changed or no longer exists.");
    }

    private MutationResponse Write(WriteRequest request, bool insert)
    {
        if (request.Row is null || (insert && request.ExpectedVersion is not null)) throw new JsonException();
        var id = key(request.Row);
        CheckVersion(id, request.ExpectedVersion);
        if (insert) table.Insert(request.Row);
        else table.Upsert(request.Row);
        return new(true, Version(id));
    }

    private MutationResponse Delete(DeleteRequest request)
    {
        CheckVersion(request.Key, request.ExpectedVersion);
        return new(table.Delete(request.Key), null);
    }

    private MutationResponse Checkpoint()
    {
        table.Checkpoint();
        return new(true, null);
    }

    public void Dispose()
    {
        table.Dispose();
        _gate.Dispose();
    }
}
