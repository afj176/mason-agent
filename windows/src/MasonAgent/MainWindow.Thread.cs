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
    /// One folded 28 px line, "Worked 1m 12s · created 6 files · ran 1 command · checked in a browser". Opening it lists the
    /// run's moments as compact rows; each opens that moment.
    /// </summary>
    static FrameworkElement WorkedLine(IReadOnlyList<CodeActivity> items, int offset, Action<int> openMoment)
    {
        var summary = Words.Worked(items);
        var chevron = Glyph("", 10);
        var label = new TextBlock { Text = summary, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var line = Row(chevron, label);
        var button = new Button { Content = line, Style = Token("MasonWorkedButton") };
        AutomationProperties.SetName(button, summary + ". Show the moments");
        var moments = new StackPanel { Spacing = 0, Visibility = Visibility.Collapsed, Margin = new Thickness(10, 4, 0, 0) };
        var scenes = CodeScenes.Group(items);
        foreach (var scene in scenes)
        {
            var first = items[scene.First];
            bool failed = Enumerable.Range(scene.First, scene.Count).Any(i => CodeScenes.Failed(items[i]));
            var time = new TextBlock { Text = first.At.ToLocalTime().ToString("HH:mm"), Style = Token("MasonMonoMuted"), Width = 44 };
            var what = new TextBlock { Text = CodeScenes.Label(scene, items), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var row = Row(time, what);
            if (failed) row.Children.Add(new TextBlock { Text = "didn't work", Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center });
            var open = new Button { Content = row, Style = Token("MasonQuietButton"), Height = 24, HorizontalAlignment = HorizontalAlignment.Left };
            int at = offset + scene.First;
            open.Click += (_, _) => openMoment(at);
            moments.Children.Add(open);
        }
        var all = CodeLink("Moments history", (_, _) => openMoment(-1)); all.FontSize = 12;
        moments.Children.Add(all);
        button.Click += (_, _) =>
        {
            bool show = moments.Visibility != Visibility.Visible;
            moments.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            chevron.Glyph = show ? "" : "";
        };
        var stack = new StackPanel();
        stack.Children.Add(button); stack.Children.Add(moments);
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
    /// One card per run (§2, §4): the 28 px pose, the headline, the count line and the size; a row per check with how it
    /// was checked or a Try it link; and the state's actions in the footer when <paramref name="act"/> is given.
    /// </summary>
    const double NarrowCardWidth = 600;

    static FrameworkElement ResultCard(Words.Result result, Func<string, Task>? act, Func<Words.Row, FrameworkElement>? tryBox)
    {
        var head = new Grid { ColumnSpacing = 10, Padding = new Thickness(14, 12, 14, 12) };
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var pose = MascotImage(result.Pose, 28, result.Headline.ToLowerInvariant()); pose.Height = 28;
        head.Children.Add(pose);
        var headline = new TextBlock { Text = result.Headline, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(headline, 1); head.Children.Add(headline);
        var count = new TextBlock { Text = result.CountLine, Style = Token("MasonBodySecondary"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(count, 2); head.Children.Add(count);
        head.RowDefinitions.Add(new() { Height = GridLength.Auto }); head.RowDefinitions.Add(new() { Height = GridLength.Auto });
        if (result.Files > 0) { var size = ChangeSize(result.Files, result.Added, result.Removed); Grid.SetColumn(size, 3); head.Children.Add(size); }
        var card = new StackPanel();
        card.Children.Add(head);

        var narrowSwaps = new List<(FrameworkElement Right, FrameworkElement Below)>();
        if (result.Rows.Count > 0)
        {
            var rows = new StackPanel { Padding = new Thickness(14, 6, 14, 6) };
            foreach (var row in result.Rows)
            {
                var line = new Grid { ColumnSpacing = 10, MinHeight = 30 };
                line.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                line.Children.Add(CheckMark(row));
                var what = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, IsTextSelectionEnabled = true };
                InlineCode(what, row.What);
                Grid.SetColumn(what, 1); line.Children.Add(what);
                var holder = new StackPanel();
                holder.Children.Add(line);
                if (row.ToTry && tryBox != null)
                {
                    FrameworkElement? box = null;
                    var tryIt = CodeLink("Try it", (_, _) =>
                    {
                        if (box == null) { box = tryBox(row); box.Margin = new Thickness(26, 2, 0, 8); holder.Children.Add(box); }
                        else box.Visibility = box.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                    });
                    tryIt.FontSize = 12; tryIt.Padding = new Thickness(0); tryIt.VerticalAlignment = VerticalAlignment.Center;
                    AutomationProperties.SetName(tryIt, "Try it: " + row.What.Replace("`", ""));
                    Grid.SetColumn(tryIt, 2); line.Children.Add(tryIt);
                }
                else
                {
                    var howText = row.ToTry ? "for you to try" : row.How;
                    var how = new TextBlock { Text = howText, Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis };
                    Grid.SetColumn(how, 2); line.Children.Add(how);
                    // A narrow card (the thread beside the review panel) moves how it was checked to a second muted line.
                    if (howText.Length > 0)
                    {
                        var below = new TextBlock { Text = howText, Style = Token("MasonCaptionTertiary"), TextTrimming = TextTrimming.CharacterEllipsis, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 1, 0, 5) };
                        var words = new StackPanel(); line.Children.Remove(what); words.Children.Add(what); words.Children.Add(below);
                        words.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(words, 1); line.Children.Add(words);
                        narrowSwaps.Add((how, below));
                    }
                }
                if (row.Expected != null || row.Saw != null)
                {
                    var detail = new StackPanel { Spacing = 2, Margin = new Thickness(26, 0, 0, 6) };
                    if (row.Expected != null) detail.Children.Add(new TextBlock { Text = "Expected  " + row.Expected, Style = Token("MasonCaptionSecondary"), TextWrapping = TextWrapping.Wrap });
                    if (row.Saw != null) detail.Children.Add(new TextBlock { Text = "Saw  " + row.Saw, Style = Token("MasonCaptionSecondary"), TextWrapping = TextWrapping.Wrap });
                    holder.Children.Add(detail);
                }
                AutomationProperties.SetName(holder, row.What.Replace("`", "") + ", " + (row.ToTry ? "for you to try" : row.Mark == Words.Mark.Failed ? "failed" : row.Mark is Words.Mark.Passed or Words.Mark.Looked ? "checked, " + row.How : "not checked"));
                rows.Children.Add(holder);
            }
            card.Children.Add(new Border { Child = rows, Style = Token("MasonCardSection") });
        }

        if (act != null && result.Actions.Length > 0)
        {
            var footer = new Grid { ColumnSpacing = 8 };
            footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); footer.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var left = Row(); left.Spacing = 8;
            for (int i = 0; i < result.Actions.Length; i++)
            {
                var name = result.Actions[i];
                var button = new Button { Content = name, Style = Token(i == 0 && result.PrimaryFirst ? "MasonPrimaryButton" : name == "Commit…" ? "MasonQuietButton" : "MasonToolButton"), Height = 30 };
                button.Click += async (_, _) => await act(name);
                if (name == "Commit…") { button.FontSize = 13; Grid.SetColumn(button, 2); footer.Children.Add(button); }
                else left.Children.Add(button);
            }
            footer.Children.Add(left);
            card.Children.Add(new Border { Child = footer, Style = Token("MasonCardFooter") });
        }
        var surface = new Border { Child = card, Style = Token("MasonResultCard") };
        // Under 600 px the count line drops under the headline and each row's how-checked text goes to a second line,
        // so a check sentence never wraps to three lines beside the review panel.
        bool? narrowShown = null;
        surface.SizeChanged += (_, e) =>
        {
            bool narrow = e.NewSize.Width < NarrowCardWidth;
            if (narrow == narrowShown) return;
            narrowShown = narrow;
            foreach (var (right, below) in narrowSwaps) { right.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible; below.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed; }
            Grid.SetColumn(count, narrow ? 1 : 2); Grid.SetRow(count, narrow ? 1 : 0); Grid.SetColumnSpan(count, narrow ? 3 : 1);
            Grid.SetRowSpan(pose, narrow ? 2 : 1);
        };
        AutomationProperties.SetName(surface, result.Headline + (result.CountLine.Length > 0 ? ", " + result.CountLine : ""));
        return surface;
    }

    /// <summary>The box under a for-you-to-try row: Open preview, Looks right, Not quite… ("Not quite" fills the request box).</summary>
    static FrameworkElement TryBox(Words.Row row, Action preview, Action looksRight, Action notQuite)
    {
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new TextBlock { Text = "One thing for you to try", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var question = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Style = Token("MasonBodySecondary") };
        InlineCode(question, row.What.TrimEnd('.') + "?"); stack.Children.Add(question);
        var open = new Button { Content = "Open preview", Style = Token("MasonToolButton") }; open.Click += (_, _) => preview();
        var good = new Button { Content = "Looks right", Style = Token("MasonGoodButton") }; good.Click += (_, _) => looksRight();
        var not = new Button { Content = "Not quite…", Style = Token("MasonToolButton") }; not.Click += (_, _) => notQuite();
        var buttons = Row(open, good, not); buttons.Spacing = 8;
        stack.Children.Add(buttons);
        stack.Children.Add(new TextBlock { Text = "“Not quite” opens the request box with your note, so Mason fixes it next.", Style = Token("MasonCaptionTertiary"), TextWrapping = TextWrapping.Wrap });
        return new Border { Child = stack, Style = Token("MasonResultCard"), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 12, 14, 12) };
    }

    /// <summary>
    /// The new session screen (§2): the 88 px pose, "What should we build in &lt;project&gt;?", the request box (placed into
    /// <paramref name="composerSlot"/> by the page) and three suggestions that fill it.
    /// </summary>
    static Grid NewSessionScreen(string project, ContentControl composerSlot, Action<string> fill)
    {
        var stack = new StackPanel { Spacing = 22, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24, 0, 24, 80) };
        var pose = MascotImage(PoseListening, 88, "ready for your request"); pose.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(pose);
        stack.Children.Add(new TextBlock { Text = "What should we build in " + project + "?", FontSize = 26, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap });
        composerSlot.Width = 680; composerSlot.MaxWidth = 680; composerSlot.HorizontalAlignment = HorizontalAlignment.Center; composerSlot.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        stack.Children.Add(composerSlot);
        var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var (label, prompt) in new[]
        {
            ("Map this project", "Give me a short map of this project: what it does, the main folders, and where to start reading."),
            ("Find a safe first improvement", "Look through this project and suggest one small, low-risk improvement. Explain what you would change before editing anything."),
            ("Explain how it builds and tests", "How is this project built and tested? List the commands you would use and what each one checks.")
        })
        {
            var chip = new Button { Content = label, Style = Token("MasonToolButton"), CornerRadius = new CornerRadius(14), Padding = new Thickness(12, 0, 12, 0) };
            chip.Click += (_, _) => fill(prompt);
            AutomationProperties.SetName(chip, "Use prompt: " + label);
            chips.Children.Add(chip);
        }
        stack.Children.Add(chips);
        var host = new Grid();
        host.Children.Add(stack);
        return host;
    }
}
