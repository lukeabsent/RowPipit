using System.Collections;
using System.Linq.Expressions;
using RowPipit.Protocol;

namespace RowPipit.Client;

/// <summary>Supply Version to a later write to prevent overwriting an intervening change.</summary>
public sealed record VersionedRow<T>(T Row, string Version);

/// <summary>A remote LINQ query root with explicit asynchronous single-row operations.</summary>
public sealed class RemoteTable<T> : IQueryable<T> where T : class
{
    private readonly RowPipitClient _client;
    private readonly string _path;

    internal RemoteTable(RowPipitClient client, string path)
    {
        _client = client;
        _path = path;
        Provider = new RemoteQueryProvider(client, path);
        Expression = Expression.Constant(this);
    }

    public Type ElementType => typeof(T);
    public Expression Expression { get; }
    public IQueryProvider Provider { get; }
    public IEnumerator<T> GetEnumerator() => throw RemoteQueryProvider.AsyncOnly();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public async Task<T?> GetAsync<TKey>(TKey key, CancellationToken cancellationToken = default)
        => (await GetVersionedAsync(key, cancellationToken).ConfigureAwait(false))?.Row;

    public Task<VersionedRow<T>?> GetVersionedAsync<TKey>(TKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _client.SendAsync<VersionedRow<T>>(_path + "get", new { key }, cancellationToken);
    }

    public Task<string> InsertAsync(T row, CancellationToken cancellationToken = default)
        => WriteAsync("insert", row, null, cancellationToken);

    public Task<string> UpsertAsync(T row, string? expectedVersion = null,
        CancellationToken cancellationToken = default)
        => WriteAsync("upsert", row, expectedVersion, cancellationToken);

    private async Task<string> WriteAsync(string operation, T row, string? expectedVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        var result = await MutateAsync(operation, new { row, expectedVersion }, cancellationToken).ConfigureAwait(false);
        return result.Version ?? throw new InvalidDataException("Missing row version in the write response.");
    }

    public async Task<bool> DeleteAsync<TKey>(TKey key, string? expectedVersion = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var result = await MutateAsync("delete", new { key, expectedVersion }, cancellationToken).ConfigureAwait(false);
        return result.Affected;
    }

    public Task CheckpointAsync(CancellationToken cancellationToken = default)
        => MutateAsync("checkpoint", new { }, cancellationToken);

    private async Task<MutationResponse> MutateAsync(string operation, object body, CancellationToken cancellationToken)
        => await _client.SendAsync<MutationResponse>(_path + operation, body, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("Missing mutation response.");
}
