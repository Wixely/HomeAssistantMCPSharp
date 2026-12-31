using ModelContextProtocol.Server;
using System.Security.Cryptography;

namespace HomeAssistantMCPSharp.Services;

internal sealed record LibraryItem(string Id, string Type, string Title, string Kind, bool Playable, bool Folder, string? Library = null);

public sealed class MediaReferences(TimeProvider clock)
{
    private readonly Dictionary<string, (LibraryItem Item, string Session, string Player, DateTimeOffset Until)> _entries = new();

    internal static string Session(McpServer server) =>
        server.SessionId ?? throw new InvalidOperationException("Media browsing requires a stateful MCP session.");

    internal string Issue(string session, string player, LibraryItem item)
    {
        lock (_entries)
        {
            var now = clock.GetUtcNow();
            foreach (var key in _entries.Where(e => e.Value.Until <= now).Select(e => e.Key).ToArray())
                _entries.Remove(key);
            var owned = _entries.Where(e => e.Value.Session == session).ToList();
            if (owned.Count >= 512) _entries.Remove(owned.MinBy(e => e.Value.Until).Key);
            if (_entries.Count >= 4096) _entries.Remove(_entries.MinBy(e => e.Value.Until).Key);
            var keyId = "media_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            _entries.Add(keyId, (item, session, player, now.AddMinutes(10)));
            return keyId;
        }
    }

    internal LibraryItem Resolve(string session, string player, string key, bool folder)
    {
        lock (_entries)
            if (_entries.TryGetValue(key, out var entry) && entry.Until > clock.GetUtcNow() &&
                entry.Session == session && entry.Player == player &&
                (folder ? entry.Item.Folder : entry.Item.Playable)) return entry.Item;
        throw new ArgumentException("This media reference is unavailable for that player or operation. Browse again.");
    }
}
