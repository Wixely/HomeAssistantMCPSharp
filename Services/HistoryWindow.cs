using System.Globalization;
using System.Text.RegularExpressions;

namespace HomeAssistantMCPSharp.Services;

internal sealed record HistoryWindow(DateTimeOffset Start, DateTimeOffset End, TimeZoneInfo Zone)
{
    internal static async Task<HistoryWindow> Read(HomeAssistantService svc, string period, CancellationToken ct)
    {
        if (!svc.Options.EnableStates) throw new InvalidOperationException("Enable state/config access to read Home Assistant's time zone.");
        var config = await svc.GetJsonAsync("api/config", ct);
        if (!config.TryGetProperty("time_zone", out var tz) || tz.GetString() is not string id)
            throw new InvalidOperationException("Home Assistant did not return its time zone.");
        return Parse(period, TimeZoneInfo.FindSystemTimeZoneById(id), DateTimeOffset.UtcNow);
    }

    internal static HistoryWindow Parse(string period, TimeZoneInfo zone, DateTimeOffset now)
    {
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        DateTimeOffset Local(DateTime date)
        {
            date = DateTime.SpecifyKind(date, DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(date) || zone.IsAmbiguousTime(date))
                throw new ArgumentException("This local time is missing or ambiguous. Supply an ISO timestamp with an offset.");
            return new DateTimeOffset(date, zone.GetUtcOffset(date));
        }
        DateTimeOffset Instant(string text)
        {
            if (text == "now") return now;
            if (Regex.IsMatch(text, @"(z|[+-]\d\d:\d\d)$") &&
                DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant)) return instant;
            foreach (var day in new[] { "today", "yesterday" })
            {
                if (text == day) return Local(day == "today" ? today : today.AddDays(-1));
                if (text.StartsWith(day + " ", StringComparison.Ordinal) &&
                    TimeOnly.TryParse(text[(day.Length + 1)..].Replace("at ", ""), CultureInfo.InvariantCulture, out var time))
                    return Local((day == "today" ? today : today.AddDays(-1)) + time.ToTimeSpan());
            }
            if (Regex.IsMatch(text, @"^\d{4}-\d\d-\d\d") && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return Local(date);
            throw new ArgumentException("Use an ISO timestamp or a local time such as yesterday 8pm.");
        }

        var key = period.Trim().ToLowerInvariant();
        DateTimeOffset start, end = now;
        switch (key)
        {
            case "today": start = Local(today); break;
            case "yesterday": start = Local(today.AddDays(-1)); end = Local(today); break;
            case "this week": start = Local(monday); break;
            case "last week": start = Local(monday.AddDays(-7)); end = Local(monday); break;
            case "last weekend": start = Local(monday.AddDays(-2)); end = Local(monday); break;
            case "overnight":
            case "last night":
                start = Local(today.AddHours(-2)); end = Local(today.AddHours(7)); if (end > now) end = now; break;
            default:
                var match = Regex.Match(key, @"^last (\d{1,3}) (minute|hour|day)s?$");
                if (match.Success)
                {
                    var n = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                    start = match.Groups[2].Value switch
                    {
                        "minute" => now.AddMinutes(-n),
                        "hour" => now.AddHours(-n),
                        _ => now.AddDays(-n)
                    };
                }
                else if (key.Split("..", StringSplitOptions.TrimEntries) is [var from, var to])
                    (start, end) = (Instant(from), Instant(to));
                else
                {
                    start = Instant(key);
                    if (key.Length == 10) end = Local(start.Date.AddDays(1));
                }
                break;
        }
        if (end > now) end = now;
        if (start >= end || end - start > TimeSpan.FromDays(366)) throw new ArgumentException("Choose a past interval up to 366 days.");
        return new(start, end, zone);
    }

    internal string Stamp(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, Zone).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
    internal string StartQuery => Uri.EscapeDataString(Start.UtcDateTime.ToString("O"));
    internal string EndQuery => Uri.EscapeDataString(End.UtcDateTime.ToString("O"));
}
