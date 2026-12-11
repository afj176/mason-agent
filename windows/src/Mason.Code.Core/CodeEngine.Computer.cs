using System.Text.Json;

namespace Mason.Code;

/// <summary>
/// Computer use (docs/design/computer-use.md): computer {actions}, app_find, app_act and request_app_access. Each action
/// is checked in the order of §11.5 — computer use on, the app under the point (or with focus) allowed, its level allows
/// the action, not a password box, not an app with higher rights, not Mason — then the patch check, then it runs. Actions
/// run in order and stop at the first failure. While a session uses the computer it holds the lock, Esc stops it, the
/// strip shows, and other apps are hidden until the request ends.
/// </summary>
public sealed partial class CodeEngine
{
    /// <summary>The operating system side; checks give a stand-in.</summary>
    public ICodeComputerHost ComputerHost { get; init; } = CodeComputerWindows.Shared;
    /// <summary>Where screenshots are kept: the CLI saves them to .mason/out as shot-NNNN.png (§11.4); the app keeps them
    /// in its data folder for the thread.</summary>
    public string? ComputerShots { get; init; }
    /// <summary>Set by Esc during a computer call: the run stops once the call's result is saved.</summary>
    volatile bool stopAfterStep;

    string ShotFolder(CodeSession session) => ComputerShots ?? Path.Combine(store.Root, "computer-shots", session.Id.ToString("N"));

    string SaveShot(CodeSession session, byte[] png)
    {
        var folder = ShotFolder(session);
        Directory.CreateDirectory(folder);
        int next = 1;
        foreach (var file in Directory.EnumerateFiles(folder, "shot-*.png"))
            if (int.TryParse(Path.GetFileNameWithoutExtension(file)[5..], out var n) && n >= next) next = n + 1;
        var path = Path.Combine(folder, $"shot-{next:D4}.png");
        File.WriteAllBytes(path, png);
        return path;
    }

    /// <summary>Ends the request's computer use: Esc watch off, hidden apps back (when Settings says so), lock released, strip gone.</summary>
    void EndComputer(CodeSession session)
    {
        var state = CodeComputer.For(session.Id);
        state.Escape?.Dispose(); state.Escape = null;
        if (state.Hidden is { } hidden)
        {
            if (CodeComputerSettings.Load(store.SettingsRoot).ShowHiddenAppsAfter) hidden.Dispose();
            state.Hidden = null;
        }
        if (state.Locked) { CodeComputerLock.Release(store.SettingsRoot, session.Id); state.Locked = false; }
        if (state.Using != null) { state.Using = null; CodeComputer.RaiseUsing(session.Id, null); }
        state.Escaped = false;
    }

    async Task<CodeToolResult> Computer(CodeSession session, CodeAction action, CodeActivity activity, CancellationToken ct)
    {
        var settings = CodeComputerSettings.Load(store.SettingsRoot);
        if (!settings.Enabled) throw new UnauthorizedAccessException(CodeComputerText.Off);
        var host = ComputerHost;
        var state = CodeComputer.For(session.Id);
        bool plan = session.Mode == "ask" || session.Permission == CodePermission.ReadOnly;
        var a = action.Arguments;
        switch (action.Tool)
        {
            case CodeComputer.AccessTool:
                return await RequestApp(session, settings, a, ct);
            case CodeComputer.FindTool:
            {
                CodeProtocol.Exact(a, a.TryGetProperty("query", out _) ? ["app", "query"] : ["app"]);
                await TakeComputer(session, state, ct);
                var name = S(a, "app");
                var app = CodeComputer.Match(host.RunningApps(), name) ?? throw new InvalidOperationException("No open app is called " + name + ". Call request_app_access with its name; Mason opens it when the user allows it.");
                if (settings.IsDenied(app.Id)) throw new UnauthorizedAccessException(CodeComputerText.Denied(app.Name));
                if (!CodeComputer.Allowed(session.Id, settings, app.Id)) throw new UnauthorizedAccessException(CodeComputerText.NotAllowed(app.Name));
                if (app.Mason) throw new UnauthorizedAccessException(CodeComputerText.Itself);
                if (app.Elevated) throw new UnauthorizedAccessException(CodeComputerText.Elevated(app.Name));
                Using(session, state, app.Name);
                state.Frame ??= Shoot(session, state, settings);
                var query = a.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString() : null;
                var controls = await host.Find(app, query, ct);
                state.Controls.Clear();
                var lines = new List<string>();
                foreach (var control in controls.Take(200))
                {
                    state.Controls[control.Id] = (app, control);
                    var centre = control.X is { } x && control.Y is { } y ? state.Frame.ToShot(x, y) : null;
                    var accepts = string.Join(",", new[] { control.Press ? "press" : null, control.Set ? "set" : null }.OfType<string>());
                    lines.Add(JsonSerializer.Serialize(new { id = control.Id, role = control.Role, name = control.Name, value = control.Password ? null : control.Value,
                        accepts = accepts.Length == 0 ? null : accepts, centre = centre is { } c ? new[] { c.X, c.Y } : null }, CodeProtocol.ModelJson));
                }
                var words = (controls.Count == 0 ? "Found no controls" : "Found " + controls.Count + (controls.Count == 1 ? " control" : " controls")) + (query is { Length: > 0 } ? " for “" + query + "”" : "");
                var result = new CodeComputerResult(app.Name, [new(CodeComputer.FindTool, "app_find in " + app.Name + ": done", words, CodeComputerStep.Done, app.Name)]);
                return new(result.Json()) { ModelContent = app.Name + ": " + controls.Count + " controls" + (controls.Count > 200 ? " (first 200)" : "") + ". Centres are pixels of the latest screenshot.\n" + string.Join("\n", lines) };
            }
            case CodeComputer.ActTool:
            {
                CodeProtocol.Exact(a, a.TryGetProperty("value", out _) ? ["id", "operation", "value"] : ["id", "operation"]);
                if (plan) throw new UnauthorizedAccessException(CodeComputerText.PlanOnly);
                await TakeComputer(session, state, ct);
                var operation = S(a, "operation");
                if (operation is not ("press" or "set")) throw new ArgumentException("operation is press or set.");
                if (!state.Controls.TryGetValue(S(a, "id"), out var found)) throw new InvalidOperationException("That id is not from the latest app_find. Call app_find again.");
                var (app, control) = found;
                if (!CodeComputer.Allowed(session.Id, settings, app.Id)) throw new UnauthorizedAccessException(settings.IsDenied(app.Id) ? CodeComputerText.Denied(app.Name) : CodeComputerText.NotAllowed(app.Name));
                if (app.Tier != CodeComputerTier.Full && !(app.Tier == CodeComputerTier.ClickOnly && operation == "press")) throw new UnauthorizedAccessException(CodeComputer.TierRefusal(app.Tier, app.Name));
                if (app.Elevated) throw new UnauthorizedAccessException(CodeComputerText.Elevated(app.Name));
                if (operation == "set" && control.Password) throw new UnauthorizedAccessException(CodeComputerText.Password);
                if (operation == "set" && !control.Set || operation == "press" && !control.Press) throw new InvalidOperationException(control.Name + " can't be " + (operation == "set" ? "set" : "pressed") + ".");
                string? value = operation == "set" ? Text(a, "value") ?? throw new ArgumentException("set needs a value.") : null;
                if (value?.Length > 4000) throw new ArgumentException("value is at most 4,000 characters.");
                Using(session, state, app.Name);
                var name = await host.Act(app, control, operation, value, ct);
                state.Controls.Clear();
                var words = operation == "press" ? "Pressed " + (name.Length > 0 ? name : control.Role) : "Set " + (name.Length > 0 ? name : control.Role) + " to " + CodeComputer.Cut(value ?? "", 40);
                var result = new CodeComputerResult(app.Name, [new(CodeComputer.ActTool, "app_act " + operation + " " + (name.Length > 0 ? name : control.Id) + " in " + app.Name + ": done", words, CodeComputerStep.Done, app.Name)]);
                return new(result.Json()) { ModelContent = result.ModelText() + "\nIds from the last app_find are no longer valid; call app_find again." };
            }
            default:
                return await Actions(session, settings, state, plan, CodeComputer.Parse(a), activity, ct);
        }
    }

    void Using(CodeSession session, CodeComputer.State state, string app)
    {
        if (state.Using == app) return;
        state.Using = app; CodeComputer.RaiseUsing(session.Id, app);
    }

    /// <summary>The lock (one session at a time), the Esc watch and hiding the other apps, at the first computer call of a request.</summary>
    async Task TakeComputer(CodeSession session, CodeComputer.State state, CancellationToken ct)
    {
        var root = store.SettingsRoot;
        if (state.Locked && !CodeComputerLock.Holds(root, session.Id)) { state.Locked = false; throw new InvalidOperationException(CodeComputerText.Busy); }
        if (!state.Locked)
        {
            if (!CodeComputerLock.TryTake(root, session.Id))
            {
                if (Unattended) throw new InvalidOperationException(CodeComputerText.Busy);
                var ask = new CodeApproval(CodeComputer.Tool, CodeComputerText.BusyTitle, "Wait until it finishes, or stop it and continue here.")
                    { Title = CodeComputerText.BusyTitle, Choices = [CodeComputerText.Wait, CodeComputerText.TakeOver], Subject = "computer lock" };
                session.State = "Awaiting review"; session.Detail = "Review required · computer"; store.Save(session); Changed();
                bool answer = await AskUser(ask, ct); ct.ThrowIfCancellationRequested(); session.State = "Running";
                int pick = ask.Chosen >= 0 ? ask.Chosen : answer ? 0 : 1;
                if (pick == 1) CodeComputerLock.TryTake(root, session.Id, force: true);
                else
                {
                    session.Detail = "Waiting for the computer"; Changed();
                    while (!CodeComputerLock.TryTake(root, session.Id)) await Task.Delay(500, ct);
                }
            }
            state.Locked = true;
        }
        if (state.Escape == null)
        {
            state.Escaped = false;
            state.Escape = ComputerHost.WatchEscape(() =>
            {
                state.Escaped = true;
                var running = state.Running;
                if (running != null) { stopAfterStep = true; try { running.Cancel(); } catch (ObjectDisposedException) { } }
                else try { activeTurn?.Cancel(); } catch (ObjectDisposedException) { }
            });
        }
        if (state.Hidden == null)
        {
            var settings = CodeComputerSettings.Load(root);
            state.Hidden = ComputerHost.HideOthers(app => app.Mason || CodeComputer.Allowed(session.Id, settings, app.Id));
        }
    }

    /// <summary>A screenshot of the session's display, fitted to 1280×800, kept as the frame coordinates refer to.</summary>
    CodeComputerFrame Shoot(CodeSession session, CodeComputer.State state, CodeComputerSettings settings)
    {
        var displays = ComputerHost.Displays();
        if (displays.Count == 0) throw new InvalidOperationException("No display was found.");
        int number = state.Display ?? ComputerHost.DefaultDisplay();
        var display = displays.FirstOrDefault(d => d.Number == number) ?? displays[0];
        var capture = ComputerHost.Capture(display, app => app.Mason || CodeComputer.Allowed(session.Id, settings, app.Id));
        return CodeComputerFrame.From(capture, displays.Count);
    }

    sealed class StepFailure(string message) : Exception(message);

    async Task<CodeToolResult> Actions(CodeSession session, CodeComputerSettings settings, CodeComputer.State state, bool plan, CodeComputerAction[] actions, CodeActivity activity, CancellationToken ct)
    {
        var host = ComputerHost;
        await TakeComputer(session, state, ct);
        bool readsImages = model is ICodeImageReader reader && await reader.ReadsImages(ct);
        var steps = new List<CodeComputerStep>();
        string? lastApp = state.Using;
        byte[]? picture = null; string? shot = null;
        bool stopped = false, failed = false;
        using var running = CancellationTokenSource.CreateLinkedTokenSource(ct);
        state.Running = running;
        try
        {
            for (int i = 0; i < actions.Length; i++)
            {
                var act = actions[i];
                if (failed || stopped) { steps.Add(new(act.Action, CodeComputer.Line(act, null, CodeComputerStep.NotRun) + "", "", CodeComputerStep.NotRun)); continue; }
                string? app = null; string? control = null; (int X, int Y)? at = null; string? detail = null; string? stepShot = null;
                try
                {
                    if (state.Escaped) throw new OperationCanceledException();
                    if (!CodeComputerLock.Holds(store.SettingsRoot, session.Id)) { state.Locked = false; throw new StepFailure(CodeComputerText.Busy); }
                    if (plan && !CodeComputer.PlanActions.Contains(act.Action)) throw new StepFailure(CodeComputerText.PlanOnly);
                    switch (act.Action)
                    {
                        case "screenshot":
                        case "wait":
                            if (act.Action == "wait") await Task.Delay(TimeSpan.FromSeconds(act.Duration ?? 1), running.Token);
                            state.Frame = Shoot(session, state, settings);
                            picture = CodeComputerImage.Png(state.Frame.Pixels, state.Frame.Width, state.Frame.Height);
                            shot = stepShot = SaveShot(session, picture);
                            break;
                        case "zoom":
                        {
                            var frame = state.Frame ?? throw new StepFailure("Take a screenshot first.");
                            if (act.Region is not { Length: 4 } r || r[0] >= r[2] || r[1] >= r[3]) throw new StepFailure("zoom needs region [x0, y0, x1, y1] with x0 < x1 and y0 < y1.");
                            if (!frame.Inside(r[0], r[1]) || r[2] > frame.Width || r[3] > frame.Height) throw new StepFailure(CodeComputerText.Outside(r[2], r[3]));
                            var display = host.Displays().First(d => d.Number == frame.Display);
                            var capture = host.Capture(display, x => x.Mason || CodeComputer.Allowed(session.Id, settings, x.Id));
                            var (x0, y0, w, h) = frame.RegionToScreen(r[0], r[1], r[2], r[3]);
                            var (zw, zh) = CodeComputerFrame.Fit(w, h);
                            // A small region is enlarged to fill the picture, so small text can be read.
                            double grow = Math.Min(CodeComputerFrame.MaxWidth / (double)w, CodeComputerFrame.MaxHeight / (double)h);
                            if (grow > 1) { zw = Math.Max(1, (int)(w * Math.Min(grow, 4))); zh = Math.Max(1, (int)(h * Math.Min(grow, 4))); }
                            var crop = CodeComputerImage.Crop(capture.Pixels, display.Width, x0, y0, w, h);
                            picture = CodeComputerImage.Png(CodeComputerImage.Resize(crop, w, h, zw, zh), zw, zh);
                            shot = stepShot = SaveShot(session, picture);
                            detail = $"{zw}×{zh} picture of ({r[0]}, {r[1]}) to ({r[2]}, {r[3]})";
                            break;
                        }
                        case "cursor_position":
                        {
                            var frame = state.Frame ?? throw new StepFailure("Take a screenshot first.");
                            var (px, py) = host.Cursor();
                            detail = frame.ToShot(px, py) is { } c ? $"({c.X}, {c.Y})" : "the pointer is on another display";
                            break;
                        }
                        case "switch_display":
                        {
                            var displays = host.Displays();
                            if (act.Display is not { } n || displays.All(d => d.Number != n)) throw new StepFailure("display is 1 to " + displays.Count + ".");
                            state.Display = n; state.Frame = null;
                            detail = "display " + n + " of " + displays.Count;
                            break;
                        }
                        case "read_clipboard":
                        {
                            if (!CodeComputerAllows.ClipboardRead(session.Id))
                            {
                                if (Unattended) throw new StepFailure(CodeComputerText.ClipboardDeclined);
                                var ask = new CodeApproval("read_clipboard", CodeComputerText.ClipboardTitle, "Mason reads the text on the clipboard and gives it to the model.") { Subject = "clipboard" };
                                session.State = "Awaiting review"; session.Detail = "Review required · clipboard"; store.Save(session); Changed();
                                bool allowed = await AskUser(ask, running.Token); session.State = "Running";
                                if (!allowed) throw new StepFailure(CodeComputerText.ClipboardDeclined);
                                CodeComputerAllows.AllowClipboardRead(session.Id);
                            }
                            var text = host.ReadClipboard() ?? "";
                            detail = text.Length == 0 ? "the clipboard has no text" : JsonSerializer.Serialize(text.Length > 4000 ? text[..4000] : text);
                            break;
                        }
                        case "write_clipboard":
                        {
                            if (act.Text is not { } text) throw new StepFailure("write_clipboard needs text.");
                            if (text.Length > 4000) throw new StepFailure("text is at most 4,000 characters.");
                            var allowedApps = CodeComputerAllows.For(session.Id).Concat(settings.AlwaysAllowed).Where(x => !settings.IsDenied(x.Id));
                            if (!allowedApps.Any(x => host.Describe(x).Tier == CodeComputerTier.Full)) throw new StepFailure(CodeComputerText.WriteClipboardNeedsFull);
                            host.WriteClipboard(text);
                            break;
                        }
                        case "type": case "key": case "hold_key":
                        {
                            if (act.Text is not { Length: > 0 } text) throw new StepFailure(act.Action + " needs text.");
                            if (act.Action == "type" && text.Length > 4000) throw new StepFailure("text is at most 4,000 characters.");
                            var keys = act.Action == "type" ? null : Keys(text);
                            var focused = host.FocusedApp() ?? throw new StepFailure("No app has the focus. Click in an allowed app first.");
                            app = focused.Name;
                            Check(session, settings, focused, act);
                            if (act.Action == "type" && await host.FocusedElement(running.Token) is { Password: true }) throw new StepFailure(CodeComputerText.Password);
                            Using(session, state, focused.Name);
                            bool sent;
                            if (act.Action == "type") sent = host.Send(CodeComputerInput.Type(text), running.Token);
                            else if (act.Action == "key") sent = host.Send(CodeComputerInput.Chord(keys!, act.Repeat ?? 1), running.Token);
                            else
                            {
                                sent = host.Send([new(CodeComputerInput.Hold(keys!, false))], running.Token);
                                try { await Task.Delay(TimeSpan.FromSeconds(act.Duration ?? 1), running.Token); }
                                finally { host.Send([new(CodeComputerInput.Hold(keys!, true))], CancellationToken.None); }
                            }
                            if (!sent) throw new StepFailure(CodeComputerText.Elevated(focused.Name));
                            break;
                        }
                        default:
                        {
                            // Pointer actions: a point in the latest screenshot (or a target a visual model finds), the app under it.
                            var frame = state.Frame ?? throw new StepFailure("Take a screenshot first.");
                            var modifiers = Keys(act.Modifiers, modifiersOnly: true);
                            int[]? point = act.Coordinate ?? (act.Action is "left_mouse_down" or "left_mouse_up" ? null : await Locate(act, frame, readsImages, running.Token));
                            if (act.Action == "left_click_drag" && act.StartCoordinate == null) throw new StepFailure("left_click_drag needs start_coordinate and coordinate.");
                            if (point == null && act.Action is not ("left_mouse_down" or "left_mouse_up")) throw new StepFailure(act.Action + " needs coordinate [x, y].");
                            if (act.Action == "scroll" && act.ScrollDirection == null) throw new StepFailure("scroll needs scroll_direction: up, down, left or right.");
                            int[] first = act.StartCoordinate ?? point ?? Shot(frame, host.Cursor());
                            foreach (var p in new[] { first, point }.OfType<int[]>())
                                if (!frame.Inside(p[0], p[1])) throw new StepFailure(CodeComputerText.Outside(p[0], p[1]));
                            var (sx, sy) = frame.ToScreen(first[0], first[1]);
                            at = (first[0], first[1]);
                            var target = host.AppAt(sx, sy) ?? throw new StepFailure("Nothing is at (" + first[0] + ", " + first[1] + ").");
                            app = target.Name;
                            Check(session, settings, target, act);
                            if (point != null && act.StartCoordinate != null)
                            {
                                var (ex, ey) = frame.ToScreen(point[0], point[1]);
                                if (host.AppAt(ex, ey) is { } end && end.Id != target.Id) Check(session, settings, end, act);
                            }
                            // §4.4: the screen must still look as the model saw it around the point.
                            if (CodeComputer.Clicks.Contains(act.Action) || act.Action is "left_click_drag" or "scroll" or "left_mouse_down")
                            {
                                var display = host.Displays().First(d => d.Number == frame.Display);
                                var now = frame.Refit(host.Capture(display, x => x.Mason || CodeComputer.Allowed(session.Id, settings, x.Id)));
                                if (CodeComputerImage.PatchDifference(frame.Pixels, now, frame.Width, frame.Height, first[0], first[1]) > CodeComputerImage.ChangedAbove)
                                    throw new StepFailure(CodeComputerText.Changed(first[0], first[1]));
                            }
                            if (CodeComputer.Clicks.Contains(act.Action) && await host.ElementAt(sx, sy, running.Token) is { Name.Length: > 0 } element) control = element.Name;
                            Using(session, state, target.Name);
                            var screen = host.Screen();
                            IReadOnlyList<CodeComputerInput.Segment> input = act.Action switch
                            {
                                "left_click" => CodeComputerInput.Click(sx, sy, "left", 1, modifiers, screen),
                                "right_click" => CodeComputerInput.Click(sx, sy, "right", 1, modifiers, screen),
                                "middle_click" => CodeComputerInput.Click(sx, sy, "middle", 1, modifiers, screen),
                                "double_click" => CodeComputerInput.Click(sx, sy, "left", 2, modifiers, screen),
                                "triple_click" => CodeComputerInput.Click(sx, sy, "left", 3, modifiers, screen),
                                "mouse_move" => CodeComputerInput.Move(sx, sy, screen),
                                "scroll" => CodeComputerInput.Scroll(sx, sy, act.ScrollDirection!, act.ScrollAmount ?? 3, modifiers, screen),
                                "left_click_drag" => Drag(frame, first, point!, screen),
                                _ => CodeComputerInput.Button(act.Coordinate != null ? sx : null, act.Coordinate != null ? sy : null, act.Action == "left_mouse_down", screen),
                            };
                            if (!host.Send(input, running.Token)) throw new StepFailure(CodeComputerText.Elevated(target.Name));
                            if (act.Action is "left_click_drag" or "left_mouse_down" or "left_mouse_up") at = null;
                            break;
                        }
                    }
                    lastApp = app ?? lastApp;
                    steps.Add(new(act.Action, CodeComputer.Line(act, app, CodeComputerStep.Done, detail), CodeComputer.Words(act, app, control, at), CodeComputerStep.Done, app, stepShot));
                }
                catch (OperationCanceledException) when (state.Escaped && !ct.IsCancellationRequested)
                {
                    stopped = true;
                    steps.Add(new(act.Action, CodeComputer.Line(act, app, CodeComputerStep.Failed, CodeComputerText.Stopped), "✕ " + CodeComputerText.Stopped, CodeComputerStep.Failed, app));
                }
                catch (Exception e) when (e is StepFailure or ArgumentException or InvalidOperationException or UnauthorizedAccessException or IOException)
                {
                    failed = true;
                    lastApp = app ?? lastApp;
                    steps.Add(new(act.Action, CodeComputer.Line(act, app, CodeComputerStep.Failed, e.Message), "✕ " + e.Message, CodeComputerStep.Failed, app));
                }
            }
            // §1: the result ends with a screenshot unless the last action was one (or zoom, or cursor_position).
            var last = actions[^1];
            bool lastLooked = !failed && !stopped && last.Action is "screenshot" or "zoom" or "wait" or "cursor_position";
            if (!stopped && !lastLooked)
            {
                try
                {
                    await Task.Delay(failed ? 0 : 300, running.Token);
                    state.Frame = Shoot(session, state, settings);
                    picture = CodeComputerImage.Png(state.Frame.Pixels, state.Frame.Width, state.Frame.Height);
                    shot = SaveShot(session, picture);
                }
                catch (Exception e) when (e is InvalidOperationException or IOException) { }
                catch (OperationCanceledException) when (state.Escaped && !ct.IsCancellationRequested) { stopped = true; }
            }
            if (last.Action == "cursor_position" && !failed && !stopped) picture = null;
        }
        finally { state.Running = null; }
        string? front = null;
        try { front = ComputerHost.FocusedApp()?.Name; } catch (Exception e) when (e is InvalidOperationException or IOException) { }
        var screenLine = state.Frame?.Line(front);
        string? seen = null;
        CodeToolResult toolResult;
        if (picture != null && !readsImages && !stopped)
            seen = await Describe(session, settings, state, picture, ct);
        var result = new CodeComputerResult(lastApp, [.. steps], screenLine, shot, seen);
        toolResult = new(result.Json(), Failed: failed || stopped) { ModelContent = result.ModelText() };
        if (picture != null && readsImages && !stopped)
            toolResult = toolResult with { Image = "data:image/png;base64," + Convert.ToBase64String(picture), ImagePath = "computer screenshot" };
        if (stopped) stopAfterStep = true;
        return toolResult;
    }

    static int[] Shot(CodeComputerFrame frame, (int X, int Y) cursor) => frame.ToShot(cursor.X, cursor.Y) is { } p ? [p.X, p.Y] : [-1, -1];

    static ushort[] Keys(string? text, bool modifiersOnly = false)
    {
        try { return modifiersOnly ? CodeComputerInput.ParseModifiers(text) : CodeComputerInput.Parse(text ?? ""); }
        catch (ArgumentException e) { throw new StepFailure(e.Message); }
    }

    static IReadOnlyList<CodeComputerInput.Segment> Drag(CodeComputerFrame frame, int[] from, int[] to, CodeComputerInput.VirtualScreen screen)
    {
        var (x0, y0) = frame.ToScreen(from[0], from[1]);
        var (x1, y1) = frame.ToScreen(to[0], to[1]);
        return CodeComputerInput.Drag(x0, y0, x1, y1, screen);
    }

    /// <summary>§11.5 in order: allowed (not denied) → the level allows it → not Mason, not higher rights.</summary>
    static void Check(CodeSession session, CodeComputerSettings settings, CodeComputerTarget app, CodeComputerAction act)
    {
        if (app.Mason) throw new StepFailure(CodeComputerText.Itself);
        if (settings.IsDenied(app.Id)) throw new StepFailure(CodeComputerText.Denied(app.Name));
        if (!CodeComputer.Allowed(session.Id, settings, app.Id)) throw new StepFailure(CodeComputerText.NotAllowed(app.Name));
        if (!CodeComputer.TierAllows(app.Tier, act)) throw new StepFailure(CodeComputer.TierRefusal(app.Tier, app.Name));
        if (app.Elevated) throw new StepFailure(CodeComputerText.Elevated(app.Name));
    }

    /// <summary>§1 (C13): a coding model that does not read images may give a target; the visual model finds its point.</summary>
    async Task<int[]?> Locate(CodeComputerAction act, CodeComputerFrame frame, bool readsImages, CancellationToken ct)
    {
        if (act.Target is not { Length: > 0 } target) return null;
        if (readsImages) throw new StepFailure("Give coordinate [x, y] in pixels of the latest screenshot; target is for models that do not read images.");
        if (model is not IDesktopVision eyes || model is ICodeVisualVerifier { Enabled: false })
            throw new StepFailure("No visual model is set, so a target can't be found. Use app_find and app_act, or keys.");
        var png = CodeComputerImage.Png(frame.Pixels, frame.Width, frame.Height);
        var picture = new DesktopFrame(frame.Width, frame.Height, CodeProtocol.Hash(png), Convert.ToBase64String(png));
        var decision = await eyes.See("Find this on the screen and give the point at its centre to click: " + target, picture, false, ct);
        if (decision.Action == "observe" || !frame.Inside(decision.X, decision.Y)) throw new StepFailure("The visual model could not find " + target + " on the screen." + (decision.Observation.Length > 0 ? " It sees: " + decision.Observation : ""));
        return [decision.X, decision.Y];
    }

    /// <summary>§1 (C13): for a model that does not read images, the screenshot in words: the front app's controls and,
    /// when a visual model is set, its description.</summary>
    async Task<string> Describe(CodeSession session, CodeComputerSettings settings, CodeComputer.State state, byte[] png, CancellationToken ct)
    {
        var parts = new List<string>();
        try
        {
            if (ComputerHost.FocusedApp() is { Mason: false } front && CodeComputer.Allowed(session.Id, settings, front.Id) && state.Frame is { } frame)
            {
                var controls = await ComputerHost.Find(front, null, ct);
                var lines = controls.Where(c => c.Name.Length > 0 && c.X != null).Take(40).Select(c =>
                    frame.ToShot(c.X!.Value, c.Y!.Value) is { } p ? $"  {c.Role} \"{c.Name}\" at ({p.X}, {p.Y})" : null).OfType<string>().ToArray();
                if (lines.Length > 0) parts.Add("Controls of " + front.Name + " on screen:\n" + string.Join("\n", lines));
            }
        }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or IOException or JsonException) { }
        if (model is IDesktopVision eyes && model is not ICodeVisualVerifier { Enabled: false } && state.Frame is { } shot)
        {
            try
            {
                var decision = await eyes.See("Describe this screen for an agent that cannot see it: the windows, the controls that matter with their pixel positions, and any text it needs.",
                    new DesktopFrame(shot.Width, shot.Height, CodeProtocol.Hash(png), Convert.ToBase64String(png)), true, ct);
                if (decision.Observation.Length > 0) parts.Add("What the screen shows (from the visual model): " + decision.Observation);
            }
            catch (Exception e) when (e is InvalidOperationException or InvalidDataException or IOException or HttpRequestException) { parts.Add("The visual model could not describe the screen: " + e.Message); }
        }
        else parts.Add("No visual model is set, so the screenshot can't be described. Use app_find to read controls and their centres; give target only when a visual model is set.");
        return string.Join("\n", parts);
    }

    /// <summary>request_app_access {app, reason} (§4.1, board A): one app per ask.</summary>
    async Task<CodeToolResult> RequestApp(CodeSession session, CodeComputerSettings settings, JsonElement a, CancellationToken ct)
    {
        CodeProtocol.Exact(a, "app", "reason");
        var name = S(a, "app").Trim(); var reason = S(a, "reason").Trim();
        if (name.Length == 0) throw new ArgumentException("Name the app, such as Paint.");
        var host = ComputerHost;
        var open = host.RunningApps();
        // §4.3: asking for Mason itself is refused by name, not answered with "no such app".
        if (CodeComputer.Match(open.Where(x => x.Mason).Select(x => x with { Mason = false }), name) != null) throw new UnauthorizedAccessException(CodeComputerText.Itself);
        var running = CodeComputer.Match(open, name);
        var app = running ?? host.Installed(name) ?? throw new InvalidOperationException("No app called " + name + " is open or installed. Ask the user to open it, then call request_app_access again.");
        if (app.Mason) throw new UnauthorizedAccessException(CodeComputerText.Itself);
        if (settings.IsDenied(app.Id)) throw new UnauthorizedAccessException(CodeComputerText.Denied(app.Name));
        string Level(CodeComputerTarget t) => t.Tier switch { CodeComputerTier.ViewOnly => "view only", CodeComputerTier.ClickOnly => "click only", _ => "full" };
        CodeComputerResult Answer(CodeComputerTarget t, string how) => new(t.Name, [new(CodeComputer.AccessTool, "request_app_access " + t.Name + ": " + how + " (" + Level(t) + ")", how switch
        {
            "refused" => "✕ Not allowed to use " + t.Name,
            _ => "Allowed to use " + t.Name + (how.Contains("always") ? " always" : " this session")
        }, how == "refused" ? CodeComputerStep.Failed : CodeComputerStep.Done, t.Name)]);
        async Task<CodeComputerTarget> Open(CodeComputerTarget t)
        {
            if (t.ProcessId != 0) return t;
            var opened = await host.Launch(t, ct);
            if (opened != null && opened.Id != t.Id) CodeComputerAllows.Allow(session.Id, opened.App);
            return opened ?? t;
        }
        if (CodeComputer.Allowed(session.Id, settings, app.Id))
        {
            var ready = await Open(app);
            CodeComputer.For(session.Id).Hidden?.Show(x => x.Id == ready.Id || x.Id == app.Id);
            var known = Answer(ready, settings.IsAlwaysAllowed(app.Id) ? "allowed always" : "allowed for this session");
            return new(known.Json()) { ModelContent = known.ModelText() + LevelNote(ready) };
        }
        if (Unattended) throw new UnauthorizedAccessException(app.Name + " is not allowed, and no one can answer during this run. " + CodeAsks.NobodyToAsk);
        if (reason.Length == 0) throw new ArgumentException("Give the reason the user sees.");
        var limit = CodeComputer.LimitLine(app.Tier, app.Name);
        // §4.1: Full access does not skip this ask; only Always allow does.
        var ask = new CodeApproval(CodeComputer.AccessTool, CodeComputerText.AskTitle(app.Name), reason)
            { Title = CodeComputerText.AskTitle(app.Name), Choices = CodeComputerText.Choices, Subject = app.Id, Limit = limit, Warning = app.Warning };
        session.State = "Awaiting review"; session.Detail = "Review required · " + app.Name; store.Save(session); Changed();
        bool allowed = await AskUser(ask, ct); ct.ThrowIfCancellationRequested(); session.State = "Running";
        int pick = ask.Chosen >= 0 ? ask.Chosen : allowed ? 0 : 2;
        if (!allowed || pick == 2)
        {
            var refused = Answer(app, "refused");
            return new(refused.Json(), Failed: true) { ModelContent = refused.ModelText() + "\nThe user did not allow " + app.Name + ". Don't use it; do the work another way or ask the user." };
        }
        if (pick == 1) CodeComputerSettings.AlwaysAllow(store.SettingsRoot, app.App);
        else CodeComputerAllows.Allow(session.Id, app.App);
        var opened = await Open(app);
        CodeComputer.For(session.Id).Hidden?.Show(x => x.Id == opened.Id || x.Id == app.Id);
        var given = Answer(opened, pick == 1 ? "allowed always" : "allowed for this session");
        return new(given.Json()) { ModelContent = given.ModelText() + LevelNote(opened) };
    }

    static string LevelNote(CodeComputerTarget app) => app.Tier switch
    {
        CodeComputerTier.ViewOnly => "\n" + CodeComputerText.ViewOnly(app.Name) + " Use the browser tools for web pages.",
        CodeComputerTier.ClickOnly => "\n" + CodeComputerText.ClickOnly(app.Name) + " Use run_command or run_shell for commands.",
        _ => "\nTake a screenshot to see it."
    };
}
