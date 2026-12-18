namespace RowPipit.Engine.Abstractions;

internal enum EngineIndexKind
{
    Hash,
    Ordered,
}

internal sealed record EngineIndexDescriptor(
    string Name,
    EngineIndexKind Kind,
    IReadOnlyList<string> MemberPaths,
    bool IsUnique = false,
    bool SupportsRange = false);
