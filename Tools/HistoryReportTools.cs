using System.ComponentModel;
using System.Text.Json;
using HomeAssistantMCPSharp.Services;
using ModelContextProtocol.Server;

namespace HomeAssistantMCPSharp.Tools;

[McpServerToolType]
public static class HistoryReportTools
{
    private const string Period = "Use yesterday, overnight, last weekend, last N hours/days, an ISO date or start..end in Home Assistant time. Raw history covers up to 32 days.";

    private static async Task<EntityHistory> Read(HomeAssistantService svc, string entityId, string period, string? attribute, CancellationToken ct)
    {
        svc.Require(entityId);
        return await EntityHistory.Load(svc, entityId, await HistoryWindow.Read(svc, period, ct), attribute, ct);
    }

    [McpServerTool(Name = "ha_state_at_time"), Description("Look up a state or scalar attribute at an ISO timestamp or local time such as yesterday at 8pm.")]
    public static async Task<string> At(HomeAssistantService svc, string entityId, string instant, string? attribute = null, CancellationToken ct = default)
    {
        var w = await HistoryWindow.Read(svc, instant + "..now", ct);
        if (w.End - w.Start > TimeSpan.FromSeconds(1)) w = w with { End = w.Start.AddSeconds(1) };
        var h = await EntityHistory.Load(svc, entityId, w, attribute, ct);
        var value = h.Rows.FirstOrDefault(r => r.Baseline)?.Value;
        return JsonOpts.Serialize(new { entityId, attribute, at = w.Stamp(w.Start), value, status = value == null ? "no_record_at_time" : "recorded" });
    }

    [McpServerTool(Name = "ha_last_state_change"), Description("Find the most recent change, optionally into a particular state. " + Period)]
    public static async Task<string> Last(HomeAssistantService svc, string entityId, string? state = null, string period = "last 24 hours",
        string? attribute = null, CancellationToken ct = default)
    {
        var h = await Read(svc, entityId, period, attribute, ct);
        return JsonOpts.Serialize(new { h.Summary, latest = h.Latest(state) });
    }

    [McpServerTool(Name = "ha_state_count"), Description("Count changes into a state or all transitions. Excludes the initial value. " + Period)]
    public static async Task<string> Count(HomeAssistantService svc, string entityId, string? state = null, string period = "last 24 hours",
        string? attribute = null, CancellationToken ct = default)
    {
        var h = await Read(svc, entityId, period, attribute, ct);
        return JsonOpts.Serialize(new { h.Summary, state, observedCount = h.Rows.Count(r => !r.Baseline && (state == null || state == r.Value)) });
    }

    [McpServerTool(Name = "ha_state_duration"), Description("Total recorded seconds in a state or attribute value. " + Period)]
    public static async Task<string> Duration(HomeAssistantService svc, string entityId, string state, string period = "last 24 hours",
        string? attribute = null, CancellationToken ct = default)
    {
        var h = await Read(svc, entityId, period, attribute, ct);
        return JsonOpts.Serialize(new { h.Summary, state, recordedSeconds = h.Seconds(state) });
    }

    [McpServerTool(Name = "ha_state_timeline"), Description("Show newest changes first, including the final state on each page. Use nextOffset with the same fixed interval. " + Period)]
    public static async Task<string> Timeline(HomeAssistantService svc, string entityId, string period = "last 24 hours",
        string? attribute = null, int offset = 0, int limit = 12, CancellationToken ct = default)
    {
        var w = await HistoryWindow.Read(svc, period, ct);
        var h = await EntityHistory.Load(svc, entityId, w, attribute, ct);
        return ToolData.Page(h.Rows.Reverse().Select(r => new { at = w.Stamp(r.At), value = ToolData.Short(r.Value), initial = r.Baseline }).ToArray(),
            offset, limit, h.Summary);
    }

    [McpServerTool(Name = "ha_device_availability"), Description("Measure unavailable and unknown intervals separately from gaps in recorder data. " + Period)]
    public static async Task<string> Availability(HomeAssistantService svc, string entityId, string period = "last 24 hours", CancellationToken ct = default)
    {
        var w = await HistoryWindow.Read(svc, period, ct);
        var h = await EntityHistory.Load(svc, entityId, w, null, ct);
        return JsonOpts.Serialize(new
        {
            h.Summary,
            unavailableSeconds = h.Seconds("unavailable"),
            unknownSeconds = h.Seconds("unknown"),
            missingSeconds = ((h.Rows.FirstOrDefault()?.At ?? w.End) - w.Start).TotalSeconds + h.Seconds(null),
            outages = h.Rows.Count(r => r.Value == "unavailable"),
            latestOutage = h.Latest("unavailable")
        });
    }

    [McpServerTool(Name = "ha_compare_history"), Description("Compare two periods for one entity. Supply state for durations or omit for numeric summaries. " + Period)]
    public static async Task<string> Compare(HomeAssistantService svc, string entityId, string firstPeriod, string secondPeriod,
        string? state = null, string? attribute = null, CancellationToken ct = default)
    {
        var first = await Read(svc, entityId, firstPeriod, attribute, ct);
        var second = await Read(svc, entityId, secondPeriod, attribute, ct);
        if (state == null) return JsonOpts.Serialize(new { first = first.Statistics(), second = second.Statistics() });
        return JsonOpts.Serialize(new
        {
            state,
            first = new { first.Summary, seconds = first.Seconds(state) },
            second = new { second.Summary, seconds = second.Seconds(state) },
            deltaSeconds = first.Status == "recorded" && second.Status == "recorded" ? second.Seconds(state) - first.Seconds(state) : (double?)null
        });
    }

    [McpServerTool(Name = "ha_state_statistics"), Description("Numeric min, max and time-weighted mean. Auto uses hourly recorder statistics for long or missing state history, up to 366 days. " + Period)]
    public static async Task<string> Statistics(HomeAssistantService svc, IHomeAssistantCommands commands, string entityId, string period = "last 24 hours",
        string? attribute = null, string source = "auto", CancellationToken ct = default)
    {
        if (!svc.Options.EnableHistory) throw new InvalidOperationException("History tools are disabled.");
        svc.Require(entityId);
        if (source is not ("auto" or "history" or "recorder")) throw new ArgumentException("Choose auto, history or recorder.");
        var w = await HistoryWindow.Read(svc, period, ct);
        if (source == "history" || source == "auto" && (attribute != null || w.End - w.Start <= TimeSpan.FromDays(32)))
        {
            var h = await EntityHistory.Load(svc, entityId, w, attribute, ct);
            if (source == "history" || attribute != null || h.Rows.Count != 0) return JsonOpts.Serialize(h.Statistics());
        }
        if (attribute != null) throw new ArgumentException("Recorder statistics cover entity states only.");
        var result = await commands.SendCommandAsync(new Dictionary<string, object?>
        {
            ["type"] = "recorder/statistics_during_period",
            ["statistic_ids"] = new[] { entityId },
            ["period"] = "hour",
            ["start_time"] = w.Start.ToString("O"),
            ["end_time"] = w.End.ToString("O"),
            ["types"] = new[] { "min", "max", "mean" }
        }, ct);
        var hours = result.Field(entityId).Items().Where(r => r.Number("start") >= w.Start.ToUnixTimeMilliseconds()
            && r.Number("end") <= w.End.ToUnixTimeMilliseconds() && r.Number("mean") != null).ToArray();
        return JsonOpts.Serialize(new
        {
            entityId,
            source = "recorder",
            start = w.Stamp(w.Start),
            end = w.Stamp(w.End),
            status = hours.Length == 0 ? "no_numeric_history" : "recorded_hours_only",
            recordedHours = hours.Length,
            min = hours.Min(r => r.Number("min")),
            max = hours.Max(r => r.Number("max")),
            mean = hours.Average(r => r.Number("mean"))
        });
    }
}
