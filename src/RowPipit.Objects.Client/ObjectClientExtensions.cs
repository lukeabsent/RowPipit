using System.Net;
using RowPipit.Client;
using RowPipit.Objects.Protocol;

namespace RowPipit.Objects.Client;

public static class ObjectClientExtensions
{
    /// <summary>Open a typed handle using an existing connection. The caller still owns the client.</summary>
    public static ObjectDatabase Objects(this RowPipitClient client, string name, ObjectModel model)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(model);
        Wire.ValidateName(name);
        return new ObjectDatabase(model, new RemoteConnection(client, $"v1/objects/{name}/"));
    }

    private sealed class RemoteConnection(RowPipitClient client, string path) : IGraphConnection
    {
        public Task<GraphView> ReadAsync(GraphRead request, CancellationToken token)
            => SendAsync<GraphView>("read", request, token);

        public Task<GraphReceipt> CommitAsync(GraphCommit request, CancellationToken token)
            => SendAsync<GraphReceipt>("commit", request, token);

        public Task<GraphReceipt> CheckpointAsync(GraphCheckpoint request, CancellationToken token)
            => SendAsync<GraphReceipt>("checkpoint", request, token);

        private async Task<T> SendAsync<T>(string operation, object body, CancellationToken token) where T : class
        {
            try
            {
                return await client.SendAsync<T>(path + operation, body, token).ConfigureAwait(false)
                    ?? throw new InvalidDataException("Missing object database response.");
            }
            catch (RowPipitException error) when (error.StatusCode == HttpStatusCode.Conflict &&
                                                 error.Code == "object_conflict")
            {
                throw new ObjectConflictException(error.Message);
            }
        }

        public void Dispose() { }
    }
}
