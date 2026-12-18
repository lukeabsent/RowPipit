using System.Linq.Expressions;
using System.Reflection;
using RowPipit.Engine.Abstractions;

namespace RowPipit.Engine.Querying;

internal sealed class SystemExpressionQueryExecutor
{
    public bool TryExecute(Type entityType, Expression expression, IIndexedEngineCollection collection,
        QueryPlan plan, out EngineQueryExecutionResult result)
    {
        result = null!;
        if (entityType != collection.EntityType || plan.Analysis.EntityType != entityType)
            return false;

        var shape = plan.Analysis.ExecutionShape;
        var candidates = EngineAccessPathResolver.Resolve(collection, plan, out var windowed);
        var handles = candidates.Handles;
        var skip = windowed ? 0 : Math.Min(handles.Count, shape.SkipCount);
        var length = windowed ? handles.Count : Math.Min(handles.Count - skip, shape.TakeCount ?? int.MaxValue);
        var materialized = 0;
        var returned = 0;
        var sortedMatches = false;
        object value;
        switch (shape.TerminalOperation)
        {
            case QueryTerminalOperationKind.Count:
                value = length;
                break;
            case QueryTerminalOperationKind.LongCount:
                value = (long)length;
                break;
            case QueryTerminalOperationKind.Any:
                value = length != 0;
                break;
            case QueryTerminalOperationKind.None:
                var selector = plan.Analysis.ProjectedMembers.Count == 0
                    ? null
                    : GetDirectMember((MethodCallExpression)expression);
                var rows = Array.CreateInstance(selector?.Type ?? entityType, length);
                if (length != 0)
                {
                    if (plan.RequiresPostSort && shape.HasOrdering)
                    {
                        sortedMatches = true;
                        var orderBy = expression;
                        while (orderBy is MethodCallExpression call
                            && call.Method.Name is not (nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending)))
                            orderBy = call.Arguments[0];

                        var key = GetDirectMember((MethodCallExpression)orderBy);
                        var matches = handles.Select(collection.Materialize);
                        var sorted = shape.Orderings[0].Descending
                            ? matches.OrderByDescending(row => ReadMember(key, row), EngineValueComparer.Instance)
                            : matches.OrderBy(row => ReadMember(key, row), EngineValueComparer.Instance);
                        var offset = 0;
                        foreach (var row in sorted.Skip(skip).Take(length))
                            rows.SetValue(ReadMember(selector, row), offset++);
                        materialized = handles.Count;
                    }
                    else
                    {
                        // Storage enumerates live slots, while a hash seek can
                        // reorder an updated row and a range seek sorts by key.
                        if (plan.RequiresPostSort && !InStorageOrder(handles))
                        {
                            sortedMatches = true;
                            handles = handles.OrderBy(h => h.SlotIndex).ToArray();
                        }

                        for (var i = 0; i < length; i++)
                            rows.SetValue(ReadMember(selector, collection.Materialize(handles[skip + i])), i);
                        materialized = length;
                    }
                }
                returned = length;
                value = rows;
                break;
            default:
                return false;
        }

        var statistics = new EngineQueryExecutionStatistics(candidates.TotalCount, handles.Count,
            materialized, returned, UsedHandleWindowing: windowed,
            AppliedPostSort: sortedMatches);
        result = new EngineQueryExecutionResult(value, candidates.TotalCount, statistics);
        return true;
    }

    private static MemberExpression GetDirectMember(MethodCallExpression call)
        => (MemberExpression)((LambdaExpression)((UnaryExpression)call.Arguments[1]).Operand).Body;

    private static bool InStorageOrder(IReadOnlyList<EngineRowHandle> handles)
    {
        for (var i = 1; i < handles.Count; i++)
            if (handles[i - 1].SlotIndex > handles[i].SlotIndex)
                return false;
        return true;
    }

    private static object? ReadMember(MemberExpression? selector, object? row) => selector?.Member switch
    {
        PropertyInfo property => property.GetValue(row),
        FieldInfo field => field.GetValue(row),
        _ => row
    };
}
