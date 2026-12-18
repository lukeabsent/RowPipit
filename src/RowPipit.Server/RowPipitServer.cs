using System.Linq.Expressions;
using System.Text.Json;
using RowPipit.Protocol;
using RowPipit.Objects;

namespace RowPipit.Server;

/// <summary>Configures the tables of a standalone RowPipit host at startup.</summary>
public interface IRowPipitStartup
{
    void Configure(RowPipitServer server);
}

/// <summary>Owns the open files shared by all client sessions. Register before mapping endpoints.</summary>
public sealed class RowPipitServer : IDisposable
{
    private readonly string _directory;
    private readonly Dictionary<string, IRemoteDataset> _tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IRemoteDataset> _objects = new(StringComparer.OrdinalIgnoreCase);
    private bool _mapped;
    private bool _disposed;

    public RowPipitServer(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
    }

    public void Table<TRow, TKey>(string name, Expression<Func<TRow, TKey>> key,
        Action<IndexBuilder<TRow>>? configure = null, int checkpointInterval = 10_000)
        where TRow : class where TKey : notnull
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_mapped) throw new InvalidOperationException("Register tables before mapping endpoints.");
        Wire.ValidateName(name);
        if (_tables.ContainsKey(name)) throw new ArgumentException("Table already registered.", nameof(name));
        var path = Path.Combine(_directory, $"table-{name.ToLowerInvariant()}.rp");
        var accessor = key.Compile();
        var table = RowPipit.Table<TRow, TKey>.Open(path, key, configure, checkpointInterval);
        _tables.Add(name, new RemoteDataset<TRow, TKey>(table, accessor));
    }

    /// <summary>Open an independent graph file for one model and transaction boundary.</summary>
    public void Objects(string name, ObjectModel model, int checkpointInterval = 1_000)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_mapped) throw new InvalidOperationException("Register object databases before mapping endpoints.");
        Wire.ValidateName(name);
        if (_objects.ContainsKey(name)) throw new ArgumentException("Object database already registered.", nameof(name));
        var path = Path.Combine(_directory, $"objects-{name.ToLowerInvariant()}.rp");
        _objects.Add(name, new RemoteGraph(new GraphStore(model, path, checkpointInterval)));
    }

    internal void Seal()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_tables.Count == 0 && _objects.Count == 0) throw new InvalidOperationException("Register a table or object database.");
        _mapped = true;
    }

    internal IRemoteDataset Resolve(string name, bool objects)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (objects)
            return _objects.TryGetValue(name, out var graph) ? graph
                : throw new RequestError(404, "database_not_found", "Unknown object database.");
        return _tables.TryGetValue(name, out var dataset) ? dataset
            : throw new RequestError(404, "table_not_found", "Unknown table.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        List<Exception>? failures = null;
        foreach (var table in _tables.Values.Concat(_objects.Values))
        {
            try { table.Dispose(); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        if (failures is not null) throw new AggregateException(failures);
    }
}

internal sealed class RequestError(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

internal interface IRemoteDataset : IDisposable
{
    ValueTask<object?> ExecuteAsync(string operation, JsonElement request, int maxPageSize, CancellationToken token);
}
