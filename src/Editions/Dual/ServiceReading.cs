using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace CodexMeter;

/// <summary>5-hour and weekly limits of a service read through its own CLI (Claude, Gemini), with the time they were read.</summary>
public sealed record ServiceReading(IReadOnlyList<Quota> Windows, DateTimeOffset Updated, string Source)
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);
    public Quota? FiveHour => Windows.FirstOrDefault(q => q.Minutes == 300);
    public Quota? Weekly => Windows.FirstOrDefault(q => q.Minutes == 10080);
    public bool IsStale(DateTimeOffset now) => now - Updated > StaleAfter;
    /// <summary>Windows whose reset has passed are unknown: usage may have refilled since the last report.</summary>
    public IReadOnlyList<Quota> Known(DateTimeOffset now) => Windows.Where(q => !q.ResetPending(now)).ToArray();
    /// <summary>Input for the shared alert policy: the reading time is the sample time, so old reports are rejected as stale.</summary>
    internal Snapshot AlertSnapshot() => new(Windows, Windows.FirstOrDefault()?.Bucket ?? "", null, null, null, Updated);
}

/// <summary>Stored form of a reading: only percentages, reset times and the update time. No session, path or account data.</summary>
internal static class ReadingFile
{
    private sealed record StoredWindow(int Minutes, double Used, long? ResetsAt);
    private sealed record Stored(int Schema, long Updated, string Source, StoredWindow[] Windows);

    public static string Serialize(ServiceReading reading) => JsonSerializer.Serialize(new Stored(1, reading.Updated.ToUnixTimeSeconds(), reading.Source,
        reading.Windows.Select(q => new StoredWindow(q.Minutes ?? 0, q.Used, q.Reset?.ToUnixTimeSeconds())).ToArray()));

    public static ServiceReading? Deserialize(string json, string bucket, string label)
    {
        var stored = JsonSerializer.Deserialize<Stored>(json);
        if (stored == null || stored.Schema != 1 || stored.Windows == null) return null;
        var windows = stored.Windows.Where(w => w.Minutes > 0 && double.IsFinite(w.Used))
            .Select(w => new Quota(bucket, label, Math.Clamp(w.Used, 0, 100), w.Minutes, w.ResetsAt is long r ? DateTimeOffset.FromUnixTimeSeconds(r) : null)).ToArray();
        return new ServiceReading(windows, DateTimeOffset.FromUnixTimeSeconds(stored.Updated), stored.Source ?? "unknown");
    }

    public static void Write(ServiceReading reading, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp";
        File.WriteAllText(temp, Serialize(reading));
        File.Move(temp, path, true);
    }
}

/// <summary>Reads a stored reading only when its file changes.</summary>
public sealed class ReadingStore
{
    private readonly string path, bucket, label;
    private DateTime lastWrite;
    public ServiceReading? Current { get; private set; }
    public ReadingStore(string path, string bucket, string label) { this.path = path; this.bucket = bucket; this.label = label; }
    public bool Refresh()
    {
        try
        {
            if (!File.Exists(path)) { bool had = Current != null; Current = null; lastWrite = default; return had; }
            var stamp = File.GetLastWriteTimeUtc(path);
            if (stamp == lastWrite) return false;
            Current = ReadingFile.Deserialize(File.ReadAllText(path), bucket, label);
            lastWrite = stamp;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }
}
