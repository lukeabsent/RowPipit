using System.Text.Json;

namespace RowPipit.Objects;

// References in Fields are positive IDs. The model supplies their target type.
// Only aliases travel over the wire. Nothing in a graph chooses a CLR type.
internal readonly record struct ObjectKey(string Type, long Id);
internal sealed record StoredNode(ObjectKey Key, Guid Version, Dictionary<string, JsonElement> Fields);
internal sealed record GraphBatch(Guid Previous, Guid Revision, StoredNode[] Puts, ObjectKey[] Deletes);

internal sealed record Observation(ObjectKey Key, Guid? Version);
internal sealed record ProposedNode(ObjectKey Key, Dictionary<string, JsonElement> Fields);
internal sealed record GraphRead(string Schema, string Type, long? Id, Observation[] Reads, Guid? ScanRevision);
internal sealed record GraphView(Guid Revision, ObjectKey[] Roots, StoredNode[] Nodes);
internal sealed record GraphCommit(string Schema, Observation[] Reads, Guid? ScanRevision,
    ProposedNode[] Puts, ObjectKey[] Deletes);
internal sealed record GraphCheckpoint(string Schema);
internal sealed record GraphReceipt(Guid Revision);

internal interface IGraphConnection : IDisposable
{
    Task<GraphView> ReadAsync(GraphRead request, CancellationToken token);
    Task<GraphReceipt> CommitAsync(GraphCommit request, CancellationToken token);
    Task<GraphReceipt> CheckpointAsync(GraphCheckpoint request, CancellationToken token);
}

/// <summary>The transaction cannot commit against the current object graph.</summary>
public sealed class ObjectConflictException(string message) : InvalidOperationException(message);
