using RowPipit.Engine.Abstractions;

namespace RowPipit.Engine.Querying;

internal sealed class HeuristicQueryPlanner
{
    // Plans bind the current filter values. Reusing an earlier plan by expression
    // shape alone would also reuse the earlier values.
    public QueryPlan CreatePlan(QueryAnalysis analysis, EngineCollectionSchema schema)
    {
        var shape = analysis.ExecutionShape;
        var filter = analysis.Constraints.FirstOrDefault();
        IndexSelection? index = null;
        if (filter?.MemberPath == schema.KeyMemberName && filter.Operator == QueryComparisonOperator.Equal)
        {
            index = new IndexSelection(EngineQuerySpecialPaths.PrimaryKeySeek, EngineIndexKind.Hash,
                "Look up a single primary key.", ProvidesOrdering: true);
        }
        else if (filter?.MemberPath == schema.KeyMemberName || (filter is null && shape.HasOrdering))
        {
            index = new IndexSelection(EngineQuerySpecialPaths.PrimaryKeyOrderedScan, EngineIndexKind.Ordered,
                "Scan the ordered primary key index.", ProvidesOrdering: true);
        }
        else if (filter is not null)
        {
            var descriptor = schema.Indexes
                .Where(candidate => SafeQuery.IsUsable(candidate, filter))
                .OrderByDescending(candidate => candidate.Kind == EngineIndexKind.Hash)
                .First();
            index = new IndexSelection(descriptor.Name, descriptor.Kind,
                $"Look up matches in '{descriptor.Name}' on '{filter.MemberPath}'.");
        }

        var steps = new List<string> { index?.Reason ?? "Read the table in storage order." };
        var sort = shape.TerminalOperation == QueryTerminalOperationKind.None && index is not null
            && index.IndexName != EngineQuerySpecialPaths.PrimaryKeySeek
            && !(index.ProvidesOrdering && shape.HasOrdering);
        if (sort)
            steps.Add(shape.HasOrdering
                ? "Sort the matches by primary key."
                : "Restore storage order for the matching rows.");
        if (shape.SkipCount > 0 || shape.TakeCount.HasValue)
            steps.Add("Apply the requested page.");
        if (analysis.ProjectedMembers.Count != 0)
            steps.Add($"Select '{analysis.ProjectedMembers[0]}'.");
        if (shape.TerminalOperation != QueryTerminalOperationKind.None)
            steps.Add($"Apply {shape.TerminalOperation} to the matching handles.");

        return new QueryPlan(analysis, index, steps, sort);
    }
}
