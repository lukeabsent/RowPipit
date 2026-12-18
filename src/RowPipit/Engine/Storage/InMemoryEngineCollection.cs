using System.Linq.Expressions;
using RowPipit.Engine.Abstractions;

namespace RowPipit.Engine.Storage;

internal sealed partial class InMemoryEngineCollection<T> : IIndexedEngineCollection
{
    private const string SourceName = "default";
    private readonly object _gate = new();
    private readonly Func<T, object?> _keyAccessor;
    private readonly Dictionary<object, Row> _rows = [];
    private readonly List<Row?> _slots = [];
    private readonly Stack<int> _freeSlots = [];
    private readonly Index[] _indexes;
    private readonly Dictionary<string, Index> _byName;
    private long _nextVersion;

    private sealed record Row(T Value, EngineRowHandle Handle, object[] Keys);

    public InMemoryEngineCollection(EngineCollectionSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (schema.EntityType != typeof(T))
            throw new ArgumentException("Collection schema does not match the row type.", nameof(schema));

        Schema = schema;
        _keyAccessor = CompileMemberAccessor(schema.KeyMemberName);
        var primary = new EngineIndexDescriptor(EngineQuerySpecialPaths.PrimaryKeyOrderedScan,
            EngineIndexKind.Ordered, [schema.KeyMemberName], IsUnique: true, SupportsRange: true);
        _indexes = [new OrderedIndex(primary), .. schema.Indexes.Select(CreateIndex)];
        _byName = _indexes.ToDictionary(index => index.Descriptor.Name, StringComparer.Ordinal);
    }

    public string Name => Schema.Name;
    // Attached only after recovery. Replay uses the same validation and index
    // maintenance as normal writes without logging its own input again.
    internal IWriteAheadLog<T>? Log { get; set; }

    internal IEnumerable<(T Value, object[] Keys)> ExportRows()
    {
        foreach (var row in _slots)
            if (row is not null) yield return (row.Value, row.Keys);
    }

    internal int[] ExportFreeSlots() => _freeSlots.ToArray();

    // Preserve scan order even when a delete precedes the checkpoint and a
    // later WAL insert reuses its slot. The stack is exported top first.
    internal void PrepareSnapshotSlots(int count, int[] free)
    {
        if (free.Length == 0) return;
        int size = checked(count + free.Length);
        var holes = new HashSet<int>(free);
        if (holes.Count != free.Length || free.Any(i => (uint)i >= (uint)size))
            throw new InvalidDataException("Invalid snapshot slot map.");

        for (int i = 0; i < size; i++) _slots.Add(null);
        for (int i = free.Length - 1; i >= 0; i--) _freeSlots.Push(free[i]);
        for (int i = size - 1; i >= 0; i--)
            if (!holes.Contains(i)) _freeSlots.Push(i);
    }

    internal void ValidatePersistedKeys(T entity, object[] keys)
    {
        if (!Equals(keys[0], _keyAccessor(entity)))
            throw new InvalidOperationException("The primary key did not survive JSON serialization.");
        for (int i = 1; i < keys.Length; i++)
            if (!Equals(keys[i], _indexes[i].ReadKey(entity)))
                throw new InvalidOperationException("An index key did not survive JSON serialization.");
    }

    internal int Count { get { lock (_gate) return _rows.Count; } }
    public Type EntityType => typeof(T);
    public EngineCollectionSchema Schema { get; }

    public EngineCollectionStatistics GetStatistics()
    {
        lock (_gate)
        {
            return new EngineCollectionStatistics(_rows.Count,
                [new EngineSourceStatistics(SourceName, _rows.Count)],
                _indexes.Skip(1).Select(index => index.GetStatistics()).ToArray());
        }
    }

    public IReadOnlyCollection<string> GetSourceNames() => [SourceName];

    public bool TryGet(object key, out T entity)
    {
        lock (_gate)
        {
            if (_rows.TryGetValue(key, out var row))
            {
                entity = row.Value;
                return true;
            }

            entity = default!;
            return false;
        }
    }

    public bool TryGetHandle(object key, out EngineRowHandle handle)
    {
        lock (_gate)
        {
            if (_rows.TryGetValue(key, out var row))
            {
                handle = row.Handle;
                return true;
            }

            handle = default;
            return false;
        }
    }

    public ValueTask InsertAsync(T entity, CancellationToken cancellationToken = default)
        => WriteAsync(entity, allowOverwrite: false, cancellationToken);

    public ValueTask UpsertAsync(T entity, CancellationToken cancellationToken = default)
        => WriteAsync(entity, allowOverwrite: true, cancellationToken);

    public async ValueTask InsertRangeAsync(IEnumerable<T> entities, CancellationToken cancellationToken = default)
    {
        foreach (var entity in entities)
            await InsertAsync(entity, cancellationToken);
    }

    public async ValueTask UpsertRangeAsync(IEnumerable<T> entities, CancellationToken cancellationToken = default)
    {
        foreach (var entity in entities)
            await UpsertAsync(entity, cancellationToken);
    }

    private ValueTask WriteAsync(T entity, bool allowOverwrite, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(entity);
        var key = _keyAccessor(entity) ?? throw new ArgumentException("Primary keys cannot be null.", nameof(entity));

        // Evaluate each getter once. Store the keys so removal never calls user code.
        var keys = new object[_indexes.Length];
        keys[0] = key;
        for (var i = 1; i < _indexes.Length; i++)
            keys[i] = _indexes[i].ReadKey(entity);

        lock (_gate)
        {
            _rows.TryGetValue(key, out var previous);
            if (previous is not null && !allowOverwrite)
                throw new EngineMutationConflictException($"Collection '{Name}' already contains key '{key}'.");

            // Validate every constraint under the write lock before touching any live index.
            for (var i = 1; i < _indexes.Length; i++)
            {
                var index = _indexes[i];
                if (index.Descriptor.IsUnique && index.HasOtherOwner(keys[i], previous?.Handle))
                    throw new EngineMutationConflictException($"Duplicate key for unique index '{index.Descriptor.Name}'.");
            }

            Log?.Append(allowOverwrite ? MutationKind.Upsert : MutationKind.Insert, keys, entity);

            var slot = previous?.Handle.SlotIndex ?? (_freeSlots.Count == 0 ? _slots.Count : _freeSlots.Pop());
            var handle = new EngineRowHandle(SourceName, slot, ++_nextVersion);
            var row = new Row(entity, handle, keys);

            if (previous is not null)
                RemoveFromIndexes(previous);

            for (var i = 0; i < _indexes.Length; i++)
                _indexes[i].Add(keys[i], key, handle);

            if (slot == _slots.Count)
                _slots.Add(row);
            else
                _slots[slot] = row;

            _rows[key] = row;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> DeleteAsync(object key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_rows.TryGetValue(key, out var row))
                return ValueTask.FromResult(false);

            Log?.Append(MutationKind.Delete, row.Keys, default);
            RemoveFromIndexes(row);
            _rows.Remove(key);
            _slots[row.Handle.SlotIndex] = null;
            _freeSlots.Push(row.Handle.SlotIndex);
            return ValueTask.FromResult(true);
        }
    }

    private void RemoveFromIndexes(Row row)
    {
        for (var i = 0; i < _indexes.Length; i++)
            _indexes[i].Remove(row.Keys[i], row.Keys[0], row.Handle);
    }

    private T Read(EngineRowHandle handle)
    {
        if ((uint)handle.SlotIndex >= (uint)_slots.Count ||
            _slots[handle.SlotIndex] is not { } row || row.Handle != handle)
            throw new InvalidOperationException("The row handle is stale.");

        return row.Value;
    }

    public object? Materialize(EngineRowHandle handle)
    {
        lock (_gate)
            return Read(handle);
    }

    public IQueryable<T> FromHandles(IReadOnlyList<EngineRowHandle> handles)
    {
        lock (_gate)
            return handles.Select(Read).ToArray().AsQueryable();
    }

    public IQueryable<T> AsQueryable(IReadOnlyCollection<string>? sourceNames = null)
    {
        lock (_gate)
            return _slots.OfType<Row>().Select(row => row.Value).ToArray().AsQueryable();
    }

    public IReadOnlyList<EngineRowHandle> SnapshotHandles(IReadOnlyCollection<string>? sourceNames = null)
    {
        lock (_gate)
            return _slots.OfType<Row>().Select(row => row.Handle).ToArray();
    }

    public IQueryable<T> Seek(string indexName, object? value, IReadOnlyCollection<string>? sourceNames = null)
    {
        lock (_gate)
            return FromHandles(SeekHandles(indexName, value, sourceNames));
    }

    public IReadOnlyList<EngineRowHandle> SeekHandles(string indexName, object? value, IReadOnlyCollection<string>? sourceNames = null)
    {
        lock (_gate)
            return _byName[indexName].Seek(value);
    }

    public IQueryable<T> ScanRange(string indexName, object? lowerBound = null, bool lowerInclusive = true,
        object? upperBound = null, bool upperInclusive = true, IReadOnlyCollection<string>? sourceNames = null)
    {
        lock (_gate)
            return FromHandles(ScanRangeHandles(indexName, lowerBound, lowerInclusive, upperBound, upperInclusive, sourceNames));
    }

    public IReadOnlyList<EngineRowHandle> ScanRangeHandles(string indexName, object? lowerBound = null,
        bool lowerInclusive = true, object? upperBound = null, bool upperInclusive = true,
        IReadOnlyCollection<string>? sourceNames = null)
        => ScanRangeWindowHandles(indexName, lowerBound, lowerInclusive, upperBound, upperInclusive, sourceNames: sourceNames).Handles;

    public EngineHandleWindow ScanRangeWindowHandles(string indexName, object? lowerBound = null,
        bool lowerInclusive = true, object? upperBound = null, bool upperInclusive = true,
        int skipCount = 0, int? takeCount = null, bool descending = false, IReadOnlyCollection<string>? sourceNames = null)
    {
        lock (_gate)
        {
            if (_byName[indexName] is not OrderedIndex index)
                throw new NotSupportedException($"Index '{indexName}' does not support ranges.");

            return index.Window(lowerBound, lowerInclusive, upperBound, upperInclusive, skipCount, takeCount, descending);
        }
    }

    public bool TryAggregateRangeOnIndex(string indexName, object? lowerBound, bool lowerInclusive,
        object? upperBound, bool upperInclusive, QueryTerminalOperationKind aggregateKind, Type elementType,
        IReadOnlyCollection<string>? sourceNames, out EngineIndexAggregationResult result)
    {
        lock (_gate)
        {
            result = default!;
            return _byName[indexName] is OrderedIndex index &&
                index.TryAggregateRange(lowerBound, lowerInclusive, upperBound, upperInclusive, aggregateKind, elementType, out result);
        }
    }

    IQueryable IIndexedEngineCollection.AsQueryable(IReadOnlyCollection<string>? sourceNames) => AsQueryable(sourceNames);
    IQueryable IIndexedEngineCollection.FromHandles(IReadOnlyList<EngineRowHandle> handles) => FromHandles(handles);
    IQueryable IIndexedEngineCollection.Seek(string name, object? value, IReadOnlyCollection<string>? sources) => Seek(name, value, sources);
    IQueryable IIndexedEngineCollection.ScanRange(string name, object? lower, bool lowerInclusive, object? upper,
        bool upperInclusive, IReadOnlyCollection<string>? sources) => ScanRange(name, lower, lowerInclusive, upper, upperInclusive, sources);

    private static Func<T, object?> CompileMemberAccessor(string member)
    {
        var row = Expression.Parameter(typeof(T), "row");
        var value = Expression.Convert(Expression.PropertyOrField(row, member), typeof(object));
        return Expression.Lambda<Func<T, object?>>(value, row).Compile();
    }
}
