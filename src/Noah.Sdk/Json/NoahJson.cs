using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Noah.Sdk.Json;

/// <summary>
/// Shared JSON configuration for the whole harness. Serialization between the
/// harness, extensions, SDK consumers and providers should go through this so
/// that casing/nulling behaviour is consistent everywhere.
/// </summary>
public static class NoahJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static readonly JsonSerializerOptions ModelTextOptions = new(Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>
    /// Serializes for a model to read. Quotes, angle brackets and symbols stay
    /// readable instead of becoming \u0022-style codes, which cost extra tokens.
    /// Do not embed the result in HTML.
    /// </summary>
    public static string SerializeForModel<T>(T value) => JsonSerializer.Serialize(value, ModelTextOptions);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);

    public static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}

/// <summary>
/// Backward-compatibility alias for <see cref="NoahJson"/>.
/// </summary>
[Obsolete("Use NoahJson instead.")]
public static class IRLJson
{
    public static JsonSerializerOptions Options => NoahJson.Options;
    public static string Serialize<T>(T value) => NoahJson.Serialize(value);
    public static T? Deserialize<T>(string json) => NoahJson.Deserialize<T>(json);
    public static JsonElement Parse(string json) => NoahJson.Parse(json);
}