using RowPipit.Engine.Abstractions;

namespace RowPipit.Engine.Querying;

internal static class EngineAccessPathResolver
{
    // Only the primary index can deliver an ordered page directly. Other
    // indexes can narrow the candidates but their order need not match LINQ.
    internal static EngineHandleWindow Resolve(IIndexedEngineCollection collection, QueryPlan plan, out bool windowed)
    {
        windowed = false;
        var index = plan.ChosenIndex;
        var constraints = plan.Analysis.Constraints;
        var shape = plan.Analysis.ExecutionShape;
        IReadOnlyList<EngineRowHandle> handles;
        if (index is null)
        {
            handles = collection.SnapshotHandles();
        }
        else if (index.IndexName == EngineQuerySpecialPaths.PrimaryKeySeek)
        {
            handles = collection.TryGetHandle(constraints[0].Value!, out var handle) ? [handle] : [];
        }
        else if (index.Kind == EngineIndexKind.Hash)
        {
            handles = collection.SeekHandles(index.IndexName, constraints[0].Value);
        }
        else
        {
            // SafeQuery normalizes a bounded range to lower, upper.
            var lower = constraints.FirstOrDefault(c => c.Operator != QueryComparisonOperator.LessThan
                && c.Operator != QueryComparisonOperator.LessThanOrEqual);
            var upper = constraints.FirstOrDefault(c => c.Operator != QueryComparisonOperator.GreaterThan
                && c.Operator != QueryComparisonOperator.GreaterThanOrEqual);
            var includeLower = lower?.Operator != QueryComparisonOperator.GreaterThan;
            var includeUpper = upper?.Operator != QueryComparisonOperator.LessThan;
            if (shape.HasOrdering && index.IndexName == EngineQuerySpecialPaths.PrimaryKeyOrderedScan)
            {
                windowed = shape.SkipCount > 0 || shape.TakeCount.HasValue;
                return collection.ScanRangeWindowHandles(index.IndexName, lower?.Value, includeLower, upper?.Value, includeUpper,
                    shape.SkipCount, shape.TakeCount, shape.Orderings[0].Descending);
            }

            handles = collection.ScanRangeHandles(index.IndexName, lower?.Value, includeLower, upper?.Value, includeUpper);
        }

        return new EngineHandleWindow(handles, handles.Count);
    }
}
