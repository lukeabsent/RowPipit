namespace RowPipit.Engine.Abstractions;

internal sealed class EngineValueComparer : IComparer<object?>
{
    public static EngineValueComparer Instance { get; } = new();

    public int Compare(object? x, object? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        // A change of culture must never invalidate a sorted index.
        return x is string a && y is string b
            ? StringComparer.Ordinal.Compare(a, b)
            : ((IComparable)x).CompareTo(y);
    }
}
