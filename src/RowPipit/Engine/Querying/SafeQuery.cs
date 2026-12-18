using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using RowPipit.Engine.Abstractions;

namespace RowPipit.Engine.Querying;

/// <summary>
/// Accept only query shapes the engine can execute in full. An unsupported step
/// sends the original expression to LINQ to Objects over the complete snapshot.
/// </summary>
internal static class SafeQuery
{
    internal static bool TryAnalyze(Expression expression, EngineCollectionSchema schema, out QueryAnalysis analysis)
    {
        analysis = null!;

        // Peel operators in reverse. For example, Take(...).Where(...) leaves
        // an unconsumed Take and cannot push the filter ahead of the window.
        var terminal = QueryTerminalOperationKind.None;
        if (expression is MethodCallExpression { Arguments.Count: 1 } end && end.Method.DeclaringType == typeof(Queryable))
        {
            terminal = end.Method.Name switch
            {
                nameof(Queryable.Count) => QueryTerminalOperationKind.Count,
                nameof(Queryable.LongCount) => QueryTerminalOperationKind.LongCount,
                nameof(Queryable.Any) => QueryTerminalOperationKind.Any,
                _ => QueryTerminalOperationKind.None
            };
            if (terminal != QueryTerminalOperationKind.None)
                expression = end.Arguments[0];
        }

        string[] projection = [];
        if (Pop(ref expression, nameof(Queryable.Select), out var selector))
        {
            if (terminal != QueryTerminalOperationKind.None || !TryMember(selector, schema.EntityType, out var member))
                return false;
            projection = [member.Member.Name];
        }

        int? take = null;
        if (Pop(ref expression, nameof(Queryable.Take), out var limit))
        {
            if (limit is not ConstantExpression { Value: int count })
                return false;
            take = Math.Max(0, count);
        }

        var skip = 0;
        if (Pop(ref expression, nameof(Queryable.Skip), out var offset))
        {
            if (offset is not ConstantExpression { Value: int count })
                return false;
            skip = Math.Max(0, count);
        }

        QuerySortKey[] order = [];
        var descending = Pop(ref expression, nameof(Queryable.OrderByDescending), out var key);
        if (descending || Pop(ref expression, nameof(Queryable.OrderBy), out key))
        {
            if (!TryMember(key, schema.EntityType, out var member)
                || member.Member.Name != schema.KeyMemberName || !IsOrderedScalar(member.Type))
                return false;
            order = [new QuerySortKey(member.Member.Name, descending)];
        }

        FilterConstraint[] constraints = [];
        if (Pop(ref expression, nameof(Queryable.Where), out var predicate))
        {
            if (predicate is not UnaryExpression { Operand: LambdaExpression { Parameters.Count: 1 } lambda }
                || lambda.Parameters[0].Type != schema.EntityType
                || !TryFilter(lambda.Body, lambda.Parameters[0], out constraints)
                || !HasIndex(schema, constraints[0]))
                return false;
        }

        if (expression is not ConstantExpression { Value: IQueryable root } || root.ElementType != schema.EntityType)
            return false;

        var shape = new QueryExecutionShape(terminal, order.Length != 0, skip, take, order);
        analysis = new QueryAnalysis(schema.EntityType, constraints, projection, shape);
        return true;
    }

    private static bool Pop(ref Expression expression, string name, out Expression operand)
    {
        operand = null!;
        if (expression is not MethodCallExpression { Arguments.Count: 2 } call
            || call.Method.DeclaringType != typeof(Queryable) || call.Method.Name != name)
            return false;

        operand = call.Arguments[1];
        expression = call.Arguments[0];
        return true;
    }

    // Only read fields and non-overridable auto-properties under the table lock.
    private static bool TryMember(Expression expression, Type entityType, out MemberExpression member)
    {
        member = null!;
        if (expression is not UnaryExpression { Operand: LambdaExpression { Parameters.Count: 1 } lambda }
            || lambda.Parameters[0].Type != entityType || lambda.Body is not MemberExpression body
            || !IsDirect(body, lambda.Parameters[0]))
            return false;
        member = body;
        return true;
    }

    private static bool IsDirect(MemberExpression member, ParameterExpression row)
        => member.Expression == row && (member.Member is FieldInfo
            || member.Member is PropertyInfo { GetMethod: { } getter }
                && (!getter.IsVirtual || getter.IsFinal || row.Type.IsSealed)
                && getter.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false));

    private static bool TryFilter(Expression body, ParameterExpression row, out FilterConstraint[] constraints)
    {
        constraints = [];
        if (body is BinaryExpression { NodeType: ExpressionType.AndAlso } pair)
        {
            if (!TryComparison(pair.Left, row, out var left) || !TryComparison(pair.Right, row, out var right)
                || left.MemberPath != right.MemberPath)
                return false;

            if (left.Operator is QueryComparisonOperator.LessThan or QueryComparisonOperator.LessThanOrEqual)
                (left, right) = (right, left);
            if (left.Operator is not (QueryComparisonOperator.GreaterThan or QueryComparisonOperator.GreaterThanOrEqual)
                || right.Operator is not (QueryComparisonOperator.LessThan or QueryComparisonOperator.LessThanOrEqual)
                || EngineValueComparer.Instance.Compare(left.Value, right.Value) >= 0)
                return false;

            constraints = [left, right];
            return true;
        }

        if (!TryComparison(body, row, out var comparison))
            return false;
        constraints = [comparison];
        return true;
    }

    private static bool TryComparison(Expression body, ParameterExpression row, out FilterConstraint constraint)
    {
        constraint = null!;
        if (body is not BinaryExpression { Left: MemberExpression member } comparison
            || !IsDirect(member, row) || member.Type != comparison.Right.Type)
            return false;

        var op = comparison.NodeType switch
        {
            ExpressionType.Equal => QueryComparisonOperator.Equal,
            ExpressionType.GreaterThan => QueryComparisonOperator.GreaterThan,
            ExpressionType.GreaterThanOrEqual => QueryComparisonOperator.GreaterThanOrEqual,
            ExpressionType.LessThan => QueryComparisonOperator.LessThan,
            ExpressionType.LessThanOrEqual => QueryComparisonOperator.LessThanOrEqual,
            _ => (QueryComparisonOperator?)null
        };
        if (op is null || !(IsOrderedScalar(member.Type) || (member.Type == typeof(string) && op == QueryComparisonOperator.Equal)))
            return false;

        // Manually built expression trees can substitute a comparison method
        // or request reference equality for strings. Neither is an index seek.
        if (comparison.Method is { } method)
        {
            var expected = op == QueryComparisonOperator.Equal ? "op_Equality" : "op_" + op;
            if (method.DeclaringType != member.Type || method.Name != expected)
                return false;
        }
        else if (member.Type == typeof(string))
            return false;

        // Read a captured local every execution. Never invoke arbitrary getters or methods.
        var value = comparison.Right switch
        {
            ConstantExpression literal => literal.Value,
            MemberExpression { Expression: ConstantExpression { Value: { } closure }, Member: FieldInfo field }
                when closure.GetType().IsDefined(typeof(CompilerGeneratedAttribute), inherit: false) => field.GetValue(closure),
            _ => null
        };
        if (value is null || value.GetType() != member.Type)
            return false;

        constraint = new FilterConstraint(member.Member.Name, op.Value, value);
        return true;
    }

    private static bool IsOrderedScalar(Type type)
        => type == typeof(int) || type == typeof(long) || type == typeof(decimal) || type == typeof(Guid)
            || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(DateOnly)
            || type == typeof(TimeOnly);

    private static bool HasIndex(EngineCollectionSchema schema, FilterConstraint filter)
        => filter.MemberPath == schema.KeyMemberName || schema.Indexes.Any(index => IsUsable(index, filter));

    internal static bool IsUsable(EngineIndexDescriptor index, FilterConstraint filter)
        => index.MemberPaths.Count == 1 && index.MemberPaths[0] == filter.MemberPath
            && ((index.Kind == EngineIndexKind.Hash && filter.Operator == QueryComparisonOperator.Equal)
                || (index.Kind == EngineIndexKind.Ordered && index.SupportsRange));
}
