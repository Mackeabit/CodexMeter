using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodexMeter;

/// <summary>
/// Asks the Claude Code CLI for current limits by sending one minimal Haiku request
/// (no tools, no MCP, no settings, short system prompt, no saved session) and reading
/// the rate_limit_event from its stream-json output. Each poll spends a small amount of usage;
/// the caller schedules polls on the meter's refresh interval.
/// </summary>
public sealed class ClaudePoller
{
    private readonly SemaphoreSlim gate = new(1, 1);
    public string? LastError { get; private set; }

    public static string? Locate() => CliProbe.Locate(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe"), "claude.exe");

    /// <summary>Reads both windows from stream-json lines. utilization is a 0..1 fraction.</summary>
    public static ServiceReading? ParseStream(IEnumerable<string> lines, DateTimeOffset now)
    {
        ServiceReading? found = null;
        foreach (var line in lines)
        {
            if (!line.Contains("rate_limit_event", StringComparison.Ordinal)) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); } catch (JsonException) { continue; }
            using (doc)
            {
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var t) || t.GetString() != "rate_limit_event") continue;
                if (!root.TryGetProperty("rate_limit_info", out var info) || info.ValueKind != JsonValueKind.Object) continue;
                var windows = new List<Quota>();
                if (info.TryGetProperty("unifiedWindows", out var unified) && unified.ValueKind == JsonValueKind.Object)
                {
                    foreach (var (name, minutes) in new[] { ("five_hour", 300), ("seven_day", 10080) })
                        if (unified.TryGetProperty(name, out var w) && Window(w, minutes) is Quota q) windows.Add(q);
                }
                else if (info.TryGetProperty("rateLimitType", out var type) && type.ValueKind == JsonValueKind.String)
                {
                    int? minutes = type.GetString() switch { "five_hour" => 300, "seven_day" => 10080, _ => null };
                    if (minutes is int m && Window(info, m) is Quota q) windows.Add(q);
                }
                if (windows.Count > 0) found = new ServiceReading(windows, now, "poll");
            }
        }
        return found;
    }

    private static Quota? Window(JsonElement w, int minutes)
    {
        if (w.ValueKind != JsonValueKind.Object || !w.TryGetProperty("utilization", out var u) || u.ValueKind != JsonValueKind.Number || !u.TryGetDouble(out var fraction) || !double.IsFinite(fraction)) return null;
        DateTimeOffset? reset = null;
        if (w.TryGetProperty("resetsAt", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt64(out var seconds))
            try { reset = DateTimeOffset.FromUnixTimeSeconds(seconds); } catch (ArgumentOutOfRangeException) { }
        return new Quota(ClaudeUsage.Bucket, ClaudeUsage.Label, Math.Clamp(fraction * 100, 0, 100), minutes, reset);
    }

    public async Task<ServiceReading?> PollAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            LastError = null;
            var exe = Locate();
            if (exe == null) { LastError = "Claude Code CLI를 찾지 못했습니다."; return null; }
            var result = await CliProbe.RunAsync(exe, new[] { "-p", "--model", "haiku", "--output-format", "stream-json", "--verbose", "--max-turns", "1", "--tools=", "--system-prompt", "Reply with one word.", "--strict-mcp-config", "--setting-sources=", "--no-session-persistence" },
                "ok", "claude-probe", cancellationToken);
            var reading = ParseStream(result.Lines, DateTimeOffset.Now);
            if (reading == null)
            {
                LastError = result.TimedOut ? "Claude 응답 시간이 초과되었습니다." : result.Failed ? "Claude 조회가 실패했습니다. 터미널에서 claude auth status를 확인하세요." : "Claude 사용량 정보가 응답에 없습니다.";
                return null;
            }
            LastError = null;
            ClaudeUsage.Write(reading);
            return reading;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            LastError = "Claude 조회를 실행하지 못했습니다.";
            return null;
        }
        finally { gate.Release(); }
    }
}
