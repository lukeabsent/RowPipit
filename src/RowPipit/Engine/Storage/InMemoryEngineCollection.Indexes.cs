using RowPipit.Engine.Abstractions;

namespace RowPipit.Engine.Storage;

internal sealed partial class InMemoryEngineCollection<T>
{
    private static Index CreateIndex(EngineIndexDescriptor descriptor) => descriptor.Kind switch
    {
        EngineIndexKind.Hash => new HashIndex(descriptor),
        EngineIndexKind.Ordered => new OrderedIndex(descriptor),
        _ => throw new NotSupportedException($"Unsupported index kind '{descriptor.Kind}'.")
    };

    private abstract class Index(EngineIndexDescriptor descriptor)
    {
        private readonly Func<T, object?> _read = CompileMemberAccessor(descriptor.MemberPaths.Single());
        public EngineIndexDescriptor Descriptor { get; } = descriptor;

        public object ReadKey(T entity) => _read(entity)
            ?? throw new ArgumentException($"Index '{Descriptor.Name}' cannot contain null values.", nameof(entity));

        public abstract bool HasOtherOwner(object key, EngineRowHandle? previous);
        public abstract void Add(object key, object primaryKey, EngineRowHandle handle);
        public abstract void Remove(object key, object primaryKey, EngineRowHandle handle);
        public abstract IReadOnlyList<EngineRowHandle> Seek(object? value);
        public abstract EngineIndexStatistics GetStatistics();
    }

    private sealed class HashIndex(EngineIndexDescriptor descriptor) : Index(descriptor)
    {
        private readonly Dictionary<object, List<EngineRowHandle>> _entries = [];
        private int _entryCount;

        public override bool HasOtherOwner(object key, EngineRowHandle? previous)
            => _entries.TryGetValue(key, out var handles) && handles[0] != previous;

        public override void Add(object key, object primaryKey, EngineRowHandle handle)
        {
            if (!_entries.TryGetValue(key, out var handles))
                _entries.Add(key, handles = []);

            handles.Add(handle);
            _entryCount++;
        }

        public override void Remove(object key, object primaryKey, EngineRowHandle handle)
        {
            var handles = _entries[key];
            if (!handles.Remove(handle))
                throw new InvalidOperationException("Missing hash index entry.");

            if (handles.Count == 0)
                _entries.Remove(key);
            _entryCount--;
        }

        public override IReadOnlyList<EngineRowHandle> Seek(object? value)
            => value is not null && _entries.TryGetValue(value, out var handles) ? handles.ToArray() : [];

        public override EngineIndexStatistics GetStatistics()
            => new(Descriptor.Name, Descriptor.Kind, _entryCount, _entries.Count);
    }

    private sealed class OrderedIndex(EngineIndexDescriptor descriptor) : Index(descriptor)
    {
        private sealed record Entry(object Key, object PrimaryKey, EngineRowHandle Handle) : IComparable<Entry>
        {
            public int CompareTo(Entry? other)
            {
                if (other is null)
                    return 1;

                int order = EngineValueComparer.Instance.Compare(Key, other.Key);
                return order != 0 ? order : EngineValueComparer.Instance.Compare(PrimaryKey, other.PrimaryKey);
            }
        }

        private readonly List<Entry> _entries = [];
        private readonly Dictionary<object, int> _counts = [];

        public override bool HasOtherOwner(object key, EngineRowHandle? previous)
        {
            var position = Bound(key, afterEqual: false);
            return position < _entries.Count && _entries[position].Handle != previous &&
                EngineValueComparer.Instance.Compare(_entries[position].Key, key) == 0;
        }

        public override void Add(object key, object primaryKey, EngineRowHandle handle)
        {
            var entry = new Entry(key, primaryKey, handle);
            var position = _entries.BinarySearch(entry);
            _entries.Insert(~position, entry);
            _counts[key] = _counts.GetValueOrDefault(key) + 1;
        }

        public override void Remove(object key, object primaryKey, EngineRowHandle handle)
        {
            var position = _entries.BinarySearch(new Entry(key, primaryKey, handle));
            _entries.RemoveAt(position);
            if (--_counts[key] == 0)
                _counts.Remove(key);
        }

        public override EngineIndexStatistics GetStatistics()
            => new(Descriptor.Name, Descriptor.Kind, _entries.Count, _counts.Count,
                _entries.Count == 0 ? null : _entries[0].Key,
                _entries.Count == 0 ? null : _entries[^1].Key);

        public override IReadOnlyList<EngineRowHandle> Seek(object? value)
            => value is null ? [] : Window(value, true, value, true, 0, null, false).Handles;

        private int Bound(object key, bool afterEqual)
        {
            int low = 0, high = _entries.Count;
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                var order = EngineValueComparer.Instance.Compare(_entries[middle].Key, key);
                if (order < 0 || (afterEqual && order == 0))
                    low = middle + 1;
                else
                    high = middle;
            }
            return low;
        }

        private (int Start, int Count) Slice(object? lower, bool lowerInclusive, object? upper, bool upperInclusive)
        {
            var start = lower is null ? 0 : Bound(lower, !lowerInclusive);
            var end = upper is null ? _entries.Count : Bound(upper, upperInclusive);
            return (start, Math.Max(0, end - start));
        }

        public EngineHandleWindow Window(object? lower, bool lowerInclusive, object? upper, bool upperInclusive,
            int skip, int? take, bool descending)
        {
            var (start, count) = Slice(lower, lowerInclusive, upper, upperInclusive);
            skip = Math.Clamp(skip, 0, count);
            var size = Math.Clamp(take ?? count, 0, count - skip);
            var handles = new EngineRowHandle[size];
            for (var i = 0; i < size; i++)
            {
                var offset = descending ? count - 1 - skip - i : skip + i;
                handles[i] = _entries[start + offset].Handle;
            }
            return new EngineHandleWindow(handles, count);
        }

        public bool TryAggregateRange(object? lower, bool lowerInclusive, object? upper, bool upperInclusive,
            QueryTerminalOperationKind kind, Type elementType, out EngineIndexAggregationResult result)
        {
            result = default!;
            var (start, count) = Slice(lower, lowerInclusive, upper, upperInclusive);
            if (count == 0 || _entries[start].Key.GetType() != elementType)
                return false;

            IEnumerable<TNumber> Values<TNumber>()
            {
                for (var i = 0; i < count; i++)
                    yield return (TNumber)_entries[start + i].Key;
            }

            object? value = kind switch
            {
                QueryTerminalOperationKind.Min => _entries[start].Key,
                QueryTerminalOperationKind.Max => _entries[start + count - 1].Key,
                QueryTerminalOperationKind.Sum when elementType == typeof(int) => Values<int>().Sum(),
                QueryTerminalOperationKind.Sum when elementType == typeof(long) => Values<long>().Sum(),
                QueryTerminalOperationKind.Sum when elementType == typeof(float) => Values<float>().Sum(),
                QueryTerminalOperationKind.Sum when elementType == typeof(double) => Values<double>().Sum(),
                QueryTerminalOperationKind.Sum when elementType == typeof(decimal) => Values<decimal>().Sum(),
                QueryTerminalOperationKind.Average when elementType == typeof(int) => Values<int>().Average(),
                QueryTerminalOperationKind.Average when elementType == typeof(long) => Values<long>().Average(),
                QueryTerminalOperationKind.Average when elementType == typeof(float) => Values<float>().Average(),
                QueryTerminalOperationKind.Average when elementType == typeof(double) => Values<double>().Average(),
                QueryTerminalOperationKind.Average when elementType == typeof(decimal) => Values<decimal>().Average(),
                _ => null
            };

            if (value is null)
                return false;

            result = new EngineIndexAggregationResult(value, count);
            return true;
        }
    }
}
