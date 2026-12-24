using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace CodexMeter;

/// <summary>Claude limits as reported by Claude Code, either to its statusLine command or to the poller's request.</summary>
public static class ClaudeUsage
{
    public const string Bucket = "claude";
    public const string Label = "Claude";
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexMeter", "claude-usage.json");
    /// <summary>Claude's 20%/5% alert history, separate from Codex's notifications-v1.json.</summary>
    public static string AlertsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexMeter", "notifications-claude-v1.json");

    /// <summary>Extracts rate_limits from the JSON Claude Code passes to a statusLine command. Returns null when absent.</summary>
    public static ServiceReading? ParseStatusLine(string json, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object) return null;
        var windows = new List<Quota>();
        foreach (var (name, minutes) in new[] { ("five_hour", 300), ("seven_day", 10080) })
        {
            if (!limits.TryGetProperty(name, out var w) || w.ValueKind != JsonValueKind.Object) continue;
            if (!TryPercent(w, out var used)) continue;
            windows.Add(new Quota(Bucket, Label, Math.Clamp(used, 0, 100), minutes, ReadTime(w, "resets_at")));
        }
        return windows.Count == 0 ? null : new ServiceReading(windows, now, "statusline");
    }

    private static bool TryPercent(JsonElement w, out double used)
    {
        used = 0;
        foreach (var key in new[] { "used_percentage", "utilization" })
            if (w.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out used) && double.IsFinite(used)) return true;
        return false;
    }

    private static DateTimeOffset? ReadTime(JsonElement e, string key)
    {
        if (!e.TryGetProperty(key, out var v)) return null;
        try
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var seconds)) return DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (v.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)) return parsed;
        }
        catch (ArgumentOutOfRangeException) { }
        return null;
    }

    public static string Serialize(ServiceReading reading) => ReadingFile.Serialize(reading);
    public static ServiceReading? Deserialize(string json) => ReadingFile.Deserialize(json, Bucket, Label);
    public static void Write(ServiceReading reading, string? path = null) => ReadingFile.Write(reading, path ?? DefaultPath);
    public static ReadingStore OpenStore(string? path = null) => new(path ?? DefaultPath, Bucket, Label);

    /// <summary>Short text Claude Code shows as its status line, so the hook stays useful in the terminal too.</summary>
    public static string StatusText(ServiceReading? reading, DateTimeOffset now)
    {
        if (reading == null) return "Claude 사용량 대기 중";
        string Part(Quota? q, string name) => q == null ? "" : $"{name} {Math.Floor(q.Remaining).ToString("0", CultureInfo.InvariantCulture)}%";
        var parts = new[] { Part(reading.FiveHour, "5h"), Part(reading.Weekly, "주") }.Where(p => p.Length > 0);
        return "Claude " + string.Join(" · ", parts) + " 남음";
    }

    /// <summary>Entry point for <c>CodexMeter.exe --claude-statusline</c>. Never fails Claude Code: errors only skip the write.</summary>
    public static int RunStatusLine(TextReader input, TextWriter output, string? path = null)
    {
        ServiceReading? reading = null;
        try
        {
            reading = ParseStatusLine(input.ReadToEnd(), DateTimeOffset.Now);
            if (reading != null) Write(reading, path);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        output.WriteLine(StatusText(reading, DateTimeOffset.Now));
        output.Flush();
        return 0;
    }
}
