using System.Text.Json;

namespace Mason.Code;

/// <summary>Which argument of a call is of the wrong kind, by the tool's own schema: "path must be text." It is looked up only
/// when reading the arguments failed, so nothing is refused that a tool can use.</summary>
static class CodeArgumentWords
{
    /// <summary>What to tell the model, or null when the error was about something else.</summary>
    public static string? Of(Exception error, string? tool, JsonElement arguments)
    {
        // What the JSON reader throws for a value of another kind, and for one that isn't there.
        if (error is not (InvalidOperationException or FormatException or KeyNotFoundException) || error.Source?.StartsWith("System.Text.Json", StringComparison.Ordinal) != true) return null;
        if (tool == null || arguments.ValueKind != JsonValueKind.Object) return null;
        foreach (var offered in CodeSchema.NativeTools(new HashSet<string> { tool }).EnumerateArray())
        {
            var function = offered.GetProperty("function");
            if (function.GetProperty("name").GetString() != tool) continue;
            var wrong = new List<string>(); Compare(function.GetProperty("parameters"), arguments, "", wrong);
            return wrong.Count == 0 ? null : string.Join(" ", wrong.Take(4)) + " Correct the call and send it again.";
        }
        return null;
    }

    static void Compare(JsonElement schema, JsonElement value, string name, List<string> wrong)
    {
        if (!schema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) return;
        var (fits, words) = type.GetString() switch
        {
            "string" => (value.ValueKind == JsonValueKind.String, "text"),
            "integer" => (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _), "a whole number"),
            "number" => (value.ValueKind == JsonValueKind.Number, "a number"),
            "boolean" => (value.ValueKind is JsonValueKind.True or JsonValueKind.False, "true or false"),
            "array" => (value.ValueKind == JsonValueKind.Array, "a list"),
            "object" => (value.ValueKind == JsonValueKind.Object, "an object"),
            _ => (true, "")
        };
        if (!fits) { wrong.Add(name + " must be " + words + "."); return; }
        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
        {
            int i = 0; foreach (var item in value.EnumerateArray()) Compare(items, item, name + "[" + i++ + "]", wrong);
        }
        else if (value.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out var properties))
        {
            var required = schema.TryGetProperty("required", out var needed) ? needed.EnumerateArray().Select(n => n.GetString()).ToHashSet() : [];
            foreach (var property in properties.EnumerateObject())
            {
                var path = name.Length == 0 ? property.Name : name + "." + property.Name;
                if (!value.TryGetProperty(property.Name, out var given)) { if (required.Contains(property.Name)) wrong.Add(path + " is missing."); }
                // One that may be left out may be null as well.
                else if (given.ValueKind != JsonValueKind.Null || required.Contains(property.Name)) Compare(property.Value, given, path, wrong);
            }
        }
    }
}
