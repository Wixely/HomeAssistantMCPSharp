using System.ComponentModel;
using System.Text.Json;
using HomeAssistantMCPSharp.Services;
using ModelContextProtocol.Server;

namespace HomeAssistantMCPSharp.Tools;

[McpServerToolType]
public static class MediaLibraryTools
{
    [McpServerTool(Name = "ha_browse_media"), Description("List folders, tracks and playlists available to this player. Start without folderRef. Use folder references for navigation and playable references with ha_play_media.")]
    public static Task<string> Browse(HomeAssistantService svc, IHomeAssistantCommands ws, McpServer server, MediaReferences refs,
        string entityId, string? folderRef = null, int offset = 0, int limit = 10,
        [Description("Optional player providing the library. Only portable media-source items can be played on a different target.")] string? libraryEntityId = null, CancellationToken ct = default)
        => Query(svc, ws, MediaReferences.Session(server), refs, entityId, libraryEntityId, folderRef, null, null, false, false, offset, limit, ct);

    [McpServerTool(Name = "ha_search_media"), Description("Find songs, artists, albums, filenames or playlists. Uses player search when available, otherwise scans a bounded folder tree. Narrow a partial search with folderRef.")]
    public static Task<string> Search(HomeAssistantService svc, IHomeAssistantCommands ws, McpServer server, MediaReferences refs,
        string entityId, string query, string? folderRef = null, string? mediaClass = null, int offset = 0, int limit = 10,
        [Description("Optional player providing the library. Only portable media-source items can be played on a different target.")] string? libraryEntityId = null, CancellationToken ct = default)
        => Query(svc, ws, MediaReferences.Session(server), refs, entityId, libraryEntityId, folderRef, query, mediaClass, true, false, offset, limit, ct);

    [McpServerTool(Name = "ha_random_media"), Description("Pick one playable item for a request like play some music. Optional folder, search or mediaClass filter. Returns a reference without starting playback. Use ha_play_media to play it.")]
    public static Task<string> RandomMedia(HomeAssistantService svc, IHomeAssistantCommands ws, McpServer server, MediaReferences refs,
        string entityId, string? folderRef = null, string? query = null, string? mediaClass = "music",
        [Description("Optional player providing the library. Only portable media-source items can be played on a different target.")] string? libraryEntityId = null, CancellationToken ct = default)
        => Query(svc, ws, MediaReferences.Session(server), refs, entityId, libraryEntityId, folderRef, query, mediaClass, true, true, 0, 1, ct);

    internal static async Task<string> Query(HomeAssistantService svc, IHomeAssistantCommands ws, string session,
        MediaReferences refs, string id, string? library, string? folder, string? query, string? filter, bool recursive, bool random, int offset, int limit, CancellationToken ct)
    {
        if (!svc.Options.EnableMediaLibrary) throw new InvalidOperationException("Media browsing is disabled.");
        svc.Require(id, "media_player");
        if (query?.Length > 160 || recursive && !random && string.IsNullOrWhiteSpace(query))
            throw new ArgumentException("Provide a search term of 1–160 characters.");
        var root = folder == null ? null : refs.Resolve(session, id, folder, true);
        library ??= root?.Library ?? id;
        svc.Require(library, "media_player");
        if (root != null && root.Library != library) throw new ArgumentException("Use the original library for this folder.");
        var state = await svc.ReadState(library, ct);
        var features = (int)(state.Field("attributes").Number("supported_features") ?? 0);
        var native = recursive && !string.IsNullOrWhiteSpace(query) && (features & MediaTools.Features["search"]) != 0;
        var pending = new Queue<(LibraryItem? Node, string Path)>();
        pending.Enqueue((root, root?.Title ?? ""));
        var seen = new HashSet<(string, string)>();
        var matches = new List<LibraryItem>();
        int folders = 0, scanned = 0, skipped = 0;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        while (pending.Count > 0 && folders < 24 && scanned < 4000)
        {
            var (parent, path) = pending.Dequeue();
            var cmd = new Dictionary<string, object?>
            {
                ["type"] = native ? "media_player/search_media" : "media_player/browse_media",
                ["entity_id"] = library
            };
            if (native) cmd["search_query"] = query;
            if (parent != null)
            {
                cmd["media_content_id"] = parent.Id;
                cmd["media_content_type"] = parent.Type;
            }
            JsonElement result;
            try { result = await ws.SendCommandAsync(cmd, budget.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { skipped++; break; }
            catch (InvalidOperationException)
            {
                if (native) { native = false; pending.Enqueue((parent, path)); continue; }
                if (folders == 0) return JsonOpts.Serialize(new { status = "browse_unavailable", hint = "Use ha_find_devices with capability browse and set libraryEntityId. Keep the requested entityId." });
                skipped++;
                folders++;
                continue;
            }
            folders++;
            var children = result.Field(native ? "result" : "children");
            if (children.ValueKind != JsonValueKind.Array) { skipped++; continue; }
            foreach (var row in children.EnumerateArray())
            {
                if (++scanned > 4000) break;
                var key = row.Text("media_content_id");
                var type = row.Text("media_content_type");
                if (key is not { Length: > 0 and <= 4096 } || type is not { Length: > 0 and <= 128 }) { skipped++; continue; }
                if (!seen.Add((key, type))) continue;
                var title = ToolData.Short(row.Text("title") ?? row.Text("name") ?? "Untitled");
                var kind = ToolData.Short(row.Text("media_class") ?? type, 40);
                var playable = row.Flag("can_play") && (id == library || key.StartsWith("media-source://", StringComparison.Ordinal));
                var item = new LibraryItem(key, type, title, kind, playable, row.Flag("can_expand"), library);
                if (!item.Playable && !item.Folder) continue;
                if (recursive && !native && item.Folder) pending.Enqueue((item, ToolData.Short(path + " " + title, 350)));
                if (random && !item.Playable) continue;
                if (!string.IsNullOrWhiteSpace(filter) && !kind.Equals(filter, StringComparison.OrdinalIgnoreCase) &&
                    !(filter.Equals("music", StringComparison.OrdinalIgnoreCase) && (type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || kind == "track"))) continue;
                var searchable = string.Join(' ', path, title, row.Text("artist"), row.Text("album"),
                    Uri.UnescapeDataString(key.Split('?', '#')[0]));
                if (!native && !string.IsNullOrWhiteSpace(query) && !searchable.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                matches.Add(item);
            }
        }
        var partial = pending.Count > 0 || scanned > 4000 || skipped > 0;
        if (offset < 0 || limit is < 1 or > 20) throw new ArgumentException("Use a nonnegative offset and a limit of 1–20.");
        var count = matches.Count;
        if (random && count > 0) matches = [matches[Random.Shared.Next(count)]];
        var page = new List<object>();
        foreach (var entry in matches.Skip(offset).Take(limit))
        {
            var row = new { title = entry.Title, kind = entry.Kind, play = entry.Playable, folder = entry.Folder, mediaRef = refs.Issue(session, id, entry) };
            if (page.Count > 0 && JsonOpts.Serialize(page.Append(row)).Length > 1300) break;
            page.Add(row);
        }
        return JsonOpts.Serialize(new
        {
            items = page,
            matched = count,
            partial,
            skipped,
            nextOffset = offset + page.Count < matches.Count ? (int?)(offset + page.Count) : null
        });
    }
}
