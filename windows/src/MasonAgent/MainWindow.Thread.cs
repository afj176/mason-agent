using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Words = Mason.Code.CodeCheckWords;

namespace Mason;

/// <summary>
/// The pieces of the session thread (docs/design/thread-first.md §2): the request as a right-aligned bubble, the folded
/// Worked line, the result card with its checks and actions, the for-you-to-try box, and the new session screen.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>The request: a right-aligned bubble at 14 px.</summary>
    static Border RequestBubble(string text)
    {
        var words = new TextBlock { Text = text, FontSize = 14, LineHeight = 21, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var bubble = new Border { Child = words, Style = Token("MasonBubble") };
        AutomationProperties.SetName(bubble, "You: " + text);
        return bubble;
    }

    /// <summary>
    /// The request with its actions under it (steps-and-rewind.md §4): Copy · Edit · Rewind to here, shown on hover or
    /// keyboard focus. Rewind to here waits while a run is active ("Stop the run first").
    /// </summary>
    static FrameworkElement RequestWithActions(string text, Action copy, Action edit, Action rewind, Func<bool> running)
    {
        var bubble = RequestBubble(text);
        Button Action(string label, Action act)
        {
            var button = new Button { Content = label, Style = Token("MasonQuietButton"), Height = 26, FontSize = 12, Padding = new Thickness(8, 0, 8, 0) };
            button.Click += (_, _) => act();
            return button;
        }
        var copyButton = Action("Copy", copy);
        var editButton = Action("Edit", edit);
        var rewindButton = Action("Rewind to here", rewind);
        AutomationProperties.SetName(copyButton, "Copy this message"); AutomationProperties.SetName(editButton, "Edit this message");
        AutomationProperties.SetName(rewindButton, "Rewind to before this message");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right, Opacity = 0 };
        actions.Children.Add(copyButton); actions.Children.Add(editButton); actions.Children.Add(rewindButton);
        var stack = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
        stack.Children.Add(bubble); stack.Children.Add(actions);
        bool over = false, focused = false;
        void Update()
        {
            bool busy = running();
            rewindButton.IsEnabled = !busy;
            ToolTipService.SetToolTip(rewindButton, busy ? "Stop the run first" : "Undo files and remove replies from here on");
            actions.Opacity = over || focused ? 1 : 0;
        }
        stack.PointerEntered += (_, _) => { over = true; Update(); };
        stack.PointerExited += (_, _) => { over = false; Update(); };
        stack.GotFocus += (_, _) => { focused = true; Update(); };
        stack.LostFocus += (_, _) => { focused = false; Update(); };
        Update();
        return stack;
    }

    /// <summary>Check words with `code` in them: the code shows in the code font, without the backticks.</summary>
    static void InlineCode(TextBlock block, string text)
    {
        block.Inlines.Clear();
        var parts = text.Split('`');
        // An unmatched backtick stays as typed.
        if (parts.Length % 2 == 0) { block.Text = text; return; }
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0) continue;
            var run = new Microsoft.UI.Xaml.Documents.Run { Text = parts[i] };
            if (i % 2 == 1) { run.FontFamily = new FontFamily("Cascadia Mono, Consolas"); run.FontSize = 12.5; }
            block.Inlines.Add(run);
        }
    }

    /// <summary>"6 files +620 −0" in the card header and on the Changes button.</summary>
    static StackPanel ChangeSize(int files, int added, int removed, bool withFiles = true)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (withFiles) line.Children.Add(new TextBlock { Text = files == 1 ? "1 file" : files + " files", Style = Token("MasonMonoMuted"), FontSize = 12 });
        line.Children.Add(new TextBlock { Text = "+" + added, Style = Token("MasonAddedText"), FontSize = 12 });
        if (withFiles || removed > 0) line.Children.Add(new TextBlock { Text = "−" + removed, Style = Token("MasonRemovedText"), FontSize = 12 });
        return line;
    }

    /// <summary>The 16 px mark of a check row: ✓ checked, ✗ failed, an open ring for "for you to try" and not checked.</summary>
    static Border CheckMark(Words.Row row)
    {
        return row.Mark switch
        {
            Words.Mark.Passed or Words.Mark.Looked => new Border { Style = Token("MasonCheckDotPassed"), Child = new TextBlock { Text = "✓", Style = Token("MasonMarkGlyphPassed") } },
            Words.Mark.Failed => new Border { Style = Token("MasonCheckDotFailed"), Child = new TextBlock { Text = "✕", Style = Token("MasonMarkGlyphFailed") } },
            _ => new Border { Style = Token("MasonCheckDotOpen") }
        };
    }

    /// <summary>
    /// One card per run that changed files (docs/design/asks.md §3): the 28 px pose, the headline and "N files changed +A −D",
    /// the state's actions at the right; failed checks with what was expected and seen; the first three files and "N more
    /// files"; and a footer with a chip for each check that ran ("Mason ran ✓ …") and Open preview.
    /// </summary>
    const double NarrowCardWidth = 600;

    static FrameworkElement ResultCard(Words.Result result, Func<string, Task>? act, IReadOnlyList<(string Path, int Added, int Removed)>? files = null, Action<string>? openFile = null, Action? openChanges = null)
    {
        var head = new Grid { ColumnSpacing = 12, RowSpacing = 8, Padding = new Thickness(14, 12, 14, 12) };
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        head.RowDefinitions.Add(new() { Height = GridLength.Auto }); head.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var pose = MascotImage(result.Pose, 28, result.Headline.ToLowerInvariant()); pose.Height = 28; pose.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(pose);
        var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new TextBlock { Text = result.Headline, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var sub = Row(); sub.Spacing = 6;
        if (result.Files > 0)
        {
            sub.Children.Add(new TextBlock { Text = result.Files == 1 ? "1 file changed" : result.Files + " files changed", Style = Token("MasonCaptionSecondary"), VerticalAlignment = VerticalAlignment.Center });
            sub.Children.Add(ChangeSize(result.Files, result.Added, result.Removed, withFiles: false));
        }
        if (result.Outcome == Words.Outcome.Failed && result.CountLine.Length > 0)
            sub.Children.Add(new TextBlock { Text = (result.Files > 0 ? "· " : "") + result.CountLine, Style = Token("MasonCaptionSecondary"), VerticalAlignment = VerticalAlignment.Center });
        if (sub.Children.Count > 0) words.Children.Add(sub);
        Grid.SetColumn(words, 1); head.Children.Add(words);

        // The state's actions sit at the right of the header; the primary one is last, nearest the edge.
        // A wrapping row, so beside the review panel the buttons go onto a second line instead of being cut off.
        WrapRow? actions = null;
        var headerActions = result.Actions.Where(a => a != "Open preview").ToArray();
        if (act != null && headerActions.Length > 0)
        {
            actions = new WrapRow { Spacing = 8, LineSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
            var ordered = result.PrimaryFirst ? headerActions.Skip(1).Reverse().Append(headerActions[0]).ToArray() : headerActions;
            foreach (var name in ordered)
            {
                bool primary = result.PrimaryFirst && name == headerActions[0];
                var button = new Button { Content = name, Style = Token(primary ? "MasonPrimaryButton" : name == "Commit…" ? "MasonQuietButton" : "MasonToolButton"), Height = 30 };
                button.Click += async (_, _) => await act(name);
                actions.Children.Add(button);
            }
            Grid.SetColumn(actions, 2); head.Children.Add(actions);
        }
        var card = new StackPanel();
        card.Children.Add(head);

        // Failed checks keep their rows: the sentence, then what was expected and what was seen.
        var failed = result.Rows.Where(r => r.Mark == Words.Mark.Failed).ToList();
        if (failed.Count > 0)
        {
            var rows = new StackPanel { Padding = new Thickness(14, 6, 14, 6) };
            foreach (var row in failed)
            {
                var line = new Grid { ColumnSpacing = 10, MinHeight = 30 };
                line.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                line.Children.Add(CheckMark(row));
                var what = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, IsTextSelectionEnabled = true };
                InlineCode(what, row.What);
                Grid.SetColumn(what, 1); line.Children.Add(what);
                var holder = new StackPanel();
                holder.Children.Add(line);
                if (row.Expected != null || row.Saw != null)
                {
                    var detail = new StackPanel { Spacing = 2, Margin = new Thickness(26, 0, 0, 6) };
                    if (row.Expected != null) detail.Children.Add(new TextBlock { Text = "Expected  " + row.Expected, Style = Token("MasonCaptionSecondary"), TextWrapping = TextWrapping.Wrap });
                    if (row.Saw != null) detail.Children.Add(new TextBlock { Text = "Saw  " + row.Saw, Style = Token("MasonCaptionSecondary"), TextWrapping = TextWrapping.Wrap });
                    holder.Children.Add(detail);
                }
                AutomationProperties.SetName(holder, row.What.Replace("`", "") + ", failed");
                rows.Children.Add(holder);
            }
            card.Children.Add(new Border { Child = rows, Style = Token("MasonCardSection") });
        }

        // The first three files the run changed, then "N more files", which opens Changes.
        if (files is { Count: > 0 })
        {
            var list = new StackPanel { Padding = new Thickness(14, 2, 14, 2) };
            foreach (var file in files.Take(3))
            {
                var line = new Grid { ColumnSpacing = 10, MinHeight = 30 };
                line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                var path = file.Path;
                FrameworkElement name = openFile != null
                    ? CodeLink(path, (_, _) => openFile(path))
                    : new TextBlock { Text = path };
                // The name follows the window's theme: a brush taken from the app's resources keeps the app theme instead.
                if (name is HyperlinkButton link) { link.Padding = new Thickness(0); link.Content = new TextBlock { Text = path, Style = Token("MasonFileLinkText") }; AutomationProperties.SetName(link, "Open " + path); }
                else if (name is TextBlock text) { text.FontFamily = new FontFamily("Cascadia Mono, Consolas"); text.FontSize = 12; text.TextTrimming = TextTrimming.CharacterEllipsis; }
                name.VerticalAlignment = VerticalAlignment.Center;
                line.Children.Add(name);
                var size = ChangeSize(1, file.Added, file.Removed, withFiles: false); Grid.SetColumn(size, 1); size.VerticalAlignment = VerticalAlignment.Center; line.Children.Add(size);
                list.Children.Add(line);
            }
            if (files.Count > 3)
            {
                int more = files.Count - 3;
                var rest = CodeLink(more == 1 ? "1 more file" : more + " more files", (_, _) => openChanges?.Invoke());
                rest.FontSize = 12; rest.Padding = new Thickness(0); rest.Margin = new Thickness(0, 2, 0, 6);
                list.Children.Add(rest);
            }
            card.Children.Add(new Border { Child = list, Style = Token("MasonCardSection") });
        }

        // The footer: a chip for each check that ran, and Open preview when there is a page and nothing failed.
        var ran = result.Ran.ToList();
        bool preview = act != null && result.Actions.Contains("Open preview");
        if (ran.Count > 0 || preview)
        {
            var footer = new Grid { ColumnSpacing = 8 };
            footer.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            // The chips wrap onto more lines rather than run past the card's edge.
            var lead = new WrapRow { Spacing = 6, LineSpacing = 6, VerticalAlignment = VerticalAlignment.Center };
            if (ran.Count > 0) lead.Children.Add(new Border { Height = 24, Padding = new Thickness(0, 0, 2, 0), Child = new TextBlock { Text = "Mason ran", Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center } });
            var current = lead;
            foreach (var row in ran)
            {
                var label = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Style = Token("MasonRanChipText"), MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis };
                InlineCode(label, row.What.TrimEnd('.'));
                var chip = new Border { Style = Token("MasonRanChip"), Child = Row(new TextBlock { Text = "✓", Style = Token("MasonRanChipText"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center }, label) };
                ((StackPanel)chip.Child).Spacing = 5;
                ToolTipService.SetToolTip(chip, row.What.Replace("`", "") + (row.How.Length > 0 ? " · " + row.How : ""));
                AutomationProperties.SetName(chip, row.What.Replace("`", "") + ", checked" + (row.How.Length > 0 ? ", " + row.How : ""));
                current.Children.Add(chip);
            }
            footer.Children.Add(lead);
            if (preview)
            {
                var open = new Button { Content = "Open preview", Style = Token("MasonToolButton"), Height = 30 };
                open.Click += async (_, _) => await act!("Open preview");
                Grid.SetColumn(open, 1); footer.Children.Add(open);
            }
            card.Children.Add(new Border { Child = footer, Style = Token("MasonCardFooter") });
        }
        var surface = new Border { Child = card, Style = Token("MasonResultCard") };
        // Under 600 px (the thread beside the review panel) the actions move under the header and use the card's full width.
        bool? narrowShown = null;
        surface.SizeChanged += (_, e) =>
        {
            bool narrow = e.NewSize.Width < NarrowCardWidth;
            if (narrow == narrowShown || actions == null) return;
            narrowShown = narrow;
            Grid.SetRow(actions, narrow ? 1 : 0); Grid.SetColumn(actions, narrow ? 0 : 2); Grid.SetColumnSpan(actions, narrow ? 3 : 1);
            actions.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        };
        AutomationProperties.SetName(surface, result.Headline + (result.Files > 0 ? ", " + result.ChangeLine : ""));
        return surface;
    }

    /// <summary>
    /// The new session screen (§2): the 88 px pose, "What should we build in &lt;project&gt;?", the request box (placed into
    /// <paramref name="composerSlot"/> by the page) and three suggestions that fill it. The suggestions name a real file
    /// of the project (<see cref="Mason.Code.CodeStarters.For"/>), the same words as on macOS and Linux.
    /// </summary>
    static Grid NewSessionScreen(string project, string? workspace, ContentControl composerSlot, Action<string> fill)
    {
        // Stretch with a cap: the column narrows beside an open side panel instead of clipping its request box.
        var stack = new StackPanel { Spacing = 22, HorizontalAlignment = HorizontalAlignment.Stretch, MaxWidth = 728, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24, 0, 24, 80) };
        var pose = MascotImage(PoseListening, 88, "ready for your request"); pose.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(pose);
        stack.Children.Add(new TextBlock { Text = "What should we build in " + project + "?", FontSize = 26, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap });
        composerSlot.MaxWidth = 680; composerSlot.HorizontalAlignment = HorizontalAlignment.Stretch; composerSlot.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        stack.Children.Add(composerSlot);
        var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var label in Mason.Code.CodeStarters.For(workspace))
        {
            var chip = new Button { Content = label, Style = Token("MasonToolButton"), CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 0, 12, 0) };
            chip.Click += (_, _) => fill(label);
            AutomationProperties.SetName(chip, "Use prompt: " + label);
            chips.Children.Add(chip);
        }
        stack.Children.Add(chips);
        var host = new Grid();
        host.Children.Add(stack);
        return host;
    }
}
