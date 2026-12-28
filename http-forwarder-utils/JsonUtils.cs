using System.Globalization;
using System.Text.Json;

namespace http_forwarder_app.Utils;

public static class JsonUtils
{
    private static JsonSerializerOptions CreateJsonSerializerOptions(bool indentedWrite = false)
    {
        return new JsonSerializerOptions { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = indentedWrite };
    }

    public static T? Deserialize<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, CreateJsonSerializerOptions());
        }
        catch (Exception ex)
        {
            throw CreateDeserializeException(typeof(T).FullName, ex);
        }
    }

    public static object? Deserialize(string json, Type type)
    {
        try
        {
            return JsonSerializer.Deserialize(json, type, CreateJsonSerializerOptions());
        }
        catch (Exception ex)
        {
            throw CreateDeserializeException(type.Name, ex);
        }
    }

    // The JSON can hold secrets, and JsonException messages can quote parts of it.
    // Report only the position, and do not attach the original exception.
    private static Exception CreateDeserializeException(string? typeName, Exception ex)
    {
        var reason = ex is JsonException { LineNumber: { } line, BytePositionInLine: { } position }
            ? string.Create(CultureInfo.InvariantCulture, $"invalid syntax or value at line {line + 1}, byte {position + 1}")
            : ex.GetType().Name;
        return new Exception($"Unable to deserialize json for type {typeName} - {reason}");
    }

    public static string Serialize<T>(T item, bool indent)
    {
        return JsonSerializer.Serialize(item, CreateJsonSerializerOptions(indent));
    }
}