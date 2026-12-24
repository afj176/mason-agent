using Mason.Code;
using static Mason.Code.CodeComputerInput;

/// <summary>docs/design/review-fixes.md §23: right before each piece of input Mason looks whether the app in front is still
/// the one the action was checked for; password boxes take no keys; and a closed question about another session that uses
/// the computer leaves that session alone. The stand-in host moves things while Mason works.</summary>
static partial class ComputerUseChecks
{
    public static async Task Focus(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "computer-focus");
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        var data = store.SettingsRoot;
        CodeComputerSettings.SetEnabled(data, true);
        int count = 0;

        // One request: a screenshot, then the action under test. Paint is allowed, the terminal is not.
        async Task<(CodeComputerStep Step, CodeComputerStep Next, FakeHost Host, CodeSession Session, List<CodeApproval> Asks)> Do(object action, Action<FakeHost>? arrange = null,
            Func<CodeApproval, int?>? answer = null, bool allowTerminal = false)
        {
            var session = store.New(Directory.CreateDirectory(Path.Combine(root, "w" + count++)).FullName); CodeAccess.Apply(session, CodePermission.Auto);
            CodeComputerAllows.Allow(session.Id, FakeHost.Paint.App);
            if (allowTerminal) CodeComputerAllows.Allow(session.Id, FakeHost.Terminal.App);
            var host = new FakeHost(); var asks = new List<CodeApproval>();
            var model = new StepModel(i =>
            {
                if (i == 1) arrange?.Invoke(host);
                return i switch { 0 => Tool("computer", new { actions = new object[] { new { action = "screenshot" } } }), 1 => Tool("computer", new { actions = new[] { action, new { action = "key", text = "F5" } } }), _ => Done("Done.") };
            });
            var engine = new CodeEngine(store, model, (request, _) =>
            {
                asks.Add(request);
                if (answer?.Invoke(request) is not { } pick) return Task.FromResult(false);
                request.Chosen = pick; return Task.FromResult(pick < request.Choices.Count - 1);
            }, () => { }) { ComputerHost = host, ComputerShots = Path.Combine(root, "shots") };
            try { await engine.Run(session, "Use Paint.", default); } catch (OperationCanceledException) { }
            var last = session.Activities.Last(a => a.Tool == "computer").Result;
            var steps = CodeComputerResult.Read(last)?.Steps ?? [new("computer", last, last, CodeComputerStep.Failed, "")]; // refused as a whole
            return (steps[0], steps[^1], host, session, asks);
        }
        static string Typed(FakeHost host) => new(Flat(host.Sent).Where(i => i.Type == InputKeyboard && (i.Data.Keyboard.Flags & KeyUp) == 0)
            .Select(i => (i.Data.Keyboard.Flags & KeyUnicode) != 0 ? (char)i.Data.Keyboard.Scan : i.Data.Keyboard.Vk == VkReturn ? '\n' : i.Data.Keyboard.Vk == VkTab ? '\t' : '?').ToArray());
        static int Presses(FakeHost host, ushort key, bool up = false) => Flat(host.Sent).Count(i => i.Type == InputKeyboard && i.Data.Keyboard.Vk == key && (i.Data.Keyboard.Flags & KeyUp) != 0 == up);
        static int Clicks(FakeHost host) => Flat(host.Sent).Count(i => i.Type == InputMouse && i.Data.Mouse.Flags is LeftDown or RightDown);
        string inFront = CodeComputerText.InFrontInstead("Paint", "Windows Terminal");
        check(inFront == "Windows Terminal is in front now, not Paint. Take a new screenshot." && CodeComputerText.InFrontInstead("Paint", null) == "Paint is no longer in front. Take a new screenshot.",
            "when Mason stops it says what is in front instead");

        // Text.
        var text = string.Concat(Enumerable.Repeat("0123456789", 30));
        int sends = 0;
        var typing = await Do(new { action = "type", text }, h => h.OnSend = () => { if (++sends == 2) h.Focus = FakeHost.Terminal; });
        check(Typed(typing.Host) == text[..64] && typing.Step.Line.EndsWith("in Paint: failed — " + inFront + " Mason stopped after 64 of 300 characters.") && typing.Next.State == CodeComputerStep.NotRun,
            "typing stops when another app comes to the front, and the rest is not run: " + typing.Step.Line);
        var letter = "Dear Zoë,\r\n\tyour order №7 is on its way — 日本語 😀\nBye";
        check(Typed((await Do(new { action = "type", text = letter })).Host).TrimEnd('?') == letter.Replace("\r", ""), "the whole text arrives when nothing comes in between");
        check(string.Concat(Pieces(letter)) == letter && Pieces(text).All(p => p.Length <= 32) && Pieces("a\tb\nc").SequenceEqual(["a\t", "b\n", "c"])
            && Pieces(new string('a', 31) + "😀b").First() == new string('a', 31) + "😀", "text goes in pieces of up to 32 characters that end after a Tab or Enter and never split a character");
        var early = await Do(new { action = "type", text = "secret plan" }, h => h.OnLook = () => h.Focus = FakeHost.Terminal);
        check(early.Step.Line.EndsWith(inFront) && early.Host.Sent.Count == 0, "nothing is typed when the focus moves while Mason still looks for a password box");
        int before = 0;
        var gone = await Do(new { action = "type", text }, h => h.OnSend = () => { if (++before == 1) h.Focus = null; });
        check(gone.Step.Line.EndsWith("Paint is no longer in front. Take a new screenshot. Mason stopped after 32 of 300 characters."), "a window that goes away stops the typing as well");
        int typedBefore = 0;
        var esc = await Do(new { action = "type", text }, h => h.OnSend = () => { if (++typedBefore == 3) h.Escape!(); });
        check(Typed(esc.Host) == text[..96] && esc.Step.Line.EndsWith(CodeComputerText.Stopped), "Esc in the middle of a long text stops it there");
        // The other app may be an allowed one: Mason still doesn't type on in it.
        int moved = 0;
        var allowed = await Do(new { action = "key", text = "ctrl+z", repeat = 4 }, h => h.OnSend = () => { if (++moved == 1) h.Focus = FakeHost.Terminal; }, allowTerminal: true);
        check(allowed.Step.Line.EndsWith(inFront + " Mason stopped after 1 of 4 presses."), "keys don't go on in another app, even one that is allowed");

        // Keys.
        int presses = 0;
        var repeated = await Do(new { action = "key", text = "ctrl+w", repeat = 5 }, h => h.OnSend = () => { if (++presses == 2) h.Focus = FakeHost.Terminal; });
        check(Presses(repeated.Host, 0x57) == 2 && Presses(repeated.Host, VkControl, up: true) == 2 && repeated.Step.Line.EndsWith(inFront + " Mason stopped after 2 of 5 presses."), "a repeated key stops when another app comes to the front");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var held = await Do(new { action = "hold_key", text = "shift+Down", duration = 8 }, h => h.OnSend = () => h.Focus = FakeHost.Terminal);
        check(watch.Elapsed < TimeSpan.FromSeconds(6) && held.Step.Line.EndsWith(inFront) && Presses(held.Host, 0x28) == 1 && Presses(held.Host, 0x28, up: true) == 1 && Presses(held.Host, VkShift, up: true) == 1,
            "a held key is let go as soon as another app is in front");

        // Clicks and drags.
        foreach (var kind in new[] { "left_click", "right_click", "double_click" })
        {
            var slow = await Do(new { action = kind, coordinate = new[] { 640, 400 } }, h => h.OnLook = () => h.Under = FakeHost.Terminal);
            check(Clicks(slow.Host) == 0 && slow.Step.State == CodeComputerStep.Failed, kind + " is not made when a window comes up while Mason reads what is there");
            var late = await Do(new { action = kind, coordinate = new[] { 640, 400 } }, h => h.OnCapture = () => h.Under = FakeHost.Terminal);
            check(Clicks(late.Host) == 0 && late.Step.Line.EndsWith("in Paint: failed — " + inFront), kind + " is not made when a window comes up after the screen was compared");
        }
        var drag = new { action = "left_click_drag", start_coordinate = new[] { 100, 100 }, coordinate = new[] { 640, 400 } };
        var covered = await Do(drag, h => h.OnCapture = () => h.Under = FakeHost.Terminal);
        check(Clicks(covered.Host) == 0 && covered.Step.Line.EndsWith(inFront), "a drag does not start in another app");
        int dragged = 0;
        var cut = await Do(drag, h => { h.OnSend = () => { if (++dragged == 1) h.Refuse = true; else h.Refuse = false; }; });
        check(Flat(cut.Host.Sent) is [{ Type: InputMouse } last] && last.Data.Mouse.Flags == LeftUp, "a drag that is cut short lets the mouse button go");
        check((await Do(drag)).Step.State == CodeComputerStep.Done && (await Do(new { action = "left_click", coordinate = new[] { 640, 400 } })).Step.State == CodeComputerStep.Done, "clicks and drags work when nothing comes in between");

        // Password boxes: the same rule for typed text, keys and held keys.
        foreach (var keys in new[] { "a", "shift+B", "ctrl+v", "space", "Backspace" })
        {
            var box = await Do(new { action = "key", text = keys }, h => h.PasswordFocus = true);
            check(box.Step.Line.EndsWith(CodeComputerText.Password) && box.Host.Sent.Count == 0, keys + " is not pressed in a password box");
        }
        check((await Do(new { action = "hold_key", text = "x", duration = 0 }, h => h.PasswordFocus = true)).Host.Sent.Count == 0, "a key is not held in a password box");
        foreach (var keys in new[] { "Return", "Tab", "shift+Tab", "Escape" })
            check((await Do(new { action = "key", text = keys }, h => h.PasswordFocus = true)).Step.State == CodeComputerStep.Done, keys + " leaves a password box the user has filled in");
        var form = await Do(new { action = "type", text = "kim@example.com\tsecret\n" }, h => h.OnSend = () => h.PasswordFocus = true);
        check(Typed(form.Host) == "kim@example.com\t" && form.Step.Line.EndsWith(CodeComputerText.Password + " Mason stopped after 16 of 23 characters."), "a Tab in the text that leads into a password box ends the typing there: " + form.Step.Line);

        // Another session uses the computer. The question is closed: that session keeps it, and this one waits.
        async Task<(bool Kept, bool Took, List<CodeApproval> Asks)> Busy(int? pick)
        {
            var other = Guid.NewGuid(); CodeComputerLock.TryTake(data, other);
            using var ends = new CancellationTokenSource();
            bool kept = true; var waited = Task.Run(async () => { for (int i = 0; i < 12; i++) { await Task.Delay(50); kept &= CodeComputerLock.Holds(data, other); } if (kept) CodeComputerLock.Release(data, other); });
            var run = await Do(new { action = "screenshot" }, answer: _ => pick);
            await waited;
            return (kept, run.Session.Activities.Where(a => a.Tool == "computer").All(a => a.State == "Completed"), run.Asks);
        }
        var closed = await Busy(null);
        check(closed.Asks is [var asked] && asked.Choices.SequenceEqual(["Stop it and continue", "Wait"]) && closed.Kept && closed.Took, "a closed question leaves the other session alone, and this one goes on once it is done");
        var last_ = await Busy(1);
        check(last_.Kept && last_.Took, "Esc in the terminal picks the last answer, Wait, which leaves the other session alone");
        var pressed = await Busy(0);
        check(!pressed.Kept && pressed.Took, "only Stop it and continue takes the computer from the other session");
        // The one that waits looks again and again whether the computer is free. Windows deletes no file that is open to be read only.
        using (var stop = new CancellationTokenSource())
        {
            Guid mine = Guid.NewGuid(), waiting = Guid.NewGuid(); int kept = 0;
            var looks = Task.Run(() => { while (!stop.IsCancellationRequested) CodeComputerLock.Holder(data, waiting); });
            for (int n = 0; n < 200; n++) { CodeComputerLock.TryTake(data, mine); CodeComputerLock.Release(data, mine); if (CodeComputerLock.Holder(data, waiting) != null) kept++; }
            stop.Cancel(); await looks;
            check(kept == 0, "a session that waits for the computer doesn't keep the other one from giving it back: " + kept + " of 200 times it stayed taken");
        }

        // Taken over between two calls of one request.
        foreach (bool done in new[] { true, false })
        {
            var other = Guid.NewGuid();
            var run = await Do(new { action = "screenshot" }, _ => { CodeComputerLock.TryTake(data, other, force: true); if (done) CodeComputerLock.Release(data, other); }, _ => 0);
            check(run.Session.Activities.Where(a => a.Tool == "computer").All(a => a.State == "Completed") && run.Asks.Count == (done ? 0 : 1) && !CodeComputerLock.Holds(data, other),
                done ? "a session that was stopped goes on by itself once the other one is done" : "as long as the other one uses the computer, a session that was stopped asks again");
        }
    }
}
