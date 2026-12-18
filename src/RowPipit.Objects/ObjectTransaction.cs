namespace RowPipit.Objects;

/// <summary>A single-use transaction and identity map. Await each operation before starting the next.</summary>
public sealed class ObjectTransaction : IDisposable
{
    private readonly ObjectDatabase _database;
    private readonly ObjectModel _model;
    private readonly IGraphConnection _connection;
    private readonly Dictionary<ObjectKey, object> _loaded = [];
    private readonly Dictionary<object, ObjectKey> _keys = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ObjectKey, Guid?> _reads = [];
    private readonly HashSet<ObjectKey> _deletes = [];
    private readonly List<object> _roots = [];
    private Guid? _scanRevision;
    private bool _completed;
    private int _busy;

    internal ObjectTransaction(ObjectDatabase database, ObjectModel model, IGraphConnection connection)
        => (_database, _model, _connection) = (database, model, connection);

    private void Enter()
    {
        _database.EnsureOpen();
        if (Interlocked.Exchange(ref _busy, 1) != 0)
            throw new InvalidOperationException("Await the previous transaction operation first.");
        if (_completed)
        {
            Leave();
            throw new InvalidOperationException("The transaction has ended.");
        }
    }

    private void Leave() => Volatile.Write(ref _busy, 0);

    /// <summary>Stage the roots and their reachable objects. Values are captured at commit.</summary>
    public void Save(params object[] roots)
    {
        Enter();
        try
        {
            ArgumentNullException.ThrowIfNull(roots);
            foreach (var root in roots)
            {
                ArgumentNullException.ThrowIfNull(root);
                _model.Resolve(root.GetType());
            }
            _roots.AddRange(roots);
        }
        finally { Leave(); }
    }

    /// <summary>Delete an object loaded by this transaction. Remove incoming links explicitly.</summary>
    public void Delete(object entity)
    {
        Enter();
        try
        {
            ArgumentNullException.ThrowIfNull(entity);
            if (!_keys.TryGetValue(entity, out var key) || !_loaded.TryGetValue(key, out var loaded) ||
                !ReferenceEquals(loaded, entity))
                throw new InvalidOperationException("Load the object in this transaction before deleting it.");
            _deletes.Add(key);
        }
        finally { Leave(); }
    }

    public async Task<T?> GetAsync<T>(long id, CancellationToken cancellationToken = default) where T : class
        => (await ReadAsync<T>(id, cancellationToken).ConfigureAwait(false)).SingleOrDefault();

    /// <summary>Load every root of this type in ID order and its reachable graph.</summary>
    public Task<IReadOnlyList<T>> AllAsync<T>(CancellationToken cancellationToken = default) where T : class
        => ReadAsync<T>(null, cancellationToken);

    private Observation[] Reads(Dictionary<ObjectKey, object>? writes = null)
    {
        // After a scan, its revision already protects every object from a
        // concurrent change. Only edits and deletes need individual proofs.
        if (_scanRevision is not null && writes is null) return [];
        return _reads.Where(x => _scanRevision is null || _deletes.Contains(x.Key) || writes!.ContainsKey(x.Key))
            .Select(x => new Observation(x.Key, x.Value)).ToArray();
    }

    private async Task<IReadOnlyList<T>> ReadAsync<T>(long? id, CancellationToken token) where T : class
    {
        Enter();
        try
        {
            token.ThrowIfCancellationRequested();
            var shape = _model.Resolve(typeof(T));
            if (id < 1 || id > shape.MaxId) throw new ArgumentOutOfRangeException(nameof(id));
            var staged = Collect(token, encode: false).Instances;
            if (id.HasValue)
            {
                var key = new ObjectKey(shape.Name, id.Value);
                if (_deletes.Contains(key)) return [];
                if (staged.TryGetValue(key, out var pending)) return [(T)pending];
                if (_loaded.TryGetValue(key, out var existing)) return [(T)existing];
                if (_reads.ContainsKey(key)) return [];
            }

            var view = await _connection.ReadAsync(new(_model.Fingerprint, shape.Name, id, Reads(), _scanRevision),
                token).ConfigureAwait(false);
            if (id is null) _scanRevision = view.Revision;
            else if (view.Roots.Length == 0) _reads.Add(new ObjectKey(shape.Name, id.Value), null);

            // Allocate every node before wiring any edges. Existing instances keep local edits.
            var fresh = new List<StoredNode>();
            foreach (var node in view.Nodes)
            {
                if (_loaded.ContainsKey(node.Key)) continue;
                if (staged.ContainsKey(node.Key)) throw Duplicate();
                var instance = _model.Resolve(node.Key.Type).Create(node.Key.Id);
                _loaded.Add(node.Key, instance);
                _keys.Add(instance, node.Key);
                _reads.Add(node.Key, node.Version);
                fresh.Add(node);
            }
            foreach (var node in fresh)
                _model.Resolve(node.Key.Type).Fill(_loaded[node.Key], node.Fields, key => _loaded[key]);

            foreach (var node in fresh)
                if (_model.Resolve(node.Key.Type).GetId(_loaded[node.Key]) != node.Key.Id)
                    throw new InvalidOperationException("A setter changed the ID while restoring the graph.");

            var result = view.Roots.Where(k => !_deletes.Contains(k)).ToDictionary(k => k, k => _loaded[k]);
            if (id is null)
                foreach (var (key, instance) in staged)
                    if (key.Type == shape.Name) result[key] = instance;
            return result.OrderBy(x => x.Key.Id).Select(x => (T)x.Value).ToArray();
        }
        catch
        {
            _completed = true;
            throw;
        }
        finally { Leave(); }
    }

    private static ObjectConflictException Duplicate() => new("Two different objects have the same type and ID.");

    private (Dictionary<ObjectKey, object> Instances, ProposedNode[] Puts) Collect(CancellationToken token, bool encode)
    {
        var instances = new Dictionary<ObjectKey, object>();
        var pending = new Queue<ObjectKey>();
        var changes = new List<ProposedNode>();

        ObjectKey Track(object instance)
        {
            var shape = _model.Resolve(instance.GetType());
            long id = shape.GetId(instance);
            if (id == 0 && !_keys.ContainsKey(instance))
            {
                // Generate before following references so a cycle can use its own ID.
                do { id = Random.Shared.NextInt64(1, shape.MaxId); }
                while (instances.ContainsKey(new(shape.Name, id)) || _reads.ContainsKey(new(shape.Name, id)));
                shape.SetId(instance, id);
            }
            var key = new ObjectKey(shape.Name, id);
            if (_keys.TryGetValue(instance, out var original) && original != key)
                throw new InvalidOperationException("The ID of a tracked object cannot change.");
            _keys[instance] = key;
            if (_deletes.Contains(key)) throw new ObjectConflictException("A saved object is marked for deletion.");
            if (_loaded.TryGetValue(key, out var loaded) && !ReferenceEquals(loaded, instance)) throw Duplicate();
            if (instances.TryAdd(key, instance)) pending.Enqueue(key);
            else if (!ReferenceEquals(instances[key], instance)) throw Duplicate();
            return key;
        }

        foreach (var root in _roots) Track(root);
        while (pending.TryDequeue(out var key))
        {
            token.ThrowIfCancellationRequested();
            var shape = _model.Resolve(key.Type);
            if (encode) changes.Add(new(key, shape.Encode(instances[key], Track)));
            else shape.VisitReferences(instances[key], Track);
        }
        foreach (var (key, instance) in instances)
            if (_model.Resolve(key.Type).GetId(instance) != key.Id)
                throw new InvalidOperationException("A getter changed an ID while saving the graph.");
        return (instances, [.. changes]);
    }

    /// <summary>Validate the entire read set and atomically publish all staged changes, or throw.</summary>
    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        Enter();
        try
        {
            _completed = true;
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var (key, instance) in _loaded)
                if (_model.Resolve(key.Type).GetId(instance) != key.Id)
                    throw new InvalidOperationException("The ID of a tracked object cannot change.");
            var changes = Collect(cancellationToken, encode: true);
            await _connection.CommitAsync(new(_model.Fingerprint, Reads(changes.Instances), _scanRevision, changes.Puts,
                [.. _deletes]), cancellationToken).ConfigureAwait(false);
        }
        finally { Leave(); }
    }

    /// <summary>End the transaction without writing. Caller-owned CLR objects keep any local edits.</summary>
    public void Rollback()
    {
        Enter();
        _completed = true;
        Leave();
    }

    public void Dispose() => _completed = true;
}
