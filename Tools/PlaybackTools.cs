using System.ComponentModel;
using System.Text.Json;
using HomeAssistantMCPSharp.Services;
using ModelContextProtocol.Server;

namespace HomeAssistantMCPSharp.Tools;

public static partial class MediaTools
{
    internal static readonly Dictionary<string, int> Features = new()
    {
        ["pause"] = 1,
        ["seek"] = 2,
        ["volume"] = 4,
        ["mute"] = 8,
        ["previous"] = 16,
        ["next"] = 32,
        ["turn_on"] = 128,
        ["turn_off"] = 256,
        ["play_media"] = 512,
        ["volume_step"] = 1024,
        ["select_source"] = 2048,
        ["stop"] = 4096,
        ["clear_playlist"] = 8192,
        ["play"] = 16384,
        ["shuffle"] = 32768,
        ["sound_mode"] = 65536,
        ["browse"] = 131072,
        ["repeat"] = 262144,
        ["group"] = 524288,
        ["announce"] = 1048576,
        ["enqueue"] = 2097152,
        ["search"] = 4194304
    };

    internal static string[] Capabilities(JsonElement state) => Features
        .Where(f => ((int)(state.Field("attributes").Number("supported_features") ?? 0) & f.Value) != 0)
        .Select(f => f.Key).ToArray();

    [McpServerTool(Name = "ha_media_capabilities"), Description("Diagnose a quiet or unavailable player. Shows controls, volume, mute, browser audio restrictions and queue support.")]
    public static async Task<string> Capabilities(HomeAssistantService svc, string entityId, CancellationToken ct = default)
    {
        svc.Require(entityId, "media_player");
        var state = await svc.ReadState(entityId, ct);
        var a = state.Field("attributes");
        var volume = a.Number("volume_level");
        return JsonOpts.Serialize(new
        {
            entityId,
            state = state.Text("state"),
            capabilities = Capabilities(state),
            volume,
            muted = a.Field("is_volume_muted").ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => (bool?)null },
            lowVolume = volume is <= 0.1,
            interactionRequired = a.Flag("audio_interaction_required"),
            group = a.Field("group_members").Items().Select(x => x.GetString()).Where(x => svc.Permitted(x)).Take(12)
        });
    }

    [McpServerTool(Name = "ha_media_play"), Description("Resume the loaded item. To play something new use ha_search_media or ha_random_media followed by ha_play_media.")]
    public static Task<string> Resume(HomeAssistantService svc, string entityId, CancellationToken ct = default) =>
        Control(svc, entityId, "media_play", null, ct);

    [McpServerTool(Name = "ha_media_pause"), Description("Pause without toggling an already paused player.")]
    public static Task<string> Pause(HomeAssistantService svc, string entityId, CancellationToken ct = default) =>
        Control(svc, entityId, "media_pause", null, ct);

    [McpServerTool(Name = "ha_media_seek"), Description("Seek to a position in seconds.")]
    public static Task<string> Seek(HomeAssistantService svc, string entityId, double seconds, CancellationToken ct = default) =>
        Control(svc, entityId, "media_seek", new() { ["seek_position"] = double.IsFinite(seconds) && seconds >= 0 ? seconds : throw new ArgumentOutOfRangeException(nameof(seconds)) }, ct);

    [McpServerTool(Name = "ha_media_shuffle"), Description("Enable or disable shuffle.")]
    public static Task<string> Shuffle(HomeAssistantService svc, string entityId, bool enabled, CancellationToken ct = default) =>
        Control(svc, entityId, "shuffle_set", new() { ["shuffle"] = enabled }, ct);

    [McpServerTool(Name = "ha_media_repeat"), Description("Set repeat mode to off, one or all.")]
    public static Task<string> Repeat(HomeAssistantService svc, string entityId, string mode, CancellationToken ct = default) =>
        Control(svc, entityId, "repeat_set", new() { ["repeat"] = mode is "off" or "one" or "all" ? mode : throw new ArgumentException("Choose off, one or all.") }, ct);

    [McpServerTool(Name = "ha_media_mute"), Description("Mute or unmute without changing the saved volume.")]
    public static Task<string> Mute(HomeAssistantService svc, string entityId, bool muted, CancellationToken ct = default) =>
        Control(svc, entityId, "volume_mute", new() { ["is_volume_muted"] = muted }, ct);

    [McpServerTool(Name = "ha_media_clear_queue"), Description("Clear the playback queue on a supported player.")]
    public static Task<string> Clear(HomeAssistantService svc, string entityId, CancellationToken ct = default) =>
        Control(svc, entityId, "clear_playlist", null, ct);

    [McpServerTool(Name = "ha_media_group"), Description("Join speakers to a leader. To leave a group pass leave=true and just the departing player's ID.")]
    public static Task<string> Group(HomeAssistantService svc, string entityId, string[]? members = null, bool leave = false, CancellationToken ct = default)
    {
        if (leave && members is { Length: > 0 } || !leave && members is not { Length: > 0 and <= 16 })
            throw new ArgumentException("Supply 1–16 members when joining and none when leaving.");
        foreach (var member in members ?? [])
        {
            svc.Require(member, "media_player");
            if (member == entityId) throw new ArgumentException("The leader cannot also be a member.");
        }
        return Control(svc, entityId, leave ? "unjoin" : "join", leave ? null : new() { ["group_members"] = members }, ct);
    }

    internal static async Task<string> Control(HomeAssistantService svc, string id, string action, Dictionary<string, object?>? args,
        CancellationToken ct, string? title = null)
    {
        EnsureWriteAndServices(svc, action);
        svc.Require(id, "media_player");
        args ??= [];
        var before = svc.Options.EnableStates ? await svc.ReadState(id, ct) : default;
        var initial = before.Text("state");
        if (initial is "unavailable" or "unknown") return JsonOpts.Serialize(new { status = "unavailable", entityId = id });
        var feature = action switch
        {
            "media_play" => "play",
            "media_pause" => "pause",
            "media_stop" => "stop",
            "media_seek" => "seek",
            "media_previous_track" => "previous",
            "media_next_track" => "next",
            "volume_set" => "volume",
            "volume_mute" => "mute",
            "repeat_set" => "repeat",
            "shuffle_set" => "shuffle",
            "join" or "unjoin" => "group",
            _ => action
        };
        bool Matches(JsonElement current)
        {
            var state = current.Text("state");
            var a = current.Field("attributes");
            bool Near(string field, string key, double tolerance) => a.Number(field) is double value &&
                Math.Abs(value - (double)args[key]!) <= tolerance;
            bool Is(string key) => a.Field(key).ValueKind != JsonValueKind.Undefined &&
                a.Field(key).GetRawText() == JsonSerializer.Serialize(args[key]);
            return action switch
            {
                "media_play" => state == "playing",
                "media_pause" => state == "paused",
                "media_play_pause" => state == (initial == "playing" ? "paused" : "playing"),
                "media_stop" => state is "idle" or "off",
                "media_seek" => Near("media_position", "seek_position", 2),
                "volume_set" => Near("volume_level", "volume_level", .005),
                "volume_mute" => Is("is_volume_muted"),
                "repeat_set" => Is("repeat"),
                "shuffle_set" => Is("shuffle"),
                "select_source" => a.Text("source") == (string?)args["source"],
                "join" => ((string[])args["group_members"]!).All(x => a.Field("group_members").Items().Any(m => m.GetString() == x)),
                "unjoin" => a.Field("group_members").ValueKind == JsonValueKind.Array && a.Field("group_members").GetArrayLength() <= 1,
                "play_media" => state == "playing" && (a.Text("media_content_id") == (string?)args["media_content_id"] &&
                    (initial != "playing" || before.Field("attributes").Text("media_content_id") != a.Text("media_content_id")) ||
                    !string.IsNullOrEmpty(title) && a.Text("media_title") == title && before.Field("attributes").Text("media_title") != title),
                "media_next_track" or "media_previous_track" => a.Text("media_content_id") is string now &&
                    before.Field("attributes").Text("media_content_id") is string old && now != old,
                _ => false
            };
        }
        if (action is not ("media_play_pause" or "play_media") && Matches(before))
            return JsonOpts.Serialize(new { entityId = id, status = "already_set", state = initial });
        var caps = Capabilities(before);
        if (before.Field("attributes").Number("supported_features") != null &&
            (Features.ContainsKey(feature) && !caps.Contains(feature) ||
             args.ContainsKey("enqueue") && !caps.Contains("enqueue") ||
             args.GetValueOrDefault("announce") is true && !caps.Contains("announce")))
            return JsonOpts.Serialize(new { entityId = id, status = "unsupported", action, capabilities = caps });
        args["entity_id"] = id;
        try
        {
            await svc.PostJsonAsync("api/services/media_player/" + action, args, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
        {
            return JsonOpts.Serialize(new { entityId = id, status = "unconfirmed", reason = "No successful service response. Check the player before retrying." });
        }
        if (!svc.Options.EnableStates || action == "clear_playlist" || args.GetValueOrDefault("enqueue") is "add" or "next" ||
            args.GetValueOrDefault("announce") is true)
            return JsonOpts.Serialize(new { entityId = id, status = "accepted", verified = false });
        var observed = before;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                if (attempt > 0) await Task.Delay(300, deadline.Token);
                observed = await svc.ReadState(id, deadline.Token);
                if (Matches(observed)) return JsonOpts.Serialize(new { entityId = id, status = "confirmed", state = observed.Text("state") });
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or JsonException) { }
        return JsonOpts.Serialize(new
        {
            entityId = id,
            status = "unconfirmed",
            state = observed.Text("state"),
            reason = "The command was sent but the requested change could not be verified. Check the player before retrying."
        });
    }
}
