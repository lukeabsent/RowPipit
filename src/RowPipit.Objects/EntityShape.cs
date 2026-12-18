using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using RowPipit.Objects.Protocol;

namespace RowPipit.Objects;

internal sealed class EntityShape
{
    private const BindingFlags PublicInstance = BindingFlags.Instance | BindingFlags.Public;
    private readonly PropertyInfo _id;
    private readonly PropertyInfo[] _properties;
    private readonly Dictionary<string, Member> _members = new(StringComparer.Ordinal);

    internal string Name { get; }
    internal Type Type { get; }
    internal long MaxId { get; }

    internal EntityShape(string name, Type type)
    {
        Name = name;
        Type = type;
        if (!type.IsClass || type.IsAbstract || type.GetConstructor(Type.EmptyTypes) is null)
            throw new ArgumentException($"{name} must be a concrete class with a public parameterless constructor.");
        if (type.GetFields(PublicInstance).Any(f => !Ignored(f)))
            throw new ArgumentException($"{name} contains public fields. Use properties or exclude fields with [JsonIgnore].");

        var properties = type.GetProperties(PublicInstance).Where(p => !Ignored(p))
            .OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
        if (properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
            throw new ArgumentException($"Ambiguous property names on {name}.");
        foreach (var property in properties)
            if (property.GetMethod?.IsPublic != true || property.SetMethod?.IsPublic != true ||
                property.GetIndexParameters().Length != 0)
                throw new ArgumentException($"{name}.{property.Name} must be a public read/write property.");

        _id = properties.FirstOrDefault(p => p.Name == "Id")
            ?? throw new ArgumentException($"{name} requires an Id property.");
        if (_id.PropertyType != typeof(int) && _id.PropertyType != typeof(long))
            throw new ArgumentException($"{name}.Id must be an int or long.");
        MaxId = _id.PropertyType == typeof(int) ? int.MaxValue : long.MaxValue;
        _properties = properties.Where(p => p != _id).ToArray();
    }

    private static bool Ignored(MemberInfo member)
        => member.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition == JsonIgnoreCondition.Always;

    internal void Bind(Dictionary<Type, EntityShape> types, BinaryWriter schema)
    {
        schema.Write(Name);
        schema.Write(_id.PropertyType.Name);
        schema.Write(_properties.Length);
        var nullable = new NullabilityInfoContext();
        foreach (var property in _properties)
        {
            var type = property.PropertyType;
            var underlying = Nullable.GetUnderlyingType(type);
            var scalar = Wire.IsScalar(underlying ?? type);
            var list = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>);
            EntityShape? target = null;
            if (!scalar && !types.TryGetValue(list ? type.GenericTypeArguments[0] : type, out target))
                throw new ArgumentException($"Unsupported property or unregistered target at {Name}.{property.Name}.");

            var optional = underlying is not null || (!type.IsValueType && !list &&
                nullable.Create(property) is { ReadState: not NullabilityState.NotNull, WriteState: not NullabilityState.NotNull });
            _members[property.Name] = new Member(property, target, list, optional);
            schema.Write(property.Name);
            schema.Write(scalar ? "scalar" : list ? "list" : "reference");
            schema.Write(target?.Name ?? (underlying ?? type).Name);
            schema.Write(optional);
        }
    }

    internal long GetId(object instance)
    {
        CheckType(instance);
        var value = _id.GetValue(instance);
        long id = value is int number ? number : (long)value!;
        return id >= 0 ? id : throw new ArgumentException($"{Name}.Id cannot be negative.");
    }

    internal void SetId(object instance, long id)
    {
        CheckType(instance);
        if (id < 0 || id > MaxId) throw new ArgumentOutOfRangeException(nameof(id));
        _id.SetValue(instance, _id.PropertyType == typeof(int) ? (object)(int)id : id);
        if (GetId(instance) != id)
            throw new InvalidOperationException($"{Name}.Id must retain the assigned value.");
    }

    internal object Create(long id)
    {
        if (id <= 0 || id > MaxId) throw new ArgumentOutOfRangeException(nameof(id));
        var entity = Activator.CreateInstance(Type)!;
        SetId(entity, id);
        return entity;
    }

    private void CheckType(object? instance)
    {
        if (instance?.GetType() != Type) throw new ArgumentException($"Expected an instance of {Name}.");
    }

    // An in-progress graph can still be missing required properties. Only
    // walk the links already present when overlaying local objects on a read.
    internal void VisitReferences(object entity, Func<object, ObjectKey> visit)
    {
        foreach (var member in _members.Values)
        {
            if (member.Target is null || member.Property.GetValue(entity) is not { } value) continue;
            if (member.List)
            {
                foreach (var item in (IList)value)
                    if (item is not null) visit(item);
            }
            else visit(value);
        }
    }

    internal Dictionary<string, JsonElement> Encode(object entity, Func<object, ObjectKey> reference)
    {
        CheckType(entity);
        var fields = new Dictionary<string, JsonElement>(_members.Count, StringComparer.Ordinal);
        foreach (var (name, member) in _members)
            fields.Add(name, member.Encode(entity, reference));
        return fields;
    }

    internal ObjectKey[] Validate(Dictionary<string, JsonElement> fields)
    {
        List<ObjectKey> outgoing = [];
        Read(fields, null, key => { outgoing.Add(key); return null; });
        return [.. outgoing];
    }

    internal void Fill(object entity, Dictionary<string, JsonElement> fields, Func<ObjectKey, object> resolve)
    {
        CheckType(entity);
        Read(fields, entity, resolve);
    }

    // Validation and materialization accept exactly the same wire values. With no entity, this
    // path visits IDs only and never creates model instances or invokes their property accessors.
    private void Read(Dictionary<string, JsonElement> fields, object? entity, Func<ObjectKey, object?> resolve)
    {
        if (fields is null || fields.Count != _members.Count)
            throw new JsonException($"Expected exactly {_members.Count} properties for {Name}.");
        foreach (var (name, field) in fields)
        {
            if (!_members.TryGetValue(name, out var member)) throw new JsonException($"Unknown property on {Name}.");
            var value = member.Decode(field, resolve, entity is not null);
            if (entity is not null) member.Property.SetValue(entity, value);
        }
    }

    private sealed record Member(PropertyInfo Property, EntityShape? Target, bool List, bool Optional)
    {
        internal JsonElement Encode(object entity, Func<object, ObjectKey> reference)
        {
            object? value = Property.GetValue(entity);
            if (value is null && !Optional) throw new ArgumentException($"{Property.Name} cannot be null.");
            if (value is not null && Target is not null)
            {
                long Link(object? item)
                {
                    Target.CheckType(item);
                    var key = reference(item!);
                    if (key.Type != Target.Name || key.Id <= 0 || key.Id > Target.MaxId)
                        throw new ArgumentException($"Invalid reference for {Property.Name}.");
                    return key.Id;
                }

                if (List)
                {
                    var items = (IList)value;
                    var ids = new long[items.Count];
                    for (var i = 0; i < ids.Length; i++) ids[i] = Link(items[i]);
                    value = ids;
                }
                else value = Link(value);
            }
            return JsonSerializer.SerializeToElement(value, Wire.Json);
        }

        internal object? Decode(JsonElement value, Func<ObjectKey, object?> resolve, bool fill)
        {
            if (value.ValueKind == JsonValueKind.Null && Optional) return null;
            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                throw new JsonException($"Missing value for {Property.Name}.");
            if (Target is null) return value.Deserialize(Property.PropertyType, Wire.Json);

            object? Link(JsonElement item)
            {
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt64(out var id) ||
                    id <= 0 || id > Target.MaxId)
                    throw new JsonException($"Invalid reference for {Property.Name}.");
                var linked = resolve(new ObjectKey(Target.Name, id));
                if (fill) Target.CheckType(linked);
                return linked;
            }

            if (!List) return Link(value);
            if (value.ValueKind != JsonValueKind.Array) throw new JsonException($"Expected an array for {Property.Name}.");
            var items = fill ? (IList)Activator.CreateInstance(Property.PropertyType)! : null;
            foreach (var item in value.EnumerateArray())
            {
                var linked = Link(item);
                items?.Add(linked);
            }
            return items;
        }
    }
}
