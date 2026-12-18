using System.Linq.Expressions;

namespace RowPipit;

/// <summary>How the provider expects to read records. A null index means a full scan.</summary>
public sealed record ReadPlan(string? Index, bool UsesFallback)
{
    /// <summary>Operations the engine selected, in execution order.</summary>
    public IReadOnlyList<string> Steps { get; init; } = [];

    /// <summary>Returns a human-readable description of the access path.</summary>
    public override string ToString() => UsesFallback ? "LINQ to Objects (snapshot)"
        : Index is null ? "Table scan" : $"Index on {Index}";
}

/// <summary>One execution, including the number of candidates before paging and rows loaded from storage.</summary>
public sealed record QueryPage<T>(T[] Rows, ReadPlan Plan, int Candidates, int Materialized);

/// <summary>Planning and measurement extensions for RowPipit queries.</summary>
public static class QueryExtensions
{
    /// <summary>Examines a query without loading any rows. Captured values may change before execution.</summary>
    public static ReadPlan Explain<T>(this IQueryable<T> query)
        => Provider(query).Explain(query.Expression);

    /// <summary>Executes a query once and returns its rows and actual work counts.</summary>
    public static QueryPage<T> ToArrayWithStats<T>(this IQueryable<T> query)
        => Provider(query).Read<T>(query.Expression);

    private static ITableProvider Provider<T>(IQueryable<T> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.Provider as ITableProvider
            ?? throw new ArgumentException("Use a query from a RowPipit table.", nameof(query));
    }
}

internal interface ITableProvider : IQueryProvider
{
    ReadPlan Explain(Expression expression);
    QueryPage<T> Read<T>(Expression expression);
    (IQueryable Source, int Count) Snapshot();
}
