using System.Runtime.InteropServices;
using System.Text.Json;
using Mason.Code;
using static Mason.Code.CodeComputerInput;

/// <summary>docs/design/computer-use.md: the four tools, input packing and coordinate maths, the patch check, tiers,
/// refusals, stored settings, the lock, Esc and the ask at every access level. The engine runs against a stand-in
/// host, so nothing here moves the mouse or presses a key on this computer; the few Windows reads at the end only read.</summary>
static partial class ComputerUseChecks
{
    static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    static CodeAction Done(string message) => new(message, null, default);

    sealed class StepModel(Func<int, CodeAction> next) : ICodeModel
    {
        int step;
        public int Calls => step;
        public readonly List<IReadOnlyList<CodeMessage>> Seen = [];
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            if (step > 20) throw new InvalidOperationException("The scripted run did not finish.");
            Seen.Add(messages.ToArray());
            return Task.FromResult(next(step++));
        }
    }
    sealed class SeeingModel(Func<int, CodeAction> next) : ICodeModel, ICodeImageReader
    {
        readonly StepModel inner = new(next);
        public List<IReadOnlyList<CodeMessage>> Seen => inner.Seen;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) => inner.Next(messages, onMessage, ct);
        public Task<bool> ReadsImages(CancellationToken ct) => Task.FromResult(true);
    }

    /// <summary>A model that can't read images until the user switches.</summary>
    sealed class SwitchingModel(Func<int, CodeAction> next) : ICodeModel, ICodeImageReader
    {
        readonly StepModel inner = new(next);
        public bool Sees;
        public List<IReadOnlyList<CodeMessage>> Seen => inner.Seen;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) => inner.Next(messages, onMessage, ct);
        public Task<bool> ReadsImages(CancellationToken ct) => Task.FromResult(Sees);
    }

    sealed class Hidden(FakeHost host) : ICodeComputerHidden
    {
        public void Show(Func<CodeComputerTarget, bool> which) { }
        public void Dispose() => host.Restored++;
    }
    sealed class Watch(FakeHost host) : IDisposable { public void Dispose() => host.Escape = null; }

    /// <summary>One 1920×1200 display (a 150% laptop screen) with Paint, Windows Terminal, Edge, Outlook, an elevated app and Mason.</summary>
    sealed class FakeHost : ICodeComputerHost
    {
        public static readonly CodeComputerDisplay Display = new(1, 0, 0, 1920, 1200, true);
        public static readonly CodeComputerTarget Paint = new(@"c:\windows\system32\mspaint.exe", "Paint", 101, 1001, CodeComputerTier.Full);
        public static readonly CodeComputerTarget Terminal = new(@"c:\program files\windowsapps\windowsterminal.exe", "Windows Terminal", 102, 1002, CodeComputerTier.ClickOnly, CodeComputerText.WarnCommands);
        public static readonly CodeComputerTarget Edge = new(@"c:\program files (x86)\microsoft\edge\application\msedge.exe", "Microsoft Edge", 103, 1003, CodeComputerTier.ViewOnly);
        public static readonly CodeComputerTarget Outlook = new(@"c:\program files\microsoft office\outlook.exe", "Outlook", 104, 1004, CodeComputerTier.Full);
        public static readonly CodeComputerTarget Admin = new(@"c:\tools\admin.exe", "Admin Tool", 105, 1005, CodeComputerTier.Full, Elevated: true);
        public static readonly CodeComputerTarget Mason = new(@"c:\mason\masonagent.exe", "Mason Agent", Environment.ProcessId, 1006, CodeComputerTier.Full, Mason: true);
        public static readonly CodeComputerTarget Calculator = new(@"c:\windows\system32\calc.exe", "Calculator", 0, 0, CodeComputerTier.Full);
        public CodeComputerTarget Under = Paint;
        public CodeComputerTarget? Focus = Paint;
        public bool PasswordFocus, Refuse;
        public (int X, int Y, int W, int H)? Changed;
        public Action? OnSend;
        /// <summary>Called while Mason asks which control has the focus or is under a point, and when it looks at the screen.</summary>
        public Action? OnLook, OnCapture;
        public Action? Escape;
        public int Hid, Restored, Launched;
        public readonly List<Segment> Sent = [];
        public string? Clipboard = "copied text";
        public IReadOnlyList<CodeComputerDisplay> Displays() => [Display];
        public int DefaultDisplay() => 1;
        public CodeComputerCapture Capture(CodeComputerDisplay display, Func<CodeComputerTarget, bool> shown)
        {
            OnCapture?.Invoke();
            var pixels = new byte[display.Width * display.Height * 4];
            for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = 200; pixels[i + 1] = 120; pixels[i + 2] = 40; pixels[i + 3] = 255; }
            if (Changed is { } c)
                for (int y = c.Y; y < c.Y + c.H; y++) for (int x = c.X; x < c.X + c.W; x++) { int p = (y * display.Width + x) * 4; pixels[p] = pixels[p + 1] = pixels[p + 2] = 255; }
            return new(display, pixels);
        }
        public CodeComputerTarget? AppAt(int x, int y) => Under;
        public CodeComputerTarget? FocusedApp() => Focus;
        public IReadOnlyList<CodeComputerTarget> RunningApps() => [Paint, Terminal, Edge, Outlook, Admin, Mason];
        public CodeComputerTarget? Installed(string name) => name.Equals("Calculator", StringComparison.OrdinalIgnoreCase) ? Calculator : null;
        public CodeComputerTarget Describe(CodeComputerApp app) => RunningApps().FirstOrDefault(a => a.Id == app.Id) ?? new(app.Id, app.Name, 0, 0, CodeComputerTier.Full);
        public Task<CodeComputerTarget?> Launch(CodeComputerTarget installed, CancellationToken ct) { Launched++; return Task.FromResult<CodeComputerTarget?>(installed with { ProcessId = 107, Window = 1007 }); }
        public Task<CodeComputerElement?> ElementAt(int x, int y, CancellationToken ct) { OnLook?.Invoke(); return Task.FromResult<CodeComputerElement?>(new("Rectangle", "Button", false)); }
        public Task<CodeComputerElement?> FocusedElement(CancellationToken ct) { OnLook?.Invoke(); return Task.FromResult<CodeComputerElement?>(new(PasswordFocus ? "Password" : "File name", "Edit", PasswordFocus)); }
        public Task<IReadOnlyList<CodeComputerControl>> Find(CodeComputerTarget app, string? query, CancellationToken ct) => Task.FromResult<IReadOnlyList<CodeComputerControl>>(
        [
            new("1", "Button", "Save", null, true, false, 960, 600),
            new("2", "Edit", "File name", "untitled.png", false, true, 300, 150),
            new("3", "Edit", "Password", null, false, true, 300, 200, Password: true),
        ]);
        public Task<string> Act(CodeComputerTarget app, CodeComputerControl control, string operation, string? value, CancellationToken ct) => Task.FromResult(control.Name);
        public VirtualScreen Screen() => new(0, 0, 1920, 1200);
        public bool Send(IReadOnlyList<Segment> segments, CancellationToken ct) { OnSend?.Invoke(); if (Refuse) return false; Sent.AddRange(segments); return true; }
        public (int X, int Y) Cursor() => (960, 600);
        public string? ReadClipboard() => Clipboard;
        public void WriteClipboard(string text) => Clipboard = text;
        public ICodeComputerHidden HideOthers(Func<CodeComputerTarget, bool> keep) { Hid++; return new Hidden(this); }
        public IDisposable WatchEscape(Action pressed) { Escape = pressed; return new Watch(this); }
    }

    static Input[] Flat(IEnumerable<Segment> segments) => segments.SelectMany(s => s.Inputs).ToArray();

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "computer-use");
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);

        // ── SendInput packing (§5) ──────────────────────────────────────────────────────────────────────────
        check(Marshal.SizeOf<Input>() == (IntPtr.Size == 8 ? 40 : 28), "INPUT is " + Marshal.SizeOf<Input>() + " bytes, as SendInput expects on this platform");
        var screen = new VirtualScreen(0, 0, 1920, 1200);
        check(Normalize(0, 0, screen) == (0, 0) && Normalize(1919, 1199, screen) == (65535, 65535), "absolute coordinates map the virtual desktop's corners to 0 and 65535");
        var wide = new VirtualScreen(-1920, 0, 3840, 1200);
        check(Normalize(-1920, 0, wide) == (0, 0) && Normalize(1919, 1199, wide) == (65535, 65535) && Normalize(0, 600, wide).Item1 is > 32700 and < 32800,
            "a display left of the primary (negative x) maps onto the whole virtual desktop");
        var click = Flat(Click(100, 200, "left", 1, [], screen));
        check(click.Length == 3 && click[0].Type == InputMouse && (click[0].Data.Mouse.Flags & (MouseMove | Absolute | VirtualDesk)) == (MouseMove | Absolute | VirtualDesk)
            && click[1].Data.Mouse.Flags == LeftDown && click[2].Data.Mouse.Flags == LeftUp && (click[0].Data.Mouse.Dx, click[0].Data.Mouse.Dy) == Normalize(100, 200, screen),
            "left_click is an absolute move, then left down and up at that point");
        check(Flat(Click(5, 5, "left", 3, [], screen)).Count(i => i.Type == InputMouse && i.Data.Mouse.Flags == LeftDown) == 3, "triple_click sends three presses");
        check(Flat(Click(5, 5, "right", 1, [], screen)).Any(i => i.Data.Mouse.Flags == RightDown), "right_click presses the right button");
        var ctrlClick = Flat(Click(5, 5, "left", 1, ParseModifiers("ctrl"), screen));
        check(ctrlClick.First(i => i.Type == InputKeyboard).Data.Keyboard is { Vk: VkControl } first && (first.Flags & KeyUp) == 0
            && ctrlClick.Last().Type == InputKeyboard && ctrlClick.Last().Data.Keyboard.Vk == VkControl && (ctrlClick.Last().Data.Keyboard.Flags & KeyUp) != 0,
            "a modifier is held down around the click and let go last");
        var typed = Flat(Type("Hi\r\n"));
        check(typed.Length == 6 && typed[0].Data.Keyboard is { Scan: 'H', Flags: KeyUnicode } && typed[3].Data.Keyboard.Flags == (KeyUnicode | KeyUp)
            && typed[4].Data.Keyboard.Vk == VkReturn && typed[5].Data.Keyboard.Vk == VkReturn && (typed[5].Data.Keyboard.Flags & KeyUp) != 0,
            "type sends Unicode key events, Enter as a real key, and drops \\r");
        check(Type(new string('a', 100)).Length >= 2, "long text is sent in batches");
        check(Parse("ctrl+s").SequenceEqual(new ushort[] { VkControl, 0x53 }) && Parse("cmd+shift+z").SequenceEqual(new ushort[] { VkControl, VkShift, 0x5A }) && Parse("super").SequenceEqual(new ushort[] { VkLWin }),
            "key chords: modifiers first, cmd is Ctrl on Windows, super is the Windows key");
        check(Words("ctrl+s") == "Ctrl+S" && Words("Return") == "Enter", "keys are named as the user reads them: " + Words("ctrl+s") + ", " + Words("Return"));
        check(Extended(0x25) && Extended(0x2E) && !Extended(0x41), "arrows and Delete are extended keys; letters are not");
        bool badKey = false; try { Parse("ctrl+notakey"); } catch (ArgumentException) { badKey = true; }
        check(badKey, "an unknown key name is refused");
        var wheel = Flat(Scroll(10, 10, "down", 3, [], screen)).Where(i => i.Data.Mouse.Flags == Wheel).ToArray();
        check(wheel.Length == 3 && wheel.All(i => (int)i.Data.Mouse.MouseData == -WheelDelta), "scroll down 3 is three wheel notches of −120");
        var drag = Flat(Drag(0, 0, 800, 400, screen));
        check(drag.Count(i => i.Data.Mouse.Flags == LeftDown) == 1 && drag.Count(i => i.Data.Mouse.Flags == LeftUp) == 1 && drag.Count(i => (i.Data.Mouse.Flags & MouseMove) != 0) >= 8,
            "left_click_drag presses, moves in steps and lets go");

        // ── Screenshots and coordinates (§3) ────────────────────────────────────────────────────────────────
        check(CodeComputerFrame.Fit(2560, 1600) == (1280, 800) && CodeComputerFrame.Fit(1920, 1200) == (1280, 800) && CodeComputerFrame.Fit(1024, 768) == (1024, 768),
            "screenshots fit inside 1280×800 keeping their shape, never scaled up");
        var ultra = CodeComputerFrame.Fit(3440, 1440);
        check(ultra.Width == 1280 && ultra.Height is 535 or 536, "an ultrawide display fits to 1280 wide: " + ultra);
        var second = new CodeComputerDisplay(2, 1920, 0, 1920, 1200, false);
        var frame = CodeComputerFrame.From(new(second, new byte[1920 * 1200 * 4]), 2);
        check(frame.Width == 1280 && frame.Height == 800 && frame.ToScreen(640, 400) == (1920 + 960, 600) && frame.ToShot(1920 + 960, 600) == (640, 400) && frame.ToShot(10, 10) == null,
            "a point in the screenshot maps to the second display's physical pixels and back; a point on another display is not in it");
        check(!frame.Inside(1280, 0) && !frame.Inside(-1, 5) && frame.Inside(1279, 799), "points outside the screenshot are refused, not clamped");
        check(frame.Line("Paint") == "Screen 1280×800 (display 2 of 2). Front app: Paint.", "the result says the screen size, display and front app");
        var before = new byte[200 * 200 * 4]; var after = (byte[])before.Clone();
        check(CodeComputerImage.PatchDifference(before, after, 200, 200, 100, 100) == 0, "the same screen has no difference around the point");
        after[(100 * 200 + 100) * 4] = 255;
        check(CodeComputerImage.PatchDifference(before, after, 200, 200, 100, 100) <= CodeComputerImage.ChangedAbove, "one changed pixel in the 64×64 patch is not a change");
        for (int y = 70; y < 130; y++) for (int x = 70; x < 130; x++) { int p = (y * 200 + x) * 4; after[p] = after[p + 1] = after[p + 2] = 255; }
        check(CodeComputerImage.PatchDifference(before, after, 200, 200, 100, 100) > CodeComputerImage.ChangedAbove, "a changed area under the point is a change (mean difference above 12/255)");
        var png = CodeComputerImage.Png(new byte[64 * 32 * 4], 64, 32);
        check(png.Take(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) && CodeComputerImage.PngSize(png) == (64, 32) && CodeComputerImage.Crc("IEND"u8.ToArray()) == 0xAE426082,
            "screenshots are PNG with the right size and CRC");

        // ── Tiers (§4.2) ────────────────────────────────────────────────────────────────────────────────────
        CodeComputerAction A(string action, string? modifiers = null) => new(action, [1, 1], null, null, modifiers, null, null, null, null, null, null);
        check(CodeComputer.TierAllows(CodeComputerTier.ClickOnly, A("left_click")) && CodeComputer.TierAllows(CodeComputerTier.ClickOnly, A("scroll"))
            && !CodeComputer.TierAllows(CodeComputerTier.ClickOnly, A("type")) && !CodeComputer.TierAllows(CodeComputerTier.ClickOnly, A("right_click"))
            && !CodeComputer.TierAllows(CodeComputerTier.ClickOnly, A("left_click", "ctrl")) && !CodeComputer.TierAllows(CodeComputerTier.ClickOnly, A("left_click_drag")),
            "Click only allows clicks and scrolling, not typing, keys, right-click, modifier clicks or drags");
        check(!CodeComputer.TierAllows(CodeComputerTier.ViewOnly, A("left_click")) && !CodeComputer.TierAllows(CodeComputerTier.ViewOnly, A("scroll")) && CodeComputer.TierAllows(CodeComputerTier.Full, A("right_click", "shift")),
            "View only allows no input; Full allows everything");
        check(CodeComputer.LimitLine(CodeComputerTier.ClickOnly, "Windows Terminal") == "Click only: Mason can click and scroll here, not type." && CodeComputer.LimitLine(CodeComputerTier.Full, "Paint") == null,
            "the ask card's limit line says Click only, and Full has none");

        // ── Stored settings (§11.1) and the lock ────────────────────────────────────────────────────────────
        var settingsRoot = Directory.CreateDirectory(Path.Combine(root, "settings")).FullName;
        var fresh = CodeComputerSettings.Load(settingsRoot);
        check(!fresh.Enabled && fresh.ShowHiddenAppsAfter && fresh.AlwaysAllowed.Count == 0 && fresh.Denied.Count == 0, "computer use is off by default and shows hidden apps again by default");
        CodeComputerSettings.SetEnabled(settingsRoot, true);
        CodeComputerSettings.AlwaysAllow(settingsRoot, new("c:\\a\\paint.exe", "Paint"));
        CodeComputerSettings.Deny(settingsRoot, new("c:\\a\\outlook.exe", "Outlook"));
        using (var stored = JsonDocument.Parse(File.ReadAllText(Path.Combine(settingsRoot, "computer-use.json"))))
        {
            var r = stored.RootElement;
            check(r.GetProperty("enabled").GetBoolean() && r.GetProperty("alwaysAllowed")[0].GetProperty("id").GetString() == "c:\\a\\paint.exe" && r.GetProperty("alwaysAllowed")[0].GetProperty("name").GetString() == "Paint"
                && r.GetProperty("denied")[0].GetProperty("name").GetString() == "Outlook" && r.GetProperty("showHiddenAppsAfter").GetBoolean(),
                "computer-use.json holds enabled, alwaysAllowed and denied ({id, name}) and showHiddenAppsAfter");
        }
        CodeComputerSettings.Deny(settingsRoot, new("c:\\a\\paint.exe", "Paint"));
        var moved = CodeComputerSettings.Load(settingsRoot);
        check(moved.IsDenied("c:\\a\\paint.exe") && !moved.IsAlwaysAllowed("c:\\a\\paint.exe"), "denying an always-allowed app moves it to Denied");
        check(CodeComputerSettings.Forget(settingsRoot, "outlook") && !CodeComputerSettings.Load(settingsRoot).IsDenied("c:\\a\\outlook.exe") && !CodeComputerSettings.Forget(settingsRoot, "nothing"),
            "/computer forget NAME removes an app by name");
        check(CodeComputerSettings.Load(settingsRoot).Describe().StartsWith("Computer use: on", StringComparison.Ordinal), "/computer shows on or off and the lists");
        Guid one = Guid.NewGuid(), two = Guid.NewGuid();
        check(CodeComputerLock.TryTake(settingsRoot, one) && !CodeComputerLock.TryTake(settingsRoot, two) && CodeComputerLock.Holder(settingsRoot, two)?.Session == one,
            "one session uses the computer at a time (computer-use.lock)");
        using (var lockFile = JsonDocument.Parse(File.ReadAllText(Path.Combine(settingsRoot, "computer-use.lock"))))
            check(lockFile.RootElement.GetProperty("pid").GetInt32() == Environment.ProcessId && lockFile.RootElement.GetProperty("session").GetString() == one.ToString(), "the lock file says {pid, session}");
        CodeComputerLock.Release(settingsRoot, one);
        check(CodeComputerLock.TryTake(settingsRoot, two) && CodeComputerLock.TryTake(settingsRoot, one, force: true) && CodeComputerLock.Holds(settingsRoot, one), "a released lock is free; Stop it and continue takes it over");
        File.WriteAllText(Path.Combine(settingsRoot, "computer-use.lock"), JsonSerializer.Serialize(new { pid = 999999, session = two }));
        check(CodeComputerLock.TryTake(settingsRoot, one), "a lock left by a process that ended is free");
        CodeComputerLock.Release(settingsRoot, one);

        // ── Esc (§4.5) ──────────────────────────────────────────────────────────────────────────────────────
        check(CodeComputerWindows.RealEscape(0x1B, 0, true) && !CodeComputerWindows.RealEscape(0x1B, 0x10, true) && !CodeComputerWindows.RealEscape(0x1B, 0, false) && !CodeComputerWindows.RealEscape(0x41, 0, true),
            "Esc stops only on a real key press, not on an injected one");

        // ── The engine with a stand-in host ─────────────────────────────────────────────────────────────────
        using var store = new CodeStore(Path.Combine(root, "profile"));
        var asks = new List<CodeApproval>();
        Func<CodeApproval, int> answer = _ => 0;
        var host = new FakeHost();
        var shots = Path.Combine(root, "shots");
        CodeEngine Engine(ICodeModel model, FakeHost? with = null) => new(store, model, (request, _) =>
        {
            asks.Add(request); int pick = answer(request); request.Chosen = pick;
            return Task.FromResult(pick < request.Choices.Count - 1 || request.Choices.Count == 0 && pick == 0);
        }, () => { }) { ComputerHost = with ?? host, ComputerShots = shots };
        int sessionCount = 0;
        CodeSession Fresh(CodePermission permission)
        {
            var workspace = Directory.CreateDirectory(Path.Combine(root, "w" + sessionCount++)).FullName;
            var session = store.New(workspace); CodeAccess.Apply(session, permission); return session;
        }
        async Task<(CodeSession Session, StepModel Model)> Go(CodePermission permission, params CodeAction[] calls)
        {
            var session = Fresh(permission);
            var model = new StepModel(i => i < calls.Length ? calls[i] : Done("Done."));
            await Engine(model).Run(session, "Use the computer.", default);
            return (session, model);
        }
        CodeComputerResult? Result(CodeSession s, int index = -1)
        {
            var calls = s.Activities.Where(a => CodeComputer.IsTool(a.Tool)).ToList();
            return calls.Count == 0 ? null : CodeComputerResult.Read(calls[index < 0 ? calls.Count + index : index].Result);
        }
        object Actions(params object[] list) => new { actions = list };
        var allow = new { app = "Paint", reason = "To draw the toolbar icon." };
        var data = store.SettingsRoot;

        // Off: the tools are not offered and a call is refused with where to turn it on.
        CodeComputerSettings.SetEnabled(data, false);
        var (off, offModel) = await Go(CodePermission.Auto, Tool("computer", Actions(new { action = "screenshot" })));
        var offCall = off.Activities.First(a => a.Tool == "computer");
        check(offCall.State is "Failed" or "Denied" && offCall.Result.Contains(CodeComputerText.Off), "with computer use off, a computer call is refused: " + offCall.Result.Split('\n')[0]);
        check(offModel.Seen.SelectMany(m => m).All(m => m.AvailableTools?.Contains("computer") != true) && offModel.Seen[0].Any(m => m.Content.Contains(CodeComputerText.Off)),
            "with computer use off the model never sees the tools and is told where to turn it on");
        CodeComputerSettings.SetEnabled(data, true);
        var (on, onModel) = await Go(CodePermission.Auto);
        check(onModel.Seen[0].Any(m => m.AvailableTools is { } t && CodeComputer.Tools.All(t.Contains)), "with computer use on the four tools are offered");

        // The ask at every level that can change things; Full access still asks for each new app (§10.1).
        foreach (var level in new[] { CodePermission.ReviewEdits, CodePermission.WorkspaceEdits, CodePermission.Auto, CodePermission.FullAccess })
        {
            asks.Clear();
            var (asked, _) = await Go(level, Tool("request_app_access", allow), Tool("request_app_access", allow));
            var card = asks.SingleOrDefault(a => a.Tool == CodeComputer.AccessTool);
            check(card != null && card.Title == "Let Mason use Paint?" && card.Detail == "To draw the toolbar icon." && card.Choices.SequenceEqual(CodeComputerText.Choices) && card.Limit == null
                && asked.Activities.Count(a => a.Tool == CodeComputer.AccessTool && a.State == "Completed") == 2,
                "at " + CodeAccess.Level(asked).Name + " Mason asks once per new app (Allow for this session · Always allow · Deny), then not again that session");
        }
        asks.Clear();
        var (terminalAsk, _) = await Go(CodePermission.Auto, Tool("request_app_access", new { app = "Windows Terminal", reason = "To read the build output." }));
        var terminalCard = asks.Single();
        check(terminalCard.Limit == CodeComputerText.ClickOnlyLine && terminalCard.Warning == CodeComputerText.WarnCommands, "a terminal's card says Click only and warns it can run commands");
        answer = r => 2; asks.Clear();
        var (deniedAsk, _) = await Go(CodePermission.Auto, Tool("request_app_access", allow), Tool("computer", Actions(new { action = "screenshot" }, new { action = "left_click", coordinate = new[] { 10, 10 } })));
        check(deniedAsk.Activities.First(a => a.Tool == CodeComputer.AccessTool).State == "Failed" && Result(deniedAsk)!.Steps[1].Words.Contains(CodeComputerText.NotAllowed("Paint")),
            "Deny refuses the app, and clicking in it is then refused as not allowed");
        answer = r => 1;
        var (always, _) = await Go(CodePermission.Auto, Tool("request_app_access", allow));
        check(CodeComputerSettings.Load(data).IsAlwaysAllowed(FakeHost.Paint.Id), "Always allow stores the app in computer-use.json");
        asks.Clear(); answer = _ => 0;
        var (known, _) = await Go(CodePermission.Auto, Tool("request_app_access", allow));
        check(asks.Count == 0 && known.Activities[0].State == "Completed", "an always-allowed app is not asked about again in a new session");
        CodeComputerSettings.Deny(data, FakeHost.Outlook.App);
        asks.Clear();
        var (outlook, _) = await Go(CodePermission.FullAccess, Tool("request_app_access", new { app = "Outlook", reason = "Read mail." }));
        check(asks.Count == 0 && outlook.Activities[0].State is "Failed" or "Denied" && outlook.Activities[0].Result.Contains(CodeComputerText.Denied("Outlook")), "a denied app is refused without asking, even at Full access");
        var (calc, _) = await Go(CodePermission.Auto, Tool("request_app_access", new { app = "Calculator", reason = "Add numbers." }));
        check(host.Launched == 1 && calc.Activities[0].State == "Completed", "an installed app that is not running is opened once the user allows it");
        var (itself, _) = await Go(CodePermission.FullAccess, Tool("request_app_access", new { app = "Mason Agent", reason = "Look." }));
        check(itself.Activities[0].State is "Failed" or "Denied" && itself.Activities[0].Result.Contains(CodeComputerText.Itself), "Mason never uses its own window");

        // Paint is always allowed from here on.
        host.Sent.Clear(); int hidBefore = host.Hid, restoredBefore = host.Restored;
        var (ordered, orderedModel) = await Go(CodePermission.Auto, Tool("computer", Actions(
            new { action = "screenshot" },
            new { action = "left_click", coordinate = new[] { 640, 400 } },
            new { action = "key", text = "ctrl+s" })));
        var steps = Result(ordered)!.Steps;
        var move = host.Sent.SelectMany(s => s.Inputs).First(i => i.Type == InputMouse);
        check(steps.All(s => s.State == CodeComputerStep.Done) && (move.Data.Mouse.Dx, move.Data.Mouse.Dy) == Normalize(960, 600, screen),
            "actions run in order, and (640, 400) in a 1280×800 screenshot of a 1920×1200 display clicks (960, 600)");
        check(steps[1].Words == "Clicked Rectangle" && steps[2].Words == "Pressed Ctrl+S", "step lines name the control and the keys: " + steps[1].Words + " · " + steps[2].Words);
        check(Directory.GetFiles(shots, "shot-*.png").Length >= 2 && CodeComputerImage.PngSize(File.ReadAllBytes(Directory.GetFiles(shots, "shot-*.png").Order().First())) == (1280, 800),
            "screenshots are saved as shot-NNNN.png at 1280×800");
        check(CodeComputer.Summary(ordered.Activities) == ("Paint", 3, 0) && CodeComputerText.Used("Paint", 3) == "Used Paint · 3 steps", "the thread says Used Paint · 3 steps");
        check(CodeComputer.Count(ordered.Activities.First(a => a.Tool == "computer")) == (3, 0), "records count each action of a computer call");
        var told = orderedModel.Seen.Last().Last().Content;
        check(told.Contains("Screen 1280×800 (display 1 of 1).") && told.Contains("can't read images, so the screenshot"), "a model that does not read images gets the screen in words instead of the picture");
        check(host.Hid == hidBefore + 1 && host.Restored == restoredBefore + 1 && CodeComputer.Current(ordered.Id) == null && !CodeComputerLock.Holds(data, ordered.Id),
            "other apps are hidden while Mason works and shown again when it finishes; the lock and the strip end with the request");

        host.Focus = FakeHost.Terminal; host.Sent.Clear();
        var terminal = Fresh(CodePermission.Auto); CodeComputerAllows.Allow(terminal.Id, FakeHost.Terminal.App);
        var stopModel = new StepModel(i => i == 0 ? Tool("computer", Actions(new { action = "screenshot" }, new { action = "type", text = "dir" }, new { action = "key", text = "Return" })) : Done("Done."));
        await Engine(stopModel).Run(terminal, "Type.", default);
        var refusedSteps = Result(terminal)!.Steps;
        check(refusedSteps[1].State == CodeComputerStep.Failed && refusedSteps[1].Words.Contains(CodeComputerText.ClickOnly("Windows Terminal")) && refusedSteps[2].State == CodeComputerStep.NotRun && host.Sent.Count == 0,
            "typing in a click-only terminal is refused, and the actions after it are not run");
        host.Focus = FakeHost.Paint;

        // models-page.md: a model that can't read images asks once a session; a switch carries the same request on.
        async Task<(int Offers, bool Waited, SwitchingModel Model, CodeSession Session)> Offered(bool switches, bool unattended = false)
        {
            int offers = 0; bool waited = false;
            var offered = Fresh(CodePermission.Auto); CodeComputerAllows.Allow(offered.Id, FakeHost.Paint.App);
            var model = new SwitchingModel(i => i % 3 < 2 ? Tool("computer", Actions(new { action = "screenshot" })) : Done("Done."));
            var engine = new CodeEngine(store, model, (_, _) => Task.FromResult(true), () => { })
            {
                ComputerHost = host, ComputerShots = shots, Unattended = unattended,
                OfferImages = (s, _) => { offers++; waited = s.Detail == "Waiting for you"; model.Sees = switches; return Task.CompletedTask; }
            };
            await engine.Run(offered, "Look.", default);
            await engine.Run(offered, "Look again.", default);
            return (offers, waited, model, offered);
        }
        static bool Pictured(SwitchingModel m) => m.Seen.Any(messages => messages.Any(x => x.Images is { Count: > 0 }));
        var kept = await Offered(false); var switched = await Offered(true); var alone = await Offered(true, unattended: true);
        check(kept.Offers == 1 && kept.Waited && !Pictured(kept.Model) && kept.Session.Detail != "Waiting for you", "keeping going without images is asked once a session, and the request carries on in words");
        check(switched.Offers == 1 && Pictured(switched.Model) && switched.Model.Seen[1].Any(x => x.Images is { Count: > 0 }), "after a switch the same request carries on with the picture it was about to look at");
        check(alone.Offers == 0 && !Pictured(alone.Model), "a run nobody is watching never asks to switch models");

        async Task<CodeComputerStep> Refusal(Action arrange, object act, CodePermission level = CodePermission.Auto)
        {
            arrange();
            var (s, _) = await Go(level, Tool("computer", Actions(new { action = "screenshot" }, act)));
            host.Under = FakeHost.Paint; host.Focus = FakeHost.Paint; host.PasswordFocus = false; host.Refuse = false; host.Changed = null; host.OnSend = null;
            return Result(s)!.Steps[1];
        }
        var at = new { action = "left_click", coordinate = new[] { 640, 400 } };
        check((await Refusal(() => { }, new { action = "left_click", coordinate = new[] { 1300, 10 } })).Words.Contains(CodeComputerText.Outside(1300, 10)), "a point outside the screenshot is refused");
        check((await Refusal(() => host.Under = FakeHost.Outlook, at)).Words.Contains(CodeComputerText.Denied("Outlook")), "a click in a denied app is refused");
        check((await Refusal(() => host.Under = FakeHost.Terminal, at)).Words.Contains(CodeComputerText.NotAllowed("Windows Terminal")), "a click in an app not allowed this session is refused");
        check((await Refusal(() => host.Under = FakeHost.Mason, at)).Words.Contains(CodeComputerText.Itself), "a click on Mason's own window is refused");
        CodeComputerSettings.AlwaysAllow(data, FakeHost.Admin.App); CodeComputerSettings.AlwaysAllow(data, FakeHost.Edge.App);
        check((await Refusal(() => host.Under = FakeHost.Admin, at)).Words.Contains(CodeComputerText.Elevated("Admin Tool")), "a window with administrator rights is refused");
        check((await Refusal(() => host.Under = FakeHost.Edge, at)).Words.Contains(CodeComputerText.ViewOnly("Microsoft Edge")), "a browser is view only");
        check((await Refusal(() => host.PasswordFocus = true, new { action = "type", text = "secret" })).Words.Contains(CodeComputerText.Password), "typing into a password box is refused");
        check((await Refusal(() => host.Refuse = true, at)).Words.Contains(CodeComputerText.Elevated("Paint")), "input Windows blocks (a window with higher rights in front) is reported, not ignored");
        check((await Refusal(() => { }, at, CodePermission.ReadOnly)).Words.Contains(CodeComputerText.PlanOnly), "at Plan Mason only looks");
        var (planLook, _) = await Go(CodePermission.ReadOnly, Tool("computer", Actions(new { action = "screenshot" })));
        check(Result(planLook)!.Steps[0].State == CodeComputerStep.Done, "at Plan a screenshot still works");

        // §4.4: the patch check, from the screenshot the model saw to the screen now.
        var changedSession = Fresh(CodePermission.Auto);
        // The second call sees a white block under (960, 600) that was not in the screenshot.
        var changing = new StepModel(i => { if (i == 1) host.Changed = (900, 540, 120, 120); return i switch { 0 => Tool("computer", Actions(new { action = "screenshot" })), 1 => Tool("computer", Actions(at)), _ => Done("Done.") }; });
        await Engine(changing).Run(changedSession, "Click.", default);
        host.Changed = null;
        check(Result(changedSession)!.Steps[0].Words.Contains(CodeComputerText.Changed(640, 400)), "a click where the screen changed since the screenshot is refused");

        // app_find and app_act (§5).
        var (found, foundModel) = await Go(CodePermission.Auto, Tool("app_find", new { app = "Paint" }), Tool("app_act", new { id = "2", operation = "set", value = "toolbar-icon.png" }),
            Tool("app_find", new { app = "Paint" }), Tool("app_act", new { id = "3", operation = "set", value = "hunter2" }));
        var findText = foundModel.Seen[1].Last().Content.Replace("\\\"", "\"");
        check(findText.Contains("\"centre\":[640,400]") && findText.Contains("\"accepts\":\"press\""), "app_find gives each control's centre in screenshot pixels and what it accepts");
        check(found.Activities.Where(a => a.Tool == "app_act").First().State == "Completed" && Result(found, 1)!.Steps[0].Words == "Set File name to toolbar-icon.png", "app_act sets a control");
        check(found.Activities.Where(a => a.Tool == "app_act").Last() is { State: "Failed" or "Denied" } pw && pw.Result.Contains(CodeComputerText.Password), "app_act never fills a password box");

        // Esc during a call stops it there: the rest is not run and the request ends.
        var escSession = Fresh(CodePermission.Auto);
        host.OnSend = () => host.Escape?.Invoke();
        var escModel = new StepModel(i => i == 0 ? Tool("computer", Actions(new { action = "screenshot" }, at, new { action = "key", text = "ctrl+s" }, new { action = "type", text = "x" })) : Done("Should not be asked again."));
        try { await Engine(escModel).Run(escSession, "Click.", default); } catch (OperationCanceledException) { }
        host.OnSend = null;
        var escSteps = Result(escSession)!.Steps;
        if (!(escSteps.Length == 4 && escModel.Calls == 1)) Console.WriteLine("Esc steps: " + string.Join(" | ", escSteps.Select(s => s.State + " " + s.Words)) + "; model calls " + escModel.Calls);
        check(escSteps[2].Words.Contains(CodeComputerText.Stopped) && escSteps[3].State == CodeComputerStep.NotRun && escModel.Calls == 1,
            "Esc stops the run: the action is marked stopped, the rest is not run, and the model is not asked again");

        // Another session holds the computer: ask Stop it and continue or Wait.
        CodeComputerLock.TryTake(data, Guid.NewGuid());
        asks.Clear(); answer = _ => 0;
        var (busy, _) = await Go(CodePermission.Auto, Tool("computer", Actions(new { action = "screenshot" })));
        check(asks.Any(a => a.Title == CodeComputerText.BusyTitle && a.Choices.SequenceEqual([CodeComputerText.TakeOver, CodeComputerText.Wait])) && Result(busy)!.Steps[0].State == CodeComputerStep.Done,
            "when another session uses the computer Mason asks, and Stop it and continue takes over");
        answer = _ => 0;

        // Settings: leave hidden apps hidden.
        CodeComputerSettings.SetShowHiddenAppsAfter(data, false);
        int restored = host.Restored;
        await Go(CodePermission.Auto, Tool("computer", Actions(new { action = "screenshot" })));
        check(host.Restored == restored, "with Show hidden apps again off, hidden apps stay hidden");
        CodeComputerSettings.SetShowHiddenAppsAfter(data, true);

        // A model that reads images gets the screenshot itself.
        var seeing = Fresh(CodePermission.Auto);
        var seeingModel = new SeeingModel(i => i == 0 ? Tool("computer", Actions(at)) : Done("Done."));
        await Engine(seeingModel).Run(seeing, "Click.", default);
        check(seeingModel.Seen.Last().Any(m => m.Content.Contains("computer screenshot")), "a model that reads images gets the screenshot after the call");

        // The clipboard is read only after the user says so.
        asks.Clear(); answer = r => r.Tool == "read_clipboard" ? 0 : 0;
        var (clip, _) = await Go(CodePermission.FullAccess, Tool("computer", Actions(new { action = "read_clipboard" })), Tool("computer", Actions(new { action = "read_clipboard" })));
        check(asks.Count(a => a.Title == null && a.Description == CodeComputerText.ClipboardTitle) == 1 && Result(clip)!.Steps[0].Line.Contains("copied text"), "reading the clipboard asks first, once a session");

        // A malformed call is refused whole.
        var (bad, _) = await Go(CodePermission.Auto, Tool("computer", new { actions = new object[] { new { action = "fly" } } }));
        check(bad.Activities[0].State == "Failed" && CodeComputerResult.Read(bad.Activities[0].Result) == null, "an unknown action is refused before anything runs");

        // ── This computer, read only ────────────────────────────────────────────────────────────────────────
        var windows = CodeComputerWindows.Shared;
        var displays = windows.Displays();
        check(displays.Count >= 1 && displays.All(d => d.Width > 0 && d.Height > 0) && displays.Count(d => d.Primary) == 1 && displays.Select(d => d.Number).SequenceEqual(Enumerable.Range(1, displays.Count)),
            "this computer's displays are numbered from 1 with one primary: " + string.Join(", ", displays.Select(d => d.Width + "×" + d.Height)));
        check(!CodeComputerWindows.Higher(Environment.ProcessId), "Mason's own process is not one with higher rights");
        check(CodeComputerWindows.Executable("\"C:\\Program Files\\App\\app.exe\" --single-argument %1") == "c:\\program files\\app\\app.exe"
            && CodeComputerWindows.Executable("C:\\Tools\\tool.exe -url") == "c:\\tools\\tool.exe", "registered commands are read as the program's path");
        var edge = Environment.ExpandEnvironmentVariables(@"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe").ToLowerInvariant();
        if (File.Exists(edge))
            check(CodeComputerWindows.Browsers().Contains(edge) && windows.Describe(new(edge, "Microsoft Edge")).Tier == CodeComputerTier.ViewOnly, "Edge is found as a browser from the registry and is view only");
        var notepad = Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\notepad.exe").ToLowerInvariant();
        check(windows.Describe(new(notepad, "Notepad")).Tier == CodeComputerTier.Full, "an ordinary app is Full");
    }
}
