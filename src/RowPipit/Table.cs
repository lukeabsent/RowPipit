using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using RowPipit.Engine.Abstractions;
using RowPipit.Engine.Storage;

namespace RowPipit;

/// <summary>Recovery work performed by the most recent open of a persistent table.</summary>
public sealed record RecoveryInfo(long CheckpointSequence, long ReplayedWrites, long TruncatedBytes);

/// <summary>A keyed collection of immutable records. Replace rows instead of editing them in place.</summary>
public sealed class Table<TRow, TKey> : IDisposable where TRow : class where TKey : notnull
{
    private readonly Lock _gate = new();
    private readonly InMemoryEngineCollection<TRow> _rows;
    private readonly TableQuery<TRow> _query;

    private JsonFilePersistence<TRow, TKey>? _file;
    private bool _disposed;
    private bool _writing;

    /// <summary>Opens or creates one persistent table. Dispose it to release the exclusive file lease.</summary>
    /// <param name="path">Path to a local table file, including its name.</param>
    /// <param name="key">Stable primary key property.</param>
    /// <param name="configure">Index definitions, which must match on reopen.</param>
    /// <param name="checkpointInterval">Checkpoint before the next write after this many mutations. Zero disables automatic checkpoints.</param>
    public static Table<TRow, TKey> Open(string path, Expression<Func<TRow, TKey>> key,
        Action<IndexBuilder<TRow>>? configure = null, int checkpointInterval = 10_000)
    {
        var table = new Table<TRow, TKey>(key, configure);
        table._file = new JsonFilePersistence<TRow, TKey>(path, table._rows, checkpointInterval);
        return table;
    }

    /// <summary>Recovery statistics at open, or null for an in-memory table.</summary>
    public RecoveryInfo? Recovery => _file?.Recovery;

    /// <summary>Defines the primary key and any additional single-property indexes before loading data.</summary>
    public Table(Expression<Func<TRow, TKey>> key, Action<IndexBuilder<TRow>>? configure = null)
    {
        var keyProperty = IndexBuilder<TRow>.Property(key);
        var indexes = new IndexBuilder<TRow>(keyProperty.Name);
        configure?.Invoke(indexes);

        var schema = new EngineCollectionSchema(typeof(TRow).Name, typeof(TRow), keyProperty.Name,
            indexes.Descriptors.ToArray());
        _rows = new InMemoryEngineCollection<TRow>(schema);
        _query = new TableQuery<TRow>(new TableProvider<TRow>(_rows, _gate, EnsureOpen));
    }

    /// <summary>Gets the number of live rows.</summary>
    public int Count { get { lock (_gate) { EnsureOpen(); return _rows.Count; } } }

    /// <summary>Returns a deferred LINQ query. Each enumeration reads the table again.</summary>
    public IQueryable<TRow> Query()
    {
        lock (_gate)
        {
            EnsureOpen();
            return _query;
        }
    }

    /// <summary>Adds a row. A duplicate primary or unique key throws <see cref="InvalidOperationException"/>.</summary>
    public void Insert(TRow row) => Write(row, overwrite: false);

    /// <summary>Inserts a new row or replaces the row with the same primary key.</summary>
    public void Upsert(TRow row) => Write(row, overwrite: true);

    private void Write(TRow row, bool overwrite)
    {
        lock (_gate)
        {
            EnsureOpen();
            _writing = true;
            try
            {
                var write = overwrite ? _rows.UpsertAsync(row) : _rows.InsertAsync(row);
                write.GetAwaiter().GetResult();
                _file?.MarkApplied();
            }
            finally { _writing = false; }
        }
    }

    /// <summary>Removes the row if present and reports whether the table changed.</summary>
    public bool Delete(TKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            EnsureOpen();
            _writing = true;
            try
            {
                bool deleted = _rows.DeleteAsync(key).GetAwaiter().GetResult();
                _file?.MarkApplied();
                return deleted;
            }
            finally { _writing = false; }
        }
    }

    /// <summary>Looks up an immutable record by its primary key.</summary>
    public bool TryGet(TKey key, [NotNullWhen(true)] out TRow? row)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            EnsureOpen();
            return _rows.TryGet(key, out row);
        }
    }

    /// <summary>Replaces the persistent table's log with a compact snapshot of the current rows.</summary>
    public void Checkpoint()
    {
        lock (_gate)
        {
            EnsureOpen();
            if (_file is null)
                throw new InvalidOperationException("Only a persistent table can be checkpointed.");
            _writing = true;
            try { _file.Checkpoint(); }
            finally { _writing = false; }
        }
    }

    internal long? VersionOf(TKey key)
    {
        lock (_gate)
        {
            EnsureOpen();
            return _rows.TryGetHandle(key, out var handle) ? handle.Version : null;
        }
    }

    private void EnsureOpen()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_writing) throw new InvalidOperationException("Reentrant table access during a write is unsupported.");
        _file?.EnsureHealthy();
    }

    /// <summary>Releases the table and its file lease. Successful writes are already logged.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_writing) throw new InvalidOperationException("Cannot dispose during a write.");
            _disposed = true;
            _file?.Dispose();
        }
    }
}

/// <summary>Declares indexes for direct, non-null scalar properties on immutable records.</summary>
public sealed class IndexBuilder<TRow> where TRow : class
{
    private readonly string _primary;
    internal List<EngineIndexDescriptor> Descriptors { get; } = [];

    internal IndexBuilder(string primary) => _primary = primary;

    /// <summary>Adds a hash index for equality lookups. Set unique to reject repeated values.</summary>
    public IndexBuilder<TRow> Hash<T>(Expression<Func<TRow, T>> property, bool unique = false)
        => Add(property, EngineIndexKind.Hash, unique);

    /// <summary>Adds an ordered index for equality and range filters. Set unique to reject repeated values.</summary>
    public IndexBuilder<TRow> Ordered<T>(Expression<Func<TRow, T>> property, bool unique = false)
        => Add(property, EngineIndexKind.Ordered, unique);

    private IndexBuilder<TRow> Add<T>(Expression<Func<TRow, T>> property, EngineIndexKind kind, bool unique)
    {
        var member = Property(property);
        if (_primary == member.Name || Descriptors.Any(x => x.Name == member.Name))
            throw new ArgumentException($"Property '{member.Name}' already has an index.", nameof(property));

        Descriptors.Add(new(member.Name, kind, [member.Name], unique, kind == EngineIndexKind.Ordered));
        return this;
    }

    internal static PropertyInfo Property<T>(Expression<Func<TRow, T>> property)
    {
        ArgumentNullException.ThrowIfNull(property);
        if (property.Body is not MemberExpression { Member: PropertyInfo info } member
            || member.Expression != property.Parameters[0] || info.GetMethod?.IsPublic != true
            || info.PropertyType != typeof(T))
            throw new ArgumentException("Select a single public property directly on the row.", nameof(property));

        var type = typeof(T);
        if (type != typeof(int) && type != typeof(long) && type != typeof(string)
            && type != typeof(Guid) && type != typeof(decimal) && type != typeof(DateTime)
            && type != typeof(DateTimeOffset) && type != typeof(DateOnly) && type != typeof(TimeOnly))
            throw new ArgumentException($"Unsupported index type '{type.Name}'.", nameof(property));

        return info;
    }
}
