using System.Text.Json;

namespace Novolis.Agent.Orchestration;

public static class CursorOutputParser
{
    public static CursorOutput Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return new CursorOutput { Raw = line };

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var eventType = ReadString(root, "type")
                            ?? ReadString(root, "event")
                            ?? ReadString(root, "kind");
            var text = FindText(root);
            var final = string.Equals(eventType, "result", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(eventType, "completed", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(eventType, "done", StringComparison.OrdinalIgnoreCase);
            return new CursorOutput
            {
                EventType = eventType,
                Text = text,
                IsFinal = final,
                Raw = line,
            };
        }
        catch (JsonException)
        {
            return new CursorOutput { Text = line, Raw = line };
        }
    }

    private static string? FindText(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
            return element.GetString();

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var text = FindText(item);
                if (!string.IsNullOrWhiteSpace(text))
                    return text;
            }

            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var propertyName in new[] { "text", "delta", "message", "content", "result", "output" })
        {
            if (!element.TryGetProperty(propertyName, out var property))
                continue;

            var text = FindText(property);
            if (!string.IsNullOrWhiteSpace(text))
                return text;
        }

        foreach (var property in element.EnumerateObject())
        {
            var text = FindText(property.Value);
            if (!string.IsNullOrWhiteSpace(text))
                return text;
        }

        return null;
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
