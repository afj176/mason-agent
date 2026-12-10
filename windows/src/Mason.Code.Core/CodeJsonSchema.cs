using System.Text.Json;

namespace Mason.Code;

/// <summary>A small JSON Schema check for `mason exec --output-schema` (docs/design/harness-parity.md §14): type, required,
/// properties, additionalProperties: false, items and enum. The same rules and words as linux/core/json_schema.cpp.</summary>
public static class CodeJsonSchema
{
    static bool HasType(JsonElement value, string type) => type switch
    {
        "string" => value.ValueKind == JsonValueKind.String,
        "number" => value.ValueKind == JsonValueKind.Number,
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var d) && d == Math.Floor(d) && !double.IsInfinity(d),
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "null" => value.ValueKind == JsonValueKind.Null,
        _ => true // a type this check does not know is not held against the answer
    };

    static string TypeName(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "object", JsonValueKind.Array => "array", JsonValueKind.String => "string",
        JsonValueKind.Number => "number", JsonValueKind.True or JsonValueKind.False => "boolean", _ => "null"
    };

    static void Check(JsonElement value, JsonElement schema, string where, List<string> output)
    {
        if (schema.ValueKind != JsonValueKind.Object || output.Count >= 20) return;
        if (schema.TryGetProperty("type", out var type))
        {
            var allowed = type.ValueKind == JsonValueKind.String ? [type.GetString()!]
                : type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList() : new List<string>();
            if (allowed.Count > 0 && !allowed.Any(name => HasType(value, name)))
            {
                output.Add(where + ": expected " + string.Join(" or ", allowed) + ", found " + TypeName(value));
                return;
            }
        }
        if (schema.TryGetProperty("enum", out var choices) && choices.ValueKind == JsonValueKind.Array && !choices.EnumerateArray().Any(c => JsonElement.DeepEquals(c, value)))
            output.Add(where + ": must be one of " + choices.GetRawText());
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
                foreach (var name in required.EnumerateArray())
                    if (name.ValueKind == JsonValueKind.String && !value.TryGetProperty(name.GetString()!, out _)) output.Add(where + ": missing " + name.GetString());
            bool hasProperties = schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object;
            bool hasExtra = schema.TryGetProperty("additionalProperties", out var extra);
            foreach (var item in value.EnumerateObject())
            {
                if (hasProperties && properties.TryGetProperty(item.Name, out var inner)) Check(item.Value, inner, where + "." + item.Name, output);
                else if (hasExtra && extra.ValueKind == JsonValueKind.False) output.Add(where + ": " + item.Name + " is not allowed");
                else if (hasExtra && extra.ValueKind == JsonValueKind.Object) Check(item.Value, extra, where + "." + item.Name, output);
            }
        }
        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
        {
            int index = 0;
            foreach (var each in value.EnumerateArray()) Check(each, items, where + "[" + index++ + "]", output);
        }
    }

    /// <summary>What is wrong with value against schema, one line each ("$.name: expected string, found number"); empty when it follows it.</summary>
    public static List<string> Problems(JsonElement value, JsonElement schema)
    {
        var output = new List<string>();
        Check(value, schema, "$", output);
        return output;
    }

    static JsonElement? Parse(string text)
    {
        try { using var document = JsonDocument.Parse(text); return document.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    /// <summary>The final answer as JSON: the whole text, else the fenced or first {…}/[…] value in it. Null when none.</summary>
    public static JsonElement? ParseAnswer(string answer)
    {
        if (Parse(answer.Trim()) is { } whole) return whole;
        int fence = answer.IndexOf("```", StringComparison.Ordinal);
        if (fence >= 0)
        {
            int start = answer.IndexOf('\n', fence), end = start < 0 ? -1 : answer.IndexOf("```", start, StringComparison.Ordinal);
            if (end >= 0 && Parse(answer[(start + 1)..end]) is { } fenced) return fenced;
        }
        int open = answer.IndexOfAny(['{', '[']), close = answer.LastIndexOfAny(['}', ']']);
        return open >= 0 && close > open ? Parse(answer[open..(close + 1)]) : null;
    }
}
