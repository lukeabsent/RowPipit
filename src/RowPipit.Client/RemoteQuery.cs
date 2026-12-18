using System.Collections;
using System.Linq.Expressions;
using RowPipit.Protocol;

namespace RowPipit.Client;

/// <summary>The rows returned by one query and its server-side execution diagnostics.</summary>
public sealed record RemotePage<T>(T[] Rows, string? Index, bool UsesFallback, int Candidates, int Materialized);

/// <summary>Executes a query on the server without synchronous enumeration.</summary>
public static class RemoteQueryExtensions
{
    public static Task<RemotePage<T>> ToPageAsync<T>(this IQueryable<T> query,
        CancellationToken cancellationToken = default)
        => ExecuteAsync<T, RemotePage<T>>(query, "rows", cancellationToken);

    public static async Task<T[]> ToArrayAsync<T>(this IQueryable<T> query,
        CancellationToken cancellationToken = default)
        => (await query.ToPageAsync(cancellationToken).ConfigureAwait(false)).Rows;

    public static async Task<List<T>> ToListAsync<T>(this IQueryable<T> query,
        CancellationToken cancellationToken = default)
        => (await query.ToArrayAsync(cancellationToken).ConfigureAwait(false)).ToList();

    public static Task<int> CountAsync<T>(this IQueryable<T> query, CancellationToken cancellationToken = default)
        => ExecuteAsync<T, int>(query, "count", cancellationToken);

    public static Task<bool> AnyAsync<T>(this IQueryable<T> query, CancellationToken cancellationToken = default)
        => ExecuteAsync<T, bool>(query, "any", cancellationToken);

    private static Task<TResult> ExecuteAsync<T, TResult>(IQueryable<T> query, string terminal,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Provider is not RemoteQueryProvider provider)
            throw new NotSupportedException("Start the query with a RowPipit client table.");
        return provider.ExecuteAsync<TResult>(query.Expression, terminal, cancellationToken);
    }
}

internal sealed class RemoteQuery<T>(IQueryProvider provider, Expression expression) : IOrderedQueryable<T>
{
    public Type ElementType => typeof(T);
    public Expression Expression { get; } = expression;
    public IQueryProvider Provider { get; } = provider;
    public IEnumerator<T> GetEnumerator() => throw RemoteQueryProvider.AsyncOnly();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed class RemoteQueryProvider(RowPipitClient client, string path) : IQueryProvider
{
    internal static NotSupportedException AsyncOnly() =>
        new("RowPipit queries are asynchronous. Use ToListAsync, ToArrayAsync, ToPageAsync, CountAsync or AnyAsync.");

    public object? Execute(Expression expression) => throw AsyncOnly();
    public TResult Execute<TResult>(Expression expression) => throw AsyncOnly();

    public IQueryable<TElement> CreateQuery<TElement>(Expression expression)
        => new RemoteQuery<TElement>(this, expression);

    public IQueryable CreateQuery(Expression expression)
    {
        var type = expression.Type;
        if (!type.IsGenericType || (type.GetGenericTypeDefinition() != typeof(IQueryable<>) &&
            type.GetGenericTypeDefinition() != typeof(IOrderedQueryable<>)))
            throw new NotSupportedException("Expected an IQueryable<T> expression.");
        var queryType = typeof(RemoteQuery<>).MakeGenericType(type.GenericTypeArguments[0]);
        return (IQueryable)Activator.CreateInstance(queryType, this, expression)!;
    }

    internal async Task<TResult> ExecuteAsync<TResult>(Expression expression, string terminal,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = QueryCapture.Capture(this, expression, terminal);
        return await client.SendAsync<TResult>(path + "query", request, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("Missing query response.");
    }
}
