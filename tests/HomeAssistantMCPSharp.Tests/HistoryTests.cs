using System.Text.Json;
using HomeAssistantMCPSharp.Services;
using HomeAssistantMCPSharp.Tools;

namespace HomeAssistantMCPSharp.Tests;

public class HistoryTests
{
    private const string Id = "media_player.study";
    private static readonly DateTimeOffset Now = new(2026, 3, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void LocalIntervalsRespectClockChanges()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
        var day = HistoryWindow.Parse("yesterday", zone, Now);
        Assert.Equal(23, (day.End - day.Start).TotalHours);
        var weekend = HistoryWindow.Parse("last weekend", zone, Now);
        Assert.Equal(47, (weekend.End - weekend.Start).TotalHours);
        Assert.Throws<ArgumentException>(() => HistoryWindow.Parse("yesterday at 1:15am", zone, Now));
        Assert.Equal(day.Start, HistoryWindow.Parse("2026-03-29T00:00:00Z..2026-03-29T03:00:00+01:00", zone, Now).Start);
        Assert.Equal(9, (HistoryWindow.Parse("overnight", zone, Now).End - day.End.AddHours(-2)).TotalHours);
    }

    [Fact]
    public void CappedTimelineKeepsFinalPauseAndReportsPartialCoverage()
    {
        var window = HistoryWindow.Parse("last 2 hours", TimeZoneInfo.Utc, Now);
        var rows = Enumerable.Range(0, 100).Select(i => new
        {
            state = i % 2 == 0 ? "playing" : "paused",
            last_changed = window.Start.AddMinutes(i)
        }).ToArray();
        var h = EntityHistory.Parse(JsonSerializer.SerializeToElement(new[] { rows }), Id, window, null, 50);
        Assert.Equal("paused", h.Final);
        Assert.Equal("partial", h.Status);
        Assert.Equal(50, h.Rows.Count);
        Assert.Equal(45 * 60, h.Seconds("paused"));
        var result = ToolData.Page(h.Rows.Reverse().ToArray(), 0, 50, h.Summary);
        Assert.True(result.Length <= 1500);
        using var doc = JsonDocument.Parse(result);
        Assert.Equal("paused", doc.RootElement.Field("summary").Text("finalState"));
        Assert.Equal(doc.RootElement.Field("items").GetArrayLength(), doc.RootElement.Number("nextOffset"));
    }

    [Fact]
    public void BaselineIsNotAChangeAndEmptyHistoryIsNotUnchanged()
    {
        var w = HistoryWindow.Parse("last 1 hour", TimeZoneInfo.Utc, Now);
        var data = JsonSerializer.SerializeToElement(new[] { new[] { new { state = "idle", last_changed = w.Start.AddDays(-1) } } });
        var h = EntityHistory.Parse(data, Id, w, null, 10);
        Assert.Equal("recorded", h.Status);
        Assert.Null(h.Latest());
        Assert.Equal(3600, h.Seconds("idle"));
        var missing = EntityHistory.Parse(JsonSerializer.SerializeToElement(Array.Empty<object>()), Id, w, null, 10);
        Assert.Equal("no_history", missing.Status);
        Assert.Null(missing.Final);
        Assert.DoesNotContain("timeWeightedMean", JsonOpts.Serialize(missing.Statistics()));
    }

    [Fact]
    public void AttributeUsesUpdateTimeAndDurationWeightedMean()
    {
        var w = HistoryWindow.Parse("last 1 hour", TimeZoneInfo.Utc, Now);
        var rows = new[] { 0, 15 }.Select(i => new
        {
            state = "playing",
            last_changed = w.Start,
            last_updated = w.Start.AddMinutes(i),
            attributes = new { volume_level = i == 0 ? 0 : 1 }
        });
        var h = EntityHistory.Parse(JsonSerializer.SerializeToElement(new[] { rows }), Id, w, "volume_level", 10);
        Assert.Equal(900, h.Seconds("0"));
        Assert.Equal(.75, JsonSerializer.SerializeToElement(h.Statistics()).Number("timeWeightedMean"));
    }
}
