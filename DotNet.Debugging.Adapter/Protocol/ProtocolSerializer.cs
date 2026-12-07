using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using DotNet.Debugging.Common.Extensions;

namespace DotNet.Debugging.Protocol;

public static class ProtocolSerializer {
    public static JsonSerializerOptions Options { get; }

    static ProtocolSerializer() {
        Options = new JsonSerializerOptions {
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        Options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
    }

    public static JsonElement? Serialize(object? value) {
        if (value == null)
            return null;
        return JsonSerializer.SerializeToElement(value, value.GetType(), Options);
    }
    public static T Deserialize<T>(JsonElement? content) where T : class, new() {
        if (content == null || content.Value.ValueKind == JsonValueKind.Null || content.Value.ValueKind == JsonValueKind.Undefined)
            return new T();
        return content.Value.Deserialize<T>(Options) ?? new T();
    }

    public static JsonElement? TryGetValue(this Dictionary<string, JsonElement> dictionary, string key) {
        if (dictionary.TryGetValue(key, out var value))
            return value;
        return null;
    }
    public static T? ToClass<T>(this JsonElement? element) where T : class {
        if (element == null || element.Value.ValueKind == JsonValueKind.Null)
            return null;

        return SafeExtensions.Invoke(() => element.Value.Deserialize<T>(Options));
    }
    public static T ToValue<T>(this JsonElement? element, T defaultValue = default) where T : struct {
        if (element == null || element.Value.ValueKind == JsonValueKind.Null)
            return defaultValue;

        return SafeExtensions.Invoke(defaultValue, () => element.Value.Deserialize<T>(Options));
    }
}
