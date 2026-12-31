using System.ComponentModel;
using System.Text.Json;
using HomeAssistantMCPSharp.Services;
using ModelContextProtocol.Server;

namespace HomeAssistantMCPSharp.Tools;

/// <summary>
/// Media-player and text-to-speech tools.
/// Listing / state inspection is derived from GET /api/states (the documented
/// media_player attributes). Transport and play_media go via POST /api/services/media_player/*.
/// TTS uses POST /api/services/tts/speak.
/// </summary>
[McpServerToolType]
public static partial class MediaTools
{
    // ---- listing & inspection ------------------------------------------

    [McpServerTool(Name = "ha_list_media_players"),
     Description("List permitted players with state, name, title, artist, volume and source. Supply limit for paging. Use ha_find_devices for aliases and rooms.")]
    public static async Task<string> ListMediaPlayers(
        HomeAssistantService svc,
        [Description("Optional state filter: 'playing', 'paused', 'idle', 'on', 'off'. Case-insensitive.")] string? stateFilter = null, int offset = 0, int? limit = null,
        CancellationToken ct = default)
    {
        if (!svc.Options.EnableStates) throw new InvalidOperationException("State tools are disabled.");
        var json = await svc.GetJsonAsync("api/states", ct);
        if (json.ValueKind != JsonValueKind.Array) return JsonOpts.Serialize(json);

        var rows = new List<object>();
        foreach (var el in json.EnumerateArray())
        {
            if (!el.TryGetProperty("entity_id", out var idEl)) continue;
            var entityId = idEl.GetString();
            if (entityId is null || !svc.Permitted(entityId) || !entityId.StartsWith("media_player.", StringComparison.OrdinalIgnoreCase)) continue;

            var state = el.TryGetProperty("state", out var s) ? s.GetString() : null;
            if (stateFilter is not null && !string.Equals(state, stateFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            rows.Add(ProjectMediaPlayer(entityId, state, el));
        }
        return limit != null || offset != 0 ? ToolData.Page(rows, offset, limit ?? 8) : JsonOpts.Serialize(rows);
    }

    [McpServerTool(Name = "ha_get_media_player"),
     Description("Get the detailed state of a single media_player entity — what's playing, volume, source, supported features.")]
    public static async Task<string> GetMediaPlayer(
        HomeAssistantService svc,
        [Description("media_player entity id, e.g. 'media_player.living_room'.")] string entityId,
        CancellationToken ct = default)
    {
        if (!svc.Options.EnableStates) throw new InvalidOperationException("State tools are disabled.");
        svc.Require(entityId, "media_player");
        var json = await svc.GetJsonAsync($"api/states/{Uri.EscapeDataString(entityId)}", ct);
        var state = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("state", out var s) ? s.GetString() : null;
        return JsonOpts.Serialize(ProjectMediaPlayer(entityId, state, json, full: true));
    }

    [McpServerTool(Name = "ha_list_media_sources"),
     Description("Return the available input sources and sound modes for a media_player (source_list and sound_mode_list attributes).")]
    public static async Task<string> ListMediaSources(
        HomeAssistantService svc,
        [Description("media_player entity id.")] string entityId,
        CancellationToken ct = default)
    {
        if (!svc.Options.EnableStates) throw new InvalidOperationException("State tools are disabled.");
        svc.Require(entityId, "media_player");
        var json = await svc.GetJsonAsync($"api/states/{Uri.EscapeDataString(entityId)}", ct);

        string[] sources = Array.Empty<string>();
        string[] soundModes = Array.Empty<string>();
        string? currentSource = null;
        string? currentSoundMode = null;
        if (json.ValueKind == JsonValueKind.Object && json.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
        {
            sources = ReadStringArray(attrs, "source_list");
            soundModes = ReadStringArray(attrs, "sound_mode_list");
            if (attrs.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.String) currentSource = src.GetString();
            if (attrs.TryGetProperty("sound_mode", out var sm) && sm.ValueKind == JsonValueKind.String) currentSoundMode = sm.GetString();
        }
        return JsonOpts.Serialize(new
        {
            entity_id = entityId,
            current_source = currentSource,
            sources,
            current_sound_mode = currentSoundMode,
            sound_modes = soundModes,
        });
    }

    // ---- transport -----------------------------------------------------

    [McpServerTool(Name = "ha_media_play_pause"),
     Description("Toggle only if explicitly requested. Use ha_media_play to resume or ha_play_media for new content. Calls media_player.media_play_pause. Requires write mode.")]
    public static Task<string> MediaPlayPause(HomeAssistantService svc, [Description("media_player entity id.")] string entityId, CancellationToken ct = default)
        => Control(svc, entityId, "media_play_pause", null, ct);

    [McpServerTool(Name = "ha_media_stop"),
     Description("Stop playback on a media_player. Calls media_player.media_stop. Requires write mode.")]
    public static Task<string> MediaStop(HomeAssistantService svc, [Description("media_player entity id.")] string entityId, CancellationToken ct = default)
        => Control(svc, entityId, "media_stop", null, ct);

    [McpServerTool(Name = "ha_media_next"),
     Description("Skip to the next track on a media_player. Calls media_player.media_next_track. Requires write mode.")]
    public static Task<string> MediaNext(HomeAssistantService svc, [Description("media_player entity id.")] string entityId, CancellationToken ct = default)
        => Control(svc, entityId, "media_next_track", null, ct);

    [McpServerTool(Name = "ha_media_previous"),
     Description("Go to the previous track on a media_player. Calls media_player.media_previous_track. Requires write mode.")]
    public static Task<string> MediaPrevious(HomeAssistantService svc, [Description("media_player entity id.")] string entityId, CancellationToken ct = default)
        => Control(svc, entityId, "media_previous_track", null, ct);

    [McpServerTool(Name = "ha_media_volume"),
     Description("Set a media_player's volume 0.0-1.0. Calls media_player.volume_set. Requires write mode.")]
    public static Task<string> MediaVolume(
        HomeAssistantService svc,
        [Description("media_player entity id.")] string entityId,
        [Description("Volume level 0.0 (mute) to 1.0 (max).")] double volumeLevel,
        CancellationToken ct = default)
        => Control(svc, entityId, "volume_set",
            new Dictionary<string, object?> { ["volume_level"] = Math.Clamp(volumeLevel, 0.0, 1.0) }, ct);

    [McpServerTool(Name = "ha_media_select_source"),
     Description("Select an input source on a media_player. Calls media_player.select_source. Requires write mode.")]
    public static Task<string> MediaSelectSource(
        HomeAssistantService svc,
        [Description("media_player entity id.")] string entityId,
        [Description("Source name (must match the entity's available source_list).")] string source,
        CancellationToken ct = default)
        => Control(svc, entityId, "select_source",
            new Dictionary<string, object?> { ["source"] = source }, ct);

    // ---- play_media ----------------------------------------------------

    [McpServerTool(Name = "ha_play_media"),
     Description("Start a new track or playlist. Prefer a mediaRef from ha_browse_media, ha_search_media or ha_random_media. Alternatively provide a known mediaContentId and mediaContentType. Use ha_media_play to resume.")]
    public static async Task<string> PlayMedia(HomeAssistantService svc, McpServer server, MediaReferences refs,
        string entityId, string? mediaContentId = null, string? mediaContentType = null, string? mediaRef = null,
        [Description("Queue operation: play, next, add or replace.")] string? enqueue = null,
        bool? announce = null, string? extraJson = null, CancellationToken ct = default)
    {
        EnsureWriteAndServices(svc, "ha_play_media");
        svc.Require(entityId, "media_player");
        string? title = null;
        if (mediaRef != null)
        {
            if (!svc.Options.EnableMediaLibrary || mediaContentId != null || mediaContentType != null)
                throw new ArgumentException("Use one library reference or a content ID and type.");
            var item = refs.Resolve(MediaReferences.Session(server), entityId, mediaRef, false);
            if (item.Library != null) svc.Require(item.Library, "media_player");
            (mediaContentId, mediaContentType, title) = (item.Id, item.Type, item.Title);
        }
        if (string.IsNullOrWhiteSpace(mediaContentId) || string.IsNullOrWhiteSpace(mediaContentType))
            throw new ArgumentException("Specify mediaRef or both mediaContentId and mediaContentType.");
        if (enqueue is not (null or "play" or "replace" or "next" or "add")) throw new ArgumentException("Invalid queue operation.");
        var body = new Dictionary<string, object?>
        {
            ["media_content_id"] = mediaContentId,
            ["media_content_type"] = mediaContentType
        };
        if (!string.IsNullOrWhiteSpace(enqueue)) body["enqueue"] = enqueue;
        if (announce.HasValue) body["announce"] = announce.Value;
        if (!string.IsNullOrWhiteSpace(extraJson))
        {
            using var doc = JsonDocument.Parse(extraJson);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name is not ("extra" or "metadata"))
                    throw new ArgumentException("Only extra and metadata parameters are allowed.");
                body[prop.Name] = prop.Value.Clone();
            }
        }
        return await Control(svc, entityId, "play_media", body, ct, title);
    }

    // ---- TTS -----------------------------------------------------------

    [McpServerTool(Name = "ha_list_tts_engines"),
     Description("List configured TTS engines (entities in the 'tts' domain) with their default language and available voices/options where exposed. Derived from GET /api/states.")]
    public static async Task<string> ListTtsEngines(HomeAssistantService svc, CancellationToken ct = default)
    {
        if (!svc.Options.EnableStates) throw new InvalidOperationException("State tools are disabled.");
        var json = await svc.GetJsonAsync("api/states", ct);
        if (json.ValueKind != JsonValueKind.Array) return JsonOpts.Serialize(json);

        var rows = new List<object>();
        foreach (var el in json.EnumerateArray())
        {
            if (!el.TryGetProperty("entity_id", out var idEl)) continue;
            var entityId = idEl.GetString();
            if (entityId is null || !svc.Permitted(entityId) || !entityId.StartsWith("tts.", StringComparison.OrdinalIgnoreCase)) continue;

            string? friendly = null, defaultLang = null;
            string[] supportedLanguages = Array.Empty<string>();
            string[] voices = Array.Empty<string>();
            if (el.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
            {
                if (attrs.TryGetProperty("friendly_name", out var fn) && fn.ValueKind == JsonValueKind.String) friendly = fn.GetString();
                if (attrs.TryGetProperty("default_language", out var dl) && dl.ValueKind == JsonValueKind.String) defaultLang = dl.GetString();
                supportedLanguages = ReadStringArray(attrs, "supported_languages");
                voices = ReadStringArray(attrs, "supported_voices");
            }
            var state = el.TryGetProperty("state", out var s) ? s.GetString() : null;
            rows.Add(new
            {
                entity_id = entityId,
                friendly_name = friendly,
                state,
                default_language = defaultLang,
                supported_languages = supportedLanguages,
                supported_voices = voices,
            });
        }
        return JsonOpts.Serialize(rows);
    }

    [McpServerTool(Name = "ha_speak"),
     Description("Speak text through a media_player using a TTS engine. Calls tts.speak (modern HA TTS action). " +
                 "Use ha_list_tts_engines to find a tts.* entity to use as the engine. Requires write mode.")]
    public static async Task<string> Speak(
        HomeAssistantService svc,
        [Description("TTS engine entity id, e.g. 'tts.google_translate_en_com' or 'tts.home_assistant_cloud'.")] string ttsEntityId,
        [Description("Target media_player entity id, e.g. 'media_player.living_room'.")] string mediaPlayerEntityId,
        [Description("The text to speak.")] string message,
        [Description("Optional language code, e.g. 'en', 'en-GB'. Defaults to the engine's configured language.")] string? language = null,
        [Description("Whether HA should cache the generated audio. Defaults to true.")] bool cache = true,
        [Description("Optional engine-specific options JSON, e.g. '{\"voice\":\"...\"}'.")] string? optionsJson = null,
        CancellationToken ct = default)
    {
        EnsureWriteAndServices(svc, "ha_speak");
        svc.Require(ttsEntityId, "tts");
        svc.Require(mediaPlayerEntityId, "media_player");
        if (string.IsNullOrWhiteSpace(message)) throw new ArgumentException("message is required.", nameof(message));

        var body = new Dictionary<string, object?>
        {
            ["entity_id"] = ttsEntityId,
            ["media_player_entity_id"] = mediaPlayerEntityId,
            ["message"] = message,
            ["cache"] = cache,
        };
        if (!string.IsNullOrWhiteSpace(language)) body["language"] = language;
        if (!string.IsNullOrWhiteSpace(optionsJson))
        {
            using var doc = JsonDocument.Parse(optionsJson);
            body["options"] = doc.RootElement.Clone();
        }
        var result = await svc.PostJsonAsync("api/services/tts/speak", body, ct);
        return JsonOpts.Serialize(result);
    }

    // ---- helpers -------------------------------------------------------

    private static object ProjectMediaPlayer(string entityId, string? state, JsonElement el, bool full = false)
    {
        string? friendly = null;
        string? mediaTitle = null, mediaArtist = null, mediaAlbum = null, mediaContentType = null, mediaContentId = null;
        string? source = null, soundMode = null;
        double? volume = null;
        bool? muted = null;
        double? duration = null, position = null;
        int? supportedFeatures = null;
        string[] sourceList = Array.Empty<string>();
        string[] soundModeList = Array.Empty<string>();

        if (el.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
        {
            if (attrs.TryGetProperty("friendly_name", out var fn) && fn.ValueKind == JsonValueKind.String) friendly = fn.GetString();
            if (attrs.TryGetProperty("media_title", out var mt) && mt.ValueKind == JsonValueKind.String) mediaTitle = mt.GetString();
            if (attrs.TryGetProperty("media_artist", out var ma) && ma.ValueKind == JsonValueKind.String) mediaArtist = ma.GetString();
            if (attrs.TryGetProperty("media_album_name", out var mal) && mal.ValueKind == JsonValueKind.String) mediaAlbum = mal.GetString();
            if (attrs.TryGetProperty("media_content_type", out var mct) && mct.ValueKind == JsonValueKind.String) mediaContentType = mct.GetString();
            if (attrs.TryGetProperty("media_content_id", out var mci) && mci.ValueKind == JsonValueKind.String) mediaContentId = mci.GetString();
            if (attrs.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.String) source = src.GetString();
            if (attrs.TryGetProperty("sound_mode", out var sm) && sm.ValueKind == JsonValueKind.String) soundMode = sm.GetString();
            if (attrs.TryGetProperty("volume_level", out var v) && v.ValueKind == JsonValueKind.Number) volume = v.GetDouble();
            if (attrs.TryGetProperty("is_volume_muted", out var im) && (im.ValueKind == JsonValueKind.True || im.ValueKind == JsonValueKind.False)) muted = im.GetBoolean();
            if (attrs.TryGetProperty("media_duration", out var d) && d.ValueKind == JsonValueKind.Number) duration = d.GetDouble();
            if (attrs.TryGetProperty("media_position", out var p) && p.ValueKind == JsonValueKind.Number) position = p.GetDouble();
            if (attrs.TryGetProperty("supported_features", out var sf) && sf.ValueKind == JsonValueKind.Number) supportedFeatures = sf.GetInt32();
            if (full)
            {
                sourceList = ReadStringArray(attrs, "source_list");
                soundModeList = ReadStringArray(attrs, "sound_mode_list");
            }
        }
        return full
            ? new
            {
                entity_id = entityId,
                friendly_name = friendly,
                state,
                volume_level = volume,
                muted,
                source,
                source_list = sourceList,
                sound_mode = soundMode,
                sound_mode_list = soundModeList,
                media_title = mediaTitle,
                media_artist = mediaArtist,
                media_album = mediaAlbum,
                media_duration = duration,
                media_position = position,
                media_content_type = mediaContentType,
                media_content_id = mediaContentId,
                supported_features = supportedFeatures,
            }
            : (object)new
            {
                entity_id = entityId,
                friendly_name = friendly,
                state,
                volume_level = volume,
                source,
                media_title = mediaTitle,
                media_artist = mediaArtist,
            };
    }

    private static string[] ReadStringArray(JsonElement attrs, string name)
    {
        if (!attrs.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return Array.Empty<string>();
        var list = new List<string>(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                list.Add(s);
        return list.ToArray();
    }

    private static void EnsureWriteAndServices(HomeAssistantService svc, string toolName)
    {
        if (!svc.Options.EnableShortcuts) throw new InvalidOperationException("Shortcut tools are disabled.");
        if (!svc.Options.EnableServices) throw new InvalidOperationException("Service tools are disabled.");
        svc.EnsureWriteAllowed(toolName);
    }
}
