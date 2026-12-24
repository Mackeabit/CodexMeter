using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodexMeter;

/// <summary>
/// Gemini limits from Google's Antigravity CLI (agy), which replaced Gemini CLI for personal accounts in June 2026.
/// Its print mode answers <c>/usage</c> itself: per its changelog (1.1.11) without an agent turn, without spending quota
/// and without leaving a conversation. CodexMeter never reads the CLI's credentials or calls Google itself.
/// </summary>
public static class GeminiUsage
{
    public const string Bucket = "gemini";
    public const string Label = "Gemini";
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexMeter", "gemini-usage.json");
    public static string AlertsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexMeter", "notifications-gemini-v1.json");
    public static ReadingStore OpenStore(string? path = null) => new(path ?? DefaultPath, Bucket, Label);

    // The CLI also reports a shared Claude/GPT group (3p-*) and special-model limits; only the general Gemini limits count here.
    private static readonly Dictionary<string, int> Buckets = new(StringComparer.Ordinal) { ["gemini-5h"] = 300, ["gemini-weekly"] = 10080 };

    /// <summary>
    /// Reads {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[{"buckets":[{"id","remaining_fraction","reset_time"}]}]}}}.
    /// remaining_fraction is 0..1; a bucket without it, or a disabled one, stays unknown instead of becoming zero.
    /// </summary>
    public static ServiceReading? Parse(string output, DateTimeOffset now)
    {
        int start = output.IndexOf('{'), end = output.LastIndexOf('}');
        if (start < 0 || end < start) return null;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(output.AsMemory(start, end - start + 1)); } catch (JsonException) { return null; }
        using (doc)
        {
            var root = doc.RootElement;
            if (Text(root, "status") != "SUCCESS" || !Object(root, "command", out var command) || Text(command, "name") != "usage" ||
                !Object(command, "data", out var data) || !data.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array) return null;
            var windows = new SortedDictionary<int, Quota>();
            foreach (var group in groups.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object || !group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array) continue;
                foreach (var b in buckets.EnumerateArray())
                {
                    if (Text(b, "id") is not string id || !Buckets.TryGetValue(id, out int minutes)) continue;
                    if (b.TryGetProperty("disabled", out var disabled) && disabled.ValueKind == JsonValueKind.True) continue;
                    if (!b.TryGetProperty("remaining_fraction", out var f) || f.ValueKind != JsonValueKind.Number || !f.TryGetDouble(out var fraction) || !double.IsFinite(fraction)) continue;
                    windows[minutes] = new Quota(Bucket, Label, Math.Clamp((1 - fraction) * 100, 0, 100), minutes, Reset(b));
                }
            }
            return windows.Count == 0 ? null : new ServiceReading(new List<Quota>(windows.Values), now, "poll");
        }
    }

    // An unused window reports the epoch (1970-01-01) as its reset, meaning that none is scheduled yet.
    private static DateTimeOffset? Reset(JsonElement bucket) =>
        Text(bucket, "reset_time") is string text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var reset) &&
        reset > DateTimeOffset.UnixEpoch ? reset : null;
    private static string? Text(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Object(JsonElement e, string key, out JsonElement value)
    {
        value = default;
        return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out value) && value.ValueKind == JsonValueKind.Object;
    }
}

/// <summary>Asks the installed Antigravity CLI for the account's limits with its documented headless usage command.</summary>
public sealed class GeminiPoller
{
    /// <summary>Starting the CLI takes several seconds, so Gemini is never asked more often than this.</summary>
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromMinutes(5);
    /// <summary>After a failure (typically signed out) the next automatic try waits longer.</summary>
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(15);
    private readonly SemaphoreSlim gate = new(1, 1);
    public string? LastError { get; private set; }

    public static string? Locate() => CliProbe.Locate(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe"), "agy.exe");

    public async Task<ServiceReading?> PollAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var exe = Locate();
            if (exe == null) { LastError = "Antigravity CLI(agy)를 찾지 못했습니다."; return null; }
            var result = await CliProbe.RunAsync(exe, new[] { "--output-format", "json", "--print-timeout", "30s", "--print", "/usage" }, null, "gemini-probe", cancellationToken);
            var reading = GeminiUsage.Parse(string.Join("\n", result.Lines), DateTimeOffset.Now);
            if (reading == null)
            {
                LastError = result.TimedOut ? "Gemini 응답 시간이 초과되었습니다." : result.Failed ? "Gemini 조회가 실패했습니다. 터미널에서 agy를 실행해 로그인 상태를 확인하세요." : "Gemini 한도 정보가 응답에 없습니다. agy 버전과 요금제를 확인하세요.";
                return null;
            }
            LastError = null;
            ReadingFile.Write(reading, GeminiUsage.DefaultPath);
            return reading;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            LastError = "Gemini 조회를 실행하지 못했습니다.";
            return null;
        }
        finally { gate.Release(); }
    }
}
