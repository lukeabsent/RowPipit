namespace RowPipit.Engine.Abstractions;

internal sealed record EngineCollectionStatistics(
    int RowCount,
    IReadOnlyList<EngineSourceStatistics> Sources,
    IReadOnlyList<EngineIndexStatistics> Indexes)
{
    public EngineIndexStatistics? FindIndex(string indexName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        return Indexes.FirstOrDefault(x => string.Equals(x.IndexName, indexName, StringComparison.Ordinal));
    }

    public int EstimateRowCount(IReadOnlyCollection<string>? sourceNames = null)
    {
        if (sourceNames is null || sourceNames.Count == 0)
        {
            return RowCount;
        }

        var sourceSet = new HashSet<string>(sourceNames, StringComparer.Ordinal);
        return Sources
            .Where(x => sourceSet.Contains(x.SourceName))
            .Sum(x => x.RowCount);
    }
}

internal sealed record EngineSourceStatistics(
    string SourceName,
    int RowCount);

internal sealed record EngineIndexStatistics(
    string IndexName,
    EngineIndexKind Kind,
    int EntryCount,
    int DistinctKeyCount,
    object? MinValue = null,
    object? MaxValue = null)
{
    public double AverageEntriesPerKey
        => DistinctKeyCount == 0
            ? 0
            : (double)EntryCount / DistinctKeyCount;
}
