using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HomeAssistantMCPSharp.Configuration;
using HomeAssistantMCPSharp.Services;
using HomeAssistantMCPSharp.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace HomeAssistantMCPSharp.Tests;

public class ConnectorTests
{
    private const string Player = "media_player.study";
    private const string Track = "https://example.invalid/audio?authSig=private";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Handler(Func<HttpRequestMessage, JsonElement, object> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = req.Content == null ? default : await req.Content.ReadFromJsonAsync<JsonElement>(ct);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(respond(req, body)) };
        }
    }

    private static HomeAssistantService Fake(Func<HttpRequestMessage, JsonElement, object> respond, HomeAssistantOptions? options = null) =>
        new(new HttpClient(new Handler(respond)) { BaseAddress = new Uri("http://example.invalid/") }, Options.Create(options ?? new() { ReadOnly = false }));

    private sealed class Commands(Func<IReadOnlyDictionary<string, object?>, object> send) : IHomeAssistantCommands
    {
        public Task<JsonElement> SendCommandAsync(IReadOnlyDictionary<string, object?> command, CancellationToken ct = default)
            => Task.FromResult(JsonSerializer.SerializeToElement(send(command)));
    }

    [Fact]
    public async Task McpSessionCanPickAndPlayWithoutDisclosingSignedIds()
    {
        int posts = 0;
        var svc = Fake((req, body) =>
        {
            if (req.Method == HttpMethod.Post)
            {
                Assert.EndsWith("/media_player/play_media", req.RequestUri!.AbsolutePath);
                Assert.Equal(Track, body.Text("media_content_id"));
                Assert.Equal(Player, body.Text("entity_id"));
                posts++;
                return Array.Empty<string>();
            }
            return new { state = posts == 0 ? "idle" : "playing", attributes = new { supported_features = 131584, media_content_id = posts == 0 ? null : Track } };
        });
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(svc);
        builder.Services.AddSingleton(new MediaReferences(TimeProvider.System));
        builder.Services.AddSingleton<IHomeAssistantCommands>(new Commands(cmd =>
        {
            Assert.Equal("media_player/browse_media", cmd["type"]);
            return new { children = new[] { new { title = "Song", media_content_id = Track, media_content_type = "audio/mpeg", media_class = "track", can_play = true } } };
        }));
        builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = false).WithToolsFromAssembly(typeof(MediaTools).Assembly);
        await using var app = builder.Build();
        app.MapMcp("/mcp");
        await app.StartAsync(Token);
        var endpoint = new Uri(app.Urls.Single() + "/mcp");
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = endpoint }), cancellationToken: Token);
        var tools = await client.ListToolsAsync(cancellationToken: Token);
        var tool = Assert.Single(tools, t => t.Name == "ha_random_media");
        Assert.DoesNotContain("refs", tool.JsonSchema.GetRawText());
        var pick = await client.CallToolAsync("ha_random_media", new Dictionary<string, object?> { ["entityId"] = Player }, cancellationToken: Token);
        var json = Assert.IsType<TextContentBlock>(Assert.Single(pick.Content)).Text;
        Assert.DoesNotContain("private", json);
        using var page = JsonDocument.Parse(json!);
        var reference = page.RootElement.Field("items")[0].Text("mediaRef");
        await using var other = await McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = endpoint }), cancellationToken: Token);
        var rejected = await other.CallToolAsync("ha_play_media", new Dictionary<string, object?> { ["entityId"] = Player, ["mediaRef"] = reference }, cancellationToken: Token);
        Assert.True(rejected.IsError);
        var play = await client.CallToolAsync("ha_play_media", new Dictionary<string, object?> { ["entityId"] = Player, ["mediaRef"] = reference }, cancellationToken: Token);
        var output = Assert.IsType<TextContentBlock>(Assert.Single(play.Content)).Text;
        Assert.Contains("\"status\":\"confirmed\"", output);
        Assert.Equal(1, posts);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void ReferencesAreBoundToSessionPlayerPurposeAndExpiry()
    {
        var clock = new Clock();
        var refs = new MediaReferences(clock);
        const string session = "first";
        var key = refs.Issue(session, Player, new(Track, "music", "Song", "track", true, false));
        Assert.Throws<ArgumentException>(() => refs.Resolve("second", Player, key, false));
        Assert.Throws<ArgumentException>(() => refs.Resolve(session, "media_player.other", key, false));
        Assert.Throws<ArgumentException>(() => refs.Resolve(session, Player, key, true));
        clock.Now = clock.Now.AddMinutes(10);
        Assert.Throws<ArgumentException>(() => refs.Resolve(session, Player, key, false));
        Assert.DoesNotContain("private", JsonOpts.Serialize(new { items = new[] { new { url = Track } } }));
    }

    [Fact]
    public async Task UnsupportedOrAlreadyPausedNeverPosts()
    {
        var svc = Fake((req, _) =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            return new { state = "paused", attributes = new { supported_features = 1 } };
        });
        Assert.Contains("already_set", await MediaTools.Pause(svc, Player, Token));
        Assert.Contains("unsupported", await MediaTools.Resume(svc, Player, Token));
        svc.Options.ReadOnly = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => MediaTools.Pause(svc, Player, Token));
    }

    [Fact]
    public async Task AnnouncementRestoresVolumeWhenSpeechFails()
    {
        double volume = .25;
        int writes = 0;
        var svc = Fake((req, body) =>
        {
            if (req.Method == HttpMethod.Post)
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("/speak")) throw new HttpRequestException();
                writes++;
                volume = body.Number("volume_level")!.Value;
            }
            return new { state = "idle", attributes = new { volume_level = volume, supported_features = 516 } };
        });
        var result = await MediaTools.Announce(svc, [Player], "Test", "tts.local", volume: .5, ct: Token);
        Assert.Contains("unconfirmed", result);
        Assert.Equal(2, writes);
        Assert.Equal(.25, volume);
    }

    [Fact]
    public async Task NamedPlayerOutranksDefaultAndBlockedEntitiesStayHidden()
    {
        var svc = Fake((_, _) => new[] { Player, "media_player.study_2", "media_player.hidden" }.Select(entity_id => new { entity_id }));
        svc.Options.EnableRegistry = false;
        svc.Options.DeviceAliases["Speaker 2"] = "media_player.study_2";
        svc.Options.PreferredPlayers["default"] = Player;
        svc.Options.BlockedEntities.Add("media_player.hidden");
        var ws = new Commands(_ => throw new InvalidOperationException());
        var result = await DeviceTools.Find(svc, ws, "speaker2", ct: Token);
        Assert.Contains("study_2", result);
        Assert.DoesNotContain("hidden", await DeviceTools.Find(svc, ws, ct: Token));
    }

    [Fact]
    public async Task SeparateLibraryOnlyOffersPortableTracksForTheRequestedPlayer()
    {
        const string library = "media_player.library";
        var svc = Fake((_, _) => new { attributes = new { supported_features = 131072 } });
        var refs = new MediaReferences(TimeProvider.System);
        var ws = new Commands(command =>
        {
            Assert.Equal(library, command["entity_id"]);
            return new
            {
                children = new[] { "local-id", "media-source://media_source/local/song.mp3" }
                .Select(media_content_id => new { media_content_id, media_content_type = "audio/mpeg", title = "Song", can_play = true })
            };
        });
        var result = await MediaLibraryTools.Query(svc, ws, "test", refs, Player, library, null, "song", "music", true, false, 0, 10, Token);
        using var page = JsonDocument.Parse(result);
        var key = Assert.Single(page.RootElement.Field("items").Items()).Text("mediaRef")!;
        Assert.StartsWith("media-source://", refs.Resolve("test", Player, key, false).Id);
        Assert.Throws<ArgumentException>(() => refs.Resolve("test", library, key, false));
        svc.Options.BlockedEntities.Add(library);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MediaLibraryTools.Query(svc, ws, "test", refs, Player, library, null, null, null, false, false, 0, 10, Token));
    }

    [Fact]
    public async Task RecorderIncludesOnlyCompleteHoursForTheRequestedEntity()
    {
        var svc = Fake((_, _) => new { time_zone = "UTC" });
        var ws = new Commands(command =>
        {
            Assert.Equal("recorder/statistics_during_period", command["type"]);
            var start = DateTimeOffset.Parse((string)command["start_time"]!).ToUnixTimeMilliseconds();
            return new Dictionary<string, object>
            {
                ["sensor.temperature"] = new[] { -1, 0, 1 }.Select(i => new
                {
                    start = start + i * 3600000,
                    end = start + (i + 1) * 3600000,
                    mean = 10 + i,
                    min = 5,
                    max = 20
                })
            };
        });
        using var report = JsonDocument.Parse(await HistoryReportTools.Statistics(svc, ws, "sensor.temperature", "last 60 days", ct: Token));
        Assert.Equal(2, report.RootElement.Number("recordedHours"));
        Assert.Equal(10.5, report.RootElement.Number("mean"));
    }

    [Fact]
    public async Task CauseDoesNotInferAnActorOrLeakBlockedContext()
    {
        var svc = Fake((req, _) => req.RequestUri!.AbsolutePath == "/api/config" ? new { time_zone = "UTC" } :
            new[] { new { entity_id = Player, state = "paused", when = DateTimeOffset.UtcNow.AddMinutes(-1), context_entity_id = "automation.hidden" } });
        svc.Options.BlockedEntities.Add("automation.hidden");
        var result = await DeviceEventTools.Cause(svc, Player, ct: Token);
        Assert.Contains("unknown_cause", result);
        Assert.DoesNotContain("hidden", result);
        svc.Options.BlockedEntities.Clear();
        Assert.Contains("automation.hidden", await DeviceEventTools.Cause(svc, Player, ct: Token));
    }

    [Fact]
    public async Task AnnouncementPreflightsEveryTargetBeforeWriting()
    {
        var svc = Fake((_, _) => throw new Exception("No request expected."));
        svc.Options.BlockedEntities.Add("media_player.other");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MediaTools.Announce(svc, [Player, "media_player.other"], "Test", "tts.local", ct: Token));
    }

    [Fact]
    public async Task PlaybackDoesNotRetryAnUncertainWrite()
    {
        int posts = 0;
        var svc = Fake((req, _) =>
        {
            if (req.Method == HttpMethod.Get) return new { state = "paused", attributes = new { supported_features = 16384 } };
            posts++;
            throw new HttpRequestException(Track);
        });
        var result = await MediaTools.Resume(svc, Player, Token);
        Assert.Contains("unconfirmed", result);
        Assert.DoesNotContain("private", result);
        Assert.Equal(1, posts);
    }

    [Fact]
    public async Task RawHistoryCapPreservesTheLatestTransition()
    {
        var svc = Fake((_, _) => new[] { new[] { new { state = "playing" }, new { state = "paused" } } });
        svc.Options.MaxHistoryEntries = 1;
        using var result = JsonDocument.Parse(await HistoryTools.History(svc, Player, ct: Token));
        Assert.True(result.RootElement.Flag("truncated"));
        Assert.Equal("paused", result.RootElement.Field("series")[0][0].Text("state"));
        await Assert.ThrowsAsync<ArgumentException>(() => HistoryTools.History(svc, ",", ct: Token));
    }
}
