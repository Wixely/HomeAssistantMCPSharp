using System.ComponentModel;
using System.Text.Json;
using HomeAssistantMCPSharp.Services;
using ModelContextProtocol.Server;

namespace HomeAssistantMCPSharp.Tools;

[McpServerToolType]
public static class DeviceTools
{
    internal static string Normalize(string? name) => new((name ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static async Task<Dictionary<string, JsonElement>> Registry(IHomeAssistantCommands ws, string kind, string key, CancellationToken ct)
    {
        var result = await ws.SendCommandAsync(new Dictionary<string, object?> { ["type"] = "config/" + kind + "_registry/list" }, ct);
        return result.Items().Where(r => r.Text(key) != null).ToDictionary(r => r.Text(key)!);
    }

    [McpServerTool(Name = "ha_find_devices"), Description("Resolve names, aliases and rooms. For a speaker use domain media_player and capability play_media. Keep an explicitly named player. Ask if the best matches tie.")]
    public static async Task<string> Find(HomeAssistantService svc, IHomeAssistantCommands ws, string? query = null, string? room = null,
        string? domain = null, string? capability = null, int offset = 0, int limit = 8, CancellationToken ct = default)
    {
        if (!svc.Options.EnableStates) throw new InvalidOperationException("State tools are disabled.");
        if (capability != null && !MediaTools.Features.ContainsKey(capability))
            throw new ArgumentException("Choose a media capability such as play_media, browse, volume or announce.");
        if (capability != null) domain = "media_player";
        var states = await svc.GetJsonAsync("api/states", ct);
        Dictionary<string, JsonElement> entities = [], devices = [], areas = [];
        var registry = "disabled";
        if (svc.Options.EnableRegistry)
        {
            try
            {
                entities = await Registry(ws, "entity", "entity_id", ct);
                devices = await Registry(ws, "device", "id", ct);
                areas = await Registry(ws, "area", "area_id", ct);
                registry = "available";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is InvalidOperationException or System.Net.WebSockets.WebSocketException or OperationCanceledException)
            { registry = "incomplete"; }
        }
        var term = Normalize(query);
        var place = Normalize(room);
        var preferred = svc.Options.PreferredPlayers.FirstOrDefault(p => Normalize(p.Key) == (place == "" ? "default" : place)).Value;
        var matches = new List<(int Rank, string Id, string? Device, object Row)>();
        foreach (var state in states.Items())
        {
            if (state.Text("entity_id") is not string id || !svc.Permitted(id) ||
                domain != null && !id.StartsWith(domain + ".", StringComparison.Ordinal)) continue;
            var entry = entities.GetValueOrDefault(id);
            var deviceId = entry.Text("device_id");
            var device = devices.GetValueOrDefault(deviceId ?? "");
            var areaId = entry.Text("area_id") ?? device.Text("area_id");
            var area = areas.GetValueOrDefault(areaId ?? "").Text("name") ?? areaId;
            var name = state.Field("attributes").Text("friendly_name") ?? id;
            var aliases = svc.Options.DeviceAliases.Where(p => p.Value == id).Select(p => p.Key)
                .Concat(entry.Field("aliases").Items().Select(x => x.GetString())).ToArray();
            if (place != "" && Normalize(area) != place && Normalize(areaId) != place &&
                !(area == null && (id == preferred || Normalize(name).Contains(place)))) continue;
            var caps = MediaTools.Capabilities(state);
            if (capability != null && !caps.Contains(capability)) continue;
            var names = aliases.Append(name).Append(id).Append(id.Split('.')[1]).Append(device.Text("name_by_user") ?? device.Text("name"))
                .Select(Normalize).ToArray();
            var rank = term == "" ? (id == preferred ? 2 : 1) : id == query ? 5 : names.Contains(term) ? 4 :
                names.Any(n => n.Contains(term)) ? 3 : Normalize(area) == term ? 2 : 0;
            if (rank == 0) continue;
            matches.Add((rank, id, deviceId, new
            {
                entityId = id,
                name = ToolData.Short(name),
                room = area,
                state = state.Text("state"),
                preferred = id == preferred,
                platform = entry.Text("platform"),
                aliases = aliases.Take(3).Select(a => ToolData.Short(a, 32)),
                canPlay = caps.Contains("play_media"),
                canBrowse = caps.Contains("browse")
            }));
        }
        var ordered = matches.OrderByDescending(x => x.Rank).ThenBy(x => x.Id, StringComparer.Ordinal).ToList();
        var peers = ordered.Where(x => x.Device != null).ToLookup(x => x.Device);
        var rows = ordered.Select(x => new
        {
            device = x.Row,
            sameDeviceAs = x.Device == null ? null :
            peers[x.Device].FirstOrDefault(y => y.Id != x.Id).Id
        }).ToArray();
        return ToolData.Page(rows, offset, Math.Min(limit, svc.Options.MaxStatesReturned), new
        {
            registry,
            ambiguous = ordered.Count > 1 && ordered[0].Rank == ordered[1].Rank,
            newPlayback = domain == "media_player" ? "ha_random_media or ha_search_media then ha_play_media" : null
        });
    }

    [McpServerTool(Name = "ha_device_diagnostics"), Description("Check availability, last update and last change. For speakers check mute, low volume and required browser interaction. A quiet sensor may simply be unchanged.")]
    public static async Task<string> Diagnostics(HomeAssistantService svc, string entityId, CancellationToken ct = default)
    {
        if (!svc.Options.EnableDiagnostics) throw new InvalidOperationException("Diagnostic tools are disabled.");
        var state = await svc.ReadState(entityId, ct);
        var a = state.Field("attributes");
        var issues = new List<string>();
        if (state.Text("state") is "unavailable" or "unknown") issues.Add("Check ha_device_availability and ha_related_events.");
        if (a.Flag("is_volume_muted")) issues.Add("Muted");
        if (a.Number("volume_level") <= .1) issues.Add("Low volume");
        if (a.Flag("audio_interaction_required")) issues.Add("Enable audio in the browser.");
        return JsonOpts.Serialize(new
        {
            entityId,
            state = state.Text("state"),
            lastUpdated = state.Text("last_updated"),
            lastChanged = state.Text("last_changed"),
            issues,
            next = new[] { "ha_state_cause", "ha_related_automations" }
        });
    }

    [McpServerTool(Name = "ha_set_power"), Description("Set a light, switch or fan on or off once and verify the resulting state. Prefer this to toggling.")]
    public static async Task<string> Power(HomeAssistantService svc, string entityId, bool on, CancellationToken ct = default)
    {
        svc.Require(entityId);
        if (entityId.Split('.')[0] is not ("light" or "switch" or "fan")) throw new ArgumentException("Use a light, switch or fan.");
        svc.EnsureWriteAllowed("ha_set_power");
        if (!svc.Options.EnableServices || !svc.Options.EnableShortcuts) throw new InvalidOperationException("Service shortcuts are disabled.");
        var before = (await svc.ReadState(entityId, ct)).Text("state");
        var expected = on ? "on" : "off";
        if (before == expected || before is "unknown" or "unavailable")
            return JsonOpts.Serialize(new { entityId, status = before == expected ? "already_set" : "unavailable" });
        if (on) await ShortcutTools.TurnOn(svc, entityId, ct);
        else await ShortcutTools.TurnOff(svc, entityId, ct);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            for (int i = 0; i < 8; i++)
            {
                if ((await svc.ReadState(entityId, budget.Token)).Text("state") == expected)
                    return JsonOpts.Serialize(new { entityId, status = "confirmed", state = expected });
                await Task.Delay(300, budget.Token);
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException) { }
        return JsonOpts.Serialize(new { entityId, status = "unconfirmed" });
    }
}
