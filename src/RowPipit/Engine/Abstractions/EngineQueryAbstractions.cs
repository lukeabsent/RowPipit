namespace RowPipit.Engine.Abstractions;

internal enum QueryComparisonOperator
{
    Equal, LessThan, LessThanOrEqual, GreaterThan, GreaterThanOrEqual
}

internal sealed record FilterConstraint(string MemberPath, QueryComparisonOperator Operator, object? Value);

internal enum QueryTerminalOperationKind
{
    None, Count, LongCount, Any, Min, Max, Sum, Average
}

internal sealed record QuerySortKey(string MemberPath, bool Descending);

internal sealed record QueryExecutionShape(
    QueryTerminalOperationKind TerminalOperation,
    bool HasOrdering,
    int SkipCount,
    int? TakeCount,
    IReadOnlyList<QuerySortKey> Orderings);

internal sealed record QueryAnalysis(
    Type EntityType,
    IReadOnlyList<FilterConstraint> Constraints,
    IReadOnlyList<string> ProjectedMembers,
    QueryExecutionShape ExecutionShape);

internal sealed record IndexSelection(
    string IndexName,
    EngineIndexKind Kind,
    string Reason,
    bool ProvidesOrdering = false);

internal static class EngineQuerySpecialPaths
{
    public const string PrimaryKeySeek = "$primary-key";
    public const string PrimaryKeyOrderedScan = "$primary-key-ordered";
}

internal sealed record QueryPlan(
    QueryAnalysis Analysis,
    IndexSelection? ChosenIndex,
    IReadOnlyList<string> Steps,
    bool RequiresPostSort);

internal sealed record EngineQueryExecutionStatistics(
    int CandidateCount,
    int HandleCount,
    int MaterializedRowCount,
    int ReturnedRowCount,
    bool UsedHandleWindowing,
    bool AppliedPostSort);

internal sealed record EngineQueryExecutionResult(
    object? Result,
    int CandidateCount,
    EngineQueryExecutionStatistics Statistics);
