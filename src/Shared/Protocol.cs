using System.Text.Json;
using System.Text.Json.Serialization;

#if OBJECTS
namespace RowPipit.Objects.Protocol;
#else
namespace RowPipit.Protocol;
#endif

// Shared by the object and network packages. All requests use the v1 path prefix.
// The server resolves property types against the registered model.
internal static class Wire
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        IncludeFields = true,
        NumberHandling = JsonNumberHandling.Strict,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    public static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 64 || !char.IsAsciiLetter(name[0]) ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-'))
            throw new ArgumentException("Use an ASCII letter followed by letters, digits, _ or - (64 characters maximum).", nameof(name));
    }

    public static bool IsScalar(Type type)
        => type == typeof(int) || type == typeof(long) || type == typeof(string) ||
           type == typeof(bool) || type == typeof(decimal) || type == typeof(Guid) ||
           type == typeof(DateTime) || type == typeof(DateTimeOffset) ||
           type == typeof(DateOnly) || type == typeof(TimeOnly);
}

#if !OBJECTS
internal sealed record Filter(string Property, string Operator, JsonElement Value);
internal sealed record QueryRequest(Filter[] Filters, string? OrderBy, bool Descending, int Skip,
    int? Take, string? Select, string Terminal);
internal sealed record ErrorResponse(string Code, string Message);
internal sealed record MutationResponse(bool Affected, string? Version);
#endif
