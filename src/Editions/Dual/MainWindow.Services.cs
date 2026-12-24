using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace CodexMeter;

/// <summary>Which services Dual shows (automatic or chosen in the menu) and how Claude and Gemini are refreshed.</summary>
public partial class MainWindow
{
    private ServiceReading? gemini;
    private readonly ReadingStore geminiStore = GeminiUsage.OpenStore();
    private readonly GeminiPoller geminiPoller = new();
    private bool geminiBusy, geminiFailed;
    private DateTimeOffset lastGeminiAttempt = DateTimeOffset.MinValue;
    private bool codexMissing;
    private (bool Claude, bool Gemini) installed;
    private DateTimeOffset installedChecked = DateTimeOffset.MinValue;
    private ServiceKind lastShown = ServiceKind.Codex | ServiceKind.Claude;

    private ServiceKind? SavedServices => ServiceChoice.Saved(prefs.Services);
    internal ServiceKind Shown => ServiceChoice.Resolve(SavedServices, Available);
    private bool Shows(ServiceKind kind) => Shown.HasFlag(kind);

    // Automatic: Codex unless it is not on this PC, Claude when its CLI is installed or has reported, and Gemini once the
    // Antigravity CLI has actually answered, so an installed but signed-out CLI does not take taskbar space.
    private ServiceKind Available
    {
        get
        {
            var found = testing ? (Claude: true, Gemini: true) : Installed();
            return (codexMissing ? ServiceKind.None : ServiceKind.Codex) |
                (found.Claude || claude != null ? ServiceKind.Claude : ServiceKind.None) |
                (found.Gemini && gemini != null ? ServiceKind.Gemini : ServiceKind.None);
        }
    }
    private (bool Claude, bool Gemini) Installed()
    {
        // Read on every one-second tick, but the disk is only checked once a minute.
        if (DateTimeOffset.Now - installedChecked > TimeSpan.FromMinutes(1))
        {
            installed = (ClaudePoller.Locate() != null, GeminiPoller.Locate() != null);
            installedChecked = DateTimeOffset.Now;
        }
        return installed;
    }
    // A service switched off in the menu is not asked at all; in automatic mode each one is asked so it can appear.
    private bool Asks(ServiceKind kind) => SavedServices is not ServiceKind saved ? kind != ServiceKind.Gemini || Installed().Gemini : saved.HasFlag(kind);

    private MeterState State(DateTimeOffset now) => new(snapshot, IsStale(now), claude, ClaudeStale(now), gemini, GeminiStale(now), Shown);
    private TimeSpan GeminiInterval => TimeSpan.FromSeconds(Math.Max(prefs.IntervalSeconds, GeminiPoller.MinimumInterval.TotalSeconds));
    private TimeSpan GeminiStaleAfter => GeminiInterval * 2 + TimeSpan.FromSeconds(15);
    private bool GeminiStale(DateTimeOffset now) => gemini != null && now - gemini.Updated > GeminiStaleAfter;
    private Snapshot? GeminiAlertSnapshot => gemini?.AlertSnapshot();
    private void CheckGeminiAlert() { if (Shows(ServiceKind.Gemini)) Notify(geminiAlerts.Observe(GeminiAlertSnapshot, DateTimeOffset.Now, prefs.Alerts && tray != null, GeminiStaleAfter.TotalSeconds)); }

    internal IReadOnlyList<SettingsEntry> ServiceEntries()
    {
        var shown = Shown;
        var entries = new List<SettingsEntry> { new("자동 (사용 중인 서비스)", () => ChooseServices(null), SavedServices == null) };
        foreach (var kind in ServiceChoice.All)
            entries.Add(new(kind.ToString(), () => ChooseServices(ServiceChoice.Toggle(Shown, kind)), shown.HasFlag(kind)));
        if (gemini == null) entries.Add(new("Gemini는 Antigravity CLI(agy) 로그인이 필요합니다", Information: true));
        return entries;
    }

    internal void ChooseServices(ServiceKind? choice)
    {
        prefs.Services = choice is ServiceKind kinds ? ServiceChoice.Save(kinds) : null;
        installedChecked = DateTimeOffset.MinValue;
        Save();
        // Newly shown services are asked on the next tick; ones asked recently keep their value.
        if (snapshot == null) nextPoll = DateTimeOffset.MinValue;
        if (gemini == null) lastGeminiAttempt = DateTimeOffset.MinValue;
        RenderState(); UpdateTray(); UpdateTaskbar();
    }

    internal void SetGemini(ServiceReading? value) { gemini = value; segmentedState = null; RenderState(); }

    // Resizes the floating window when a service appears or disappears. The top edge stays: this also happens on every
    // start, and moving the saved position each time would let the window creep across restarts.
    private void ApplyShownServices()
    {
        var shown = Shown;
        if (shown == lastShown) return;
        lastShown = shown;
        segmentedState = null;
        ApplyView(false, keepBottom: false);
    }

    /// <summary>
    /// Whether a CLI-read service is due. A report newer than one interval (a statusLine report or an earlier poll) makes
    /// a request unnecessary; an expired window asks again once, never in a loop while the CLI keeps failing.
    /// </summary>
    internal static bool PollDue(ServiceReading? reading, DateTimeOffset lastAttempt, DateTimeOffset now, TimeSpan interval)
    {
        var passed = reading?.Windows.Where(q => q.ResetPending(now)).Select(q => q.Reset!.Value).ToArray() ?? Array.Empty<DateTimeOffset>();
        if (passed.Length > 0 && lastAttempt < passed.Max()) return true;
        return now - lastAttempt >= interval && (reading == null || now - reading.Updated >= interval - TimeSpan.FromSeconds(5));
    }

    private void UpdateRefreshing() => SetDetailRefreshing(busy || claudeBusy || geminiBusy);

    // Claude uses the same interval as Codex (1, 2 or 5 minutes).
    private async Task PollClaudeAsync(bool force = false)
    {
        var now = DateTimeOffset.Now;
        if (claudeBusy || exiting || !Asks(ServiceKind.Claude)) return;
        if (!force && !PollDue(claude, lastClaudeAttempt, now, TimeSpan.FromSeconds(prefs.IntervalSeconds))) return;
        claudeBusy = true; lastClaudeAttempt = now; UpdateRefreshing();
        try
        {
            var reading = await claudePoller.PollAsync(lifetime.Token);
            if (reading != null) { claudeStore.Refresh(); claude = claudeStore.Current ?? reading; CheckClaudeAlert(); }
        }
        catch (OperationCanceledException) { }
        finally
        {
            claudeBusy = false; UpdateRefreshing();
            if (!exiting) { RenderState(); UpdateTray(); UpdateTaskbar(); }
        }
    }

    private async Task PollGeminiAsync(bool force = false)
    {
        var now = DateTimeOffset.Now;
        if (geminiBusy || exiting || !Asks(ServiceKind.Gemini)) return;
        if (!force && !PollDue(gemini, lastGeminiAttempt, now, geminiFailed ? GeminiPoller.RetryAfterFailure : GeminiInterval)) return;
        geminiBusy = true; lastGeminiAttempt = now; UpdateRefreshing();
        try
        {
            var reading = await geminiPoller.PollAsync(lifetime.Token);
            geminiFailed = reading == null;
            if (reading != null) { geminiStore.Refresh(); gemini = geminiStore.Current ?? reading; CheckGeminiAlert(); }
        }
        catch (OperationCanceledException) { }
        finally
        {
            geminiBusy = false; UpdateRefreshing();
            if (!exiting) { RenderState(); UpdateTray(); UpdateTaskbar(); }
        }
    }

    private Task PollOthersAsync(bool force = false) => Task.WhenAll(PollClaudeAsync(force), PollGeminiAsync(force));
}
