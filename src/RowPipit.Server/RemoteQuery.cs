using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using RowPipit.Protocol;

namespace RowPipit.Server;

internal static class RemoteQuery
{
    // Build a small, closed set of LINQ expressions. Never resolve types or methods from network input.
    public static object Execute<T>(IQueryable<T> source, QueryRequest query, int maxPageSize) where T : class
    {
        if (query.Filters is null or { Length: > 8 } || query.Skip < 0 || query.Take < 0 ||
            query.Terminal is not ("rows" or "count" or "any") || query.Descending && query.OrderBy is null)
            throw BadQuery();

        PropertyInfo Resolve(string name)
        {
            foreach (var field in Wire.Json.GetTypeInfo(typeof(T)).Properties)
                if (field.Get is not null && field.AttributeProvider is PropertyInfo { GetMethod.IsPublic: true } p &&
                    p.Name == name && Wire.IsScalar(p.PropertyType))
                    return p;
            throw BadQuery();
        }

        var row = Expression.Parameter(typeof(T), "row");
        Expression? predicate = null;
        foreach (var filter in query.Filters)
        {
            if (filter is null) throw BadQuery();
            var left = Expression.Property(row, Resolve(filter.Property));
            var right = Expression.Constant(filter.Value.Deserialize(left.Type, Wire.Json), left.Type);
            var op = filter.Operator switch
            {
                "Equal" => ExpressionType.Equal,
                "NotEqual" => ExpressionType.NotEqual,
                "GreaterThan" => ExpressionType.GreaterThan,
                "GreaterThanOrEqual" => ExpressionType.GreaterThanOrEqual,
                "LessThan" => ExpressionType.LessThan,
                "LessThanOrEqual" => ExpressionType.LessThanOrEqual,
                _ => throw BadQuery()
            };
            if (op is not (ExpressionType.Equal or ExpressionType.NotEqual) &&
                (left.Type == typeof(string) || left.Type == typeof(bool) || left.Type == typeof(Guid)))
                throw BadQuery();
            var comparison = Expression.MakeBinary(op, left, right);
            predicate = predicate is null ? comparison : Expression.AndAlso(predicate, comparison);
        }
        if (predicate is not null) source = source.Where(Expression.Lambda<Func<T, bool>>(predicate, row));
        if (query.OrderBy is not null)
        {
            var property = Expression.Property(row, Resolve(query.OrderBy));
            var method = query.Descending ? nameof(Queryable.OrderByDescending) : nameof(Queryable.OrderBy);
            var call = Expression.Call(typeof(Queryable), method, [typeof(T), property.Type],
                source.Expression, Expression.Quote(Expression.Lambda(property, row)));
            source = source.Provider.CreateQuery<T>(call);
        }
        if (query.Skip > 0) source = source.Skip(query.Skip);
        var selected = query.Select is null ? null : Resolve(query.Select);
        if (query.Take is int take) source = source.Take(take);
        if (query.Terminal == "count") return source.Count();
        if (query.Terminal == "any") return source.Any();

        if (query.Take > maxPageSize) throw PageLimit(maxPageSize);
        if (query.Take is null) source = source.Take(maxPageSize + 1);
        var page = source.ToArrayWithStats();
        if (page.Rows.Length > maxPageSize) throw PageLimit(maxPageSize);
        return new
        {
            Rows = selected is null ? (object)page.Rows : page.Rows.Select(x => selected.GetValue(x)).ToArray(),
            page.Plan.Index, page.Plan.UsesFallback, page.Candidates, page.Materialized
        };
    }

    private static RequestError BadQuery() => new(400, "invalid_query", "Unsupported query or property.");
    private static RequestError PageLimit(int limit) =>
        new(422, "page_limit", $"Select a page of at most {limit} rows using Skip and Take.");
}
