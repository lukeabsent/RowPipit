using System.Collections.Immutable;
using System.Text.Json;

namespace RowPipit.Objects;

// A single immutable root spans every registered type. Build and validate the
// next root before touching the journal. After flush publication is one assignment.
internal sealed class GraphStore : IGraphConnection
{
    private sealed record State(Guid Revision, ImmutableDictionary<ObjectKey, StoredNode> Nodes);
    private State _state = new(Guid.Empty, ImmutableDictionary<ObjectKey, StoredNode>.Empty);
    private readonly ObjectModel _model;
    private readonly GraphJournal? _journal;
    private readonly int _interval;
    private readonly Lock _gate = new();
    private bool _disposed;

    internal GraphStore(ObjectModel model, string? path, int checkpointInterval)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentOutOfRangeException.ThrowIfNegative(checkpointInterval);
        _model = model;
        var schema = model.Fingerprint;
        _interval = checkpointInterval;
        if (path is null) return;
        _journal = new GraphJournal(path, schema);
        try
        {
            var nodes = _state.Nodes.ToBuilder();
            var revision = _journal.Recover(node =>
            {
                if (node.Version == Guid.Empty || !nodes.TryAdd(node.Key, node))
                    throw new InvalidDataException("Invalid or duplicate snapshot object.");
            }, batch =>
            {
                var changed = new HashSet<ObjectKey>();
                foreach (var key in batch.Deletes)
                    if (!changed.Add(key) || !nodes.Remove(key))
                        throw new InvalidDataException("Invalid journal deletion.");
                foreach (var node in batch.Puts)
                {
                    if (node is null || node.Version != batch.Revision || !changed.Add(node.Key))
                        throw new InvalidDataException("Invalid journal update.");
                    nodes[node.Key] = node;
                }
            });
            foreach (var node in nodes.Values)
                foreach (var target in Validate(node))
                    if (!nodes.ContainsKey(target)) throw new InvalidDataException("Missing reference target.");
            _state = new(revision, nodes.ToImmutable());
        }
        catch (Exception e)
        {
            _journal.Dispose();
            if (e is ArgumentException or JsonException)
                throw new InvalidDataException("Invalid persisted object or relationship.", e);
            throw;
        }
    }

    private EntityShape CheckKey(ObjectKey key)
    {
        var shape = _model.Resolve(key.Type);
        if (key.Id < 1 || key.Id > shape.MaxId) throw new ArgumentException("Invalid object ID.");
        return shape;
    }

    private ObjectKey[] Validate(StoredNode node) => CheckKey(node.Key).Validate(node.Fields);

    private void CheckOpen(string schema)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _journal?.EnsureHealthy();
        if (schema != _model.Fingerprint) throw new ArgumentException("The object models do not match.");
    }

    // Recheck the complete read set, including absent keys. All<T> also guards
    // against phantoms. Unrelated point operations can commit independently.
    private HashSet<ObjectKey> CheckReads(Observation[] reads, Guid? scanRevision)
    {
        if (scanRevision is not null && scanRevision != _state.Revision)
            throw new ObjectConflictException("The graph changed after a scan.");
        ArgumentNullException.ThrowIfNull(reads);
        var seen = new HashSet<ObjectKey>();
        foreach (var read in reads)
        {
            if (read is null || !seen.Add(read.Key)) throw new ArgumentException("Invalid read set.");
            CheckKey(read.Key);
            if (_state.Nodes.GetValueOrDefault(read.Key)?.Version != read.Version)
                throw new ObjectConflictException("An object read by the transaction changed.");
        }
        return seen;
    }

    public Task<GraphView> ReadAsync(GraphRead request, CancellationToken token)
    {
        State state;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            CheckOpen(request.Schema);
            CheckReads(request.Reads, request.ScanRevision);
            state = _state;
        }

        _model.Resolve(request.Type);
        ObjectKey[] roots;
        if (request.Id is long id)
        {
            var key = new ObjectKey(request.Type, id);
            CheckKey(key);
            roots = state.Nodes.ContainsKey(key) ? [key] : [];
        }
        else
        {
            roots = state.Nodes.Keys.Where(k => k.Type == request.Type).OrderBy(k => k.Id).ToArray();
        }

        // Iterative traversal keeps cycles and long chains off the call stack.
        var pending = new Queue<ObjectKey>(roots);
        var visited = new HashSet<ObjectKey>(roots);
        var result = new List<StoredNode>();
        while (pending.TryDequeue(out var key))
        {
            token.ThrowIfCancellationRequested();
            var node = state.Nodes[key];
            result.Add(node);
            foreach (var target in Validate(node))
                if (visited.Add(target)) pending.Enqueue(target);
        }
        return Task.FromResult(new GraphView(state.Revision, roots, [.. result]));
    }

    public Task<GraphReceipt> CommitAsync(GraphCommit request, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            CheckOpen(request.Schema);
            var observed = CheckReads(request.Reads, request.ScanRevision);
            ArgumentNullException.ThrowIfNull(request.Puts);
            ArgumentNullException.ThrowIfNull(request.Deletes);
            if (request.Puts.Length == 0 && request.Deletes.Length == 0)
                return Task.FromResult(new GraphReceipt(_state.Revision));

            var next = _state.Nodes.ToBuilder();
            var revision = Guid.NewGuid();
            var changed = new HashSet<ObjectKey>();
            foreach (var key in request.Deletes)
            {
                CheckKey(key);
                if (!changed.Add(key)) throw new ArgumentException("Repeated deletion.");
                if (!observed.Contains(key) || !next.Remove(key))
                    throw new ObjectConflictException("Deletion requires an existing, versioned object.");
            }

            var puts = new StoredNode[request.Puts.Length];
            for (int i = 0; i < puts.Length; i++)
            {
                var put = request.Puts[i];
                if (put is null || !changed.Add(put.Key)) throw new ArgumentException("Repeated or invalid update.");
                CheckKey(put.Key);
                if (next.ContainsKey(put.Key) && !observed.Contains(put.Key))
                    throw new ObjectConflictException("An object with this ID already exists. Load it before editing.");
                puts[i] = new StoredNode(put.Key, revision, put.Fields);
                next[put.Key] = puts[i];
            }

            // A delete can orphan a node outside the submitted graph. Test the
            // final set, so a transaction can remove an entire cycle atomically.
            IEnumerable<StoredNode> check = request.Deletes.Length == 0 ? puts : next.Values;
            foreach (var node in check)
            {
                token.ThrowIfCancellationRequested();
                foreach (var target in Validate(node))
                    if (!next.ContainsKey(target))
                        throw new ObjectConflictException("A reference would point to a missing object.");
            }

            var prepared = new State(revision, next.ToImmutable());
            var receipt = Task.FromResult(new GraphReceipt(revision));
            var batch = new GraphBatch(_state.Revision, revision, puts, request.Deletes);
            if (_interval > 0 && _journal?.Pending >= _interval) Compact();
            // No cancellation or fallible graph work after the durable append.
            token.ThrowIfCancellationRequested();
            _journal?.Append(batch);
            _state = prepared;
            return receipt;
        }
    }

    private void Compact() => _journal?.Checkpoint(_state.Revision, _state.Nodes.Values.ToArray());

    public Task<GraphReceipt> CheckpointAsync(GraphCheckpoint request, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            CheckOpen(request.Schema);
            if (_journal is null) throw new InvalidOperationException("Only a file-backed database can checkpoint.");
            Compact();
            return Task.FromResult(new GraphReceipt(_state.Revision));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _journal?.Dispose();
        }
    }
}
