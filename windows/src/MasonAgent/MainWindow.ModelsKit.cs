using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Mason;

/// <summary>Colours of the Models page boards, each resolved from the theme family's tokens for light and dark.</summary>
public enum Ink { Text, Muted, Faint, Line, Hair, Card, Paper, Accent, OnAccent, Good, Warn, Bad, Search, Track, Tint, Segment, Weights, Context, Others, Neutral }

/// <summary>
/// The small parts the Models page is drawn with (docs/design/models-page.md, sizes from thread-first.md): 13 px text,
/// 28 px buttons with a 6 px radius (30 px in toolbars), 12 px cards with a 1 px hairline, 11 px caps labels, segmented
/// filters, bars and table rows. Every colour comes from <see cref="ThemePalette"/>, so all five theme families work in
/// light and dark, and high contrast falls back to the system colours. Each element repaints itself when its theme changes.
/// </summary>
public sealed partial class MainWindow
{
    static Color InkColor(Ink ink, bool dark)
    {
        Color Mix(Color a, Color b, double t) => Color.FromArgb(255, (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
        var card = ThemePalette.Card(dark); var text = ThemePalette.Ink(dark); var line = ThemePalette.Line(dark);
        return ink switch
        {
            Ink.Text => text,
            Ink.Muted => ThemePalette.Muted(dark),
            Ink.Faint => Mix(ThemePalette.Muted(dark), card, .3),
            Ink.Line => line,
            Ink.Hair => Mix(line, card, .45),
            Ink.Card => card,
            Ink.Paper => ThemePalette.Background(dark),
            Ink.Accent => ThemePalette.Accent(dark),
            Ink.OnAccent => ThemePalette.OnAccent(dark),
            Ink.Good => ThemePalette.Success(dark),
            Ink.Warn => ThemePalette.Caution(dark),
            Ink.Bad => ThemePalette.Critical(dark),
            Ink.Search => ThemePalette.Search(dark),
            Ink.Track => Mix(line, card, .3),
            Ink.Tint => Mix(card, ThemePalette.Accent(dark), dark ? .14 : .06),
            Ink.Segment => Mix(card, text, dark ? .1 : .05),
            Ink.Weights => Mix(ThemePalette.Success(dark), card, .2),
            Ink.Context => Mix(ThemePalette.Success(dark), card, .55),
            Ink.Others => Mix(ThemePalette.Caution(dark), card, .55),
            _ => Mix(ThemePalette.Muted(dark), card, .35)
        };
    }
    static Brush InkBrush(Ink ink, bool dark)
    {
        if (BrandHighContrast)
        {
            var ui = new Windows.UI.ViewManagement.UISettings();
            var type = ink switch
            {
                Ink.Card or Ink.Paper or Ink.Tint or Ink.Segment or Ink.Track => Windows.UI.ViewManagement.UIElementType.Window,
                Ink.Accent or Ink.Good or Ink.Weights => Windows.UI.ViewManagement.UIElementType.Highlight,
                Ink.OnAccent => Windows.UI.ViewManagement.UIElementType.HighlightText,
                _ => Windows.UI.ViewManagement.UIElementType.WindowText
            };
            return new SolidColorBrush(ui.UIElementColor(type));
        }
        return new SolidColorBrush(InkColor(ink, dark));
    }
    bool PageDark => root.ActualTheme == ElementTheme.Dark;

    /// <summary>Paints <paramref name="element"/> now and again whenever its theme changes (light/dark or theme family).</summary>
    T Painted<T>(T element, Action<T, bool> paint) where T : FrameworkElement
    {
        paint(element, PageDark);
        element.ActualThemeChanged += (_, _) => paint(element, element.ActualTheme == ElementTheme.Dark);
        element.Loaded += (_, _) => paint(element, element.ActualTheme == ElementTheme.Dark);
        return element;
    }

    TextBlock Txt(string text, double size = 13, Ink ink = Ink.Text, bool strong = false, bool mono = false)
    {
        var block = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        if (strong) block.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        if (mono) block.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        return Painted(block, (b, dark) => b.Foreground = InkBrush(ink, dark));
    }
    TextBlock Wrapped(string text, double size = 13, Ink ink = Ink.Muted)
    {
        var block = Txt(text, size, ink); block.TextWrapping = TextWrapping.WrapWholeWords; block.TextTrimming = TextTrimming.None; block.LineHeight = size * 1.5; return block;
    }
    /// <summary>11 px semibold caps with letter spacing: "WHAT IT CAN DO".</summary>
    TextBlock Caps(string text, Ink ink = Ink.Faint)
    {
        var block = Txt(text.ToUpperInvariant(), 11, ink, strong: true); block.CharacterSpacing = 50; return block;
    }
    /// <summary>A card: theme surface, 1 px hairline, 12 px radius.</summary>
    Border Panel(UIElement? child, Thickness padding, double radius = 12, Ink border = Ink.Line, Ink fill = Ink.Card) =>
        Painted(new Border { Child = child, Padding = padding, CornerRadius = new CornerRadius(radius), BorderThickness = new Thickness(1) }, (b, dark) => { b.Background = InkBrush(fill, dark); b.BorderBrush = InkBrush(border, dark); });
    /// <summary>A hairline under a row.</summary>
    Border Rule(UIElement child, Thickness padding, double height = double.NaN) =>
        Painted(new Border { Child = child, Padding = padding, Height = height, BorderThickness = new Thickness(0, 0, 0, 1) }, (b, dark) => b.BorderBrush = InkBrush(Ink.Hair, dark));
    /// <summary>A 28 px button (30 px in toolbars), 6 px radius, 12 px text; the accent one is the page's main action.</summary>
    Button Act(string text, Action click, bool accent = false, double height = 28)
    {
        var button = new Button { Content = text, Height = height, MinHeight = height, Padding = new Thickness(12, 0, 12, 0), FontSize = 12, CornerRadius = new CornerRadius(6), VerticalAlignment = VerticalAlignment.Center };
        if (accent) button.Style = Token("AccentButtonStyle");
        button.Click += (_, _) => click();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text);
        return button;
    }
    /// <summary>A text link in the accent colour.</summary>
    HyperlinkButton Link(string text, Action click, double size = 12)
    {
        var link = new HyperlinkButton { Content = text, FontSize = size, Padding = new Thickness(0), MinHeight = 0, VerticalAlignment = VerticalAlignment.Center };
        link.Click += (_, _) => click();
        return Painted(link, (l, dark) => l.Foreground = InkBrush(Ink.Accent, dark));
    }
    /// <summary>A dot of a status colour, 6 px.</summary>
    Microsoft.UI.Xaml.Shapes.Ellipse Spot(Ink ink, double size = 6) =>
        Painted(new Microsoft.UI.Xaml.Shapes.Ellipse { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center }, (e, dark) => e.Fill = InkBrush(ink, dark));
    /// <summary>A rounded bar: the filled part of a track.</summary>
    Grid Meter(double part, Ink fill, double height = 6, Ink track = Ink.Track)
    {
        part = double.IsFinite(part) ? Math.Clamp(part, 0, 1) : 0;
        var grid = new Grid { Height = height, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(Painted(new Border { CornerRadius = new CornerRadius(height / 2) }, (b, dark) => b.Background = InkBrush(track, dark)));
        var bar = new Grid(); bar.ColumnDefinitions.Add(new() { Width = new GridLength(part, GridUnitType.Star) }); bar.ColumnDefinitions.Add(new() { Width = new GridLength(1 - part, GridUnitType.Star) });
        if (part > 0) bar.Children.Add(Painted(new Border { CornerRadius = new CornerRadius(height / 2) }, (b, dark) => b.Background = InkBrush(fill, dark)));
        grid.Children.Add(bar);
        return grid;
    }
    /// <summary>A bar in segments (graphics memory: weights, context, other apps, free).</summary>
    Grid Segments(double height, params (double Part, Ink Fill)[] parts)
    {
        var grid = new Grid { Height = height };
        grid.Children.Add(Painted(new Border { CornerRadius = new CornerRadius(height / 2) }, (b, dark) => b.Background = InkBrush(Ink.Track, dark)));
        var bar = new Grid { CornerRadius = new CornerRadius(height / 2) };
        double rest = 1;
        for (int i = 0; i < parts.Length; i++)
        {
            double part = Math.Clamp(double.IsFinite(parts[i].Part) ? parts[i].Part : 0, 0, rest); rest -= part;
            bar.ColumnDefinitions.Add(new() { Width = new GridLength(part, GridUnitType.Star) });
            var fill = parts[i].Fill; var piece = Painted(new Border(), (b, dark) => b.Background = InkBrush(fill, dark));
            Grid.SetColumn(piece, i); bar.Children.Add(piece);
        }
        bar.ColumnDefinitions.Add(new() { Width = new GridLength(Math.Max(0, rest), GridUnitType.Star) });
        grid.Children.Add(bar);
        return grid;
    }
    /// <summary>A grid row with fixed and star columns ("*" or a number), children in order.</summary>
    static Grid Columns(string widths, double spacing, params UIElement[] children)
    {
        var grid = new Grid { ColumnSpacing = spacing };
        foreach (var w in widths.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            grid.ColumnDefinitions.Add(new() { Width = w == "auto" ? GridLength.Auto : w.EndsWith('*') ? new GridLength(w.Length == 1 ? 1 : double.Parse(w[..^1], System.Globalization.CultureInfo.InvariantCulture), GridUnitType.Star) : new GridLength(double.Parse(w, System.Globalization.CultureInfo.InvariantCulture)) });
        for (int i = 0; i < children.Length; i++) { if (children[i] is FrameworkElement f && f.VerticalAlignment == VerticalAlignment.Stretch) f.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn((FrameworkElement)children[i], i); grid.Children.Add(children[i]); }
        return grid;
    }
    /// <summary>Top-aligns a layout grid's columns (Columns centres them for table rows).</summary>
    static Grid Top(Grid grid)
    {
        grid.VerticalAlignment = VerticalAlignment.Top;
        foreach (var child in grid.Children.OfType<FrameworkElement>()) child.VerticalAlignment = VerticalAlignment.Top;
        return grid;
    }
    static StackPanel Across(double spacing, params UIElement[] items)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing, VerticalAlignment = VerticalAlignment.Center };
        foreach (var item in items) panel.Children.Add(item);
        return panel;
    }
    static StackPanel Down(double spacing, params UIElement[] items)
    {
        var panel = new StackPanel { Spacing = spacing };
        foreach (var item in items) panel.Children.Add(item);
        return panel;
    }
    /// <summary>A mono tag with a hairline border: "qwen4moe", "19.8 GB".</summary>
    Border Tag(string text) => Panel(Txt(text, 11, Ink.Muted, mono: true), new Thickness(7, 3, 7, 3), 5);
    /// <summary>A small filled pill: "BEST FIT".</summary>
    Border Pill2(string text, Ink ink)
    {
        var label = Txt(text, 11, ink, strong: true);
        return Painted(new Border { Child = label, Padding = new Thickness(6, 2, 6, 2), CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center },
            (b, dark) => { var c = InkColor(ink, dark); var card = InkColor(Ink.Card, dark); b.Background = BrandHighContrast ? InkBrush(Ink.Card, dark) : new SolidColorBrush(Color.FromArgb(255, (byte)(card.R + (c.R - card.R) * .15), (byte)(card.G + (c.G - card.G) * .15), (byte)(card.B + (c.B - card.B) * .15))); });
    }

    /// <summary>A segmented filter (30 px, 26 px segments). Returns the view and a way to select an index.</summary>
    (Border View, Action<int> Select, Action<int, string> Relabel) Filters(string[] labels, Action<int> chosen, int selected = 0)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
        var buttons = new List<(Button Button, TextBlock Label, Border Face)>();
        int current = selected;
        void Paint()
        {
            foreach (var (button, label, face) in buttons)
            {
                bool on = buttons.IndexOf((button, label, face)) == current;
                bool dark = face.ActualTheme == ElementTheme.Dark || (face.ActualTheme == ElementTheme.Default && PageDark);
                face.Background = on ? InkBrush(Ink.Card, dark) : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                face.BorderBrush = on ? InkBrush(Ink.Line, dark) : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                label.Foreground = InkBrush(on ? Ink.Text : Ink.Muted, dark);
                label.FontWeight = on ? Microsoft.UI.Text.FontWeights.Medium : Microsoft.UI.Text.FontWeights.Normal;
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(button, on ? "Selected" : "");
            }
        }
        for (int i = 0; i < labels.Length; i++)
        {
            var label = new TextBlock { Text = labels[i], FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            var face = new Border { Child = label, Height = 26, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1) };
            var button = new Button { Content = face, Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), MinHeight = 0, Height = 26 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, labels[i]);
            int at = i; button.Click += (_, _) => { current = at; Paint(); chosen(at); };
            buttons.Add((button, label, face)); row.Children.Add(button);
        }
        var view = Painted(new Border { Child = row, Height = 30, Padding = new Thickness(2), CornerRadius = new CornerRadius(7), VerticalAlignment = VerticalAlignment.Center }, (b, dark) => { b.Background = InkBrush(Ink.Segment, dark); Paint(); });
        return (view, i => { current = i; Paint(); }, (i, text) => { if (i < buttons.Count) { buttons[i].Label.Text = text; Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(buttons[i].Button, text); } });
    }

    /// <summary>A labelled select (30 px) with a hint under it, as on the In use card.</summary>
    (StackPanel View, ComboBox Box, TextBlock Hint) Select(string label, string[] options, int selected)
    {
        var box = new ComboBox { ItemsSource = options, SelectedIndex = Math.Clamp(selected, -1, options.Length - 1), Height = 30, MinHeight = 30, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 0, 0, 0) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, label);
        var hint = Txt("", 12, Ink.Muted);
        return (Down(5, Txt(label, 12, Ink.Muted), box, hint), box, hint);
    }

    /// <summary>A flyout with a short list of choices; picking one runs it.</summary>
    static void Choices(FrameworkElement anchor, string title, IEnumerable<(string Label, string Detail, Action Pick)> choices)
    {
        var list = new StackPanel { Spacing = 2, Width = 320 };
        var flyout = new Flyout();
        list.Children.Add(new TextBlock { Text = title, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(8, 4, 8, 6) });
        int n = 0;
        foreach (var (label, detail, pick) in choices)
        {
            n++;
            var body = new StackPanel { Spacing = 1 };
            body.Children.Add(new TextBlock { Text = label, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
            if (detail.Length > 0) body.Children.Add(new TextBlock { Text = detail, FontSize = 11, Opacity = .7, TextTrimming = TextTrimming.CharacterEllipsis });
            var item = new Button { Content = body, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Style = Token("SubtleButtonStyle"), Padding = new Thickness(8, 6, 8, 6) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, label);
            item.Click += (_, _) => { flyout.Hide(); pick(); };
            list.Children.Add(item);
        }
        if (n == 0) list.Children.Add(new TextBlock { Text = "Nothing on this PC fits this job yet. Discover finds one.", FontSize = 12, Opacity = .7, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 0, 8, 6) });
        flyout.Content = new ScrollViewer { Content = list, MaxHeight = 360 };
        flyout.ShowAt(anchor);
    }
}
