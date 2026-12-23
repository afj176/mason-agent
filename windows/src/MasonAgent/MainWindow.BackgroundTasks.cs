using System.IO;
using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Mason;

/// <summary>B1–B6 in the app: starting a request in the background, the Background panel (runs with state pills,
/// newest first, live), the Done card that applies chosen files from the run's worktree, and the notifications.</summary>
public sealed partial class MainWindow
{
    readonly DispatcherTimer backgroundTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    CodeBackground.Watcher? backgroundWatcher;
    /// <summary>The run the Background panel should open on (set by a notification), or null.</summary>
    Guid? backgroundFocus;
    /// <summary>Opens the Background panel on one run; assigned by the code workspace.</summary>
    Action<Guid>? openBackgroundRun;
    /// <summary>Opens a background run's thread read-only in a viewer tab, beside a foreground run that keeps going.</summary>
    Action<CodeSession>? openRunBeside;
    /// <summary>Opens the Background list for the current project (from Project settings, like macOS and Linux).</summary>
    Action? openBackgroundList;
    /// <summary>Whether a foreground run is going, so switching sessions would interrupt nothing but is not allowed.</summary>
    bool ForegroundBusy => codeOperation != null;

    /// <summary>A background run's own thread, read-only, in a tab of the current session: your requests, the replies
    /// and the Worked cards with their steps. It follows the run live.</summary>
    void BackgroundRunViewer(CodeTab model, CodeViewerEntry entry, ContentControl host, Action save, Action<string, string> open)
    {
        var run = Guid.TryParse(model.Target, out var id) ? codeStore?.Find(id) : null;
        if (run == null) { host.Content = CodeScroll(Stack(Heading("Background run", 19), CodeNote("This run's session is not in the list any more. It may have been discarded."))); return; }
        string shownKey = "";
        void Render()
        {
            string key = run.Turns.Count + "|" + run.Activities.Count + "|" + run.State + "|" + run.Turns.LastOrDefault()?.Text.Length + "|" + string.Join(",", run.Activities.Select(a => a.State));
            if (key == shownKey) return; shownKey = key;
            var thread = new StackPanel { Spacing = 14, Padding = new Thickness(20, 16, 20, 24), MaxWidth = 760 };
            thread.Children.Add(CodeNote("Background run · read-only · " + run.State, 12));
            for (int i = 0; i < run.Turns.Count; i++)
            {
                var turn = run.Turns[i];
                if (turn.Text.Trim().Length == 0) continue;
                if (turn.Role == "user")
                {
                    var bubble = RequestBubble(turn.Text); bubble.HorizontalAlignment = HorizontalAlignment.Right; thread.Children.Add(bubble);
                    int end = run.Turns.Skip(i + 1).FirstOrDefault(t => t.Role == "user")?.FirstActivity ?? run.Activities.Count;
                    if (end > turn.FirstActivity)
                        // Files open from the run's own worktree; the viewer never edits it.
                        thread.Children.Add(WorkedCard(run, turn.FirstActivity, end, false, preferences.FullStepDetails, null, _ => { }, (kind, target) => { if (kind == "web") open(kind, target); }));
                }
                else thread.Children.Add(CodeMarkdown(turn.Text));
            }
            host.Content = new ScrollViewer { Content = thread, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        }
        entry.Refresh = Render;
        Render();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => entry.Refresh?.Invoke();
        host.Loaded += (_, _) => timer.Start(); host.Unloaded += (_, _) => timer.Stop();
        timer.Start();
        entry.ReleaseBrowser += () => timer.Stop();
    }

    /// <summary>B7: the connections a background run uses. A model the user is not serving any more is replaced by a
    /// running one that serves the same file; Mason never starts or stops a model for it.</summary>
    TaskModelOptions BackgroundModels(CodeSession session, Guid mainId)
    {
        var choices = Store.Read<List<AiEndpointProfile>>("ai-connections.json") ?? [];
        TaskModelConnection Binding(Guid selectedId)
        {
            var profile = choices.SingleOrDefault(p => p.Id == selectedId) ?? throw new InvalidOperationException("A selected model connection was removed.");
            var live = modelServing.Running.FirstOrDefault(s => s.Profile.Id == selectedId && s.Owner.IsRunning);
            if (live == null && ModelRecords.LaunchedFile(Store.Root, selectedId) is { } file)
                live = modelServing.Running.FirstOrDefault(s => s.Owner.IsRunning && s.Model.Path.Equals(file, StringComparison.OrdinalIgnoreCase));
            var key = aiSessionKeys.TryGetValue(selectedId, out var sessionKey) ? (string.IsNullOrEmpty(sessionKey) ? "" : Store.Protect(sessionKey)) : profile.Secret;
            return new(LocalAiClient.ValidateEndpoint((live?.Profile ?? profile).Endpoint).AbsoluteUri, live?.Profile.Model ?? profile.Model, key, live?.Owner.Lifetime);
        }
        return new TaskModelOptions(Binding(mainId), CodeThinking.ForCode(session));
    }

    /// <summary>What a notification about a session carries: a click on it opens that session.</summary>
    static string NotifiedSession(CodeSession session) => "session=" + session.Id.ToString("N");

    /// <summary>B3 and B5: every second, copies background runs into the session list and tells the user when one is done or
    /// needs an OK. <paramref name="synced"/> gets the sessions that changed.</summary>
    void WatchBackground(CodeStore store, Action<IReadOnlyList<CodeSession>> synced)
    {
        var tasks = new LocalTasks(Store.Root);
        backgroundWatcher = new CodeBackground.Watcher(tasks, (id, kind) =>
        {
            try
            {
                var spec = tasks.Spec(id);
                var window = WinRT.Interop.WindowNative.GetWindowHandle(this);
                var detail = kind == CodeBackground.Watcher.DoneKind ? CodeBackground.Line(tasks.Status(id)) : CodeBackground.Line(tasks.Status(id));
                Notifications.Show(CodeBackground.Watcher.Words(spec.Name, kind), detail, window, kind == CodeBackground.Watcher.DoneKind ? PoseReview : PoseApproval, "background=" + id.ToString("N"));
                TaskbarStatus.Show(window, TaskbarStatus.Kind.NeedsYou);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException) { }
        });
        Notifications.Invoked += argument =>
        {
            int at = argument.IndexOf('=');
            if (at < 0 || argument[..at] is not ("background" or "session") || !Guid.TryParseExact(argument[(at + 1)..], "N", out var id)) return;
            bool background = argument.StartsWith("background", StringComparison.Ordinal);
            DispatcherQueue.TryEnqueue(() =>
            {
                Activate();
                if (background) { openBackgroundRun?.Invoke(id); return; }
                try { if (store.Find(id) is { } about) openCodeSession?.Invoke(about); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
            });
        };
        // The folder is looked at off the UI thread each second; while a run is active or after a task's status file
        // changed, the journals are read off the UI thread too, and only copying them into the sessions happens here.
        bool checking = false; string? seen = null;
        backgroundTimer.Tick += async (_, _) =>
        {
            if (checking) return;
            checking = true;
            try
            {
                var (stamp, active) = await Task.Run(() => BackgroundStamp(Store.Root));
                if (!active && stamp == seen) return;
                seen = stamp;
                var updates = await Task.Run(() => CodeBackground.ReadUpdates(store, tasks));
                var changed = updates.Count > 0 ? CodeBackground.Apply(store, updates) : [];
                if (changed.Count > 0) synced(changed);
                backgroundWatcher.Poll();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
            finally { checking = false; }
        };
        backgroundTimer.Start();
        Closed += (_, _) => backgroundTimer.Stop();
    }

    /// <summary>Every background task's status file write time (and whether it is hidden), and whether any status says
    /// the run is still going. Read off the UI thread; an unreadable status counts as active so it is synced.</summary>
    static (string Stamp, bool Active) BackgroundStamp(string profile)
    {
        var root = Path.Combine(Path.GetFullPath(profile), "background-tasks");
        if (!Directory.Exists(root)) return ("", false);
        var stamp = new System.Text.StringBuilder(); bool active = false;
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            var status = Path.Combine(folder, "status.json");
            if (!File.Exists(status)) continue;
            stamp.Append(Path.GetFileName(folder)).Append(File.GetLastWriteTimeUtc(status).Ticks).Append(File.Exists(Path.Combine(folder, "hidden.json")) ? 'h' : '-').Append(';');
            if (active) continue;
            try
            {
                using var stream = new FileStream(status, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var text = new StreamReader(stream).ReadToEnd();
                active = text.Contains("\"Running\"", StringComparison.Ordinal) || text.Contains("\"Starting\"", StringComparison.Ordinal) || text.Contains("\"Waiting for approval\"", StringComparison.Ordinal);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { active = true; }
        }
        return (stamp.ToString(), active);
    }

    /// <summary>B4: the Background panel. Runs of this project with their state pill, newest first, updating every second.
    /// A run that needs an OK shows what it wants to do; a finished one opens its Done card.</summary>
    FrameworkElement BackgroundTasksView(CodeSession session, CodeViewerEntry entry)
    {
        var tasks = new LocalTasks(Store.Root);
        var project = CodeStore.Home(session);
        var list = new StackPanel { Spacing = 10 };
        var message = CodeNote("");
        Guid? open = backgroundFocus; backgroundFocus = null;
        string signature = "";
        // The Done card's file list is read once per opened run; the checkboxes keep their state across refreshes.
        var cards = new Dictionary<Guid, (StackPanel Body, Dictionary<string, CheckBox> Picks)>();

        static Tone PillTone(string state) => state switch
        {
            CodeBackground.Done => Tone.Good, CodeBackground.NeedsOk => Tone.Warn, CodeBackground.Failed => Tone.Bad,
            CodeBackground.Stopped => Tone.Neutral, _ => Tone.Accent
        };

        void Refresh()
        {
            try
            {
                var runs = CodeBackground.List(tasks, project);
                var statuses = runs.Select(id => (Id: id, Spec: tasks.Spec(id), Status: tasks.Status(id))).ToArray();
                var next = string.Join('|', statuses.Select(r => r.Id.ToString("N")[..8] + CodeBackground.Line(r.Status))) + "#" + open;
                if (next == signature) return;
                signature = next;
                list.Children.Clear();
                if (statuses.Length == 0) { list.Children.Add(CodeNote("No background runs in this project yet. Write a request and choose Run in the background (Ctrl+Shift+Enter).")); return; }
                foreach (var (id, spec, status) in statuses) list.Children.Add(Card(id, spec, status));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { message.Text = e.Message; }
        }

        FrameworkElement Card(Guid id, LocalTaskSpec spec, LocalTaskStatus status)
        {
            var state = CodeBackground.State(status);
            var name = Text(spec.Name, 14); name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; name.TextTrimming = TextTrimming.CharacterEllipsis; name.MaxLines = 1;
            var head = Toolbar(name, Pill(state, PillTone(state)));
            var line = Muted(CodeBackground.Line(status) + (spec.Branch != null ? " · in worktree " + spec.Branch : spec.Warning != null ? " · " + spec.Warning : ""), 12);
            line.TextWrapping = TextWrapping.Wrap; line.MaxLines = 3; line.TextTrimming = TextTrimming.CharacterEllipsis;
            var body = new StackPanel { Spacing = 8 };
            body.Children.Add(head); body.Children.Add(line);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            void OpenRun()
            {
                var mine = status.Session is { } mirror ? codeStore?.Find(mirror) : null;
                if (mine == null) { message.Text = tasks.IsSessionDeleted(id) ? CodeBackground.SessionDeleted : "The run's session is still being added to the list. Try again in a moment."; return; }
                // A foreground run cannot be left mid-way, so the background run opens read-only in a tab beside it.
                if (ForegroundBusy)
                {
                    if (openRunBeside == null) { message.Text = "Mason is running a request in this window. Open the run when it has finished."; return; }
                    openRunBeside(mine); message.Text = "Opened read-only in a tab, because a request is running here. Switch to it fully when that request has finished.";
                    return;
                }
                openCodeSession?.Invoke(mine);
            }
            if (state == CodeBackground.NeedsOk && status.Decision is { } pending)
            {
                actions.Children.Add(Button("Review", async (_, _) => await ReviewBackground(tasks, id, pending, message, Refresh), true));
            }
            if (status.Active) { actions.Children.Add(Button("Open the run", (_, _) => OpenRun())); actions.Children.Add(Button("Stop " + spec.Name, (_, _) => { try { tasks.Cancel(id); message.Text = "Asked " + spec.Name + " to stop."; } catch (Exception e) when (e is IOException or InvalidOperationException) { message.Text = e.Message; } })); }
            else if (open != id) actions.Children.Add(Button(state == CodeBackground.Done ? "Review and apply" : "Details", (_, _) => { open = id; signature = ""; Refresh(); }, state == CodeBackground.Done));
            body.Children.Add(actions);
            if (!status.Active && open == id) body.Children.Add(DoneCard(id, spec, status, OpenRun));
            var card = ChatSurface(body, new Thickness(14, 12, 14, 12));
            if (state == CodeBackground.NeedsOk || open == id) { card.BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentFillColorDefaultBrush"]; card.BorderThickness = new Thickness(1.5); }
            AutomationProperties.SetName(card, spec.Name + ", " + CodeBackground.Line(status));
            return card;
        }

        // B5: "In worktree BRANCH · Mason caught N · verdict", one checkbox per file with +/− and hunks, then
        // Apply N files, Open the run and Discard.
        FrameworkElement DoneCard(Guid id, LocalTaskSpec spec, LocalTaskStatus status, Action openRun)
        {
            if (cards.TryGetValue(id, out var known)) { (known.Body.Parent as Panel)?.Children.Remove(known.Body); return known.Body; }
            var body = new StackPanel { Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
            var picks = new Dictionary<string, CheckBox>(StringComparer.OrdinalIgnoreCase);
            cards[id] = (body, picks);
            var journal = CodeBackground.Journal(tasks, id, status);
            body.Children.Add(CodeNote(CodeBackground.DoneLine(spec, status)));
            var files = new StackPanel { Spacing = 2 };
            var apply = Button("Apply files", (_, _) => { }, true); apply.IsEnabled = false;
            var result = CodeNote("");
            void Count() { int n = picks.Values.Count(c => c.IsChecked == true); apply.Content = n == 1 ? "Apply 1 file" : "Apply " + n + " files"; apply.IsEnabled = n > 0 && spec.Branch != null; }
            body.Children.Add(files);
            files.Children.Add(CodeNote("Reading what it changed…"));
            _ = Load();
            async Task Load()
            {
                try
                {
                    var changed = await Task.Run(() => CodeBackground.Files(spec, journal, entry.Cancellation.Token));
                    files.Children.Clear();
                    if (changed.Length == 0) files.Children.Add(CodeNote("It did not change any files."));
                    foreach (var file in changed)
                    {
                        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                        label.Children.Add(new TextBlock { Text = file.Path, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
                        label.Children.Add(Pill("+" + file.Added, Tone.Good)); label.Children.Add(Pill("−" + file.Removed, Tone.Bad));
                        if (file.Hunks > 0) label.Children.Add(Muted(file.Hunks == 1 ? "1 hunk" : file.Hunks + " hunks", 12));
                        var pick = new CheckBox { Content = label, IsChecked = spec.Branch != null, IsEnabled = spec.Branch != null };
                        AutomationProperties.SetName(pick, file.Path + ", plus " + file.Added + ", minus " + file.Removed);
                        pick.Checked += (_, _) => Count(); pick.Unchecked += (_, _) => Count();
                        picks[file.Path] = pick; files.Children.Add(pick);
                    }
                    if (spec.Branch == null && changed.Length > 0) files.Children.Add(CodeNote("These edits were made in your project folder directly, so there is nothing to apply."));
                    Count();
                }
                catch (OperationCanceledException) { }
                catch (Exception e) { files.Children.Clear(); files.Children.Add(CodeNote("Could not read its changes: " + e.Message)); }
            }
            apply.Click += async (_, _) =>
            {
                var chosen = picks.Where(p => p.Value.IsChecked == true).Select(p => p.Key).ToArray();
                if (chosen.Length == 0) return;
                apply.IsEnabled = false;
                try
                {
                    var lines = await Task.Run(() => CodeBackground.Apply(spec, chosen, entry.Cancellation.Token));
                    result.Text = string.Join("\n", lines);
                    foreach (var path in chosen.Where(p => lines.Contains("Applied " + p))) { picks[path].IsChecked = false; picks[path].IsEnabled = false; }
                }
                catch (Exception e) { result.Text = e.Message; }
                finally { Count(); }
            };
            var discard = Button("Discard", async (_, _) =>
            {
                if (dialogOpen) return;
                dialogOpen = true;
                try
                {
                    var confirm = new ContentDialog
                    {
                        XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = "Discard " + spec.Name + "?",
                        Content = CodeNote(spec.Branch != null ? "Removes the worktree " + spec.Workspace + " and the branch " + spec.Branch + ". Changes you did not apply are lost." : "Removes it from this list. Its edits stay in your project folder."),
                        PrimaryButtonText = "Discard", CloseButtonText = "Keep it", DefaultButton = ContentDialogButton.Close
                    };
                    if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
                    await CodeBackground.Discard(tasks, id, entry.Cancellation.Token);
                    if (status.Session is { } mirror && codeStore?.Find(mirror) is { } mirrored && mirrored.State is not ("Running" or "Awaiting review") && spec.Branch != null)
                        try { codeStore.Delete(mirrored.Id); } catch (Exception e) when (e is IOException or InvalidOperationException) { }
                    message.Text = "Discarded " + spec.Name + ".";
                    open = null; signature = ""; Refresh();
                }
                catch (Exception e) { message.Text = e.Message; }
                finally { dialogOpen = false; }
            });
            body.Children.Add(Row(apply, Button("Open the run", (_, _) => openRun()), discard));
            body.Children.Add(result);
            return body;
        }

        // Workspace terminals are background tasks too: send them a line, end their input or stop them.
        var terminals = new ComboBox { Header = "Workspace terminal", HorizontalAlignment = HorizontalAlignment.Stretch };
        var terminalLine = new TextBox { Header = "Terminal input", MaxLength = 4000 };
        Guid[] terminalIds = [];
        Guid? Terminal() => terminals.SelectedIndex >= 0 && terminals.SelectedIndex < terminalIds.Length ? terminalIds[terminals.SelectedIndex] : null;
        var terminalArea = Stack(terminals, terminalLine, Row(
            Button("Send line", (_, _) => { try { if (Terminal() is { } t) { tasks.SendLine(t, terminalLine.Text); terminalLine.Text = ""; } } catch (Exception e) { message.Text = e.Message; } }),
            Button("End input", (_, _) => { try { if (Terminal() is { } t) tasks.SendLine(t, null); } catch (Exception e) { message.Text = e.Message; } }),
            Button("Stop", (_, _) => { try { if (Terminal() is { } t) tasks.Cancel(t); } catch (Exception e) { message.Text = e.Message; } })));
        terminalArea.Visibility = Visibility.Collapsed;
        void RefreshTerminals()
        {
            try
            {
                var active = tasks.All(project).Where(id => tasks.Spec(id).Terminal != null && tasks.Status(id).Active).ToArray();
                if (active.SequenceEqual(terminalIds)) return;
                var keep = Terminal(); terminalIds = active;
                terminals.ItemsSource = active.Select(id => tasks.Spec(id).Prompt + " · " + id.ToString("N")[..8]).ToArray();
                terminals.SelectedIndex = keep is { } k && Array.IndexOf(active, k) is >= 0 and var at ? at : active.Length > 0 ? 0 : -1;
                terminalArea.Visibility = active.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { }
        }
        var startTerminal = Button("Start workspace terminal", async (_, _) =>
        {
            if (session.Mode != "build" || session.Permission < CodePermission.Auto) { message.Text = "Select Auto in Build to start a workspace terminal."; return; }
            var executable = new TextBox { Header = "Executable", Text = "cmd.exe" };
            var args = new TextBox { Header = "Argument array", Text = "[\"/D\",\"/Q\"]" };
            await Form("Start a terminal", Stack(executable, args), "Start", () =>
            {
                string[] given;
                try { given = System.Text.Json.JsonSerializer.Deserialize<string[]>(args.Text) ?? []; }
                catch (System.Text.Json.JsonException) { throw new ArgumentException("Write the arguments as a list, for example [\"/D\",\"/Q\"]."); }
                var command = new TerminalLaunch(executable.Text.Trim(), given, ".");
                tasks.Start(Path.Combine(AppContext.BaseDirectory, "mason.exe"), session.Workspace, "Terminal · " + command.Executable, "", "terminal", CodePermission.Auto, terminal: command);
                RefreshTerminals();
            });
        });
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => { Refresh(); RefreshTerminals(); };
        var page = Stack(Heading("Background"), CodeNote(CodeBackground.Caption), list, message, terminalArea, startTerminal);
        page.Padding = new Thickness(18);
        page.Loaded += (_, _) => { Refresh(); RefreshTerminals(); timer.Start(); };
        page.Unloaded += (_, _) => timer.Stop();
        entry.Refresh = () => { if (backgroundFocus is { } focus) { open = focus; backgroundFocus = null; } signature = ""; Refresh(); };
        return CodeScroll(page);
    }

    /// <summary>"Needs your OK": what the run wants to do, with Allow once and Decline, answered through its decision file.</summary>
    async Task ReviewBackground(LocalTasks tasks, Guid id, TaskDecision request, TextBlock message, Action refresh)
    {
        if (dialogOpen) return;
        dialogOpen = true;
        try
        {
            // The whole request, as a question in the thread shows it: a dialog scrolls, so nothing is left out.
            var asked = new TextBlock { Text = CodeVisible.Text(request.Approval.Description), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            if (CodeCommandRules.IsCommandTool(request.Approval.Tool)) { asked.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"); asked.FontSize = 12.5; }
            var body = Stack(asked, CodeNote(CodeVisible.Text(request.Approval.Detail)));
            if (request.Approval.Jpeg is { } jpeg)
            {
                using var bytes = new MemoryStream(Convert.FromBase64String(jpeg)); using var stream = bytes.AsRandomAccessStream();
                var image = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(); await image.SetSourceAsync(stream); body.Children.Add(new Image { Source = image, MaxHeight = 220 });
            }
            // A question with choices offers one button each, the same as a run in the foreground.
            var choices = CodeApprovalChoices.Of(request.Approval);
            var dialog = new ContentDialog { XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = tasks.Spec(id).Name + " needs your OK", Content = CodeScroll(body),
                PrimaryButtonText = "Allow once", SecondaryButtonText = "Decline", CloseButtonText = "Later" };
            if (choices.Length is 2 or 3)
            {
                dialog.Title = tasks.Spec(id).Name + ": " + (CodeApprovalChoices.Title(request.Approval) ?? "needs your OK");
                dialog.PrimaryButtonText = choices[0];
                if (choices.Length == 3) { dialog.SecondaryButtonText = choices[1]; dialog.CloseButtonText = choices[2]; }
                else { dialog.SecondaryButtonText = choices[1]; dialog.CloseButtonText = "Later"; }
            }
            var result = await dialog.ShowAsync();
            if (choices.Length is 2 or 3)
            {
                int chosen = result switch { ContentDialogResult.Primary => 0, ContentDialogResult.Secondary => 1, _ => choices.Length == 3 ? 2 : -1 };
                if (chosen >= 0) tasks.Decide(id, request.Id, chosen < choices.Length - 1, chosen);
            }
            else if (result != ContentDialogResult.None) tasks.Decide(id, request.Id, result == ContentDialogResult.Primary);
            refresh();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException) { message.Text = e.Message; }
        finally { dialogOpen = false; }
    }
}
