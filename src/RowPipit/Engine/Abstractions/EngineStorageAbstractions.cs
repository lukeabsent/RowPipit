namespace RowPipit.Engine.Abstractions;

internal readonly record struct EngineRowHandle(
    string SourceName,
    int SlotIndex,
    long Version);

internal sealed record EngineHandleWindow(
    IReadOnlyList<EngineRowHandle> Handles,
    int TotalCount);

internal sealed record EngineIndexAggregationResult(
    object? Value,
    int MatchedEntryCount);

internal interface IIndexedEngineCollection
{
    string Name { get; }

    Type EntityType { get; }

    EngineCollectionSchema Schema { get; }

    EngineCollectionStatistics GetStatistics();

    IQueryable AsQueryable(IReadOnlyCollection<string>? sourceNames = null);

    IQueryable FromHandles(IReadOnlyList<EngineRowHandle> handles);

    IReadOnlyList<EngineRowHandle> SnapshotHandles(IReadOnlyCollection<string>? sourceNames = null);

    object? Materialize(EngineRowHandle handle);

    bool TryGetHandle(object key, out EngineRowHandle handle);

    IQueryable Seek(string indexName, object? value, IReadOnlyCollection<string>? sourceNames = null);

    IReadOnlyList<EngineRowHandle> SeekHandles(string indexName, object? value, IReadOnlyCollection<string>? sourceNames = null);

    IQueryable ScanRange(
        string indexName,
        object? lowerBound = null,
        bool lowerInclusive = true,
        object? upperBound = null,
        bool upperInclusive = true,
        IReadOnlyCollection<string>? sourceNames = null);

    IReadOnlyList<EngineRowHandle> ScanRangeHandles(
        string indexName,
        object? lowerBound = null,
        bool lowerInclusive = true,
        object? upperBound = null,
        bool upperInclusive = true,
        IReadOnlyCollection<string>? sourceNames = null);

    EngineHandleWindow ScanRangeWindowHandles(
        string indexName,
        object? lowerBound = null,
        bool lowerInclusive = true,
        object? upperBound = null,
        bool upperInclusive = true,
        int skipCount = 0,
        int? takeCount = null,
        bool descending = false,
        IReadOnlyCollection<string>? sourceNames = null);

    bool TryAggregateRangeOnIndex(
        string indexName,
        object? lowerBound,
        bool lowerInclusive,
        object? upperBound,
        bool upperInclusive,
        QueryTerminalOperationKind aggregateKind,
        Type elementType,
        IReadOnlyCollection<string>? sourceNames,
        out EngineIndexAggregationResult result);

    IReadOnlyCollection<string> GetSourceNames();
}
