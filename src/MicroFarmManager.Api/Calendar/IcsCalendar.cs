using System.Globalization;
using System.Text;

namespace MicroFarmManager.Api.Calendar;

/// <summary>One entry in a farm calendar: all-day when <see cref="Day"/> is set, otherwise timed.</summary>
public sealed record CalendarEvent(
    string Uid,
    string Summary,
    string? Description = null,
    DateOnly? Day = null,
    DateTimeOffset? Start = null,
    DateTimeOffset? End = null,
    string? Location = null,
    string? Category = null,
    bool Tentative = false);

/// <summary>Writes RFC 5545 iCalendar text that Google, Apple and Outlook calendars subscribe to.</summary>
public static class IcsCalendar
{
    private const int MaxLineOctets = 75;
    private const string UidDomain = "microfarmmanager";

    public static string Write(string name, string description, IEnumerable<CalendarEvent> events, DateTimeOffset now)
    {
        var sb = new StringBuilder();
        Line(sb, "BEGIN:VCALENDAR");
        Line(sb, "VERSION:2.0");
        Line(sb, "PRODID:-//MicroFarm Manager//Farm calendar//EN");
        Line(sb, "CALSCALE:GREGORIAN");
        Line(sb, "METHOD:PUBLISH");
        Line(sb, "X-WR-CALNAME:" + Escape(name));
        Line(sb, "X-WR-CALDESC:" + Escape(description));
        Line(sb, "REFRESH-INTERVAL;VALUE=DURATION:PT1H");
        Line(sb, "X-PUBLISHED-TTL:PT1H");

        var stamp = Utc(now);
        foreach (var e in events)
        {
            Line(sb, "BEGIN:VEVENT");
            Line(sb, $"UID:{Escape(e.Uid)}@{UidDomain}");
            Line(sb, "DTSTAMP:" + stamp);
            if (e.Day is { } day)
            {
                Line(sb, "DTSTART;VALUE=DATE:" + Date(day));
                Line(sb, "DTEND;VALUE=DATE:" + Date(day.AddDays(1)));
                Line(sb, "TRANSP:TRANSPARENT");
            }
            else if (e.Start is { } start)
            {
                var end = e.End is { } finish && finish > start ? finish : start.AddHours(1);
                Line(sb, "DTSTART:" + Utc(start));
                Line(sb, "DTEND:" + Utc(end));
            }
            else
            {
                throw new ArgumentException($"Event {e.Uid} has neither a day nor a start time.", nameof(events));
            }

            Line(sb, "SUMMARY:" + Escape(e.Summary));
            if (!string.IsNullOrWhiteSpace(e.Description))
            {
                Line(sb, "DESCRIPTION:" + Escape(e.Description));
            }

            if (!string.IsNullOrWhiteSpace(e.Location))
            {
                Line(sb, "LOCATION:" + Escape(e.Location));
            }

            if (!string.IsNullOrWhiteSpace(e.Category))
            {
                Line(sb, "CATEGORIES:" + Escape(e.Category));
            }

            Line(sb, e.Tentative ? "STATUS:TENTATIVE" : "STATUS:CONFIRMED");
            Line(sb, "END:VEVENT");
        }

        Line(sb, "END:VCALENDAR");
        return sb.ToString();
    }

    /// <summary>Escapes a TEXT value: backslash, semicolon, comma and line breaks.</summary>
    public static string Escape(string value) => value
        .Replace(@"\", @"\\", StringComparison.Ordinal)
        .Replace(";", @"\;", StringComparison.Ordinal)
        .Replace(",", @"\,", StringComparison.Ordinal)
        .Replace("\r\n", @"\n", StringComparison.Ordinal)
        .Replace("\r", @"\n", StringComparison.Ordinal)
        .Replace("\n", @"\n", StringComparison.Ordinal);

    private static string Date(DateOnly day) => day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    private static string Utc(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Appends a content line folded at 75 octets without splitting a UTF-8 character.</summary>
    private static void Line(StringBuilder sb, string line)
    {
        var budget = MaxLineOctets;
        var octets = 0;
        var i = 0;
        while (i < line.Length)
        {
            var width = char.IsHighSurrogate(line[i]) && i + 1 < line.Length ? 2 : 1;
            var size = Encoding.UTF8.GetByteCount(line.AsSpan(i, width));
            if (octets + size > budget)
            {
                sb.Append("\r\n ");
                octets = 0;
                budget = MaxLineOctets - 1;
            }

            sb.Append(line, i, width);
            octets += size;
            i += width;
        }

        sb.Append("\r\n");
    }
}
