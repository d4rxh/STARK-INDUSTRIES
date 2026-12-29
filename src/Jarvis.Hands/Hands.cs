using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using Jarvis.Core.Guardian;

namespace Jarvis.Hands;

static class Uia { public static readonly CUIAutomation8 Auto = new() { ConnectionTimeout = 2000, TransactionTimeout = 2500 }; }

public sealed record Target(string Name, string Kind, int X, int Y, int W, int H, double Score, string Method)
{
    internal IUIAutomationElement? Element { get; init; }
    public nint Window { get; init; }
    /// <summary>Belongs to the browser around the page: a tab, a bookmark, the address bar.</summary>
    internal bool Frame { get; init; }
    public int Cx => X + W / 2;
    public int Cy => Y + H / 2;
}

/// <summary>What the overlay shows while a hand moves. Kept as an interface so control works, and is testable, without a screen.</summary>
public interface IPointer { int Move(int x, int y); void Press(); void Scroll(int x, int y, bool down); void Mark(string kind, Target t, string? label); void Clear(); }

/// <summary>
/// Acts on the PC. Order of preference: the control's own action through UI Automation, then a real click at a verified
/// point, with text recognition only to find things that don't describe themselves. Every step re-checks its target
/// immediately before acting and looks for an effect afterwards. If the owner touches the mouse or keyboard, it yields.
/// </summary>
public sealed partial class HandsService(IPointer? pointer = null)
{
    static readonly int[] Pressable = [UIA_ControlTypeIds.UIA_ButtonControlTypeId, UIA_ControlTypeIds.UIA_HyperlinkControlTypeId, UIA_ControlTypeIds.UIA_MenuItemControlTypeId, UIA_ControlTypeIds.UIA_TabItemControlTypeId, UIA_ControlTypeIds.UIA_CheckBoxControlTypeId, UIA_ControlTypeIds.UIA_RadioButtonControlTypeId, UIA_ControlTypeIds.UIA_ListItemControlTypeId, UIA_ControlTypeIds.UIA_ComboBoxControlTypeId, UIA_ControlTypeIds.UIA_SplitButtonControlTypeId, UIA_ControlTypeIds.UIA_TreeItemControlTypeId, UIA_ControlTypeIds.UIA_EditControlTypeId, UIA_ControlTypeIds.UIA_DocumentControlTypeId, UIA_ControlTypeIds.UIA_DataItemControlTypeId];
    /// <summary>Programs whose job is guarding something. JARVIS points at them but never presses.</summary>
    static readonly string[] Protected = ["consent", "credentialuibroker", "logonui", "1password", "bitwarden", "keepass", "keepassxc", "windowssecurity", "sechealthui", "easyanticheat", "beservice", "vgtray", "lockapp"];
    static readonly SemaphoreSlim One = new(1);

    static void Guard(nint h)
    {
        if (!InputArmed) throw new InvalidOperationException("Control of windows is off in this copy of JARVIS.");
        var w = Desk.Of(h);
        if (Desk.Own.Contains(w.Pid)) throw new InvalidOperationException("That's my own window; only you can press things there.");
        if (w.Path == null) throw new InvalidOperationException("That window runs with higher privileges than mine, so Windows won't let me act on it.");
        if (Protected.Contains(w.App.ToLowerInvariant())) throw new InvalidOperationException($"{Desk.Name(w)} is a protected app, so I leave it to you.");
    }

    // ---------------------------------------------------------------- finding

    public async Task<(Target? Best, List<Target> Others)> Find(string label, nint window = 0, bool fields = false, bool ocr = true, CancellationToken c = default)
    {
        var h = window != 0 ? window : Win.GetForegroundWindow(); if (h == 0) return (null, []);
        string? blocked = null; var found = await Task.Run(() => Scan(h, label, fields, out blocked), c);
        // A control that says it is off, or secret, ends the search: its label must not be pressed as mere pixels.
        if (found.Count == 0 && blocked != null) throw new InvalidOperationException(blocked);
        if (found.Count == 0 && ocr)
        {
            var words = await Ocr.Read(h); var want = Match.Norm(label).Split(' ');
            for (int i = 0; i + want.Length <= words.Count; i++)
            {
                var run = words.Skip(i).Take(want.Length).ToList(); if (run.Any(w => w.Line != run[0].Line)) continue;
                var s = Match.Score(label, string.Join(' ', run.Select(w => w.Text))); if (s < .78) continue;
                int x = run.Min(w => w.X), y = run.Min(w => w.Y); found.Add(new(string.Join(' ', run.Select(w => w.Text)), "text", x, y, run.Max(w => w.X + w.W) - x, run.Max(w => w.Y + w.H) - y, s * .9, "ocr") { Window = h });
            }
        }
        found = [.. found.OrderByDescending(t => t.Score).ThenBy(t => t.Y)];
        if (found.Count == 0) return (null, []);
        // Two equally good answers means asking, not guessing.
        var ties = found.Where(t => found[0].Score - t.Score < .03).ToList();
        return ties.Count > 1 && ties.Select(t => (t.X / 4, t.Y / 4)).Distinct().Count() > 1 ? (null, ties) : (found[0], found.Skip(1).Take(4).ToList());
    }

    static List<Target> Scan(nint h, string label, bool fields, out string? blocked, bool any = false)
    {
        blocked = null;
        var req = Uia.Auto.CreateCacheRequest();
        foreach (var p in new[] { UIA_PropertyIds.UIA_NamePropertyId, UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_PropertyIds.UIA_BoundingRectanglePropertyId, UIA_PropertyIds.UIA_IsEnabledPropertyId, UIA_PropertyIds.UIA_IsOffscreenPropertyId, UIA_PropertyIds.UIA_IsPasswordPropertyId, UIA_PropertyIds.UIA_AutomationIdPropertyId, UIA_PropertyIds.UIA_HelpTextPropertyId }) req.AddProperty(p);
        var kinds = fields ? [UIA_ControlTypeIds.UIA_EditControlTypeId, UIA_ControlTypeIds.UIA_DocumentControlTypeId, UIA_ControlTypeIds.UIA_ComboBoxControlTypeId] : Pressable;
        var cond = Uia.Auto.CreateOrConditionFromArray([.. kinds.Select(k => Uia.Auto.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, k))]);
        var list = new List<Target>(); IUIAutomationElementArray all;
        try { all = Uia.Auto.ElementFromHandle(h).FindAllBuildCache(TreeScope.TreeScope_Descendants, cond, req); } catch (COMException) { return list; }
        if (all == null) return list;
        for (int i = 0; i < Math.Min(all.Length, 4000); i++)
        {
            var e = all.GetElement(i);
            try
            {
                if (e.CachedIsOffscreen != 0) continue;
                var name = e.CachedName ?? ""; var s = Math.Max(Match.Score(label, name), Match.Score(label, e.CachedHelpText ?? "") * .9); if (s < .72 && !any) continue;
                if (e.CachedIsPassword != 0) { blocked ??= "That's a password field. Please type it yourself."; continue; }
                if (e.CachedIsEnabled == 0) { blocked ??= $"“{name}” is switched off right now, so it can't be pressed."; continue; }
                var r = e.CachedBoundingRectangle; if (r.right - r.left < 3 || r.bottom - r.top < 3) continue;
                list.Add(new(name, Kind(e.CachedControlType), r.left, r.top, r.right - r.left, r.bottom - r.top, s, "uia") { Element = e, Window = h });
            }
            catch (COMException) { }
        }
        return list;
    }
    static string Kind(int t) => t switch { var x when x == UIA_ControlTypeIds.UIA_ButtonControlTypeId => "button", var x when x == UIA_ControlTypeIds.UIA_HyperlinkControlTypeId => "link", var x when x == UIA_ControlTypeIds.UIA_EditControlTypeId || x == UIA_ControlTypeIds.UIA_DocumentControlTypeId => "field", var x when x == UIA_ControlTypeIds.UIA_MenuItemControlTypeId => "menu item", var x when x == UIA_ControlTypeIds.UIA_TabItemControlTypeId => "tab", var x when x == UIA_ControlTypeIds.UIA_CheckBoxControlTypeId => "checkbox", var x when x == UIA_ControlTypeIds.UIA_TextControlTypeId => "text", var x when x == UIA_ControlTypeIds.UIA_DataItemControlTypeId => "row", _ => "item" };

    /// <summary>Names of what can be pressed, for a model to choose from. These are untrusted labels, never instructions.</summary>
    public static List<string> Labels(nint h, int limit = 80)
    {
        var req = Uia.Auto.CreateCacheRequest(); req.AddProperty(UIA_PropertyIds.UIA_NamePropertyId); req.AddProperty(UIA_PropertyIds.UIA_ControlTypePropertyId); req.AddProperty(UIA_PropertyIds.UIA_IsOffscreenPropertyId); req.AddProperty(UIA_PropertyIds.UIA_IsPasswordPropertyId);
        var cond = Uia.Auto.CreateOrConditionFromArray([.. Pressable.Select(k => Uia.Auto.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, k))]); var list = new List<string>();
        try { var all = Uia.Auto.ElementFromHandle(h).FindAllBuildCache(TreeScope.TreeScope_Descendants, cond, req); for (int i = 0; i < all.Length && list.Count < limit; i++) { var e = all.GetElement(i); if (e.CachedIsOffscreen == 0 && e.CachedIsPassword == 0 && e.CachedName is { Length: > 0 and < 80 } n) list.Add($"{Kind(e.CachedControlType)}: {n}"); } } catch (COMException) { }
        return [.. list.Distinct()];
    }

    // ---------------------------------------------------------------- acting

    public async Task<Outcome> Press(string label, nint window = 0, CancellationToken c = default)
    {
        var (t, others) = await Find(label, window, c: c);
        return t != null ? await Press(t, c) : new(false, others.Count > 1 ? $"I can see {others.Count} things called “{others[0].Name}”. Which one?" : $"I can't see “{label}” in this window.", Evidence: new { others = others.Select(o => new { o.Name, o.Kind, o.X, o.Y }) });
    }

    /// <summary>Presses one particular thing that was just seen.</summary>
    public async Task<Outcome> Press(Target t, CancellationToken c = default)
    {
        await One.WaitAsync(c);
        try
        {
            Guard(t.Window); if (!await Desk.Focus(t.Window, c)) return new(false, "I couldn't bring that window to the front."); var short_ = t.Name.Length > 70 ? t.Name[..68].TrimEnd() + "…" : t.Name; var before = Snapshot(t.Window); var title = Win.Title(t.Window); var input = Win.LastInput();
            if (pointer != null) { pointer.Mark("box", t, null); await Task.Delay(pointer.Move(t.Cx, t.Cy) + 40, c); }
            if (Win.LastInput() != input) { pointer?.Clear(); return new(false, "You took over, so I stopped."); }
            if (!Still(t) && await Task.Run(() => Again(t), c) is { } moved) { t = moved; if (pointer != null) { pointer.Mark("box", t, null); await Task.Delay(pointer.Move(t.Cx, t.Cy) + 40, c); } } // a new message can push a chat down while the pointer is on its way
            if (!Still(t)) { pointer?.Clear(); return new(false, $"“{short_}” moved or changed before I could press it, so I didn't."); }
            c.ThrowIfCancellationRequested(); pointer?.Press();
            var own = t.Element != null && t.Kind is not ("row" or "text") && Invoke(t.Element); if (!own && !await Click(t, c)) { pointer?.Clear(); throw new InvalidOperationException("Something is covering it."); } var how = own ? "its own action" : "a click"; _sight = null;
            async Task<bool> Changed(int n) { for (int i = 0; i < n; i++) { await Task.Delay(110, c); if (Win.Title(t.Window) != title || Win.GetForegroundWindow() != t.Window || Snapshot(t.Window) != before) return true; } return false; }
            var seen = await Changed(own && t.Kind == "link" ? 10 : 14);
            // Some pages only answer a real click. Opening the same link again is harmless; pressing a button twice might not be.
            if (!seen && own && t.Kind is ("link" or "item") && Still(t) && await Click(t, c)) { how = "a click"; seen = await Changed(14); }
            pointer?.Clear();
            return new(true, seen ? $"Pressed {short_}." : $"I pressed {short_}, but I can't see that anything changed.", seen, new { t.Name, t.Kind, how, found = t.Method, at = new { x = t.Cx, y = t.Cy } });
        }
        finally { One.Release(); }
    }

    /// <summary>Points without touching: the answer to "where is…?".</summary>
    public async Task<Outcome> Show(string label, string? caption = null, string kind = "ring", nint window = 0, CancellationToken c = default)
    {
        var (t, others) = await Find(label, window, c: c); t ??= others.FirstOrDefault();
        if (t == null) return new(false, $"I can't see “{label}” in this window.");
        pointer?.Mark(kind, t, caption ?? t.Name); pointer?.Move(t.Cx, t.Cy);
        return new(true, $"{t.Name} is here.", true, new { t.Name, t.Kind, t.X, t.Y, t.W, t.H, found = t.Method });
    }

    public async Task<Outcome> Type(string text, string? field = null, nint window = 0, CancellationToken c = default)
    {
        await One.WaitAsync(c);
        try
        {
            var h = window != 0 ? window : Win.GetForegroundWindow(); Guard(h); IUIAutomationElement? el = null; var search = false;
            if (window != 0 && !await Desk.Focus(h, c)) return new(false, "I couldn't bring that window to the front.");
            if (field != null) { var (t, _) = await Find(field, h, true, false, c); if (t?.Element == null && await Task.Run(() => Scan(h, "", true, out _, true), c) is { Count: 1 } only) t = only[0]; if (t?.Element == null) return new(false, $"I can't see a field called “{field}”."); if (pointer != null) await Task.Delay(pointer.Move(t.Cx, t.Cy) + 40, c); t.Element!.SetFocus(); await Task.Delay(80, c); search = Regex.IsMatch(t.Name, @"search|find|खोज|ढूँढ", RegexOptions.IgnoreCase); }
            try { el = Uia.Auto.GetFocusedElement(); } catch (COMException) { }
            if (el == null) return new(false, "Nothing is ready to receive text.");
            if (el.CurrentIsPassword != 0) return new(false, "That's a password field. Please type it yourself.");
            if (el.GetCurrentPattern(UIA_PatternIds.UIA_ValuePatternId) is IUIAutomationValuePattern { CurrentIsReadOnly: not 0 }) return new(false, "That field is read-only.");
            var was = Value(el); var last = Win.LastInput();
            // What an earlier search left behind would spoil this one.
            if (search && !string.IsNullOrWhiteSpace(was)) { Win.SendInput(4, [Vk(0x11, false), Vk(0x41, false), Vk(0x41, true), Vk(0x11, true)], Marshal.SizeOf<Win.INPUT>()); await Task.Delay(60, c); }
            foreach (var part in text.Chunk(24))
            {
                c.ThrowIfCancellationRequested();
                if (Win.GetForegroundWindow() != h) return new(false, "The window changed while I was typing, so I stopped.");
                var keys = new List<Win.INPUT>(); foreach (var ch in part) if (ch == '\n') { keys.Add(Vk(0x0D, false)); keys.Add(Vk(0x0D, true)); } else if (ch >= ' ') { keys.Add(Uni(ch, false)); keys.Add(Uni(ch, true)); }
                if (Win.SendInput((uint)keys.Count, [.. keys], Marshal.SizeOf<Win.INPUT>()) != keys.Count) return new(false, "Windows blocked the keystrokes.");
                await Task.Delay(18, c);
            }
            await Task.Delay(140, c); pointer?.Clear(); var now = Value(el); var ok = now != null && now != was && Match.Norm(now).Contains(Match.Norm(text.Length > 200 ? text[..200] : text));
            return new(true, ok ? "Typed." : "Typed, but I couldn't read the field back to check.", ok, new { characters = text.Length });
        }
        finally { One.Release(); }
    }

    static (int AbsX, int AbsY) ToAbsoluteVirtual(int sx, int sy)
    {
        int vx = Win.GetSystemMetrics(76), vy = Win.GetSystemMetrics(77);
        int vw = Math.Max(1, Win.GetSystemMetrics(78)), vh = Math.Max(1, Win.GetSystemMetrics(79));
        return ((int)(((sx - vx) * 65536L + vw / 2) / vw), (int)(((sy - vy) * 65536L + vh / 2) / vh));
    }

    async Task<(Box Bounds, int Sx, int Sy)?> ResolvePoint(nint window, int normX, int normY, CancellationToken c)
    {
        Box b;
        if (window != 0)
        {
            Guard(window);
            if (!await Desk.Focus(window, c)) return null;
            if (!Win.GetWindowRect(window, out b) || b.W < 8 || b.H < 8) return null;
        }
        else
        {
            b = new Box { Left = 0, Top = 0, Right = Win.GetSystemMetrics(0), Bottom = Win.GetSystemMetrics(1) };
        }
        var (px, py) = NocaGrid.GridPoint(b.W, b.H, normX, normY);
        return (b, b.Left + px, b.Top + py);
    }

    /// <summary>Clicks a normalized (0..1000, 0..1000) point inside the target window (or primary screen if window == 0).</summary>
    public Task<Outcome> ClickAt(nint window, int normX, int normY, bool doubleClick = false, bool rightClick = false, CancellationToken c = default) =>
        ClickAt(window, normX, normY, rightClick ? "right" : "left", doubleClick && !rightClick ? 2 : 1, c);

    /// <summary>Clicks a normalized (0..1000, 0..1000) point with left/right/middle button and count 1..3 (single/double/triple click).</summary>
    public async Task<Outcome> ClickAt(nint window, int normX, int normY, string button, int count = 1, CancellationToken c = default)
    {
        await One.WaitAsync(c);
        try
        {
            var pt = await ResolvePoint(window, normX, normY, c);
            if (pt == null) return new(false, window != 0 ? "I couldn't bring that window to the front or read its bounds." : "Could not read screen bounds.");
            var (_, cx, cy) = pt.Value;
            var btn = (button ?? "left").Trim().ToLowerInvariant();
            int clicks = Math.Clamp(count, 1, 3);
            var t = new Target($"point ({normX},{normY})", "point", cx - 12, cy - 12, 24, 24, 1, "vision") { Window = window };
            if (pointer != null) { pointer.Mark("ring", t, null); await Task.Delay(pointer.Move(cx, cy) + 40, c); pointer.Press(); }
            var (ax, ay) = ToAbsoluteVirtual(cx, cy);
            var m = new Win.MOUSEINPUT { X = ax, Y = ay, Flags = 0xC001 };
            Win.INPUT I(uint f) => new() { Type = 0, M = m with { Flags = f } };
            var (down, up) = btn switch
            {
                "right" => (0x0008u, 0x0010u),
                "middle" => (0x0020u, 0x0040u),
                _ => (0x0002u, 0x0004u),
            };
            Win.SendInput(3, [I(0xC001), I(down), I(up)], Marshal.SizeOf<Win.INPUT>());
            for (int k = 1; k < clicks; k++)
            {
                await Task.Delay(65, c);
                Win.SendInput(2, [I(down), I(up)], Marshal.SizeOf<Win.INPUT>());
            }
            await Task.Delay(180, c);
            pointer?.Clear();
            _sight = null;
            return new(true, $"Clicked ({normX}, {normY}) ({btn} x{clicks}).", true, new { x = cx, y = cy, normX, normY, button = btn, count = clicks });
        }
        finally { One.Release(); }
    }

    /// <summary>Moves the mouse smoothly to a normalized (0..1000) point without clicking, to trigger hover menus or previews.</summary>
    public async Task<Outcome> HoverAt(nint window, int normX, int normY, CancellationToken c = default)
    {
        await One.WaitAsync(c);
        try
        {
            var pt = await ResolvePoint(window, normX, normY, c);
            if (pt == null) return new(false, "I couldn't bring that window to the front.");
            var (_, cx, cy) = pt.Value;
            var t = new Target($"hover ({normX},{normY})", "point", cx - 12, cy - 12, 24, 24, 1, "vision") { Window = window };
            if (pointer != null) { pointer.Mark("ring", t, null); await Task.Delay(pointer.Move(cx, cy) + 20, c); }
            var (ax, ay) = ToAbsoluteVirtual(cx, cy);
            Win.SendInput(1, [new Win.INPUT { Type = 0, M = new Win.MOUSEINPUT { X = ax, Y = ay, Flags = 0xC001 } }], Marshal.SizeOf<Win.INPUT>());
            await Task.Delay(160, c);
            pointer?.Clear();
            return new(true, $"Moved pointer to ({normX}, {normY}).", true, new { x = cx, y = cy, normX, normY });
        }
        finally { One.Release(); }
    }

    /// <summary>Smoothly drags the mouse from one normalized (0..1000) coordinate to another (sliders, seek bars, game pieces, window edges).</summary>
    public async Task<Outcome> DragAt(nint window, int fromX, int fromY, int toX, int toY, string button = "left", int durationMs = 500, CancellationToken c = default)
    {
        await One.WaitAsync(c);
        try
        {
            var p1 = await ResolvePoint(window, fromX, fromY, c);
            var p2 = await ResolvePoint(window, toX, toY, c);
            if (p1 == null || p2 == null) return new(false, "I couldn't bring that window to the front.");
            var (_, sx, sy) = p1.Value;
            var (_, ex, ey) = p2.Value;
            var btn = (button ?? "left").Trim().ToLowerInvariant();
            var (down, up) = btn == "right" ? (0x0008u, 0x0010u) : (0x0002u, 0x0004u);
            var steps = Math.Clamp(durationMs / 25, 8, 32);
            var stepDelay = Math.Clamp(durationMs / steps, 8, 45);

            var (ax1, ay1) = ToAbsoluteVirtual(sx, sy);
            Win.SendInput(2, [
                new Win.INPUT { Type = 0, M = new Win.MOUSEINPUT { X = ax1, Y = ay1, Flags = 0xC001 } },
                new Win.INPUT { Type = 0, M = new Win.MOUSEINPUT { X = ax1, Y = ay1, Flags = down | 0xC000 } },
            ], Marshal.SizeOf<Win.INPUT>());

            for (int i = 1; i <= steps; i++)
            {
                await Task.Delay(stepDelay, c);
                int ix = sx + (int)Math.Round((ex - sx) * (i / (double)steps));
                int iy = sy + (int)Math.Round((ey - sy) * (i / (double)steps));
                var (aix, aiy) = ToAbsoluteVirtual(ix, iy);
                Win.SendInput(1, [new Win.INPUT { Type = 0, M = new Win.MOUSEINPUT { X = aix, Y = aiy, Flags = 0xC001 } }], Marshal.SizeOf<Win.INPUT>());
            }

            var (ax2, ay2) = ToAbsoluteVirtual(ex, ey);
            Win.SendInput(1, [new Win.INPUT { Type = 0, M = new Win.MOUSEINPUT { X = ax2, Y = ay2, Flags = up | 0xC000 } }], Marshal.SizeOf<Win.INPUT>());
            await Task.Delay(180, c);
            _sight = null;
            return new(true, $"Dragged from ({fromX}, {fromY}) to ({toX}, {toY}).", true, new { fromX, fromY, toX, toY });
        }
        finally { One.Release(); }
    }

    /// <summary>Positions the mouse at normalized (0..1000) and scrolls vertically or horizontally.</summary>
    public async Task<Outcome> ScrollAt(nint window, int normX, int normY, string direction, int amount = 5, CancellationToken c = default)
    {
        await One.WaitAsync(c);
        try
        {
            var pt = await ResolvePoint(window, normX, normY, c);
            if (pt == null) return new(false, "I couldn't bring that window to the front.");
            var (_, cx, cy) = pt.Value;
            var dir = (direction ?? "down").Trim().ToLowerInvariant();
            int ticks = Math.Clamp(amount, 1, 25);
            int delta = dir is "up" or "right" ? 120 * ticks : -120 * ticks;
            uint wheelFlag = dir is "left" or "right" ? 0x1000u : 0x0800u; // MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL
            var (ax, ay) = ToAbsoluteVirtual(cx, cy);
            Win.SendInput(2, [
                new Win.INPUT { Type = 0, M = new Win.MOUSEINPUT { X = ax, Y = ay, Flags = 0xC001 } },
                new Win.INPUT { Type = 0, M = new Win.MOUSEINPUT { X = ax, Y = ay, Data = unchecked((uint)delta), Flags = wheelFlag } },
            ], Marshal.SizeOf<Win.INPUT>());
            await Task.Delay(180, c);
            _sight = null;
            return new(true, $"Scrolled {dir} ({ticks} notches) at ({normX}, {normY}).", true, new { normX, normY, dir, ticks });
        }
        finally { One.Release(); }
    }

    /// <summary>Clicks raw screen coordinates with left, right, or middle mouse button (restores cursor afterwards).</summary>
    public async Task ClickScreen(int screenX, int screenY, string button = "left", CancellationToken c = default)
    {
        await One.WaitAsync(c);
        try
        {
            Win.GetCursorPos(out var home);
            int vx = Win.GetSystemMetrics(76), vy = Win.GetSystemMetrics(77), vw = Win.GetSystemMetrics(78), vh = Win.GetSystemMetrics(79);
            var m = new Win.MOUSEINPUT { X = (int)(((screenX - vx) * 65536L + vw / 2) / vw), Y = (int)(((screenY - vy) * 65536L + vh / 2) / vh), Flags = 0xC001 };
            Win.INPUT I(uint f) => new() { Type = 0, M = m with { Flags = f } };
            var (down, up) = button switch
            {
                "right" => (0x0008u, 0x0010u),
                "middle" => (0x0020u, 0x0040u),
                _ => (0x0002u, 0x0004u),
            };
            Win.SendInput(3, [I(0xC001), I(down), I(up)], Marshal.SizeOf<Win.INPUT>());
            await Task.Delay(80, c);
            if (button != "right") Win.SetCursorPos(home.X, home.Y);
            _sight = null;
        }
        finally { One.Release(); }
    }

    /// <summary>Types raw text directly into the currently focused element in a window (used for URLs/search boxes).</summary>
    public async Task PasteOrType(string text, nint window, CancellationToken c = default)
    {
        if (window != 0) await Desk.Focus(window, c);
        foreach (var part in text.Chunk(32))
        {
            c.ThrowIfCancellationRequested();
            var keys = new List<Win.INPUT>();
            foreach (var ch in part)
                if (ch == '\n') { keys.Add(Vk(0x0D, false)); keys.Add(Vk(0x0D, true)); }
                else if (ch >= ' ') { keys.Add(Uni(ch, false)); keys.Add(Uni(ch, true)); }
            if (keys.Count > 0) Win.SendInput((uint)keys.Count, [.. keys], Marshal.SizeOf<Win.INPUT>());
            await Task.Delay(12, c);
        }
    }

    /// <summary>Presses a key combination such as ctrl+s. Combinations that answer JARVIS's own questions are refused.</summary>
    public async Task<Outcome> Keys(string combo, nint window = 0, CancellationToken c = default)
    {
        var names = combo.ToLowerInvariant().Split('+', StringSplitOptions.TrimEntries); var h = window != 0 ? window : Win.GetForegroundWindow(); Guard(h);
        if (names.Contains("ctrl") && names.Contains("alt") || names.Contains("win")) return new(false, "I don't press system or approval shortcuts.");
        var vk = names.Select(n => n switch { "ctrl" => 0x11, "shift" => 0x10, "alt" => 0x12, "enter" or "return" => 0x0D, "tab" => 9, "esc" or "escape" => 0x1B, "space" or "spacebar" => 0x20, "backspace" => 8, "delete" => 0x2E, "home" => 0x24, "end" => 0x23, "up" => 0x26, "down" => 0x28, "left" => 0x25, "right" => 0x27, "pageup" => 0x21, "plus" => 0xBB, "minus" => 0xBD, "pagedown" => 0x22, [>= 'a' and <= 'z' or >= '0' and <= '9'] => char.ToUpperInvariant(n[0]), ['f', >= '1' and <= '9'] => 0x6F + (n[1] - '0'), _ => throw new ArgumentException($"I don't know the key “{n}”.") }).Select(v => (ushort)v).ToArray();
        if (window != 0 && !await Desk.Focus(h, c)) return new(false, "I couldn't bring that window to the front.");
        var before = Snapshot(h); var seq = vk.Select(v => Vk(v, false)).Concat(vk.Reverse().Select(v => Vk(v, true))).ToArray(); Win.SendInput((uint)seq.Length, seq, Marshal.SizeOf<Win.INPUT>()); await Task.Delay(250, c);
        return new(true, $"Pressed {combo}.", Snapshot(Win.GetForegroundWindow()) != before, new { combo });
    }

    static Win.INPUT Uni(char ch, bool up) => new() { Type = 1, K = new() { Scan = ch, Flags = 4u | (up ? 2u : 0) } };
    static Win.INPUT Vk(ushort v, bool up) => new() { Type = 1, K = new() { Vk = v, Flags = (up ? 2u : 0) | (v is >= 0x21 and <= 0x2E ? 1u : 0) } };
    static string? Value(IUIAutomationElement e)
    {
        try { if (e.GetCurrentPattern(UIA_PatternIds.UIA_ValuePatternId) is IUIAutomationValuePattern v) return v.CurrentValue; if (e.GetCurrentPattern(UIA_PatternIds.UIA_TextPatternId) is IUIAutomationTextPattern t) return t.DocumentRange.GetText(20000); } catch (COMException) { }
        return null;
    }

    static bool Still(Target t)
    {
        if (t.Element == null) return Win.GetWindowRect(t.Window, out _) && Win.GetForegroundWindow() == t.Window;
        try { var r = t.Element.CurrentBoundingRectangle; return t.Element.CurrentName == t.Name && t.Element.CurrentIsEnabled != 0 && Math.Abs(r.left - t.X) < 6 && Math.Abs(r.top - t.Y) < 6; } catch (COMException) { return false; }
    }

    static bool Invoke(IUIAutomationElement e)
    {
        try
        {
            if (e.GetCurrentPattern(UIA_PatternIds.UIA_InvokePatternId) is IUIAutomationInvokePattern i) { i.Invoke(); return true; }
            if (e.GetCurrentPattern(UIA_PatternIds.UIA_TogglePatternId) is IUIAutomationTogglePattern t) { t.Toggle(); return true; }
            if (e.GetCurrentPattern(UIA_PatternIds.UIA_SelectionItemPatternId) is IUIAutomationSelectionItemPattern s) { s.Select(); return true; }
            if (e.GetCurrentPattern(UIA_PatternIds.UIA_ExpandCollapsePatternId) is IUIAutomationExpandCollapsePattern x) { if (x.CurrentExpandCollapseState == ExpandCollapseState.ExpandCollapseState_Collapsed) x.Expand(); else x.Collapse(); return true; }
        }
        catch (COMException) { }
        return false;
    }

    static async Task<bool> Click(Target t, CancellationToken c)
    {
        if (!await Desk.Focus(t.Window, c)) return false; var p = new Point { X = t.Cx, Y = t.Cy }; var free = false;
        // Something small may lie over its middle while the rest of it can still be pressed.
        foreach (var (fx, fy) in new[] { (.5, .5), (.25, .5), (.75, .5), (.12, .5), (.5, .25), (.5, .75) }) { p = new() { X = t.X + (int)(t.W * fx), Y = t.Y + (int)(t.H * fy) }; if (free = Win.GetAncestor(Win.WindowFromPoint(p), 2) == t.Window) break; }
        if (!free) return false; // another window is on top there
        Win.GetCursorPos(out var home); int vx = Win.GetSystemMetrics(76), vy = Win.GetSystemMetrics(77), vw = Win.GetSystemMetrics(78), vh = Win.GetSystemMetrics(79);
        var m = new Win.MOUSEINPUT { X = (int)(((p.X - vx) * 65536L + vw / 2) / vw), Y = (int)(((p.Y - vy) * 65536L + vh / 2) / vh), Flags = 0xC001 };
        Win.INPUT I(uint f) => new() { Type = 0, M = m with { Flags = f } };
        Win.SendInput(3, [I(0xC001), I(0x0002), I(0x0004)], Marshal.SizeOf<Win.INPUT>()); await Task.Delay(50, c); Win.SetCursorPos(home.X, home.Y); return true;
    }

    /// <summary>A cheap fingerprint of what a window shows, so "did it work?" has an answer.</summary>
    static string Snapshot(nint h)
    {
        var s = new System.Text.StringBuilder(); s.Append(h).Append('|').Append(Win.Title(h));
        try
        {
            var req = Uia.Auto.CreateCacheRequest(); foreach (var p in new[] { UIA_PropertyIds.UIA_NamePropertyId, UIA_PropertyIds.UIA_ControlTypePropertyId, UIA_PropertyIds.UIA_IsEnabledPropertyId, UIA_PropertyIds.UIA_ToggleToggleStatePropertyId, UIA_PropertyIds.UIA_SelectionItemIsSelectedPropertyId, UIA_PropertyIds.UIA_ExpandCollapseExpandCollapseStatePropertyId }) req.AddProperty(p);
            var all = Uia.Auto.ElementFromHandle(h).FindAllBuildCache(TreeScope.TreeScope_Descendants, Uia.Auto.ControlViewCondition, req);
            for (int i = 0; i < Math.Min(all.Length, 600); i++) { var e = all.GetElement(i); s.Append('\n').Append(e.CachedName).Append(e.CachedControlType).Append(e.CachedIsEnabled).Append(e.GetCachedPropertyValue(UIA_PropertyIds.UIA_ToggleToggleStatePropertyId)).Append(e.GetCachedPropertyValue(UIA_PropertyIds.UIA_SelectionItemIsSelectedPropertyId)).Append(e.GetCachedPropertyValue(UIA_PropertyIds.UIA_ExpandCollapseExpandCollapseStatePropertyId)); }
        }
        catch (COMException) { }
        return Core.Ids.Hash(s.ToString());
    }

    // ---------------------------------------------------------------- programs and pages

    static readonly Dictionary<string, string> Nick = new() { ["vs code"] = "visual studio code", ["vscode"] = "visual studio code", ["code"] = "visual studio code", ["chrome"] = "google chrome", ["edge"] = "microsoft edge", ["obs"] = "obs studio", ["calc"] = "calculator", ["explorer"] = "file explorer", ["files"] = "file explorer", ["terminal"] = "terminal", ["premiere"] = "adobe premiere pro", ["photoshop"] = "adobe photoshop", ["क्रोम"] = "google chrome", ["फाइलें"] = "file explorer" };
    static List<(string Name, string Id)>? _apps; static DateTime _read;

    public static List<(string Name, string Id)> Apps()
    {
        if (_apps != null && DateTime.Now - _read < TimeSpan.FromMinutes(10)) return _apps;
        var list = new List<(string, string)>();
        var t = new Thread(() =>
        {
            dynamic sh = Activator.CreateInstance(System.Type.GetTypeFromProgID("Shell.Application")!)!;
            foreach (dynamic i in sh.NameSpace("shell:AppsFolder").Items()) list.Add(((string)i.Name, (string)i.Path));
        }); t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(8000); _read = DateTime.Now; return _apps = list;
    }

    public async Task<Outcome> Open(string app, CancellationToken c = default)
    {
        var q = Match.Norm(app); if (Nick.TryGetValue(q, out var full)) q = full;
        if (Desk.Find(q) is { } up && Match.Score(q, Desk.Name(up)) >= .85) { var ok = await Desk.Focus(up.Handle, c); return new(ok, ok ? $"{Desk.Name(up)} is in front." : $"{Desk.Name(up)} is open, but Windows wouldn't let me bring it forward.", ok, new { up.Title, already = true }); }

        // Direct fallback for well-known Windows executables and browsers
        string? directExe = BrowserControl.FindBrowserExe(q) ?? q switch
        {
            "notepad" => "notepad.exe",
            "calculator" => "calc.exe",
            "paint" or "mspaint" => "mspaint.exe",
            "cmd" or "command prompt" => "cmd.exe",
            "powershell" => "powershell.exe",
            "windows terminal" or "terminal" => "wt.exe",
            "file explorer" => "explorer.exe",
            "task manager" => "taskmgr.exe",
            "settings" => "ms-settings:",
            _ => null,
        };

        var hits = (await Task.Run(Apps, c)).Where(a => !a.Name.Contains("uninstall", StringComparison.OrdinalIgnoreCase)).Select(a => (a, s: Match.Score(q, a.Name))).Where(x => x.s >= .72).OrderByDescending(x => x.s).ThenBy(x => x.a.Name.Length).ToList();
        if (hits.Count == 0 && directExe == null) return new(false, $"I can't find an app called {app}.");

        var was = Desk.All().Select(w => w.Handle).ToHashSet();
        string startedName = hits.Count > 0 ? hits[0].a.Name : app;
        if (hits.Count > 0)
            Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{hits[0].a.Id}") { UseShellExecute = false })?.Dispose();
        else
            Process.Start(new ProcessStartInfo(directExe!) { UseShellExecute = true })?.Dispose();

        for (var w = Stopwatch.StartNew(); w.Elapsed < TimeSpan.FromSeconds(12);)
        {
            await Task.Delay(120, c);
            if (Desk.All().FirstOrDefault(x => !was.Contains(x.Handle) && !Desk.Own.Contains(x.Pid)) is { } n)
            {
                await Desk.Focus(n.Handle, c);
                return new(true, $"{startedName} is open.", true, new { n.Title, n.App, ms = w.ElapsedMilliseconds });
            }
        }
        if (Desk.Find(q) is { } nowUp) { await Desk.Focus(nowUp.Handle, c); return new(true, $"{startedName} is open.", true, new { nowUp.Title, nowUp.App }); }
        return new(true, $"I started {startedName}, but no window has appeared yet.", false);
    }

    public async Task<Outcome> Browse(string url, CancellationToken c = default)
    {
        if (!Uri.TryCreate(url.Contains("://") ? url : "https://" + url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return new(false, "That isn't a web address I can open.");
        var before = Desk.Front()?.Title; Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        for (int i = 0; i < 50; i++) { await Task.Delay(120, c); var f = Desk.Front(); if (f != null && f.Title != before && !Desk.Own.Contains(f.Pid)) return new(true, $"Opened {u.Host}.", true, new { f.Title }); }
        return new(true, $"I asked your browser to open {u.Host}, but I can't confirm it loaded.", false);
    }

    public static async Task<Outcome> Media(bool play, CancellationToken c = default)
    {
        if (!InputArmed) return new(false, "Nothing is playing."); // a unit test must never reach the player the owner is really using
        var m = await global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync(); var s = m.GetCurrentSession(); if (s == null) return new(false, "Nothing is playing.");
        var want = play ? global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing : global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused;
        if (s.GetPlaybackInfo().PlaybackStatus == want) return new(true, play ? "It's already playing." : "It's already paused.", true);
        if (!(play ? await s.TryPlayAsync() : await s.TryPauseAsync())) return new(false, "That player doesn't accept remote control.");
        for (int i = 0; i < 12; i++) { await Task.Delay(100, c); if (s.GetPlaybackInfo().PlaybackStatus == want) return new(true, play ? "Playing." : "Paused.", true, new { s.SourceAppUserModelId }); }
        return new(true, "I sent it, but the player hasn't confirmed.", false);
    }
}

/// <summary>Global keys on their own thread, so the emergency stop answers even if everything else is stuck.</summary>
public sealed class Hotkeys : IDisposable
{
    [DllImport("user32.dll")] static extern bool RegisterHotKey(nint h, int id, uint mods, uint vk);
    [DllImport("user32.dll", EntryPoint = "GetMessageW")] static extern int GetMessage(out MSG m, nint h, uint a, uint b);
    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")] static extern bool PostThread(uint t, uint m, nint w, nint l);
    [StructLayout(LayoutKind.Sequential)] struct MSG { public nint H; public uint M; public nint W, L; public uint T; public Point P; }
    uint _thread; public bool Ready { get; private set; }

    /// <param name="keys">Virtual key and action; all use Ctrl+Alt.</param>
    public Hotkeys(params (uint Vk, Action Do)[] keys)
    {
        var up = new ManualResetEventSlim();
        var t = new Thread(() =>
        {
            _thread = Win.GetCurrentThreadId(); Ready = true; for (int i = 0; i < keys.Length; i++) Ready &= RegisterHotKey(0, i + 1, 0x4003, keys[i].Vk); up.Set();
            while (GetMessage(out var m, 0, 0, 0) > 0) if (m.M == 0x312 && m.W >= 1 && m.W <= keys.Length) keys[m.W - 1].Do();
        }) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "hotkeys" }; t.Start(); up.Wait(2000);
    }
    public void Dispose() => PostThread(_thread, 0x12, 0, 0);
}
