namespace RowPipit.Engine.Abstractions;

internal sealed record EngineCollectionSchema(
    string Name,
    Type EntityType,
    string KeyMemberName,
    IReadOnlyList<EngineIndexDescriptor> Indexes);
