using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Mason;

public sealed partial class MainWindow
{
    /// <summary>
    /// The answers panel on the message box (docs/design/asks.md §1–§2): the pose, a short title, one 40 px row per answer
    /// with its number and note, and a field to answer in your own words. 1–N picks, ↑/↓ move, Enter sends, Esc closes.
    /// </summary>
    /// <param name="keyboard">Whether it takes the keyboard when it comes up (CodeAskPlace).</param>
    /// <param name="typing">Hears what is in the field, so it is kept when the panel goes.</param>
    static FrameworkElement AskPanel(CodeAsk ask, bool keyboard, Action<string> typing, Action<CodeAskAnswer> choose, Action<string> ownWords, Action close)
    {
        // A key or a click that was meant for what stood here before is no answer.
        long since = Environment.TickCount64; bool Seen() => Environment.TickCount64 - since >= CodeSessionQuestions.GlanceMilliseconds;
        var answers = CodeAsks.Answers(ask);
        int highlighted = CodeAsks.Highlighted(ask);
        bool access = ask.Kind == CodeAsk.AccessKind;
        Brush Resource(string key) => (Brush)Application.Current.Resources[key];
        var root = new StackPanel { Spacing = 0 };

        var head = new Grid { ColumnSpacing = 10, Padding = new Thickness(14, 12, 8, 6) };
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var pose = MascotImage(access ? PoseApproval : PoseListening, 30, access ? "asking for access" : "listening"); pose.Height = 26; pose.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(pose);
        var title = new TextBlock { Text = CodeAsks.Title(ask), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(title, 1); head.Children.Add(title);
        if (access)
        {
            var now = new TextBlock { Text = "Now: Plan", Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(now, 2); head.Children.Add(now);
        }
        var closeButton = new Button { Content = new FontIcon { Glyph = "", FontSize = 11 }, Style = Token("MasonQuietButton"), Width = 28, Height = 28, Padding = new Thickness(0) };
        AutomationProperties.SetName(closeButton, "Close and type instead");
        ToolTipService.SetToolTip(closeButton, "Close and type instead · Esc");
        closeButton.Click += (_, _) => close();
        Grid.SetColumn(closeButton, 3); head.Children.Add(closeButton);
        root.Children.Add(head);

        var list = new StackPanel { Spacing = 0, Padding = new Thickness(6, 0, 6, 0) };
        AutomationProperties.SetName(list, CodeAsks.Title(ask));
        var rows = new List<(Button Button, Border Surface, TextBlock Number, FontIcon Arrow)>();
        void Highlight(int index)
        {
            highlighted = index;
            for (int i = 0; i < rows.Count; i++)
            {
                bool on = i == index;
                // Styles, not brushes from the app's resources, so the row follows the window's theme.
                rows[i].Surface.Style = Token(on ? "MasonAskRowOn" : "MasonAskRow");
                rows[i].Number.Style = Token(on ? "MasonAskNumberOn" : "MasonAskNumber");
                rows[i].Arrow.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        for (int i = 0; i < answers.Length; i++)
        {
            var answer = answers[i];
            var line = new Grid { ColumnSpacing = 12 };
            line.ColumnDefinitions.Add(new() { Width = new GridLength(12) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var number = new TextBlock { Text = (i + 1).ToString(), Style = Token("MasonAskNumber") };
            line.Children.Add(number);
            var label = new TextBlock { Text = answer.Label, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(label, 1); line.Children.Add(label);
            if (answer.Note.Length > 0)
            {
                var note = new TextBlock { Text = "· " + answer.Note, Style = Token("MasonCaptionSecondary"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetColumn(note, 2); line.Children.Add(note);
            }
            var arrow = new FontIcon { Glyph = "", Style = Token("MasonGlyphAccent"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(arrow, 3); line.Children.Add(arrow);
            var rowSurface = new Border { Style = Token("MasonAskRow"), Child = line };
            var button = new Button
            {
                Content = rowSurface, Height = 40, Padding = new Thickness(0), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(8),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            };
            AutomationProperties.SetName(button, (i + 1) + ". " + answer.Label + (answer.Note.Length > 0 ? ", " + answer.Note : ""));
            int index = i;
            button.Click += (_, _) => { if (Seen()) choose(answer); };
            button.PointerEntered += (_, _) => Highlight(index);
            button.GotFocus += (_, _) => Highlight(index);
            rows.Add((button, rowSurface, number, arrow));
            list.Children.Add(button);
        }
        root.Children.Add(list);

        var own = new Grid { ColumnSpacing = 10, MinHeight = 40 };
        own.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); own.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); own.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        own.Children.Add(new FontIcon { Glyph = "", Style = Token("MasonGlyphSecondary"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        var field = new TextBox { PlaceholderText = CodeAsks.OwnWords, BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), FontSize = 14, VerticalAlignment = VerticalAlignment.Center, MaxLength = 16000 };
        AutomationProperties.SetName(field, "Answer in your own words");
        ComposerBox(field);
        field.TextChanged += (_, _) => typing(Typed(field));
        Grid.SetColumn(field, 1); own.Children.Add(field);
        var hint = new TextBlock { Text = CodeAsks.Hint(ask), Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(hint, 2); own.Children.Add(hint);
        // The divider comes from a style so it follows the window's theme.
        root.Children.Add(new Border { Style = Token("MasonAskOwnWords"), Child = own });

        root.KeyDown += (_, e) =>
        {
            bool inField = field.FocusState != FocusState.Unfocused;
            if (e.Key == VirtualKey.Escape) { close(); e.Handled = true; return; }
            if (e.Key == VirtualKey.Enter)
            {
                if (inField && field.Text.Trim().Length > 0) ownWords(field.Text.Trim());
                else if (Seen()) choose(answers[highlighted]);
                e.Handled = true; return;
            }
            if (inField) return;
            if (e.Key is VirtualKey.Down or VirtualKey.Up)
            {
                Highlight((highlighted + (e.Key == VirtualKey.Down ? 1 : answers.Length - 1)) % answers.Length);
                rows[highlighted].Button.Focus(FocusState.Keyboard);
                e.Handled = true; return;
            }
            int n = e.Key >= VirtualKey.Number1 && e.Key <= VirtualKey.Number9 ? e.Key - VirtualKey.Number1 + 1
                : e.Key >= VirtualKey.NumberPad1 && e.Key <= VirtualKey.NumberPad9 ? e.Key - VirtualKey.NumberPad1 + 1 : 0;
            if (n >= 1 && n <= answers.Length) { if (Seen()) choose(answers[n - 1]); e.Handled = true; }
        };
        Highlight(highlighted);
        var surface = Fluent.Float(new Border { Child = root, Style = Token("MasonComposer"), BorderBrush = Resource("AccentFillColorDefaultBrush") }, 8);
        surface.Loaded += (_, _) => { since = Environment.TickCount64; if (keyboard) rows[highlighted].Button.Focus(FocusState.Programmatic); };
        AutomationProperties.SetName(surface, access ? "Mason is asking for access" : "Mason is asking");
        return surface;
    }
}
