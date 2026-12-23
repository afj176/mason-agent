using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Words = Mason.Code.CodeRunResult;

namespace Mason;

/// <summary>
/// Steps open in place (docs/design/steps-and-rewind.md §2). The "Worked …" line is a card: its 34 px header folds the
/// run's steps, one 30 px row each (chevron · glyph · label · detail on the right), and a row opens right there: an edit
/// shows its first diff lines and "N more lines · Open in Changes", a command a dark terminal box, reads the files, a
/// browser check its pages. With "Show full step details" on, every step starts open.
/// </summary>
public sealed partial class MainWindow
{
    static readonly FontFamily StepMono = new("Cascadia Mono, Consolas");
    static Brush Resource(string key) => (Brush)Application.Current.Resources[key];

    /// <summary>The Worked card for the calls <paramref name="start"/> up to <paramref name="end"/>.</summary>
    static FrameworkElement WorkedCard(CodeSession session, int start, int end, bool startOpen, bool full, Action<bool>? toggled, Action<string> openInChanges, Action<string, string> open)
    {
        var items = session.Activities.Skip(start).Take(Math.Max(0, end - start)).ToList();
        var summary = Words.Worked(items);
        var chevron = Glyph(startOpen ? "" : "", 10);
        var label = new TextBlock { Text = summary, FontSize = 12, Style = Token("MasonBodySecondary"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var headerLine = Row(chevron, label);
        var header = new Button { Content = headerLine, Style = Token("MasonQuietButton"), Height = 34, CornerRadius = new CornerRadius(0), Padding = new Thickness(12, 0, 12, 0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(header, summary + ". Show the steps");
        var body = new StackPanel { Padding = new Thickness(0, 4, 0, 4), Visibility = Visibility.Collapsed };
        var divider = new Border { Style = Token("MasonCardSection"), Visibility = Visibility.Collapsed };
        bool built = false;
        void Build()
        {
            if (built) return; built = true;
            foreach (var step in CodeSteps.For(session, start, end))
                body.Children.Add(StepRow(session, step, full, openInChanges, open));
        }
        void Show(bool show)
        {
            if (show) Build();
            body.Visibility = divider.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            chevron.Glyph = show ? "" : "";
        }
        header.Click += (_, _) => { bool show = body.Visibility != Visibility.Visible; Show(show); toggled?.Invoke(show); };
        if (startOpen || full) Show(true);
        var stack = new StackPanel();
        stack.Children.Add(header); stack.Children.Add(divider); stack.Children.Add(body);
        return new Border { Child = stack, Style = Token("MasonBlockCard") };
    }

    /// <summary>One step: its 30 px row, and what opens under it.</summary>
    static FrameworkElement StepRow(CodeSession session, CodeStep step, bool open, Action<string> openInChanges, Action<string, string> openTab)
    {
        var chevron = new FontIcon { Glyph = open ? "" : "", FontSize = 9, Foreground = Hex("8A837A"), VerticalAlignment = VerticalAlignment.Center };
        var (glyphText, glyphBrush, glyphMono) = step.Kind switch
        {
            CodeStepKind.Read => ("◔", "TextFillColorTertiaryBrush", false),
            CodeStepKind.Created or CodeStepKind.Edited => ("✎", "SystemFillColorSuccessBrush", false),
            CodeStepKind.Command => (">_", "TextFillColorSecondaryBrush", true),
            CodeStepKind.Browser => ("◎", "SystemFillColorSuccessBrush", false),
            CodeStepKind.Helper => ("◇", "TextFillColorSecondaryBrush", false),
            CodeStepKind.Computer => ("▣", "TextFillColorSecondaryBrush", false),
            _ => ("•", "TextFillColorTertiaryBrush", false)
        };
        if (step.Failed) glyphBrush = "SystemFillColorCriticalBrush";
        var glyph = new TextBlock { Text = glyphText, Width = 14, FontSize = glyphMono ? 10.5 : 13, Foreground = Resource(glyphBrush), VerticalAlignment = VerticalAlignment.Center };
        if (glyphMono) glyph.FontFamily = StepMono;
        var label = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
        label.Inlines.Add(new Run { Text = step.Label });
        if (step.Command != null) label.Inlines.Add(new Run { Text = " " + step.Command, FontFamily = StepMono, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Normal });
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (step.Detail.Length > 0)
        {
            var detail = new TextBlock { Text = step.Detail, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 340 };
            // "Exit N" is a result (amber); red is for a command that could not run (harness-speed §6).
            detail.Foreground = Resource(step.Kind == CodeStepKind.Command && !step.Running ? step.Failed ? "SystemFillColorCriticalBrush" : step.Detail.StartsWith("Exit ", StringComparison.Ordinal) || step.Detail.Contains("failed", StringComparison.Ordinal) ? "SystemFillColorCautionBrush" : "SystemFillColorSuccessBrush" : "TextFillColorTertiaryBrush");
            right.Children.Add(detail);
        }
        if (step.Added > 0) right.Children.Add(new TextBlock { Text = "+" + step.Added, Style = Token("MasonAddedText") });
        if (step.Removed > 0) right.Children.Add(new TextBlock { Text = "−" + step.Removed, Style = Token("MasonRemovedText") });
        var grid = new Grid { ColumnSpacing = 10, Height = 30, Padding = new Thickness(12, 0, 12, 0) };
        foreach (var width in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) grid.ColumnDefinitions.Add(new() { Width = width });
        grid.Children.Add(chevron);
        Grid.SetColumn(glyph, 1); grid.Children.Add(glyph);
        Grid.SetColumn(label, 2); grid.Children.Add(label);
        Grid.SetColumn(right, 3); grid.Children.Add(right);
        var button = new Button { Content = grid, Style = Token("MasonQuietButton"), Padding = new Thickness(0), CornerRadius = new CornerRadius(0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        string name = step.Label + (step.Command != null ? " " + step.Command : "") + (step.Detail.Length > 0 ? ", " + step.Detail : "");
        AutomationProperties.SetName(button, name);
        var holder = new StackPanel();
        holder.Children.Add(button);
        FrameworkElement? shown = null;
        void Set(bool show)
        {
            if (show && shown == null) { shown = Drawn(() => StepDetail(session, step, openInChanges, openTab), name); holder.Children.Add(shown); }
            if (shown != null) shown.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            chevron.Glyph = show ? "" : "";
            label.FontWeight = show ? Microsoft.UI.Text.FontWeights.Medium : Microsoft.UI.Text.FontWeights.Normal;
            grid.Style = show ? Token("MasonStepOpen") : null;
            if (!show) grid.Background = null;
            AutomationProperties.SetName(button, name + (show ? ". Hide the details" : ". Show the details"));
        }
        button.Click += (_, _) => Set(shown == null || shown.Visibility != Visibility.Visible);
        if (open) Set(true);
        return holder;
    }

    /// <summary>What opens under a step: a diff preview, a terminal box, the files read, or the pages checked.</summary>
    static FrameworkElement StepDetail(CodeSession session, CodeStep step, Action<string> openInChanges, Action<string, string> openTab)
    {
        var calls = Enumerable.Range(step.Scene.First, step.Scene.Count).Where(i => i < session.Activities.Count).Select(i => session.Activities[i]).ToArray();
        switch (step.Kind)
        {
            case CodeStepKind.Created or CodeStepKind.Edited when step.Paths.Length == 1:
                return DiffPreview(session, step.Paths[0], calls, openInChanges);
            case CodeStepKind.Created or CodeStepKind.Edited:
            {
                var list = new StackPanel { Padding = new Thickness(0, 4, 0, 4) };
                foreach (var path in step.Paths)
                {
                    var (added, removed) = CodeSteps.Lines(session, path);
                    var line = new Grid { ColumnSpacing = 8, Height = 26, Padding = new Thickness(10, 0, 6, 0) };
                    foreach (var width in new[] { new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) line.ColumnDefinitions.Add(new() { Width = width });
                    var file = new TextBlock { Text = path, FontFamily = StepMono, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                    var size = Row(new TextBlock { Text = "+" + added, Style = Token("MasonAddedText") }); if (removed > 0) size.Children.Add(new TextBlock { Text = "−" + removed, Style = Token("MasonRemovedText") });
                    size.Spacing = 5;
                    var target = path;
                    var link = CodeLink("Open in Changes", (_, _) => openInChanges(target)); link.FontSize = 12; link.Padding = new Thickness(4, 0, 4, 0);
                    line.Children.Add(file); Grid.SetColumn(size, 1); line.Children.Add(size); Grid.SetColumn(link, 2); line.Children.Add(link);
                    list.Children.Add(line);
                }
                return new Border { Child = list, Style = Token("MasonStepDetail") };
            }
            case CodeStepKind.Command when (calls.LastOrDefault(c => c.Tool is "run_command" or "run_shell" or "run_tests" or "run_check") ?? calls.LastOrDefault()) is { } call:
                return TerminalBox(CodeSteps.Terminal(call, 12));
            case CodeStepKind.Read:
            {
                var lines = new List<string>();
                foreach (var call in calls)
                {
                    if ((CodeScenes.Argument(call, "query") ?? CodeScenes.Argument(call, "pattern")) is { } query && call.Tool is "search_files" or "search_text" or "search_next" or "semantic_search")
                        lines.Add("search “" + query + "”");
                    else if (CodeScenes.PathOf(call) is { } path && !lines.Contains(path)) lines.Add(path);
                    else if (call.Tool == "list_files") lines.Add("list " + (CodeScenes.Argument(call, "path") ?? "."));
                    else if (call.Tool == "web_search" && CodeScenes.Argument(call, "query") is { } searched) lines.Add("web search “" + searched + "”");
                }
                // search-providers.md §4: a failed search shows the same words the model got, with a way to Settings › Web search.
                var searchFailure = calls.LastOrDefault(c => c.Tool == "web_search" && CodeScenes.Failed(c) && c.Result.Contains(CodeWebSearchSettings.Place, StringComparison.Ordinal));
                if (searchFailure != null) lines.Add(searchFailure.Result);
                return DetailLines(lines, searchFailure == null ? null : ("Search settings", () => openTab("settings", "web-search")));
            }
            case CodeStepKind.Computer:
                return ComputerStepDetail(calls);
            case CodeStepKind.Browser:
            {
                var lines = step.Paths.Select(p => p).ToList();
                foreach (var call in calls.Where(CodeScenes.Failed)) lines.Add("error: " + Clip(CodeActivityText.Result(call).ReplaceLineEndings(" "), 140));
                var first = step.Paths.FirstOrDefault(p => p.StartsWith("http", StringComparison.OrdinalIgnoreCase));
                return DetailLines(lines, first == null ? null : ("Open", () => openTab("web", first)));
            }
            default:
            {
                var last = calls.LastOrDefault();
                var result = last == null ? "" : CodeActivityText.Result(last).Trim();
                return DetailLines(result.Length == 0 ? [last == null ? "" : StateWords(last.State)] : result.Replace("\r\n", "\n").Split('\n').Take(12).ToList(), null);
            }
        }
    }

    static string Clip(string text, int length) => text.Length > length ? text[..(length - 1)] + "…" : text;

    static FrameworkElement DetailLines(IReadOnlyList<string> lines, (string Label, Action Act)? action)
    {
        var list = new StackPanel { Padding = new Thickness(10, 6, 10, 6), Spacing = 2 };
        foreach (var line in lines.Take(40))
            list.Children.Add(new TextBlock { Text = line, FontFamily = StepMono, FontSize = 11.5, Style = Token("MasonBodySecondary"), TextTrimming = TextTrimming.CharacterEllipsis, IsTextSelectionEnabled = true });
        if (lines.Count > 40) list.Children.Add(Muted((lines.Count - 40) + " more", 12));
        if (action is { } a) { var link = CodeLink(a.Label, (_, _) => a.Act()); link.FontSize = 12; link.Padding = new Thickness(0, 2, 0, 0); list.Children.Add(link); }
        return new Border { Child = list, Style = Token("MasonStepDetail") };
    }

    /// <summary>The first changed lines of one file, with line numbers, then "N more lines · Open in Changes".</summary>
    static FrameworkElement DiffPreview(CodeSession session, string path, CodeActivity[] calls, Action<string> openInChanges)
    {
        var change = ChangeFor(session, path);
        string? before = change?.Before, after = change?.After;
        if (change == null && calls.LastOrDefault(c => (c.Tool == "create_file" || c.Tool == "write_file" && c.Result.StartsWith("Created ", StringComparison.Ordinal)) && string.Equals(CodeScenes.PathOf(c), path, StringComparison.OrdinalIgnoreCase)) is { } create)
            after = CodeScenes.Argument(create, "content");
        var changed = after == null ? [] : CodeProtocol.Diff(before, after).Where(r => r.Kind is '+' or '-').ToList();
        int show = changed.Count <= 8 ? changed.Count : 4;
        var rows = new StackPanel { Padding = new Thickness(0, 4, 0, 4) };
        foreach (var row in changed.Take(show))
        {
            var line = new Grid { Style = Token(row.Kind == '+' ? "MasonDiffAddedRow" : "MasonDiffRemovedRow") };
            line.ColumnDefinitions.Add(new() { Width = new GridLength(44) }); line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            var number = new TextBlock { Text = (row.After ?? row.Before)?.ToString() ?? "", FontFamily = StepMono, FontSize = 11.5, LineHeight = 20, Foreground = Hex("8A837A"), TextAlignment = TextAlignment.Right, Padding = new Thickness(0, 0, 10, 0) };
            var text = new TextBlock { Text = row.Text.Replace("\t", "    "), FontFamily = StepMono, FontSize = 11.5, LineHeight = 20, TextWrapping = TextWrapping.NoWrap, IsTextSelectionEnabled = true };
            line.Children.Add(number); Grid.SetColumn(text, 1); line.Children.Add(text);
            AutomationProperties.SetName(line, (row.Kind == '+' ? "Added line " : "Removed line ") + (row.After ?? row.Before) + ": " + row.Text);
            rows.Children.Add(line);
        }
        var footer = new Grid { Style = Token("MasonStepFooter") };
        footer.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        int more = changed.Count - show;
        footer.Children.Add(new TextBlock { Text = more > 0 ? (more == 1 ? "1 more line" : more + " more lines") : change == null ? "Put back since" : "", FontSize = 12, Style = Token("MasonBodySecondary"), VerticalAlignment = VerticalAlignment.Center });
        if (change != null)
        {
            var link = CodeLink("Open in Changes", (_, _) => openInChanges(path)); link.FontSize = 12; link.Padding = new Thickness(4, 0, 4, 0);
            Grid.SetColumn(link, 1); footer.Children.Add(link);
        }
        var stack = new StackPanel();
        if (show > 0) stack.Children.Add(new ScrollViewer { Content = rows, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled });
        stack.Children.Add(footer);
        return new Border { Child = stack, Style = Token("MasonStepDetail") };
    }

    /// <summary>The dark terminal box: the command first, the last lines of output, then how it ended.</summary>
    static FrameworkElement TerminalBox((string Command, string[] Output, string Ending, bool Failed) run)
    {
        var muted = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x9C, 0x95, 0x8B));
        var text = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE8, 0xE4, 0xDE));
        var lines = new StackPanel();
        TextBlock Line(string value, Brush brush) => new() { Text = value, FontFamily = StepMono, FontSize = 11.5, LineHeight = 19, Foreground = brush, TextWrapping = TextWrapping.NoWrap, IsTextSelectionEnabled = true };
        lines.Children.Add(Line("$ " + run.Command, muted));
        foreach (var output in run.Output) lines.Children.Add(Line(output, text));
        lines.Children.Add(Line(run.Ending, run.Failed ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xF0, 0xA3, 0x9A)) : muted));
        var scroll = new ScrollViewer { Content = lines, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled };
        var box = new Border { Child = scroll, Style = Token("MasonTerminal") };
        AutomationProperties.SetName(box, "Command " + run.Command + ", " + run.Ending);
        return box;
    }

    /// <summary>What opens under a live tool row: the same detail as the finished step, from this one call.</summary>
    static (string Key, Func<FrameworkElement> Build)? LiveStepDetail(CodeSession session, Guid id, Action<string> openInChanges, Action<string, string> openTab)
    {
        int index = session.Activities.FindIndex(a => a.Id == id);
        if (index < 0) return null;
        var call = session.Activities[index];
        string key = call.State + "|" + call.Result.Length;
        return (key, () => Drawn(() => CodeSteps.For(session, index, index + 1) is { Count: > 0 } steps ? StepDetail(session, steps[0], openInChanges, openTab) : new Border(), session.Activities[index].Tool));
    }
}
