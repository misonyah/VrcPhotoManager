using System.Text.Json;
using System.Text.Json.Serialization;

namespace VrcPhotoManager.Services.Control;

/// <summary>Wire format between <c>VrcPhotoManager.exe --mcp</c> and the running app: one JSON
/// object per line in each direction, one request per pipe connection (see ControlPipeServer).
/// snake_case so the names Claude sees in tool arguments are the same names the app parses.</summary>
public static class ControlJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static JsonElement ToElement(object? value) =>
        JsonSerializer.SerializeToElement(value, Options);
}

public sealed record ControlRequest(string Id, string Method, JsonElement Params)
{
    public static ControlRequest Create(string method, object? @params) =>
        new(Guid.NewGuid().ToString("N"), method, ControlJson.ToElement(@params ?? new { }));

    /// <summary>Params deserialized as T, or a fresh T when the request carried none.</summary>
    public T ParamsAs<T>() where T : new() =>
        Params.ValueKind == JsonValueKind.Object ? Params.Deserialize<T>(ControlJson.Options) ?? new T() : new T();
}

public sealed record ControlResponse(string Id, bool Ok, JsonElement? Result, string? Error)
{
    public static ControlResponse Success(string id, object? result) => new(id, true, ControlJson.ToElement(result), null);
    public static ControlResponse Failure(string id, string error) => new(id, false, null, error);
}

/// <summary>Request-level failure the handler reports as Ok=false with this message (a bad
/// argument, an ambiguous name) - as opposed to an unexpected exception.</summary>
public sealed class ControlException(string message) : Exception(message);

public static class FilterValues
{
    /// <summary>Null when value is one of the dropdown's own options; otherwise an error naming
    /// what is allowed, so Claude can correct itself without another lookup.</summary>
    public static string? Validate(string filterName, string value, IReadOnlyList<string> allowed) =>
        allowed.Contains(value)
            ? null
            : $"'{value}' isn't a value of the {filterName} filter. Allowed: {string.Join(", ", allowed)}.";
}
