using System.Text.Json;
using RowPipit.Objects;
using RowPipit.Protocol;

namespace RowPipit.Server;

internal sealed class RemoteGraph(GraphStore store) : IRemoteDataset
{
    // Queue durable commits asynchronously. A transaction never holds a lock between requests.
    private readonly SemaphoreSlim _writer = new(1, 1);

    public async ValueTask<object?> ExecuteAsync(string operation, JsonElement request, int maxPageSize,
        CancellationToken token)
    {
        T Decode<T>() where T : class => request.Deserialize<T>(Wire.Json) ?? throw new JsonException();

        try
        {
            if (operation == "read")
                return await store.ReadAsync(Decode<GraphRead>(), token);
            await _writer.WaitAsync(token);
            try
            {
                return operation switch
                {
                    "commit" => await store.CommitAsync(Decode<GraphCommit>(), token),
                    "checkpoint" => await store.CheckpointAsync(Decode<GraphCheckpoint>(), token),
                    _ => throw new RequestError(404, "operation_not_found", "Unknown object operation.")
                };
            }
            finally { _writer.Release(); }
        }
        catch (ObjectConflictException error)
        {
            throw new RequestError(409, "object_conflict", error.Message);
        }
    }

    public void Dispose()
    {
        store.Dispose();
        _writer.Dispose();
    }
}
