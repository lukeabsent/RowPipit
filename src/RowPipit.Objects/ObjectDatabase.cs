namespace RowPipit.Objects;

/// <summary>An object database shared by independent optimistic transactions.</summary>
public sealed class ObjectDatabase : IDisposable
{
    private readonly ObjectModel _model;
    private readonly IGraphConnection _connection;
    private bool _disposed;

    internal ObjectDatabase(ObjectModel model, IGraphConnection connection)
    {
        _ = model.Fingerprint;
        _model = model;
        _connection = connection;
    }

    public static ObjectDatabase InMemory(ObjectModel model) => new(model, new GraphStore(model, null, 0));

    /// <summary>Opens one graph file. Zero disables automatic checkpoints.</summary>
    public static ObjectDatabase Open(string path, ObjectModel model, int checkpointInterval = 1_000)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new(model, new GraphStore(model, path, checkpointInterval));
    }

    public ObjectTransaction BeginTransaction()
    {
        EnsureOpen();
        return new ObjectTransaction(this, _model, _connection);
    }

    /// <summary>Inserts a new graph in one transaction. Load existing objects in a transaction to edit them.</summary>
    public async Task SaveAsync(params object[] roots)
    {
        using var transaction = BeginTransaction();
        transaction.Save(roots);
        await transaction.CommitAsync().ConfigureAwait(false);
    }

    public async Task CheckpointAsync(CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        await _connection.CheckpointAsync(new(_model.Fingerprint), cancellationToken).ConfigureAwait(false);
    }

    internal void EnsureOpen() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _connection.Dispose();
    }
}
