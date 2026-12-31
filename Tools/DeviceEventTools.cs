using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using HomeAssistantMCPSharp.Services;
using ModelContextProtocol.Server;

namespace HomeAssistantMCPSharp.Tools;

[McpServerToolType]
public static class DeviceEventTools
{
    private sealed record Entry(DateTimeOffset At, JsonElement Data);

    private static async Task<Entry[]> Events(HomeAssistantService svc, HistoryWindow w, string? id, CancellationToken ct)
    {
        if (!svc.Options.EnableLogbook) throw new InvalidOperationException("Logbook tools are disabled.");
        if (w.End - w.Start > TimeSpan.FromDays(7)) throw new ArgumentException("Choose up to seven days of logbook events.");
        var path = $"api/logbook/{w.StartQuery}?end_time={w.EndQuery}" + (id == null ? "" : "&entity=" + id);
        using var doc = JsonDocument.Parse(await svc.GetBytesAsync(path, ct: ct));
        var entries = new List<Entry>();
        foreach (var row in doc.RootElement.Items())
        {
            var entity = row.Text("entity_id");
            if (!svc.Permitted(entity) || id != null && id != entity) continue;
            if (!DateTimeOffset.TryParse(row.Text("when"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            {
                if (row.Number("when") is not double seconds) continue;
                at = DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000));
            }
            if (at >= w.Start && at < w.End) entries.Add(new(at, row.Clone()));
        }
        return entries.OrderByDescending(e => e.At).ToArray();
    }

    [McpServerTool(Name = "ha_state_cause"), Description("Look for recorded context for the latest matching state in the logbook. A user context alone cannot identify who acted.")]
    public static async Task<string> Cause(HomeAssistantService svc, string entityId, string period = "last 24 hours", string? state = null, CancellationToken ct = default)
    {
        svc.Require(entityId);
        var w = await HistoryWindow.Read(svc, period, ct);
        var entry = (await Events(svc, w, entityId, ct)).FirstOrDefault(e => e.Data.Text("state") is string s && (state == null || state == s));
        if (entry == null) return JsonOpts.Serialize(new { entityId, status = "no_matching_logbook_entry" });
        var row = entry.Data;
        var origin = row.Text("context_entity_id");
        if (!svc.Permitted(origin)) origin = null;
        var userContext = !string.IsNullOrEmpty(row.Text("context_user_id"));
        var service = row.Text("context_service");
        var evidence = origin != null || userContext || service != null;
        return JsonOpts.Serialize(new
        {
            entityId,
            at = w.Stamp(entry.At),
            state = ToolData.Short(row.Text("state")),
            status = evidence ? "recorded_context" : "unknown_cause",
            origin,
            userContext,
            service
        });
    }

    [McpServerTool(Name = "ha_related_events"), Description("Show nearby events around the latest matching logbook state. Timing alone does not establish a cause.")]
    public static async Task<string> Related(HomeAssistantService svc, string entityId, string period = "last 24 hours", string? state = null,
        int seconds = 60, int offset = 0, int limit = 10, CancellationToken ct = default)
    {
        svc.Require(entityId);
        if (seconds is < 1 or > 600) throw new ArgumentOutOfRangeException(nameof(seconds));
        var w = await HistoryWindow.Read(svc, period, ct);
        var focus = (await Events(svc, w, entityId, ct)).FirstOrDefault(e => e.Data.Text("state") is string s && (state == null || s == state));
        if (focus == null) return JsonOpts.Serialize(new { entityId, status = "no_matching_logbook_entry" });
        var nearby = w with { Start = focus.At.AddSeconds(-seconds), End = focus.At.AddSeconds(seconds) };
        var events = await Events(svc, nearby, null, ct);
        var rows = events.Where(e => e.Data.Text("entity_id") != entityId).OrderBy(e => Math.Abs((e.At - focus.At).TotalSeconds))
            .Select(e => new
            {
                at = w.Stamp(e.At),
                entityId = e.Data.Text("entity_id"),
                state = ToolData.Short(e.Data.Text("state")),
                relation = focus.Data.Text("context_id") is { Length: > 0 } key && e.Data.Text("context_id") == key ? "shared_context" : "nearby_only"
            }).ToArray();
        return ToolData.Page(rows, offset, limit, new { entityId, at = w.Stamp(focus.At), state = focus.Data.Text("state"), seconds });
    }

    [McpServerTool(Name = "ha_related_automations"), Description("Find configured automations, scenes and scripts associated with an entity. Use ha_state_cause for evidence that one ran.")]
    public static async Task<string> Automations(HomeAssistantService svc, IHomeAssistantCommands commands, string entityId,
        int offset = 0, int limit = 10, CancellationToken ct = default)
    {
        if (!svc.Options.EnableRegistry) throw new InvalidOperationException("Registry tools are disabled.");
        svc.Require(entityId);
        var related = await commands.SendCommandAsync(new Dictionary<string, object?>
        {
            ["type"] = "search/related",
            ["item_type"] = "entity",
            ["item_id"] = entityId
        }, ct);
        var ids = new[] { "automation", "script", "scene" }.SelectMany(kind => related.Field(kind).Items())
            .Select(v => v.GetString()).Where(svc.Permitted).Distinct().Order().ToArray();
        return ToolData.Page(ids, offset, limit, new { entityId });
    }
}
