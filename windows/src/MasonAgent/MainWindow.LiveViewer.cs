using System.IO;
using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Mason;

// The step detail pieces (steps-and-rewind.md §1, §2): the viewer's shelf chips, diffs, command output, reads, pages and
// helper rows. The Moments feed that used them is gone; steps now open in place under "Worked …".
public sealed partial class MainWindow
{
    /// <summary>Redraws the viewer's header (the shelf of open pages) when a page opens or closes.</summary>
    Action? liveSurfaceChanged;

    /// <summary>One item on the viewer's shelf: a view that is open, or something the run made. Selected is outlined; open views can close.</summary>
    static FrameworkElement ShelfChip(string label, bool selected, Action show, Action? close)
    {
        var name = new Button { Content = new TextBlock { Text = label, FontSize = 12.5, MaxWidth = 180, TextTrimming = TextTrimming.CharacterEllipsis }, Padding = new Thickness(10, 5, close == null ? 10 : 4, 5), MinHeight = 32, Style = Token("SubtleButtonStyle"), VerticalAlignment = VerticalAlignment.Center };
        name.Click += (_, _) => show();
        AutomationProperties.SetName(name, (selected ? "Showing " : "Show ") + label);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
        row.Children.Add(name);
        if (close != null)
        {
            var x = new Button { Content = new TextBlock { Text = "✕", FontSize = 10 }, Padding = new Thickness(6, 4, 8, 4), MinHeight = 32, MinWidth = 24, Style = Token("SubtleButtonStyle"), VerticalAlignment = VerticalAlignment.Center };
            x.Click += (_, _) => close();
            AutomationProperties.SetName(x, "Close " + label); ToolTipService.SetToolTip(x, "Close " + label);
            row.Children.Add(x);
        }
        var chip = ThemedBorder(selected
            ? "BorderBrush='{ThemeResource AccentFillColorDefaultBrush}' BorderThickness='1.5' CornerRadius='8' Background='{ThemeResource CardBackgroundFillColorDefaultBrush}'"
            : "BorderBrush='{ThemeResource CardStrokeColorDefaultBrush}' BorderThickness='1' CornerRadius='8' Background='{ThemeResource CardBackgroundFillColorSecondaryBrush}'");
        chip.Child = row;
        return chip;
    }

    /// <summary>The TabView still hosts every view; the viewer's own header replaces its strip.</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TabView, FrameworkElement> hiddenStrips = new();
    static void HideTabStrip(TabView tabs)
    {
        if (hiddenStrips.TryGetValue(tabs, out var known)) { if (known.Visibility != Visibility.Collapsed) known.Visibility = Visibility.Collapsed; return; }
        static FrameworkElement? Find(DependencyObject node, string name)
        {
            if (node is FrameworkElement element && element.Name == name) return element;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (Find(VisualTreeHelper.GetChild(node, i), name) is { } found) return found;
            return null;
        }
        if (Find(tabs, "TabContainerGrid") is { } strip) { strip.Visibility = Visibility.Collapsed; hiddenStrips.AddOrUpdate(tabs, strip); }
    }

    static FrameworkElement HeaderRow(FrameworkElement left, FrameworkElement middle, FrameworkElement right)
    {
        var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(14, 10, 10, 10) };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        left.VerticalAlignment = VerticalAlignment.Center; middle.VerticalAlignment = VerticalAlignment.Center; right.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(left); Grid.SetColumn(middle, 1); grid.Children.Add(middle); Grid.SetColumn(right, 2); grid.Children.Add(right);
        return grid;
    }

    static string Ago(DateTimeOffset at)
    {
        var span = DateTimeOffset.UtcNow - at;
        return span.TotalSeconds < 45 ? "just now" : span.TotalMinutes < 60 ? $"{Math.Max(1, (int)span.TotalMinutes)} m" : span.TotalHours < 24 ? $"{(int)span.TotalHours} h" : at.ToLocalTime().ToString("MMM d");
    }

    static CodeChange? ChangeFor(CodeSession session, string path) =>
        session.Changes.LastOrDefault(c => !c.Restored && string.Equals(CodeScenes.Normalize(c.Path), path, StringComparison.OrdinalIgnoreCase));

    static CodeHelperRun? HelperFor(CodeSession session, CodeActivity call)
    {
        try { return session.Helpers.LastOrDefault(h => h.ActivityId == call.Id); } catch (InvalidOperationException) { return null; }
    }

    /// <summary>The helper's own compact rows: reads, edits with +/−, Mason caught and checks.</summary>
    static FrameworkElement HelperRows(CodeHelperRun helper, bool dark)
    {
        var rows = new StackPanel { Spacing = 4 };
        foreach (var step in helper.Activities.ToArray())
        {
            var kind = CodeScenes.KindOf(step.Tool);
            var path = CodeScenes.PathOf(step);
            string words = kind switch
            {
                CodeSceneKind.Read => (step.Tool is "list_files" or "search_files" or "search_text" or "search_next" or "semantic_search" ? "Searched " : "Read ") + (path ?? CodeScenes.Argument(step, "query") ?? ""),
                CodeSceneKind.Edit => (step.Tool == "create_file" || step.Tool == "write_file" && step.Result.StartsWith("Created ", StringComparison.Ordinal) ? "Created " : "Changed ") + (path ?? ""),
                CodeSceneKind.Command => "Ran " + CodeActivityText.Command(step),
                CodeSceneKind.Page => "Checked " + (path ?? "the page"),
                CodeSceneKind.Computer => CodeComputerResult.Read(step.Result) is { } used ? string.Join(" · ", used.Steps.Select(s => s.Words)) : "Asked to use an app",
                _ => step.Tool.Replace('_', ' ')
            };
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var label = Text(words.Length > 90 ? words[..89] + "…" : words, 12.5); label.TextTrimming = TextTrimming.CharacterEllipsis; label.MaxLines = 1;
            line.Children.Add(new TextBlock { Text = CodeScenes.Failed(step) ? "✕" : step.State == "Completed" ? "✓" : "·", FontSize = 12, Foreground = ModelTones.InkBrush(CodeScenes.Failed(step) ? Tone.Bad : Tone.Good, dark) });
            line.Children.Add(label);
            if (kind == CodeSceneKind.Edit && step.State == "Completed" && path != null && helper.Changed.FirstOrDefault(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) is { } changed)
            { line.Children.Add(Pill("+" + changed.Added, Tone.Good)); if (changed.Removed > 0) line.Children.Add(Pill("−" + changed.Removed, Tone.Bad)); }
            if (step.State == "Denied") line.Children.Add(Pill(StateWords(step.State), Tone.Bad));
            else if (kind == CodeSceneKind.Command && step.State == "Completed" && CodeScenes.Command(step).ExitCode is { } exit && exit != 0) line.Children.Add(Pill("Exit " + exit, Tone.Warn));
            rows.Children.Add(line);
            if (step.State == "Denied" && step.Result.Length > 0) { var why = Muted(step.Result, 12); why.TextWrapping = TextWrapping.Wrap; why.MaxLines = 2; rows.Children.Add(why); }
        }
        foreach (var entry in helper.Caught.ToArray()) rows.Children.Add(Row(Pill(CodeCaught.Label(entry.Kind), Tone.Accent), Muted(entry.Detail, 12)));
        foreach (var check in helper.Report?.Checks ?? CodeHelpers.Checks(helper.Activities.ToArray()))
            rows.Children.Add(Row(Pill(check.Passed ? "check passed" : "check failed", check.Passed ? Tone.Good : Tone.Bad), Muted(check.What, 12)));
        if (rows.Children.Count == 0) rows.Children.Add(Muted("Starting with a fresh context…", 12));
        return rows;
    }

    static IEnumerable<int> Indices(CodeScene scene) => Enumerable.Range(scene.First, scene.Count);

    /// <summary>Mason's own words for why it started this scene: the update it sent with the scene's first call.</summary>
    static string Why(CodeSession session, CodeScene scene)
    {
        var text = session.Turns.FirstOrDefault(t => t.Role == "assistant" && t.ActivityCount > 0 && scene.Contains(t.FirstActivity))?.Text.Trim() ?? "";
        return text.Length > 360 ? text[..359] + "…" : text;
    }

    static FrameworkElement WhyLine(string text)
    {
        var bar = ThemedBorder("Background='{ThemeResource AccentFillColorDefaultBrush}' Width='3' CornerRadius='2'");
        var words = Muted(text, 13); words.TextWrapping = TextWrapping.Wrap;
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(bar); Grid.SetColumn(words, 1); grid.Children.Add(words);
        return grid;
    }

    /// <summary>One tool call as the old Activity list showed it: what ran, how it was authorised, and what came back.</summary>
    static FrameworkElement ActivityCard(CodeSession session, int index, bool raw)
    {
        var activity = session.Activities[index];
        var result = raw ? activity.Result : CodeActivityText.Result(activity);
        var value = result.Length > 12000 ? result[..12000] + "\n[Viewer clipped to 12,000 characters; full result remains in the session.]" : result;
        var toolName = Text(activity.Tool.Replace('_', ' '), 15); toolName.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var card = Stack(Toolbar(toolName, activity.State == "Skipped" ? Pill("↻ Skipped · repeated", Tone.Warn) : Badge(activity.State)), CodeNote(activity.Authorization));
        card.Spacing = 8;
        card.Children.Add(ChatInline(raw ? activity.Arguments : CodeActivityText.Command(activity), 12, true));
        if (value.Length > 0) card.Children.Add(ChatInline(value, 13, true));
        return ChatSurface(card, new Thickness(14, 10, 14, 12));
    }

    static Tone StateTone(string state) => state switch { "Completed" => Tone.Good, "Running" or "Pending" => Tone.Accent, "Skipped" => Tone.Warn, "Failed" or "Denied" or "Outcome unknown" => Tone.Bad, _ => Tone.Neutral };
    static string StateWords(string state) => state switch { "Denied" => "Declined", "Skipped" => "Repeat skipped", _ => state };

    static StackPanel PillRow(params FrameworkElement?[] pills)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var pill in pills) if (pill != null) row.Children.Add(pill);
        return row;
    }

    static (int Added, int Removed) LineCounts(CodeChange change)
    {
        int added = 0, removed = 0;
        foreach (var line in CodeProtocol.Diff(change.Before, change.After)) { if (line.Kind == '+') added++; else if (line.Kind == '-') removed++; }
        return (added, removed);
    }

    static FrameworkElement DiffBlock(CodeChange change, bool dark, int limit = 160)
    {
        var rows = new StackPanel();
        int count = 0;
        bool contrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        foreach (var line in CodeProtocol.Diff(change.Before, change.After))
        {
            if (++count > limit) { rows.Children.Add(Muted("More lines below · open the file or Review to see all of it", 12)); break; }
            if (line.Kind == '@') { var gap = Muted("⋯ " + line.Text, 12); gap.Margin = new Thickness(8, 3, 8, 3); rows.Children.Add(gap); continue; }
            var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(6, 1, 10, 1) };
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(40) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var number = new TextBlock { Text = (line.After ?? line.Before)?.ToString() ?? "", FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, Opacity = .6, HorizontalTextAlignment = TextAlignment.Right };
            var text = new TextBlock { Text = (line.Kind == ' ' ? "  " : line.Kind + " ") + line.Text, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, IsTextSelectionEnabled = true };
            grid.Children.Add(number); Grid.SetColumn(text, 1); grid.Children.Add(text);
            if (line.Kind != ' ' && !contrast) grid.Background = ModelTones.FillBrush(line.Kind == '+' ? Tone.Good : Tone.Bad, dark);
            AutomationProperties.SetName(grid, (line.Kind == '+' ? "Added line " : line.Kind == '-' ? "Removed line " : "Line ") + (line.After ?? line.Before) + ": " + line.Text);
            rows.Children.Add(grid);
        }
        var scroll = new ScrollViewer { Content = rows, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled };
        var frame = ThemedBorder("BorderBrush='{ThemeResource CardStrokeColorDefaultBrush}' BorderThickness='1' CornerRadius='6' Padding='0,4,0,4'");
        frame.Child = scroll;
        return frame;
    }

    void EditLens(CodeSession session, CodeScene scene, StackPanel body, Action<string, string> open, bool dark, string? only = null)
    {
        var calls = Indices(scene).Select(i => session.Activities[i]).ToArray();
        var paths = calls.Select(CodeScenes.PathOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (only != null) paths = paths.Where(p => string.Equals(p, only, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var path in paths)
        {
            var mine = calls.Where(a => string.Equals(CodeScenes.PathOf(a), path, StringComparison.OrdinalIgnoreCase)).ToArray();
            var change = session.Changes.LastOrDefault(c => !c.Restored && string.Equals(CodeScenes.Normalize(c.Path), path, StringComparison.OrdinalIgnoreCase));
            var name = Text(path, 14); name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; name.TextTrimming = TextTrimming.CharacterEllipsis;
            FrameworkElement? counts = null, extra = null;
            if (change != null)
            {
                var (added, removed) = LineCounts(change);
                counts = PillRow(change.Before == null ? Badge("new file") : null, Pill("+" + added, Tone.Good), removed > 0 ? Pill("−" + removed, Tone.Bad) : null);
            }
            if (mine.LastOrDefault(CodeScenes.Failed) is { } failure) extra = Pill(StateWords(failure.State), StateTone(failure.State));
            else if (mine.Any(a => a.State is "Running" or "Pending")) extra = Pill("Writing…", Tone.Accent);
            var target = change?.Path ?? path;
            var actions = Row(CodeLink("Open file", (_, _) => open("file", target)));
            body.Children.Add(Toolbar(Row(name, PillRow(counts, extra)), actions));
            if (change != null)
            {
                body.Children.Add(DiffBlock(change, dark));
                body.Children.Add(Muted(change.Before == null ? "The whole file, as this session wrote it." : "Everything this session has changed in the file so far, against its original.", 12));
            }
            else if (mine.LastOrDefault() is { } last && CodeActivityText.Result(last) is { Length: > 0 } result)
                body.Children.Add(CodeNote(result.Length > 800 ? result[..800] + "…" : result));
        }
        foreach (var other in calls.Where(a => only == null && CodeScenes.PathOf(a) == null)) body.Children.Add(ActivityCard(session, session.Activities.IndexOf(other), false));
        if (session.Changes.Any(c => !c.Restored)) body.Children.Add(Row(CodeLink("Review all changes", (_, _) => open("changes", ""))));
    }

    static void CommandLens(CodeSession session, CodeScene scene, StackPanel body)
    {
        var indices = Indices(scene).ToArray();
        const int shown = 6;
        if (indices.Length > shown) body.Children.Add(Muted($"{indices.Length - shown} earlier commands are under Step details.", 12));
        foreach (int i in indices.Skip(Math.Max(0, indices.Length - shown)))
        {
            var call = session.Activities[i];
            var summary = CodeScenes.Command(call);
            var command = CodeActivityText.Command(call);
            var line = CodeBadge(command.Length > 160 ? command[..159] + "…" : command);
            var pills = PillRow(
                // A nonzero exit is a normal result (harness-speed §6): "Exit N", not a broken step.
                summary.ExitCode is { } exit ? Pill("Exit " + exit, exit == 0 ? Tone.Good : Tone.Warn) : Pill(StateWords(call.State), StateTone(call.State)),
                summary.Passed is { } passed ? Pill(passed + " passed", Tone.Good) : null,
                summary.Failed is { } failedCount && failedCount > 0 ? Pill(failedCount + " failed", Tone.Bad) : null,
                summary.Truncated ? Pill("output clipped", Tone.Warn) : null,
                call.State == "Skipped" ? Pill("Repeat skipped", Tone.Warn) : null);
            var card = Stack(line, pills);
            card.Spacing = 8;
            if (call.Authorization.Length > 0) card.Children.Add(Muted(call.Authorization, 12));
            foreach (var failure in summary.Failures)
            {
                var bar = ThemedBorder("Background='{ThemeResource SystemFillColorCriticalBrush}' Width='3' CornerRadius='2'");
                var words = CodeSource(failure, 12); words.TextWrapping = TextWrapping.Wrap;
                var grid = new Grid { ColumnSpacing = 10 };
                grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                grid.Children.Add(bar); Grid.SetColumn(words, 1); grid.Children.Add(words);
                card.Children.Add(grid);
            }
            var output = summary.Output.TrimEnd();
            if (output.Length > 0)
            {
                int lines = output.Count(c => c == '\n') + 1;
                var tail = output.Length > 8000 ? "[earlier output omitted · full output is under Raw]\n" + output[^8000..] : output;
                var text = CodeSource(tail, 12); text.TextWrapping = TextWrapping.NoWrap;
                var scroll = new ScrollViewer { Content = text, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 360 };
                bool open = summary.Failures.Length == 0 && (summary.ExitCode is not (null or 0) || call.State is "Running" or "Pending");
                card.Children.Add(new Expander { Header = lines == 1 ? "Output · 1 line" : $"Output · {lines} lines", Content = scroll, IsExpanded = open, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
            }
            body.Children.Add(ChatSurface(card, new Thickness(14, 12, 14, 12)));
        }
    }

    static void ReadLens(CodeSession session, CodeScene scene, StackPanel body)
    {
        var calls = Indices(scene).Select(i => session.Activities[i]).ToArray();
        bool Search(CodeActivity a) => a.Tool is "search_files" or "search_text" or "search_next" or "semantic_search" or "list_files";
        int files = calls.Where(a => !Search(a)).Select(CodeScenes.PathOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Count();
        int searches = calls.Count(Search);
        body.Children.Add(PillRow(files > 0 ? Badge(files == 1 ? "1 file" : files + " files") : null, searches > 0 ? Badge(searches == 1 ? "1 search" : searches + " searches") : null,
            calls.Count(CodeScenes.Failed) is > 0 and var failed ? Pill(failed + " failed", Tone.Bad) : null));
        var folders = CodeScenes.Folders(calls);
        if (folders.Length > 1)
        {
            body.Children.Add(Text("Where Mason looked", 14));
            var grid = new Grid { ColumnSpacing = 10, RowSpacing = 4 };
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(160) }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            int max = folders.Max(f => f.Count), row = 0;
            foreach (var (folder, count) in folders.Take(8))
            {
                grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
                var name = CodeSource(folder, 12); name.TextTrimming = TextTrimming.CharacterEllipsis; name.TextWrapping = TextWrapping.NoWrap;
                var bar = ThemedBorder("Background='{ThemeResource AccentFillColorDefaultBrush}' Height='8' CornerRadius='4' HorizontalAlignment='Left' VerticalAlignment='Center'");
                bar.Width = Math.Max(8, 220.0 * count / max);
                var number = Muted(count.ToString(), 12);
                Grid.SetRow(name, row); Grid.SetRow(bar, row); Grid.SetColumn(bar, 1); Grid.SetRow(number, row); Grid.SetColumn(number, 2);
                grid.Children.Add(name); grid.Children.Add(bar); grid.Children.Add(number);
                AutomationProperties.SetName(bar, $"{folder}: {count}");
                row++;
            }
            body.Children.Add(grid);
        }
        var list = new StackPanel { Spacing = 6 };
        foreach (var call in calls)
        {
            string subject = CodeScenes.Argument(call, "query") ?? CodeScenes.Argument(call, "pattern") ?? CodeScenes.Argument(call, "symbol") ?? CodeActivityText.Command(call);
            var verb = Muted(call.Tool.Replace('_', ' '), 12); verb.VerticalAlignment = VerticalAlignment.Center;
            var what = CodeSource(subject.Length > 140 ? subject[..139] + "…" : subject, 12); what.TextWrapping = TextWrapping.Wrap;
            var line = new Grid { ColumnSpacing = 10 };
            line.ColumnDefinitions.Add(new() { Width = new GridLength(110) }); line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            line.Children.Add(verb); Grid.SetColumn(what, 1); line.Children.Add(what);
            if (call.State != "Completed") { var pill = Pill(StateWords(call.State), StateTone(call.State)); Grid.SetColumn(pill, 2); line.Children.Add(pill); }
            list.Children.Add(line);
            if (Search(call) && call.State == "Completed")
            {
                var hits = CodeActivityText.Result(call).Replace("\r\n", "\n").Split('\n').Where(l => l.Trim().Length > 0).ToArray();
                if (hits.Length > 0)
                {
                    var preview = CodeSource(string.Join('\n', hits.Take(5)) + (hits.Length > 5 ? $"\n… {hits.Length - 5} more" : ""), 11); preview.Opacity = .8; preview.Margin = new Thickness(120, 0, 0, 4);
                    preview.TextWrapping = TextWrapping.NoWrap;
                    list.Children.Add(preview);
                }
            }
        }
        body.Children.Add(list);
    }

    static void PageLens(CodeSession session, CodeScene scene, StackPanel body, Action<string, string> open)
    {
        foreach (int i in Indices(scene))
        {
            var call = session.Activities[i];
            var url = CodeScenes.Argument(call, "url");
            var title = Text(call.Tool.Replace('_', ' '), 14); title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var card = Stack(Toolbar(Row(title, Pill(StateWords(call.State), StateTone(call.State))), url is { Length: > 0 } ? CodeLink("Open page", (_, _) => { try { open("web", CodeProtocol.PreviewUri(url).AbsoluteUri); } catch (ArgumentException) { } }) : new Border()));
            card.Spacing = 8;
            var subject = url ?? CodeActivityText.Command(call);
            if (subject.Length > 0) card.Children.Add(CodeBadge(subject.Length > 160 ? subject[..159] + "…" : subject));
            var result = CodeActivityText.Result(call).Trim();
            if (result.Length > 0) { var text = CodeSource(result.Length > 2400 ? result[..2400] + "…" : result, 12); text.TextWrapping = TextWrapping.Wrap; card.Children.Add(text); }
            body.Children.Add(ChatSurface(card, new Thickness(14, 12, 14, 12)));
        }
    }

    static void PlanLens(CodeSession session, StackPanel body, Action<string, string> open)
    {
        body.Children.Add(Text("Plan", 19));
        var statuses = CodeMilestones.Inspect(new CodeWorkspace(session.Workspace), session.Milestones).ToArray();
        foreach (var status in statuses)
        {
            bool done = status.State.Equals("Done", StringComparison.OrdinalIgnoreCase) || status.State.Equals("Complete", StringComparison.OrdinalIgnoreCase) || status.State.Equals("Completed", StringComparison.OrdinalIgnoreCase);
            var mark = new FontIcon { Glyph = done ? "" : "", FontSize = 14, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
            var words = new StackPanel { Spacing = 2 };
            var title = Text(status.Item.Title, 14); title.TextWrapping = TextWrapping.Wrap; words.Children.Add(title);
            if (status.Reason.Length > 0) { var reason = Muted(status.Reason, 12); reason.TextWrapping = TextWrapping.Wrap; words.Children.Add(reason); }
            var pill = Badge(status.State); pill.VerticalAlignment = VerticalAlignment.Top;
            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            grid.Children.Add(mark); Grid.SetColumn(words, 1); grid.Children.Add(words); Grid.SetColumn(pill, 2); grid.Children.Add(pill);
            body.Children.Add(ChatSurface(grid, new Thickness(12, 10, 12, 10)));
        }
        body.Children.Add(Row(CodeLink("Open plan & repository map", (_, _) => open("plan", "")), CodeLink("Model roles & decisions", (_, _) => open("roles", ""))));
    }

    static void ReceiptLens(CodeSession session, StackPanel body, Action<string, string> open)
    {
        var ending = session.Ending!;
        var look = CodeRunEnding.Look(ending.Code);
        int start = CodeScenes.RequestStart(session);
        var calls = session.Activities.Skip(start).ToArray();
        var request = session.Turns.LastOrDefault(t => t.Role == "user")?.Text.Trim() ?? session.Title;
        if (request.Length > 120) request = request[..119] + "…";
        var span = calls.Length > 1 ? calls[^1].At - calls[0].At : TimeSpan.Zero;
        string duration = span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes} min {span.Seconds} s" : $"{Math.Max(1, (int)span.TotalSeconds)} s";

        var title = Text(request, 18); title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; title.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(Stack(PillRow(EndingPill(ending), Badge(duration), Badge(calls.Length == 1 ? "1 step" : calls.Length + " steps")), title));

        var changes = session.Changes.Where(c => !c.Restored).ToArray();
        var counts = changes.Take(40).Select(LineCounts).ToArray();
        int commands = calls.Count(a => CodeScenes.KindOf(a.Tool) == CodeSceneKind.Command);
        int failedCommands = calls.Count(a => CodeScenes.KindOf(a.Tool) == CodeSceneKind.Command && (CodeScenes.Failed(a) || CodeScenes.Command(a).ExitCode is not (null or 0)));
        var stats = new Grid { ColumnSpacing = 1 };
        var tiles = new (string Value, string Label)[]
        {
            (changes.Length.ToString(), changes.Length == 1 ? "file changed" : "files changed"),
            ("+" + counts.Sum(c => c.Added) + " −" + counts.Sum(c => c.Removed), "lines"),
            (commands.ToString(), commands == 1 ? "command run" : "commands run"),
            (failedCommands.ToString(), failedCommands == 1 ? "command failed" : "commands failed"),
        };
        for (int i = 0; i < tiles.Length; i++)
        {
            stats.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            var value = Heading(tiles[i].Value, 22); var label = Muted(tiles[i].Label, 12);
            var tile = new StackPanel { Spacing = 0, Padding = new Thickness(12, 8, 12, 8) }; tile.Children.Add(value); tile.Children.Add(label);
            Grid.SetColumn(tile, i); stats.Children.Add(tile);
        }
        body.Children.Add(ChatSurface(stats, new Thickness(4)));

        if (changes.Length > 0)
        {
            var list = new StackPanel { Spacing = 6 };
            for (int i = 0; i < changes.Length && i < 40; i++)
            {
                var path = changes[i].Path;
                var name = CodeSource(path, 12); name.TextWrapping = TextWrapping.NoWrap; name.TextTrimming = TextTrimming.CharacterEllipsis; name.VerticalAlignment = VerticalAlignment.Center;
                list.Children.Add(Toolbar(Row(name, PillRow(changes[i].Before == null ? Badge("new") : null, Pill("+" + counts[i].Added, Tone.Good), counts[i].Removed > 0 ? Pill("−" + counts[i].Removed, Tone.Bad) : null)),
                    CodeLink("Open", (_, _) => open("file", path))));
            }
            if (changes.Length > 40) list.Children.Add(Muted($"{changes.Length - 40} more in Review", 12));
            body.Children.Add(list);
        }

        var notes = new List<string>();
        if (ending.Code == CodeRunEnding.ModelLoop && session.RepeatStop is { } repeat) notes.Add(repeat.Explanation(ending.Kept > 0));
        else if (CodeRunEnding.Explains(ending.Code) && session.Detail.Length > 0) notes.Add(session.Detail);
        if (CodeRunEnding.Hint(ending.Code, terminal: false) is { Length: > 0 } hint) notes.Add(hint);
        if (calls.Count(a => a.State == "Skipped") is > 0 and var skipped && ending.Code != CodeRunEnding.ModelLoop) notes.Add(skipped == 1 ? "Mason skipped one repeated call." : $"Mason skipped {skipped} repeated calls.");
        if (calls.Any(a => a.State == "Outcome unknown")) notes.Add("Some steps were interrupted and their outcome is unknown. Check Step details before continuing.");
        foreach (var note in notes) { var words = Muted(note, 13); words.TextWrapping = TextWrapping.Wrap; body.Children.Add(words); }

        if (changes.Length > 0)
        {
            var review = Button("Review all changes", (_, _) => open("changes", ""));
            var ship = Button(session.Delivery?.Url != null ? "Pull request & CI" : "Commit & open pull request…", (_, _) => open("delivery", ""), true);
            body.Children.Add(Row(review, ship));
        }
    }
}
