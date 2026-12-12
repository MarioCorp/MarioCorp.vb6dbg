using System.Text.Json;

namespace Vb6Debugger.Mcp;

/// <summary>A tool failure: the message becomes an MCP result with isError true.</summary>
internal sealed class ToolException : Exception
{
    public ToolException(string message) : base(message) { }
}

/// <summary>
/// Lenient readers for tool arguments. Numbers may arrive as JSON strings and strings as
/// numbers; empty strings count as unset. Wrong shapes read as unset rather than throwing.
/// </summary>
internal static class Args
{
    public static string? Str(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out var p)) return null;
        return p.ValueKind switch
        {
            JsonValueKind.String => p.GetString(),
            JsonValueKind.Number => p.GetRawText(),
            _ => null,
        };
    }

    /// <summary>A trimmed string, or null when missing or empty.</summary>
    public static string? NonEmpty(JsonElement input, string name)
    {
        string? s = Str(input, name)?.Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    public static double? Number(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out var p)) return null;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var d)) return d;
        if (p.ValueKind == JsonValueKind.String
            && double.TryParse(p.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    public static int? Int(JsonElement input, string name)
    {
        double? d = Number(input, name);
        if (d is not { } v || double.IsNaN(v) || double.IsInfinity(v)) return null;
        return (int)Math.Clamp(Math.Round(v), int.MinValue, int.MaxValue);
    }

    public static int RequireInt(JsonElement input, string name)
        => Int(input, name) ?? throw new ToolException($"'{name}' is required and must be an integer");

    public static bool Bool(JsonElement input, string name)
        => input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

    public static List<int> IntArray(JsonElement input, string name)
    {
        var list = new List<int>();
        if (input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Array)
            foreach (var item in p.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var d)) list.Add((int)Math.Round(d));
                else if (item.ValueKind == JsonValueKind.String && int.TryParse(item.GetString(), out var n)) list.Add(n);
            }
        return list;
    }

    public static List<string> StringArray(JsonElement input, string name)
    {
        var list = new List<string>();
        if (input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Array)
            foreach (var item in p.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    list.Add(item.GetString()!.Trim());
        return list;
    }
}

internal static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static readonly JsonSerializerOptions Indented = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static JsonElement ToElement(object value) => JsonSerializer.SerializeToElement(value, Options);

    /// <summary>Copies the properties of a JSON object and adds or overrides some.</summary>
    public static Dictionary<string, object?> Merge(JsonElement obj, params (string Key, object? Value)[] extra)
    {
        var result = new Dictionary<string, object?>();
        if (obj.ValueKind == JsonValueKind.Object)
            foreach (var prop in obj.EnumerateObject())
                result[prop.Name] = prop.Value;
        foreach (var (key, value) in extra)
            result[key] = value;
        return result;
    }

    public static string? String(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    public static bool IsTrue(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

    public static long? Long(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v) ? v : null;
}
