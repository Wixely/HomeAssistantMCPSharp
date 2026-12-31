using System.Text.Json;
using System.Text.RegularExpressions;
using HomeAssistantMCPSharp.Services;

namespace HomeAssistantMCPSharp.Tools;

internal static partial class ToolData
{
    internal static JsonElement Field(this JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;

    internal static string? Text(this JsonElement item, string name) =>
        item.Field(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    internal static double? Number(this JsonElement item, string name) =>
        item.Field(name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var n) && double.IsFinite(n) ? n : null;

    internal static bool Flag(this JsonElement item, string name) => item.Field(name).ValueKind == JsonValueKind.True;
    internal static IEnumerable<JsonElement> Items(this JsonElement item) =>
        item.ValueKind == JsonValueKind.Array ? item.EnumerateArray() : [];

    [GeneratedRegex(@"^[a-z0-9_]+\.[a-z0-9_]+\z")]
    private static partial Regex EntityPattern();

    internal static void Require(this HomeAssistantService svc, string id, string? domain = null)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 255 || !EntityPattern().IsMatch(id) ||
            domain != null && !id.StartsWith(domain + ".", StringComparison.Ordinal))
            throw new ArgumentException("Supply one valid entity ID in the requested domain.");
        svc.EnsureEntityAllowed(id);
    }

    internal static bool Permitted(this HomeAssistantService svc, string? id)
    {
        if (id == null || !EntityPattern().IsMatch(id)) return false;
        try { svc.EnsureEntityAllowed(id); return true; }
        catch (InvalidOperationException) { return false; }
    }

    internal static Task<JsonElement> ReadState(this HomeAssistantService svc, string id, CancellationToken ct)
    {
        if (!svc.Options.EnableStates) throw new InvalidOperationException("State tools are disabled.");
        svc.Require(id);
        return svc.GetJsonAsync("api/states/" + id, ct);
    }

    internal static string Short(string? value, int max = 80) =>
        string.IsNullOrEmpty(value) ? "" : JsonOpts.Sensitive(value) ? "[redacted]" : value.Length <= max ? value : value[..(char.IsHighSurrogate(value[max - 1]) ? max - 1 : max)] + "…";

    // Keep each page intact when a client limits the tool result to 1,600 characters.
    internal static string Page<T>(IReadOnlyList<T> rows, int offset, int limit, object? summary = null)
    {
        if (offset < 0 || limit is < 1 or > 50) throw new ArgumentOutOfRangeException(nameof(limit), "Use a nonnegative offset and a limit of 1–50.");
        var take = Math.Min(limit, Math.Max(0, rows.Count - offset));
        while (true)
        {
            var next = offset + take;
            var result = JsonOpts.Serialize(new
            {
                summary,
                total = rows.Count,
                offset,
                nextOffset = next < rows.Count ? (int?)next : null,
                items = rows.Skip(offset).Take(take)
            });
            if (result.Length <= 1500 || take <= 1) return result;
            take--;
        }
    }
}
