using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using RowPipit.Protocol;

namespace RowPipit.Client;

internal static class QueryCapture
{
    private const int MaxFilters = 8;

    internal static QueryRequest Capture(RemoteQueryProvider provider, Expression expression, string terminal)
    {
        // Walk back to the root, then process in source order. Reordering a filter past Take changes its meaning.
        var calls = new Stack<MethodCallExpression>();
        while (expression is MethodCallExpression call && call.Method.DeclaringType == typeof(Queryable)
            && call.Arguments.Count == 2 && calls.Count < MaxFilters + 4)
        {
            calls.Push(call);
            expression = call.Arguments[0];
        }
        if (expression is not ConstantExpression { Value: IQueryable root } || root.Provider != provider)
            throw Unsupported();

        List<Filter> filters = [];
        string? orderBy = null, select = null;
        var descending = false;
        int? skip = null, take = null;
        foreach (var call in calls)
        {
            var argument = call.Arguments[1];
            switch (call.Method.Name)
            {
                case nameof(Queryable.Where) when orderBy is null && skip is null && take is null && select is null:
                    var predicate = Lambda(argument);
                    AddFilters(predicate.Body, predicate.Parameters[0], filters);
                    break;
                case nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending)
                    when orderBy is null && skip is null && take is null && select is null:
                    orderBy = Selector(argument);
                    descending = call.Method.Name == nameof(Queryable.OrderByDescending);
                    break;
                case nameof(Queryable.Skip) when skip is null && take is null && select is null:
                    skip = Count(argument);
                    break;
                case nameof(Queryable.Take) when take is null && select is null:
                    take = Count(argument);
                    break;
                case nameof(Queryable.Select) when select is null:
                    select = Selector(argument);
                    break;
                default:
                    throw Unsupported();
            }
        }
        return new QueryRequest([.. filters], orderBy, descending, skip ?? 0, take, select, terminal);
    }

    private static int Count(Expression expression)
        => expression is ConstantExpression { Value: int count } ? Math.Max(0, count) : throw Unsupported();

    private static LambdaExpression Lambda(Expression expression)
        => expression is UnaryExpression { NodeType: ExpressionType.Quote,
            Operand: LambdaExpression { Parameters.Count: 1 } lambda } ? lambda : throw Unsupported();

    private static string Selector(Expression expression)
    {
        var selector = Lambda(expression);
        return Property(selector.Body, selector.Parameters[0]);
    }

    private static string Property(Expression expression, ParameterExpression parameter)
        => expression is MemberExpression { Member: PropertyInfo { GetMethod.IsPublic: true } property } member
            && member.Expression == parameter && Wire.IsScalar(property.PropertyType)
                ? property.Name
                : throw new NotSupportedException("Expected a direct scalar property of the row.");

    private static void AddFilters(Expression expression, ParameterExpression parameter, List<Filter> filters,
        int depth = 0)
    {
        if (filters.Count == MaxFilters || depth >= MaxFilters)
            throw new NotSupportedException($"At most {MaxFilters} comparisons are supported.");
        if (expression is BinaryExpression { NodeType: ExpressionType.AndAlso, Method: null } andAlso)
        {
            AddFilters(andAlso.Left, parameter, filters, depth + 1);
            AddFilters(andAlso.Right, parameter, filters, depth + 1);
            return;
        }
        if (expression is not BinaryExpression binary ||
            binary.NodeType is not (ExpressionType.Equal or ExpressionType.NotEqual or ExpressionType.GreaterThan
                or ExpressionType.GreaterThanOrEqual or ExpressionType.LessThan or ExpressionType.LessThanOrEqual)
            || binary.Left.Type != binary.Right.Type
            || binary.Method is { } method && method.DeclaringType != binary.Left.Type)
            throw Unsupported();

        var property = Property(binary.Left, parameter);
        var value = JsonSerializer.SerializeToElement(ReadValue(binary.Right), binary.Right.Type, Wire.Json);
        filters.Add(new Filter(property, binary.NodeType.ToString(), value));
    }

    // Read captured fields at execution time. Never compile expressions or invoke property getters.
    private static object? ReadValue(Expression expression)
        => expression switch
        {
            ConstantExpression constant => constant.Value,
            MemberExpression { Member: FieldInfo { IsStatic: false } field, Expression: { } target }
                => field.GetValue(ReadValue(target) ?? throw Unsupported()),
            _ => throw new NotSupportedException("Compare a property to a constant or captured field.")
        };

    private static NotSupportedException Unsupported()
        => new("Supported query order is Where (comparisons joined by &&), OrderBy or OrderByDescending, " +
            "Skip, Take, then Select of a single property.");
}
