using System.Text.Json;

namespace Aim;

internal static class ExplainJson
{
    public static bool IsComplete(string? text) => TryNormalize(text, out _, out _);

    public static bool TryNormalize(string? raw, out string json, out string error)
    {
        json = "";
        var text = ModelText.StripFence(raw);
        if (text.Length == 0)
        {
            error = "The model returned an empty response.";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "The model did not return an explanation JSON object.";
                return false;
            }

            if (!TryString(doc.RootElement, "summary", out var summary) || summary.Length == 0)
            {
                error = "The explanation JSON is missing a summary.";
                return false;
            }

            if (!TryProperty(doc.RootElement, "changes", out var changes) || changes.ValueKind != JsonValueKind.Array)
            {
                error = "The explanation JSON is missing a changes array.";
                return false;
            }

            foreach (var item in changes.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !TryString(item, "path", out var path) || path.Length == 0 ||
                    !TryString(item, "what", out var what) || what.Length == 0 ||
                    !TryString(item, "why", out var why) || why.Length == 0)
                {
                    error = "Each change must be an object with path, what, and why.";
                    return false;
                }
            }

            json = text.Trim();
            error = "";
            return true;
        }
        catch (JsonException)
        {
            error = "The model did not return an explanation JSON object.";
            return false;
        }
    }

    private static bool TryString(JsonElement obj, string name, out string value)
    {
        value = "";
        if (!TryProperty(obj, name, out var property) || property.ValueKind != JsonValueKind.String)
            return false;

        value = property.GetString()?.Trim() ?? "";
        return true;
    }

    private static bool TryProperty(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
