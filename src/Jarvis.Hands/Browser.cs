using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Interop.UIAutomationClient;
using Jarvis.Core.Guardian;
using Microsoft.Win32;

namespace Jarvis.Hands;

/// <summary>
/// Browser and YouTube control for Edge, Chrome, Brave and Firefox without requiring any browser extension.
/// Handles browser-specific URL opening, YouTube play/pause, timestamp seeking (e.g. 15 min), and search-and-play.
/// </summary>
public static class BrowserControl
{
    static readonly Dictionary<string, (string Exe, string[] Paths)> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["edge"] = ("msedge.exe", [
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
        ]),
        ["msedge"] = ("msedge.exe", [
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
        ]),
        ["microsoft edge"] = ("msedge.exe", [
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
        ]),
        ["chrome"] = ("chrome.exe", [
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
        ]),
        ["google chrome"] = ("chrome.exe", [
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
        ]),
        ["brave"] = ("brave.exe", [
            @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe",
            @"C:\Program Files (x86)\BraveSoftware\Brave-Browser\Application\brave.exe",
        ]),
        ["firefox"] = ("firefox.exe", [
            @"C:\Program Files\Mozilla Firefox\firefox.exe",
            @"C:\Program Files (x86)\Mozilla Firefox\firefox.exe",
        ]),
    };

    public static string? FindBrowserExe(string name)
    {
        var key = Match.Norm(name);
        if (!Browsers.TryGetValue(key, out var info)) return null;
        foreach (var p in info.Paths) if (File.Exists(p)) return p;
        // Check Windows App Paths registry
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            using var sub = root.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{info.Exe}");
            if (sub?.GetValue("") is string val && File.Exists(val)) return val;
        }
        return info.Exe;
    }

    public static string NormalizeUrl(string raw)
    {
        var u = raw.Trim();
        return u.ToLowerInvariant() switch
        {
            "youtube" or "yt" => "https://www.youtube.com",
            "google" => "https://www.google.com",
            "github" => "https://github.com",
            "gmail" => "https://mail.google.com",
            "chatgpt" => "https://chatgpt.com",
            _ when u.Contains("://") => u,
            _ => "https://" + u,
        };
    }

    public static Win32Window? FindBrowserWindow(string? browserHint = null, bool preferYouTube = false)
    {
        var all = Desk.All().Where(w => !Desk.Own.Contains(w.Pid)).ToList();
        if (!string.IsNullOrWhiteSpace(browserHint))
        {
            var matched = Desk.Find(browserHint);
            if (matched != null && HandsService.Browser(matched.Handle)) return matched;
        }
        var browsers = all.Where(w => HandsService.Browser(w.Handle)).ToList();
        if (preferYouTube)
        {
            var yt = browsers.FirstOrDefault(w => w.Title.Contains("YouTube", StringComparison.OrdinalIgnoreCase));
            if (yt != null) return yt;
        }
        if (Desk.Working() is { } front && HandsService.Browser(front.Handle)) return front;
        return browsers.FirstOrDefault();
    }

    public static async Task<Outcome> OpenUrl(HandsService hands, string url, string? browser = null, CancellationToken c = default)
    {
        var fullUrl = NormalizeUrl(url);
        if (!Uri.TryCreate(fullUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return new(false, "That is not a valid web address.");

        if (!string.IsNullOrWhiteSpace(browser) && FindBrowserExe(browser) is { } exe)
        {
            try
            {
                var beforeTitle = Desk.Front()?.Title;
                Process.Start(new ProcessStartInfo(exe) { Arguments = $"\"{uri.AbsoluteUri}\"", UseShellExecute = true })?.Dispose();
                for (int i = 0; i < 45; i++)
                {
                    await Task.Delay(140, c);
                    var w = FindBrowserWindow(browser, uri.Host.Contains("youtube"));
                    if (w != null)
                    {
                        await Desk.Focus(w.Handle, c);
                        if (w.Title != beforeTitle || i > 8)
                            return new(true, $"Opened {uri.Host} in {Desk.Name(w)}.", true, new { w.Title, browser });
                    }
                }
                return new(true, $"Launched {uri.Host} in {browser}.", true);
            }
            catch (Exception) { }
        }

        // If a specific browser window is open (or requested), focus it and use Ctrl+T + address bar
        if (!string.IsNullOrWhiteSpace(browser) && Desk.Find(browser) is { } existing)
        {
            await Desk.Focus(existing.Handle, c);
            await hands.Keys("ctrl+t", existing.Handle, c);
            await Task.Delay(250, c);
            await NavigateAddressBar(hands, existing.Handle, uri.AbsoluteUri, c);
            return new(true, $"Opened {uri.Host} in {Desk.Name(existing)}.", true);
        }

        return await hands.Browse(uri.AbsoluteUri, c);
    }

    /// <summary>Parses spoken or clock timestamps ("15 min", "15 minutes", "15:00", "1:30:00", "900") into seconds.</summary>
    public static int? ParseSeconds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim().ToLowerInvariant();
        if (int.TryParse(s, out var rawSec) && rawSec >= 0) return rawSec;

        // hh:mm:ss or mm:ss
        var clock = Regex.Match(s, @"^(?:(\d{1,2}):)?(\d{1,3}):(\d{2})$");
        if (clock.Success)
        {
            var h = clock.Groups[1].Success ? int.Parse(clock.Groups[1].Value) : 0;
            var m = int.Parse(clock.Groups[2].Value);
            var sec = int.Parse(clock.Groups[3].Value);
            return h * 3600 + m * 60 + sec;
        }

        double total = 0;
        var any = false;
        foreach (System.Text.RegularExpressions.Match m in Regex.Matches(s, @"(\d+(?:\.\d+)?)\s*(hours?|hrs?|hr|h|ghante|ghanta|घंटे|minutes?|mins?|min|m|minat|मिनट|seconds?|secs?|sec|s|सेकंड)"))
        {
            any = true;
            var n = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            var u = m.Groups[2].Value;
            total += u[0] is 'h' or 'g' or 'घ' ? n * 3600 : u[0] is 'm' or 'म' ? n * 60 : n;
        }
        return any ? (int)Math.Round(total) : null;
    }

    static string? ReadAddressBar(nint hwnd)
    {
        try
        {
            var root = Uia.Auto.ElementFromHandle(hwnd);
            var cond = Uia.Auto.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_EditControlTypeId);
            var all = root.FindAll(TreeScope.TreeScope_Descendants, cond);
            for (int i = 0; i < Math.Min(all?.Length ?? 0, 12); i++)
            {
                var el = all!.GetElement(i);
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_ValuePatternId) is IUIAutomationValuePattern v &&
                    v.CurrentValue is { Length: > 4 } val && !val.Contains(' '))
                {
                    if (val.StartsWith("http", StringComparison.OrdinalIgnoreCase) || val.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) || val.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
                        return val;
                }
            }
        }
        catch (COMException) { }
        return null;
    }

    static async Task NavigateAddressBar(HandsService hands, nint hwnd, string url, CancellationToken c)
    {
        await Desk.Focus(hwnd, c);
        await hands.Keys("ctrl+l", hwnd, c);
        await Task.Delay(120, c);
        await hands.PasteOrType(url, hwnd, c);
        await Task.Delay(80, c);
        await hands.Keys("enter", hwnd, c);
    }

    static bool TrySeekSlider(nint hwnd, int seconds)
    {
        try
        {
            var root = Uia.Auto.ElementFromHandle(hwnd);
            var cond = Uia.Auto.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_SliderControlTypeId);
            var all = root.FindAll(TreeScope.TreeScope_Descendants, cond);
            for (int i = 0; i < Math.Min(all?.Length ?? 0, 10); i++)
            {
                var el = all!.GetElement(i);
                var name = el.CurrentName ?? "";
                if (!name.Contains("seek", StringComparison.OrdinalIgnoreCase) && !name.Contains("progress", StringComparison.OrdinalIgnoreCase) && !name.Contains("timeline", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_RangeValuePatternId) is IUIAutomationRangeValuePattern rv && rv.CurrentIsReadOnly == 0)
                {
                    if (seconds >= rv.CurrentMinimum && seconds <= rv.CurrentMaximum)
                    {
                        rv.SetValue(seconds);
                        return true;
                    }
                }
            }
        }
        catch (COMException) { }
        return false;
    }

    static async Task<bool> ClickYouTubePlayPause(HandsService hands, nint hwnd, bool wantPlay, CancellationToken c)
    {
        var look = wantPlay ? "Play" : "Pause";
        var (t, _) = await hands.Find(look, hwnd, ocr: false, c: c);
        if (t != null && (t.Name.Contains("(k)", StringComparison.OrdinalIgnoreCase) || t.Name.Equals(look, StringComparison.OrdinalIgnoreCase)))
        {
            var o = await hands.Press(t, c);
            return o.Ok;
        }
        return false;
    }

    public static async Task<Outcome> YouTube(HandsService hands, string action, string? value = null, string? browser = null, CancellationToken c = default)
    {
        var act = action.Trim().ToLowerInvariant();
        if (act == "search_play")
        {
            if (string.IsNullOrWhiteSpace(value)) return new(false, "Tell me what video to search and play on YouTube.");
            var searchUrl = "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(value.Trim());
            var opened = await OpenUrl(hands, searchUrl, browser, c);
            if (!opened.Ok) return opened;
            var w = FindBrowserWindow(browser, preferYouTube: true);
            if (w == null) return opened;

            for (int i = 0; i < 10; i++)
            {
                await Task.Delay(500, c);
                var s = await hands.Look(w.Handle, c);
                var vids = s.Things.Where(t => t.Kind == "link" && !t.Frame && t.Name.Length >= 10 && !t.Name.Equals("Skip navigation", StringComparison.OrdinalIgnoreCase) && !t.Name.Equals("YouTube Home", StringComparison.OrdinalIgnoreCase)).ToList();
                if (vids.Count > 0)
                {
                    var res = await hands.Press(vids[0], c);
                    return new(true, $"Playing “{vids[0].Name}” on YouTube.", res.Verified);
                }
            }
            return new(true, $"Opened YouTube search for “{value}”.", false);
        }

        var ytWin = FindBrowserWindow(browser, preferYouTube: true);
        if (ytWin == null)
        {
            if (act is "play" or "pause" or "toggle")
                return await HandsService.Media(act == "play", c);
            return new(false, "No YouTube browser window is open right now. Open YouTube first.");
        }

        await Desk.Focus(ytWin.Handle, c);

        if (act is "play" or "pause" or "toggle")
        {
            if (act != "toggle" && await ClickYouTubePlayPause(hands, ytWin.Handle, act == "play", c))
                return new(true, act == "play" ? "Playing the YouTube video." : "Paused the YouTube video.", true);
            await hands.Keys("k", ytWin.Handle, c);
            return new(true, $"Sent YouTube {act}.", true);
        }

        if (act is "forward" or "rewind")
        {
            var secs = ParseSeconds(value) ?? 10;
            var key10 = act == "forward" ? "l" : "j";
            var key5 = act == "forward" ? "right" : "left";
            for (int i = 0; i < Math.Min(secs / 10, 30); i++) { await hands.Keys(key10, ytWin.Handle, c); await Task.Delay(50, c); }
            if (secs % 10 >= 4) await hands.Keys(key5, ytWin.Handle, c);
            return new(true, $"{(act == "forward" ? "Skipped forward" : "Rewound")} {secs} seconds.", true);
        }

        if (act == "seek")
        {
            var secs = ParseSeconds(value);
            if (secs == null) return new(false, $"Could not understand timestamp “{value}”. Use formats like '15 min' or '15:00'.");

            // Strategy 1: Windows Media Transport absolute position (instant when browser reports it)
            if (HandsService.InputArmed)
            {
                try
                {
                    var mgr = await global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                    var ses = mgr.GetCurrentSession();
                    var tl = ses?.GetTimelineProperties();
                    if (ses != null && ses.GetPlaybackInfo().Controls.IsPlaybackPositionEnabled && tl != null && tl.EndTime.TotalSeconds >= secs.Value)
                    {
                        if (await ses.TryChangePlaybackPositionAsync(TimeSpan.FromSeconds(secs.Value).Ticks))
                        {
                            await ses.TryPlayAsync();
                            return new(true, $"Jumped video to {TimeSpan.FromSeconds(secs.Value):hh\\:mm\\:ss} and playing.", true);
                        }
                    }
                }
                catch { }
            }

            // Strategy 2: Direct UIA Seek slider
            if (TrySeekSlider(ytWin.Handle, secs.Value))
            {
                await Task.Delay(250, c);
                await ClickYouTubePlayPause(hands, ytWin.Handle, true, c);
                return new(true, $"Moved YouTube video to {TimeSpan.FromSeconds(secs.Value):hh\\:mm\\:ss} and playing.", true);
            }

            // Strategy 2: Update URL &t={secs}s in address bar (guaranteed to jump to exact timestamp & play)
            var url = ReadAddressBar(ytWin.Handle);
            if (url != null)
            {
                if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) url = "https://" + url;
                if (url.Contains("youtube.com/watch", StringComparison.OrdinalIgnoreCase) || url.Contains("youtu.be/", StringComparison.OrdinalIgnoreCase))
                {
                    var updated = Regex.Replace(url, @"([?&])t=\d+s?(&|$)", "$1");
                    updated = updated.TrimEnd('&', '?');
                    updated += (updated.Contains('?') ? "&" : "?") + $"t={secs.Value}s";
                    await NavigateAddressBar(hands, ytWin.Handle, updated, c);
                    await Task.Delay(1800, c);
                    await ClickYouTubePlayPause(hands, ytWin.Handle, true, c);
                    return new(true, $"Jumped YouTube video to {secs.Value / 60}m {secs.Value % 60}s and playing.", true);
                }
            }

            // Strategy 3: Relative seek from start using Home + l/right
            await hands.Keys("home", ytWin.Handle, c);
            await Task.Delay(150, c);
            int tens = Math.Min(secs.Value / 10, 120);
            for (int i = 0; i < tens; i++) { await hands.Keys("l", ytWin.Handle, c); await Task.Delay(35, c); }
            if (secs.Value % 10 >= 4) await hands.Keys("right", ytWin.Handle, c);
            await ClickYouTubePlayPause(hands, ytWin.Handle, true, c);
            return new(true, $"Seeked YouTube video to ~{secs.Value / 60}m {secs.Value % 60}s.", true);
        }

        return new(false, $"Unknown YouTube action: {action}");
    }

    public sealed record BrowserTab(string Name, bool Selected, int X, int Y, int W, int H, IUIAutomationElement Element)
    {
        public int Cx => X + W / 2;
        public int Cy => Y + H / 2;
    }

    public static List<BrowserTab> GetTabs(nint hwnd)
    {
        var list = new List<BrowserTab>();
        try
        {
            var root = Uia.Auto.ElementFromHandle(hwnd);
            var req = Uia.Auto.CreateCacheRequest();
            req.AddProperty(UIA_PropertyIds.UIA_NamePropertyId);
            req.AddProperty(UIA_PropertyIds.UIA_BoundingRectanglePropertyId);
            req.AddProperty(UIA_PropertyIds.UIA_IsOffscreenPropertyId);
            req.AddProperty(UIA_PropertyIds.UIA_SelectionItemIsSelectedPropertyId);
            var cond = Uia.Auto.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_TabItemControlTypeId);
            var all = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, cond, req);
            for (int i = 0; i < (all?.Length ?? 0); i++)
            {
                var el = all!.GetElement(i);
                try
                {
                    if (el.CachedIsOffscreen != 0) continue;
                    var r = el.CachedBoundingRectangle;
                    if (r.right - r.left < 12 || r.bottom - r.top < 12) continue;
                    var selObj = el.GetCachedPropertyValue(UIA_PropertyIds.UIA_SelectionItemIsSelectedPropertyId);
                    var selected = selObj is bool b ? b : selObj is int k && k != 0;
                    list.Add(new(el.CachedName ?? "", selected, r.left, r.top, r.right - r.left, r.bottom - r.top, el));
                }
                catch (COMException) { }
            }
        }
        catch (COMException) { }
        return list;
    }

    static BrowserTab? MatchTab(List<BrowserTab> tabs, string query)
    {
        var q = query.Trim();
        return tabs
            .Select(t => (Tab: t, Score: Math.Max(Match.Score(q, t.Name), t.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ? 0.92 : 0.0)))
            .Where(x => x.Score >= 0.55)
            .OrderByDescending(x => x.Score)
            .Select(x => x.Tab)
            .FirstOrDefault();
    }

    static bool ClickTabCloseButton(IUIAutomationElement tabEl)
    {
        try
        {
            var cond = Uia.Auto.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_ButtonControlTypeId);
            var btns = tabEl.FindAll(TreeScope.TreeScope_Descendants, cond);
            for (int i = 0; i < (btns?.Length ?? 0); i++)
            {
                var b = btns!.GetElement(i);
                var n = b.CurrentName ?? "";
                if (n.Contains("close", StringComparison.OrdinalIgnoreCase) || n.Contains("बंद", StringComparison.Ordinal))
                {
                    if (b.GetCurrentPattern(UIA_PatternIds.UIA_InvokePatternId) is IUIAutomationInvokePattern inv)
                    {
                        inv.Invoke();
                        return true;
                    }
                }
            }
        }
        catch (COMException) { }
        return false;
    }

    static bool TryInvokeCloseOtherTabsMenuItem(uint browserPid)
    {
        try
        {
            var root = Uia.Auto.GetRootElement();
            var topWins = root.FindAll(TreeScope.TreeScope_Children, Uia.Auto.RawViewCondition);
            var cond = Uia.Auto.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_ControlTypeIds.UIA_MenuItemControlTypeId);
            for (int w = 0; w < (topWins?.Length ?? 0); w++)
            {
                var win = topWins!.GetElement(w);
                try
                {
                    if ((uint)win.CurrentProcessId != browserPid) continue;
                    var items = win.FindAll(TreeScope.TreeScope_Descendants, cond);
                    for (int i = 0; i < Math.Min(items?.Length ?? 0, 50); i++)
                    {
                        var el = items!.GetElement(i);
                        var name = el.CurrentName ?? "";
                        if (name.Contains("close other tabs", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("close all other tabs", StringComparison.OrdinalIgnoreCase))
                        {
                            if (el.GetCurrentPattern(UIA_PatternIds.UIA_InvokePatternId) is IUIAutomationInvokePattern inv)
                            {
                                inv.Invoke();
                                return true;
                            }
                        }
                    }
                }
                catch (COMException) { }
            }
        }
        catch (COMException) { }
        return false;
    }

    public static async Task<Outcome> Tabs(HandsService hands, string action, string? target = null, string? browser = null, CancellationToken c = default)
    {
        var act = action.Trim().ToLowerInvariant();
        var w = FindBrowserWindow(browser);
        if (w == null) return new(false, "No browser window is open right now.");
        await Desk.Focus(w.Handle, c);

        if (act == "new_tab") { await hands.Keys("ctrl+t", w.Handle, c); return new(true, "Opened a new tab.", true); }
        if (act == "reopen_closed") { await hands.Keys("ctrl+shift+t", w.Handle, c); return new(true, "Reopened the last closed tab.", true); }

        var tabs = GetTabs(w.Handle);
        if (act == "list")
        {
            if (tabs.Count == 0) return new(false, $"Could not read open tabs in {Desk.Name(w)}.");
            var lines = tabs.Select((t, i) => $"{i + 1}. {(t.Selected ? "[ACTIVE] " : "")}{t.Name}");
            return new(true, string.Join("\n", lines), true);
        }

        if (act == "switch")
        {
            if (string.IsNullOrWhiteSpace(target)) return new(false, "Tell me which tab to switch to.");
            var hit = MatchTab(tabs, target);
            if (hit == null) return new(false, $"Couldn't find a tab matching “{target}”.");
            try { if (hit.Element.GetCurrentPattern(UIA_PatternIds.UIA_SelectionItemPatternId) is IUIAutomationSelectionItemPattern sel) { sel.Select(); return new(true, $"Switched to “{hit.Name}”.", true); } } catch (COMException) { }
            await hands.ClickScreen(hit.Cx, hit.Cy, "left", c);
            return new(true, $"Switched to “{hit.Name}”.", true);
        }

        if (act == "close_tab")
        {
            if (!string.IsNullOrWhiteSpace(target))
            {
                var hit = MatchTab(tabs, target);
                if (hit == null) return new(false, $"Couldn't find a tab matching “{target}”.");
                if (!ClickTabCloseButton(hit.Element)) await hands.ClickScreen(hit.Cx, hit.Cy, "middle", c);
                return new(true, $"Closed tab “{hit.Name}”.", true);
            }
            await hands.Keys("ctrl+w", w.Handle, c);
            return new(true, $"Closed the active tab in {Desk.Name(w)}.", true);
        }

        if (act == "close_others")
        {
            if (tabs.Count == 0) return new(false, $"Could not read tabs in {Desk.Name(w)}, so I didn't close anything.");
            if (tabs.Count == 1) return new(true, $"Only “{tabs[0].Name}” is open — nothing else to close.", true);

            var keep = !string.IsNullOrWhiteSpace(target) ? MatchTab(tabs, target) : tabs.FirstOrDefault(t => t.Selected);
            if (keep == null) return new(false, "I couldn't confirm which tab to keep open, so I didn't close any tabs.");

            if (!keep.Selected)
            {
                try { if (keep.Element.GetCurrentPattern(UIA_PatternIds.UIA_SelectionItemPatternId) is IUIAutomationSelectionItemPattern sel) sel.Select(); } catch (COMException) { await hands.ClickScreen(keep.Cx, keep.Cy, "left", c); }
                await Task.Delay(180, c);
                tabs = GetTabs(w.Handle);
                keep = tabs.FirstOrDefault(t => t.Selected) ?? keep;
            }

            // Primary: Right-click the selected tab to use the browser's built-in "Close other tabs" command (never closes the active tab!)
            await hands.ClickScreen(keep.Cx, keep.Cy, "right", c);
            await Task.Delay(280, c);
            if (TryInvokeCloseOtherTabsMenuItem(w.Pid))
            {
                await Task.Delay(250, c);
                var after = GetTabs(w.Handle);
                return new(true, $"Closed other tabs and kept “{keep.Name}” ({after.Count} tab remaining).", after.Count <= 1 || after.Count < tabs.Count);
            }
            await hands.Keys("escape", w.Handle, c);
            await Task.Delay(100, c);

            // Fallback: Close ONLY non-selected tabs one by one via their close button or middle-click (never closing the selected tab)
            int closed = 0;
            for (int step = 0; step < 30; step++)
            {
                var cur = GetTabs(w.Handle);
                var other = cur.LastOrDefault(t => !t.Selected);
                if (other == null || cur.Count <= 1) break;
                if (!ClickTabCloseButton(other.Element))
                    await hands.ClickScreen(other.Cx, other.Cy, "middle", c);
                await Task.Delay(160, c);
                if (GetTabs(w.Handle).Count < cur.Count) closed++;
                else break;
            }
            return new(closed > 0, closed > 0 ? $"Closed {closed} other tab(s) and kept “{keep.Name}”." : $"Could not close the other tabs cleanly, so I kept “{keep.Name}” safe.", closed > 0);
        }

        return new(false, $"Unknown browser tab action: {action}");
    }
}
