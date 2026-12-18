using System.Collections;
using System.Linq.Expressions;
using RowPipit.Engine.Abstractions;
using RowPipit.Engine.Querying;
using RowPipit.Engine.Storage;

namespace RowPipit;

internal sealed class TableQuery<T> : IOrderedQueryable<T>
{
    public TableQuery(ITableProvider provider, Expression? expression = null)
    {
        Provider = provider;
        Expression = expression ?? Expression.Constant(this);
    }

    public Type ElementType => typeof(T);
    public Expression Expression { get; }
    public IQueryProvider Provider { get; }
    public IEnumerator<T> GetEnumerator() => Provider.Execute<IEnumerable<T>>(Expression).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed class TableProvider<TRow>(InMemoryEngineCollection<TRow> table, Lock gate, Action ensureOpen) : ITableProvider
    where TRow : class
{
    private static readonly ReadPlan Fallback = new(null, true) { Steps = ["Run the original query over a complete snapshot."] };
    private readonly HeuristicQueryPlanner _planner = new();
    private readonly SystemExpressionQueryExecutor _executor = new();

    public IQueryable<T> CreateQuery<T>(Expression expression) => new TableQuery<T>(this, expression);

    public IQueryable CreateQuery(Expression expression)
    {
        var query = expression.Type.GetInterfaces().Append(expression.Type)
            .FirstOrDefault(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IQueryable<>))
            ?? throw new ArgumentException("Expected a query expression.", nameof(expression));
        var type = typeof(TableQuery<>).MakeGenericType(query.GenericTypeArguments[0]);
        return (IQueryable)Activator.CreateInstance(type, this, expression)!;
    }

    public ReadPlan Explain(Expression expression)
    {
        lock (gate)
        {
            ensureOpen();
            return Describe(Plan(expression));
        }
    }

    public (IQueryable Source, int Count) Snapshot()
    {
        lock (gate)
        {
            ensureOpen();
            return (table.AsQueryable(), table.Count);
        }
    }

    public TResult Execute<TResult>(Expression expression) => (TResult)Execute(expression)!;

    public object? Execute(Expression expression)
    {
        if (TryRead(expression, out var result, out _))
            return result.Result;

        var (provider, bound, _) = Rebind(expression);
        return typeof(IQueryable).IsAssignableFrom(bound.Type)
            ? provider.CreateQuery(bound)
            : provider.Execute(bound);
    }

    public QueryPage<T> Read<T>(Expression expression)
    {
        if (TryRead(expression, out var result, out var plan))
        {
            var rows = result.Result as T[] ?? ((IEnumerable<T>)result.Result!).ToArray();
            return new(rows, plan, result.CandidateCount, result.Statistics.MaterializedRowCount);
        }

        var (provider, bound, count) = Rebind(expression);
        return new(provider.CreateQuery<T>(bound).ToArray(), Fallback, count, count);
    }

    private QueryPlan? Plan(Expression expression)
    {
        if (!SafeQuery.TryAnalyze(expression, table.Schema, out var analysis))
            return null;
        return _planner.CreatePlan(analysis, table.Schema);
    }

    private ReadPlan Describe(QueryPlan? plan)
    {
        if (plan is null) return Fallback;
        var index = plan.ChosenIndex?.IndexName;
        if (index is EngineQuerySpecialPaths.PrimaryKeySeek or EngineQuerySpecialPaths.PrimaryKeyOrderedScan)
            index = table.Schema.KeyMemberName;
        return new(index, false) { Steps = plan.Steps };
    }

    private bool TryRead(Expression expression, out EngineQueryExecutionResult result, out ReadPlan description)
    {
        // Keep index selection and handle dereferencing in one critical section.
        lock (gate)
        {
            ensureOpen();
            var plan = Plan(expression);
            if (plan is not null && _executor.TryExecute(typeof(TRow), expression, table, plan, out result))
            {
                description = Describe(plan);
                return true;
            }
        }
        result = null!;
        description = Fallback;
        return false;
    }

    private (IQueryProvider Provider, Expression Expression, int Count) Rebind(Expression expression)
    {
        // Execute arbitrary LINQ outside the table lock. Replace each distinct root
        // with its own snapshot, including roots from a second table of the same type.
        var visitor = new SnapshotVisitor();
        var bound = visitor.Visit(expression)!;
        return (Array.Empty<TRow>().AsQueryable().Provider, bound, visitor.Count);
    }

    private sealed class SnapshotVisitor : ExpressionVisitor
    {
        private readonly Dictionary<ITableProvider, IQueryable> _sources = new();
        public int Count { get; private set; }

        protected override Expression VisitConstant(ConstantExpression node)
        {
            if (node.Value is not IQueryable { Provider: ITableProvider provider })
                return base.VisitConstant(node);

            if (!_sources.TryGetValue(provider, out var source))
            {
                var snapshot = provider.Snapshot();
                source = snapshot.Source;
                Count += snapshot.Count;
                _sources.Add(provider, source);
            }
            return source.Expression;
        }
    }
}
