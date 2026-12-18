using System.Security.Cryptography;
using RowPipit.Objects.Protocol;

namespace RowPipit.Objects;

/// <summary>Registers the concrete types and stable storage names of a persistent object graph.</summary>
public sealed class ObjectModel
{
    private readonly Dictionary<Type, EntityShape> _types = [];
    private readonly Dictionary<string, EntityShape> _names = new(StringComparer.Ordinal);
    private volatile string? _fingerprint;

    /// <summary>Register each type once, before opening a store or connecting a client.</summary>
    public ObjectModel Entity<T>(string name) where T : class
    {
        lock (_types)
        {
            if (_fingerprint is not null) throw new InvalidOperationException("The object model is frozen.");
            Wire.ValidateName(name);
            if (_types.ContainsKey(typeof(T)) || _names.Keys.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException("An entity type or storage name is already registered.", nameof(name));

            var shape = new EntityShape(name, typeof(T));
            _types.Add(typeof(T), shape);
            _names.Add(name, shape);
            return this;
        }
    }

    internal string Fingerprint => _fingerprint ?? Freeze();

    private string Freeze()
    {
        lock (_types)
        {
            if (_fingerprint is not null) return _fingerprint;
            if (_types.Count == 0) throw new ArgumentException("Register at least one entity.");

            // Resolve relationship targets only once all types (including cycles) are registered.
            // Length-prefixed names and ordinal ordering make the digest independent of registration order.
            using var schema = new MemoryStream();
            using var writer = new BinaryWriter(schema);
            foreach (var shape in _names.Values.OrderBy(s => s.Name, StringComparer.Ordinal))
                shape.Bind(_types, writer);
            writer.Flush();
            return _fingerprint = Convert.ToHexString(SHA256.HashData(schema.ToArray()));
        }
    }

    internal EntityShape Resolve(Type type)
    {
        _ = Fingerprint;
        return _types.TryGetValue(type, out var shape) ? shape
            : throw new ArgumentException("Unregistered entity type.", nameof(type));
    }

    internal EntityShape Resolve(string alias)
    {
        _ = Fingerprint;
        return _names.TryGetValue(alias, out var shape) ? shape
            : throw new ArgumentException("Unregistered entity name.", nameof(alias));
    }
}
