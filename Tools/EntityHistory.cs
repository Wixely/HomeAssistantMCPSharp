using System.Globalization;
using System.Text.Json;
using HomeAssistantMCPSharp.Services;

namespace HomeAssistantMCPSharp.Tools;

internal sealed record Observation(DateTimeOffset At, string? Value, bool Baseline);

internal sealed class EntityHistory(string id, HistoryWindow range, List<Observation> rows, bool truncated, string? attribute)
{
    internal IReadOnlyList<Observation> Rows => rows;
    internal string? Final => rows.LastOrDefault()?.Value;
    internal string Status => truncated ? "partial" : rows.Count == 0 ? "no_history" :
        rows[0].At > range.Start || rows.Any(r => r.Value == null) ? "incomplete" : "recorded";

    internal object Summary => new
    {
        entity = id,
        attribute,
        start = range.Stamp(range.Start),
        end = range.Stamp(range.End),
        zone = range.Zone.Id,
        status = Status,
        truncated,
        finalState = Final == null ? null : ToolData.Short(Final),
        changes = rows.Count(x => !x.Baseline)
    };

    internal static async Task<EntityHistory> Load(HomeAssistantService svc, string id, HistoryWindow window, string? attribute, CancellationToken ct)
    {
        if (!svc.Options.EnableHistory) throw new InvalidOperationException("History tools are disabled.");
        svc.Require(id);
        if (window.End - window.Start > TimeSpan.FromDays(32))
            throw new ArgumentException("Use at most 32 days for raw history or request recorder statistics.");
        if (attribute != null && (attribute.Length is 0 or > 100 || !attribute.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')))
            throw new ArgumentException("Specify a single attribute name.");
        var path = $"api/history/period/{window.StartQuery}?filter_entity_id={id}&end_time={window.EndQuery}";
        if (attribute == null) path += "&no_attributes&minimal_response";
        var data = await svc.GetBytesAsync(path, ct: ct);
        using var doc = JsonDocument.Parse(data);
        return Parse(doc.RootElement, id, window, attribute, Math.Clamp(svc.Options.MaxHistoryEntries, 1, 100000));
    }

    internal static EntityHistory Parse(JsonElement data, string id, HistoryWindow window, string? attribute, int cap)
    {
        var changes = new List<Observation>();
        bool partial = false;
        foreach (var series in data.Items())
        {
            foreach (var row in series.Items())
            {
                if (row.Text("entity_id") is string entity && entity != id) continue;
                var stamp = attribute is null ? row.Text("last_changed") : row.Text("last_updated");
                if (!DateTimeOffset.TryParse(stamp ?? row.Text("last_changed"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
                { partial = true; continue; }
                if (at >= window.End) continue;
                var state = row.Text("state");
                string? value = state;
                if (attribute != null)
                {
                    var field = row.Field("attributes").Field(attribute);
                    value = field.ValueKind switch
                    {
                        JsonValueKind.String => field.GetString(),
                        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => field.GetRawText(),
                        _ => null
                    };
                    if (state is "unavailable" or "unknown") value = null;
                }
                if (attribute != null && value?.Length > 512) { value = null; partial = true; }
                changes.Add(new(at, value, at <= window.Start));
            }
        }
        var result = new List<Observation>();
        foreach (var point in changes.OrderBy(x => x.At))
        {
            if (point.Baseline)
            {
                result.Clear();
                result.Add(point with { At = window.Start });
            }
            else if (result.Count == 0 || result[^1].Value != point.Value) result.Add(point);
        }
        if (result.Count > cap)
        {
            result.RemoveRange(0, result.Count - cap);
            partial = true;
        }
        return new(id, window, result, partial, attribute);
    }

    internal double Seconds(string? value) => rows.Select((r, i) => r.Value == value ?
        ((i + 1 == rows.Count ? range.End : rows[i + 1].At) - r.At).TotalSeconds : 0).Sum();

    internal object Statistics()
    {
        var numbers = rows.Select((r, i) => new
        {
            value = double.TryParse(r.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? (double?)n : null,
            seconds = ((i + 1 < rows.Count ? rows[i + 1].At : range.End) - r.At).TotalSeconds
        }).Where(x => x.value.HasValue && x.seconds > 0).ToArray();
        var seconds = numbers.Sum(n => n.seconds);
        var mean = seconds > 0 ? numbers.Sum(n => n.value!.Value * (n.seconds / seconds)) : (double?)null;
        return new
        {
            source = "history",
            summary = Summary,
            numericSeconds = seconds,
            min = numbers.Min(n => n.value),
            max = numbers.Max(n => n.value),
            timeWeightedMean = mean is double d && double.IsFinite(d) ? mean : null
        };
    }

    internal object? Latest(string? target = null) => rows.LastOrDefault(r => !r.Baseline && (target == null || r.Value == target))
        is { } last ? new { at = range.Stamp(last.At), value = ToolData.Short(last.Value) } : null;
}
