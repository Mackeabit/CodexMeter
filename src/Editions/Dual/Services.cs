using System;
using System.Collections.Generic;
using System.Linq;

namespace CodexMeter;

/// <summary>Services Dual can show, in display order.</summary>
[Flags]
internal enum ServiceKind { None = 0, Codex = 1, Claude = 2, Gemini = 4 }

/// <summary>Which services are shown: the user's saved choice, or automatically the ones available on this PC.</summary>
internal static class ServiceChoice
{
    internal static readonly ServiceKind[] All = { ServiceKind.Codex, ServiceKind.Claude, ServiceKind.Gemini };
    internal static IEnumerable<ServiceKind> Each(ServiceKind kinds) => All.Where(k => kinds.HasFlag(k));
    internal static string Names(ServiceKind kinds) => string.Join(" · ", Each(kinds));

    /// <summary>The saved choice, or null for automatic. Unknown names are ignored; an empty choice means automatic.</summary>
    internal static ServiceKind? Saved(IEnumerable<string>? names)
    {
        var kinds = All.Where(k => names?.Contains(k.ToString(), StringComparer.OrdinalIgnoreCase) == true).Aggregate(ServiceKind.None, (a, k) => a | k);
        return kinds == ServiceKind.None ? null : kinds;
    }
    internal static string[] Save(ServiceKind kinds) => Each(kinds).Select(k => k.ToString()).ToArray();
    internal static ServiceKind Resolve(ServiceKind? saved, ServiceKind available) => saved ?? (available == ServiceKind.None ? ServiceKind.Codex : available);
    /// <summary>Adds or removes one service; the last one stays, so the meter is never empty.</summary>
    internal static ServiceKind Toggle(ServiceKind shown, ServiceKind kind) => (shown ^ kind) == ServiceKind.None ? shown : shown ^ kind;
}

/// <summary>Everything the taskbar, tray and window views need to draw the shown services.</summary>
internal sealed record MeterState(Snapshot? Codex, bool CodexStale, ServiceReading? Claude, bool? ClaudeStale = null,
    ServiceReading? Gemini = null, bool? GeminiStale = null, ServiceKind Show = ServiceKind.Codex | ServiceKind.Claude)
{
    internal RingService[] Services(DateTimeOffset now) => ServiceChoice.Each(Show).Select(k => k switch
    {
        ServiceKind.Codex => CodexService(now),
        ServiceKind.Claude => ReadingService(k, Claude, ClaudeStale, now),
        _ => ReadingService(k, Gemini, GeminiStale, now),
    }).ToArray();

    private static Quota? Pick(IEnumerable<Quota> rows, int minutes) => rows.FirstOrDefault(q => q.Minutes == minutes);

    private RingService CodexService(DateTimeOffset now)
    {
        var rows = Codex?.Windows.Where(q => q.Bucket == "codex").ToArray() ?? Array.Empty<Quota>();
        if (rows.Length == 0 && Codex?.Main is Quota main) rows = new[] { main };
        // A Codex plan that reports a single window still gets a visible ring.
        var five = Pick(rows, 300) ?? rows.FirstOrDefault(q => q.Minutes != 10080);
        bool warning = Codex?.Allowed == false || (CodexStale && Codex == null);
        // "No 5-hour limit" only when Codex answered without that window (observed for a prolite account: primary =
        // weekly, secondary = null). The other services can legitimately report a single window, so there a missing
        // 5-hour value always stays unknown.
        return new RingService(ServiceKind.Codex, five, Pick(rows, 10080), CodexStale, warning, rows.Length > 0 && five == null, now);
    }

    private static RingService ReadingService(ServiceKind kind, ServiceReading? reading, bool? stale, DateTimeOffset now)
    {
        var known = reading?.Known(now) ?? Array.Empty<Quota>();
        return new RingService(kind, Pick(known, 300), Pick(known, 10080), stale ?? reading?.IsStale(now) == true, false, false, now);
    }

    internal string HoverText(DateTimeOffset now) => "Codex Meter · 다음 리셋 (PC 현지시간)\n\n" + string.Join("\n\n", Services(now).Select(s =>
    {
        bool denied = s.Kind == ServiceKind.Codex && Codex?.Allowed == false;
        string? note = s.Kind switch
        {
            ServiceKind.Claude => Claude == null ? "Claude Code 사용 후 표시" : $"{Claude.Updated.ToLocalTime():HH:mm} 기준",
            ServiceKind.Gemini => Gemini == null ? "Antigravity CLI(agy) 로그인 후 표시" : $"{Gemini.Updated.ToLocalTime():HH:mm} 기준",
            _ => null,
        };
        return s.Short + (note == null ? "" : " · " + note) + (s.Blocking is Quota b ? $" · 사용 불가 ({RingArtwork.ShortCountdown(b, now)} 후 재개)" : "") + "\n" +
            string.Join("\n", new[] { ("5시간", s.FiveHour), ("주간", s.Weekly) }.Where(p => p.Item2 != null).Select(p => (s.IsShown(p.Item2) ? "• " : "") + p.Item1 + " · " + UsageHover.Describe(p.Item2, s.Stale, denied, now).Replace("\n", " · ")))
            + (s.NoFiveHour ? "\n5시간 · 없음 (주간 한도만 있음)" : "")
            + (s.FiveHour == null && s.Weekly == null ? "사용량 미확인" : "");
    }));
}
