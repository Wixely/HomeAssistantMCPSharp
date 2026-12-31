using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace HomeAssistantMCPSharp.Tools;

internal static class JsonOpts
{
    public static readonly JsonSerializerOptions Default = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
    };

    public static string Serialize<T>(T value)
    {
        var json = JsonSerializer.Serialize(value, Default);
        if (!Sensitive(json)) return json;
        var root = JsonNode.Parse(json);
        return Clean(root)?.ToJsonString(Default) ?? "null";
    }

    internal static bool Sensitive(string text) => text.Contains("authSig", StringComparison.OrdinalIgnoreCase)
        || text.Contains("access_token", StringComparison.OrdinalIgnoreCase)
        || text.Contains("token=", StringComparison.OrdinalIgnoreCase)
        || text.Contains("media-source://tts/", StringComparison.OrdinalIgnoreCase)
        || text.Contains("sig=", StringComparison.OrdinalIgnoreCase)
        || text.Contains("signature=", StringComparison.OrdinalIgnoreCase);

    private static JsonNode? Clean(JsonNode? node)
    {
        if (node is JsonValue v && v.TryGetValue<string>(out var text) && Sensitive(text)) return "[redacted]";
        if (node is JsonObject map)
            foreach (var (key, child) in map.ToArray())
            {
                if (Sensitive(key)) map[key] = "[redacted]";
                else if (Clean(child) != child) map[key] = "[redacted]";
            }
        if (node is JsonArray array)
            for (var i = 0; i < array.Count; i++)
                if (Clean(array[i]) != array[i]) array[i] = "[redacted]";
        return node;
    }
}
