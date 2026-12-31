using System.ComponentModel;
using System.Text.Json;
using HomeAssistantMCPSharp.Services;
using ModelContextProtocol.Server;

namespace HomeAssistantMCPSharp.Tools;

public static partial class MediaTools
{
    [McpServerTool(Name = "ha_announce"), Description("Send a spoken intercom message to 1–12 explicit players. For whole-house announcements confirm the speaker list. Native announce lets supported players resume. Other busy players are skipped unless interrupt is true.")]
    public static async Task<string> Announce(HomeAssistantService svc, string[] entityIds, string message,
        string? ttsEntityId = null, string? language = null, string? voice = null,
        [Description("Optional temporary volume from 0 to 1.")] double? volume = null,
        [Description("Seconds before restoring volume when playback end cannot be observed.")] int holdSeconds = 10,
        [Description("Optional local media-source://media_source/local/ audio file.")] string? chime = null,
        int chimeSeconds = 2, bool interrupt = false, CancellationToken ct = default)
    {
        EnsureWriteAndServices(svc, "ha_announce");
        if (entityIds.Length is < 1 or > 12 || string.IsNullOrWhiteSpace(message) || message.Length > 1000)
            throw new ArgumentException("Supply 1–12 speakers and a message of 1–1000 characters.");
        if (volume is < 0 or > 1 || holdSeconds is < 1 or > 60 || chimeSeconds is < 1 or > 10)
            throw new ArgumentException("Check volume, holdSeconds (1–60) and chimeSeconds (1–10).");
        if (chime != null && (!chime.StartsWith("media-source://media_source/local/", StringComparison.Ordinal) ||
            chime.Contains("..") || chime.IndexOfAny(['?', '#', '%', '\\']) >= 0))
            throw new ArgumentException("Use a local Home Assistant chime path.");
        var engine = ttsEntityId ?? svc.Options.AnnouncementTtsEntity ?? throw new ArgumentException("Choose a TTS engine with ha_list_tts_engines.");
        svc.Require(engine, "tts");
        foreach (var id in entityIds) svc.Require(id, "media_player");
        voice ??= svc.Options.AnnouncementVoice;
        var source = $"media-source://tts/{engine}?message={Uri.EscapeDataString(message)}&cache=false";
        if (language != null) source += "&language=" + Uri.EscapeDataString(language);
        if (voice != null) source += "&tts_options=" + Uri.EscapeDataString(JsonSerializer.Serialize(new { voice }));

        async Task<object> Send(string id)
        {
            double? previous = null;
            bool restore = false, native = false;
            var status = "unconfirmed";
            string? restoration = null;
            Task<JsonElement> Play(string content, bool announce, CancellationToken token) =>
                svc.PostJsonAsync("api/services/media_player/play_media", new
                {
                    entity_id = id,
                    media_content_id = content,
                    media_content_type = "music",
                    announce
                }, token);
            try
            {
                var before = await svc.ReadState(id, ct);
                var a = before.Field("attributes");
                var caps = Capabilities(before);
                native = caps.Contains("announce");
                if (before.Text("state") is "unavailable" or "unknown") return new { id, status = "unavailable" };
                if (a.Flag("is_volume_muted")) return new { id, status = "muted" };
                if (!caps.Contains("play_media")) return new { id, status = "unsupported" };
                if (!native && !interrupt && before.Text("state") is "playing" or "paused" or "buffering")
                    return new { id, status = "busy" };
                previous = a.Number("volume_level");
                if (volume.HasValue && volume != previous)
                {
                    if (previous is not (>= 0 and <= 1) || !caps.Contains("volume"))
                        return new { id, status = "cannot_restore_volume" };
                    restore = true;
                    using var response = JsonDocument.Parse(await MediaVolume(svc, id, volume.Value, ct));
                    if (response.RootElement.Text("status") is not ("confirmed" or "already_set"))
                        throw new InvalidOperationException("Volume change unconfirmed.");
                }
                if (chime != null)
                {
                    await Play(chime, native, ct);
                    await Task.Delay(TimeSpan.FromSeconds(chimeSeconds), ct);
                }
                if (native) await Play(source, true, ct);
                else await Speak(svc, engine, id, message, language, false, voice == null ? null : JsonSerializer.Serialize(new { voice }), ct);
                status = "accepted";
                if (restore)
                {
                    bool started = false;
                    for (int i = 0; i < holdSeconds; i++)
                    {
                        await Task.Delay(1000, ct);
                        var current = (await svc.ReadState(id, ct)).Text("state");
                        if (current == "playing") started = true;
                        if (started && current is "idle" or "off" or "paused") break;
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or InvalidOperationException or OperationCanceledException or JsonException)
            { status = "unconfirmed"; }
            finally
            {
                if (restore)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    restoration = "unconfirmed";
                    try
                    {
                        var level = (await svc.ReadState(id, cleanup.Token)).Field("attributes").Number("volume_level");
                        if (level != null && Math.Abs(level.Value - volume!.Value) <= .005)
                        {
                            using var result = JsonDocument.Parse(await MediaVolume(svc, id, previous!.Value, cleanup.Token));
                            restoration = result.RootElement.Text("status");
                        }
                        else if (level != null) restoration = "left_changed_volume";
                    }
                    catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or OperationCanceledException or JsonException) { }
                }
            }
            return new { id, status, native, restoration };
        }
        var results = await Task.WhenAll(entityIds.Distinct().Select(Send));
        return JsonOpts.Serialize(new { verifiedAudible = false, results });
    }
}
