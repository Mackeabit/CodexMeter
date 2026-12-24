using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Drawing = System.Drawing;

namespace CodexMeter;

/// <summary>Checks for the Gemini source, the choice of services and the stepped taskbar layouts. Synthetic data only.</summary>
internal static class ServiceVerification
{
    private const ServiceKind Three = ServiceKind.Codex | ServiceKind.Claude | ServiceKind.Gemini;

    internal static void Run(string folder, Action<bool, string> check)
    {
        GeminiChecks(folder, check);
        ChoiceChecks(check);
        LayoutChecks(folder, check);
    }

    private static ServiceReading Reading(string bucket, string label, double fiveLeft, double weekLeft, DateTimeOffset now, double fiveHours, double weekHours) => new(new[] {
        new Quota(bucket, label, 100 - fiveLeft, 300, now.AddHours(fiveHours).AddSeconds(30)), new Quota(bucket, label, 100 - weekLeft, 10080, now.AddHours(weekHours).AddSeconds(30)) }, now, "fixture");

    private static void GeminiChecks(string folder, Action<bool, string> check)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        // Envelope of `agy --output-format json --print /usage`.
        string Envelope(string geminiBuckets, string status = "SUCCESS", string name = "usage") => $$$$"""
            {"conversation_id":"","status":"{{{{status}}}}","response":"","num_turns":0,"command":{"name":"{{{{name}}}}","data":{"groups":[
            {"name":"Gemini Models","buckets":[{{{{geminiBuckets}}}}]},
            {"name":"Claude and GPT models","buckets":[{"id":"3p-5h","window":"5h","remaining_fraction":0.01,"reset_time":"2027-01-15T10:00:00Z"},{"id":"3p-weekly","window":"weekly","remaining_fraction":0.02,"reset_time":"2027-01-15T10:00:00Z"}]}]}}}
            """;
        const string Week = """{"id":"gemini-weekly","name":"Weekly","window":"weekly","remaining_fraction":0.4327886402606964,"reset_time":"2027-01-20T06:54:52Z"}""";
        const string Five = """{"id":"gemini-5h","name":"Five hour","window":"5h","remaining_fraction":0.75,"reset_time":"2027-01-15T10:00:00Z"}""";
        var both = GeminiUsage.Parse(Envelope(Week + "," + Five), now);
        check(both is { Windows.Count: 2 } && both.FiveHour?.Remaining == 75 && Math.Floor(both.Weekly!.Remaining) == 43 && both.FiveHour.Reset == new DateTimeOffset(2027, 1, 15, 10, 0, 0, TimeSpan.Zero) && both.Windows.All(q => q.Bucket == "gemini"),
            "agy usage JSON yields Gemini's 5-hour and weekly limits and ignores the shared Claude/GPT group");
        check(GeminiUsage.Parse("notice: update available\n" + Envelope(Five), now) is { Windows.Count: 1, Weekly: null }, "text printed before the JSON is skipped and an absent window stays absent");
        var unused = GeminiUsage.Parse(Envelope("""{"id":"gemini-5h","remaining_fraction":1,"reset_time":"1970-01-01T00:00:00Z"}"""), now);
        check(unused?.FiveHour is { Remaining: 100, Reset: null } && unused.Known(now).Count == 1, "an unused window's epoch reset means no reset is scheduled, not one that has passed");
        check(GeminiUsage.Parse(Envelope("""{"id":"gemini-5h","window":"5h","reset_time":"2027-01-15T10:00:00Z"},{"id":"gemini-weekly","remaining_fraction":0,"disabled":true}"""), now) == null,
            "a bucket without a value or a disabled one is unknown, never zero");
        check(GeminiUsage.Parse(Envelope("""{"id":"gemini-argon-weekly","window":"weekly","remaining_fraction":0}"""), now) == null, "a special-model limit is not taken for the general Gemini limit");
        check(GeminiUsage.Parse(Envelope(Five, status: "ERROR"), now) == null && GeminiUsage.Parse(Envelope(Five, name: "credits"), now) == null &&
            new[] { "", "Error: authentication required", "{", "[]", "{\"status\":\"SUCCESS\",\"command\":null}" }.All(x => GeminiUsage.Parse(x, now) == null),
            "errors, sign-in messages and malformed output produce no reading");
        string path = Path.Combine(folder, "gemini-usage-test.json");
        ReadingFile.Write(both!, path);
        var store = GeminiUsage.OpenStore(path);
        check(store.Refresh() && store.Current?.Weekly?.Bucket == "gemini" && store.Current.FiveHour?.Label == "Gemini" && !File.ReadAllText(path).Contains("conversation"), "the stored Gemini reading round-trips with limits only");
        var alert = new UsageAlerts(null, "Gemini").Observe(Reading("gemini", "Gemini", 19, 60, now, 2, 70).AlertSnapshot(), now, true, 615);
        check(alert?.Title == "Gemini 잔여량 20% 미만", $"Gemini follows the same low-usage policy ({alert?.Title})");
        check(new[] { GeminiUsage.AlertsPath, ClaudeUsage.AlertsPath, UsageAlerts.DefaultPath, GeminiUsage.DefaultPath, ClaudeUsage.DefaultPath }.Distinct().Count() == 5, "each service keeps its own files");

        // Polling: at most once per interval, once more after a reset passes, not again while that keeps failing.
        var interval = TimeSpan.FromMinutes(5);
        var fresh = Reading("gemini", "Gemini", 50, 50, now, 1, 70);
        check(!MainWindow.PollDue(fresh, now, now.AddMinutes(4), interval) && MainWindow.PollDue(fresh, now, now.AddMinutes(5), interval) && MainWindow.PollDue(null, DateTimeOffset.MinValue, now, interval), "a service is asked once per interval");
        var after = now.AddHours(1).AddMinutes(1);
        check(MainWindow.PollDue(fresh, after.AddMinutes(-2), after, interval) && !MainWindow.PollDue(fresh, after.AddSeconds(-10), after, interval), "a passed reset is asked about once, not in a loop");
    }

    private static void ChoiceChecks(Action<bool, string> check)
    {
        check(ServiceChoice.Resolve(null, ServiceKind.Codex | ServiceKind.Gemini) == (ServiceKind.Codex | ServiceKind.Gemini) && ServiceChoice.Resolve(null, ServiceKind.None) == ServiceKind.Codex,
            "automatic mode shows the available services and never nothing");
        check(ServiceChoice.Resolve(ServiceKind.Claude, Three) == ServiceKind.Claude, "a saved choice overrides what is available");
        check(ServiceChoice.Toggle(ServiceKind.Codex | ServiceKind.Claude, ServiceKind.Codex) == ServiceKind.Claude && ServiceChoice.Toggle(ServiceKind.Claude, ServiceKind.Claude) == ServiceKind.Claude &&
            ServiceChoice.Toggle(ServiceKind.Claude, ServiceKind.Gemini) == (ServiceKind.Claude | ServiceKind.Gemini), "services switch on and off individually but the last one stays");
        var stored = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(new Preferences { Services = ServiceChoice.Save(ServiceKind.Codex | ServiceKind.Gemini) }))!;
        check(ServiceChoice.Saved(stored.Services) == (ServiceKind.Codex | ServiceKind.Gemini) && ServiceChoice.Saved(JsonSerializer.Deserialize<Preferences>("{}")!.Services) == null &&
            ServiceChoice.Saved(new[] { "Other" }) == null, "the choice persists; settings from older versions and unknown names mean automatic");
    }

    private static void LayoutChecks(string folder, Action<bool, string> check)
    {
        var now = DateTimeOffset.Now;
        var codex = new Snapshot(new[] { new Quota("codex", "Codex", 37, 300, now.AddHours(2)), new Quota("codex", "Codex", 63, 10080, now.AddDays(6).AddHours(13)) }, "plus", null, true, null, now);
        var claude = Reading("claude", "Claude", 96, 85, now, 4.3, 70);
        var gemini = Reading("gemini", "Gemini", 75, 43, now, 3.2, 130);

        check(RingArtwork.Width(MeterTier.Full, 2) == RingArtwork.WideWidth && RingArtwork.Width(MeterTier.Token, 2) == RingArtwork.PreferredWidth && RingArtwork.Width(MeterTier.Rings, 2) == RingArtwork.MinimumWidth,
            "two services keep the previous full, token and ring widths");
        for (int n = 1; n <= 3; n++)
        {
            var widths = Enum.GetValues<MeterTier>().Select(t => RingArtwork.Width(t, n)).ToArray();
            check(widths.Zip(widths.Skip(1)).All(p => p.First < p.Second) && Enum.GetValues<MeterTier>().All(t => new[] { 1f, 1.25f, 1.5f, 2f }.All(k =>
                RingArtwork.TierFor((int)Math.Round(RingArtwork.Width(t, n) * k) / k, 44, k, n) == t)), $"every layout for {n} service(s) is drawn at the width reserved for it ({string.Join("/", widths)} DIP)");
        }

        // Measured live on this PC (2560x72 at 150%, centered taskbar): with 13 apps the buttons span 683..1879 and the tray
        // starts at 2137. Every further app adds 66 px, half on each side; from the 14th the full layout missed the left
        // gap by 2 px and the meter dropped to bare rings beside the tray (the user's screenshot).
        var bar = new Drawing.Rectangle(0, 0, 2560, 72);
        var tray = new Drawing.Rectangle(2137, 0, 423, 72);
        Drawing.Rectangle[] Apps(int count) => new[] { Drawing.Rectangle.FromLTRB(683 - (count - 13) * 33, 0, 1879 + (count - 13) * 33, 72), tray };
        MeterTier Tier(Drawing.Rectangle? p, int n) => RingArtwork.TierFor(p!.Value.Width / 1.5f, 44, 1.5f, n);
        foreach (int n in new[] { 1, 2, 3 })
        {
            var tiers = new System.Collections.Generic.List<string>();
            bool good = true;
            for (int apps = 13; apps <= 19; apps++)
            {
                var place = TaskbarHost.FindMeterSpace(bar, Apps(apps), 2137 - 9, 1.5f, 66, n);
                good &= place != null && Apps(apps).All(r => !r.IntersectsWith(place.Value));
                // Two services keep a readable time through 19 apps, three through 14; below that at least the token.
                if (place != null) { var tier = Tier(place, n); tiers.Add($"{apps}:{tier}"); good &= tier >= (n < 3 || apps <= 14 ? MeterTier.Brief : MeterTier.Token); }
            }
            check(good, $"{n} service(s): opening more apps shortens the meter step by step in the widest free gap instead of dropping to rings ({string.Join(" ", tiers)})");
        }
        var reported = TaskbarHost.FindMeterSpace(bar, Apps(14), 2137 - 9, 1.5f, 66);
        check(reported is { } r14 && r14.Right < 650 && Tier(reported, 2) == MeterTier.Short, $"the reported taskbar (14 apps) keeps both rows of both services left of the Start button ({reported})");

        foreach (float scale in new[] { 1f, 1.25f, 1.5f, 2f })
        {
            double W(string t, float size) => TextArt.Width(t, TextArt.Face.Text, size, scale);
            double shortTime = new[] { "6일", "23:59", "59분", "확인", "—" }.Max(t => W(t, RingArtwork.RowTextSize));
            double briefTime = Math.Max(new[] { "6일 23시간", "23시간 59분", "6일 23시간 후", "23시간 59분 후", "확인 중" }.Max(t => W(t, 12)), W("사용 불가", 11));
            check(shortTime <= RingArtwork.ShortRowWidth - RingArtwork.RowTimeX && briefTime <= RingArtwork.BriefWidth,
                $"shortened layouts fit their text at {scale * 100:0}% (short {shortTime:0.#}/{RingArtwork.ShortRowWidth - RingArtwork.RowTimeX:0.#}, brief {briefTime:0.#}/{RingArtwork.BriefWidth} DIP)");
        }

        var services = new MeterState(codex, false, claude, false, gemini, false, Three).Services(now);
        check(services.Select(s => s.Short).SequenceEqual(new[] { "Codex", "Claude", "Gemini" }) && services[2].Center == "75" && !services[2].NoFiveHour, "Gemini follows Codex and Claude with the same 5-hour-first number");
        check(new MeterState(codex, false, claude, false, gemini, false, ServiceKind.Gemini).Services(now) is [{ Kind: ServiceKind.Gemini }], "only the chosen services are drawn");
        check(new MeterState(codex, false, claude, false, gemini, false, Three).HoverText(now) is string hover && new[] { "Codex\n", "Claude · ", "Gemini · " }.All(hover.Contains), "the tooltip lists every shown service");
        var blocked = Reading("gemini", "Gemini", 0, 60, now, 3.2, 130);
        var gone = new MeterState(null, false, null, null, blocked, false, ServiceKind.Gemini).Services(now)[0];
        check(RingArtwork.Token(gone, gone.Shown!, now, words: true) == ("사용 불가", "3시간 12분 후") && RingArtwork.RowText(gone, gone.FiveHour, true, now, words: false).Time == "3:12",
            "the shortened layouts still say when an exhausted service can be used again");
        using (var image = RingArtwork.Render(RingArtwork.Width(MeterTier.Rings, 3), 44, 1, services, false, now))
        {
            int Count(Drawing.Color c, int slot) => Enumerable.Range(RingArtwork.Pad + slot * (RingArtwork.RingCell + RingArtwork.RingGap), RingArtwork.RingCell).Sum(x => Enumerable.Range(0, 44).Count(y => image.GetPixel(x, y).ToArgb() == c.ToArgb()));
            check(Count(RingService.CodexAccent, 0) > 20 && Count(RingService.ClaudeAccent, 1) > 20 && Count(RingService.GeminiAccent, 2) > 20, "each of the three rings has its own service color");
        }
        double Lum(Drawing.Color c) { double L(int v) { double x = v / 255.0; return x <= .03928 ? x / 12.92 : Math.Pow((x + .055) / 1.055, 2.4); } return .2126 * L(c.R) + .7152 * L(c.G) + .0722 * L(c.B); }
        double Contrast(Drawing.Color a, Drawing.Color b) { double x = Lum(a), y = Lum(b); return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05); }
        double worst = Math.Min(Contrast(RingService.GeminiAccent, Drawing.Color.FromArgb(32, 32, 32)), Contrast(RingService.GeminiTextOnLight, Drawing.Color.FromArgb(243, 243, 243)));
        check(worst >= 4.5, $"Gemini blue text keeps 4.5:1 on dark and light taskbars ({worst:0.0}:1)");

        foreach (var tier in Enum.GetValues<MeterTier>())
        {
            string name = tier.ToString().ToLowerInvariant();
            foreach (var (n, show) in new[] { (2, ServiceKind.Codex | ServiceKind.Claude), (3, Three) })
                TaskbarHost.SavePreview(Path.Combine(folder, $"tier-{n}-{name}.png"), codex, claude, false, 1.5f, RingArtwork.Width(tier, n), false, now, gemini: gemini, show: show);
        }
        TaskbarHost.SavePreview(Path.Combine(folder, "tier-3-short-light.png"), codex, claude, false, 1.5f, RingArtwork.Width(MeterTier.Short, 3), true, now, gemini: blocked, show: Three);
        TaskbarHost.SavePreview(Path.Combine(folder, "tier-3-brief-desktop-100.png"), codex, claude, false, 1f, RingArtwork.Width(MeterTier.Brief, 3), false, now, heightDip: 36, gemini: blocked, show: Three);
        TaskbarHost.SavePreview(Path.Combine(folder, "tier-1-gemini.png"), codex, claude, false, 1.5f, RingArtwork.Width(MeterTier.Full, 1), false, now, gemini: gemini, show: ServiceKind.Gemini);
    }

    /// <summary>The three floating views and the menu with Gemini, then with a single service, then back.</summary>
    internal static async Task RunWindow(MainWindow window, string folder, Snapshot codex, ServiceReading claude, Action<bool, string> check)
    {
        async Task Settle() => await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        string Text(Panel? panel) => panel == null ? "" : string.Join(" ", Verification.FindText(panel));
        MenuItem[] Menu() => window.BuildSettingsMenu().Items.Cast<MenuItem>().Single(i => (string)i.Header == "표시할 서비스").Items.Cast<MenuItem>().ToArray();
        bool Checked(string title) => Menu().Single(i => (string)i.Header == title).IsChecked;
        void Click(string title) => Menu().Single(i => (string)i.Header == title).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        window.SetView(WindowView.Detail, false);
        window.SetSnapshot(codex); window.SetClaude(claude); window.SetGemini(null);
        await Settle();
        double two = window.ActualHeight;
        check(Checked("자동 (사용 중인 서비스)") && Checked("Codex") && Checked("Claude") && !Checked("Gemini") && window.GeminiSection?.Visibility == Visibility.Collapsed && Menu().Any(i => ((string)i.Header).Contains("agy")),
            "automatic mode leaves Gemini out until its CLI has answered, and the menu says what it needs");
        window.SetGemini(Reading("gemini", "Gemini", 75, 43, DateTimeOffset.Now, 3.2, 130));
        await Settle();
        window.Capture(Path.Combine(folder, "detail-three.png"));
        check(Checked("자동 (사용 중인 서비스)") && Checked("Gemini") && Text(window.GeminiSection).Contains("75%") && Text(window.GeminiSection).Contains("43%") && window.ActualHeight > two + 60, $"Gemini appears automatically with both limits ({Text(window.GeminiSection)})");
        window.SetView(WindowView.Compact, false); await Settle();
        window.Capture(Path.Combine(folder, "compact-three.png"));
        check(Text(window.CompactGemini).Contains("Gemini") && window.Width == MainWindow.CompactWidth(3), "the compact view widens for a third service");
        window.SetView(WindowView.Segmented, false); await Settle();
        window.Capture(Path.Combine(folder, "segmented-three.png"));
        check(window.SegmentRows.Children.Count == 6, "the bar view lists both limits of all three services");

        window.SetView(WindowView.Detail, false);
        Click("Codex"); Click("Gemini"); await Settle();
        window.Capture(Path.Combine(folder, "detail-claude-only.png"));
        check(!Checked("자동 (사용 중인 서비스)") && !Checked("Codex") && Checked("Claude") && !Checked("Gemini") && window.CodexSection?.Visibility == Visibility.Collapsed && window.ClaudeSection?.Visibility == Visibility.Visible && window.ActualHeight < two,
            "clicking services in the menu hides them and switches automatic off");
        Click("Claude");
        check(Checked("Claude"), "the last shown service cannot be switched off");
        window.SetView(WindowView.Compact, false); await Settle();
        window.Capture(Path.Combine(folder, "compact-claude-only.png"));
        window.SetView(WindowView.Segmented, false); await Settle();
        check(window.SegmentRows.Children.Count == 2, "the bar view lists only the chosen service");
        Click("자동 (사용 중인 서비스)");
        window.SetGemini(null);
        window.SetView(WindowView.Detail, false); await Settle();
        check(Checked("자동 (사용 중인 서비스)") && Checked("Codex") && Checked("Claude") && window.ActualHeight == two, "automatic restores the previous view");

        // The position is saved on exit and every start begins with the default services, so a move made for a service
        // that appears (or is hidden) would add up with each restart.
        double top = window.Top;
        window.Top = SystemParameters.WorkArea.Top + 20; await Settle();
        double placed = window.Top;
        window.SetGemini(Reading("gemini", "Gemini", 75, 43, DateTimeOffset.Now, 3.2, 130)); await Settle();
        double grown = window.Top;
        window.SetGemini(null); await Settle();
        Click("Codex"); await Settle();
        double shrunk = window.Top;
        Click("자동 (사용 중인 서비스)"); await Settle();
        check(grown == placed && shrunk == placed && window.Top == placed, $"services appearing or hidden never move the window ({placed:0.#} / {grown:0.#} / {shrunk:0.#})");
        window.Top = top; await Settle();
    }
}
