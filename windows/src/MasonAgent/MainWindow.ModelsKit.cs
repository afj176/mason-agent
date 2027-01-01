using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Mason;

/// <summary>Colours of the Models page boards, each resolved from the theme family's tokens for light and dark.</summary>
public enum Ink { Text, Muted, Faint, Line, Hair, Card, Paper, Accent, OnAccent, Good, Warn, Bad, Track, Tint, Segment, Bar, Apps, Model, Context, ContextInUse, Other }

/// <summary>
/// The small parts the Models page is drawn with (docs/design/models-page.md, sizes from thread-first.md): 13 px text,
/// 28 px buttons with a 6 px radius (30 px in toolbars), 12 px cards with a 1 px hairline, 11 px caps labels, segmented
/// filters, bars and table rows. Every colour comes from <see cref="ThemePalette"/>, so all theme families work in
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
            Ink.Track => Mix(line, card, .3),
            Ink.Tint => Mix(card, ThemePalette.Accent(dark), dark ? .14 : .06),
            Ink.Segment => Mix(card, text, dark ? .1 : .05),
            // The graphics memory bar: other apps, a model that isn't in use, its context, and another loaded model.
            Ink.Bar => Mix(ThemePalette.Muted(dark), card, .45),
            Ink.Apps => Mix(ThemePalette.Muted(dark), card, .55),
            Ink.Model => Mix(card, ThemePalette.Accent(dark), dark ? .24 : .3),
            Ink.ContextInUse => Mix(card, ThemePalette.Accent(dark), dark ? .55 : .5),
            Ink.Context => Mix(card, ThemePalette.Accent(dark), dark ? .12 : .16),
            _ => Mix(ThemePalette.Muted(dark), card, .62)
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
                Ink.Accent or Ink.Good or Ink.Model or Ink.Bar => Windows.UI.ViewManagement.UIElementType.Highlight,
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
    /// <summary>A link that stands on its own in a card.</summary>
    HyperlinkButton StrongLink(string text, Action click) { var link = Link(text, click, 13); link.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; return link; }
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
    /// <summary>A menu surface (10 or 12 px radius) built for the theme in view. The Models page holds still while one is open.</summary>
    Flyout Menu(FrameworkElement content, Thickness padding, double radius = 10, FlyoutPlacementMode placement = FlyoutPlacementMode.BottomEdgeAlignedLeft)
    {
        bool dark = PageDark;
        var style = new Style(typeof(FlyoutPresenter));
        void Set(DependencyProperty property, object value) => style.Setters.Add(new Setter(property, value));
        Set(Control.PaddingProperty, padding); Set(Control.CornerRadiusProperty, new CornerRadius(radius)); Set(Control.BorderThicknessProperty, new Thickness(1));
        Set(Control.BackgroundProperty, InkBrush(Ink.Card, dark)); Set(Control.BorderBrushProperty, InkBrush(Ink.Line, dark));
        Set(FrameworkElement.MinWidthProperty, 0d); Set(FrameworkElement.MinHeightProperty, 0d); Set(FrameworkElement.MaxWidthProperty, 720d); Set(FrameworkElement.MaxHeightProperty, 900d);
        content.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        var flyout = new Flyout { Content = content, Placement = placement, FlyoutPresenterStyle = style, ShouldConstrainToRootBounds = true };
        flyout.Opening += (_, _) => openMenus++;
        flyout.Closed += (_, _) => { openMenus--; ShowModels(); };
        return flyout;
    }
    int openMenus;

    /// <summary>A row that is a button: no border, 8 px radius, filled while it is the chosen one.</summary>
    Button RowButton(UIElement content, string name, Action click, bool selected, double height, double radius = 8, double side = 12)
    {
        var row = new Button
        {
            Content = content, Style = Token("SubtleButtonStyle"), Height = height, MinHeight = height, Padding = new Thickness(side, 0, side, 0), CornerRadius = new CornerRadius(radius),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center
        };
        row.Click += (_, _) => click();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, name);
        if (!selected) return row;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(row, "Selected");
        return Painted(row, (b, dark) => b.Background = InkBrush(Ink.Segment, dark));
    }

    /// <summary>A menu of choices, each with a line saying what it does, and a check on the chosen one.</summary>
    Flyout OptionMenu((string Name, string Hint)[] options, int selected, Action<int> chosen, double width, FlyoutPlacementMode placement = FlyoutPlacementMode.BottomEdgeAlignedLeft)
    {
        var list = Down(2); list.Width = width;
        var flyout = Menu(list, new Thickness(5), 10, placement);
        for (int i = 0; i < options.Length; i++)
        {
            int at = i; var (name, hint) = options[i];
            var words = Down(1, Txt(name, 13, strong: true), Txt(hint, 12, Ink.Muted)); words.VerticalAlignment = VerticalAlignment.Center;
            var check = Sign("\uE73E", 12, Ink.Accent); check.Opacity = at == selected ? 1 : 0;
            list.Children.Add(RowButton(Columns("* auto", 10, words, check), name + ". " + hint, () => { flyout.Hide(); chosen(at); }, at == selected, 46, 7, 9));
        }
        return flyout;
    }
    static Ink ToneInk(SizeTone tone) => tone switch { SizeTone.Good => Ink.Good, SizeTone.Warn => Ink.Warn, SizeTone.Bad => Ink.Bad, _ => Ink.Muted };
    /// <summary>An icon in one of the page's colours.</summary>
    FontIcon Sign(string glyph, double size, Ink ink) => Painted(Glyph(glyph, size), (g, dark) => g.Foreground = InkBrush(ink, dark));

    /// <summary>What an element shows, as text: page content is replaced only when this changes, so a reading every few
    /// seconds never moves the keyboard focus or restarts a picture.</summary>
    static string Seen(object? element)
    {
        var text = new System.Text.StringBuilder();
        void Add(object? e)
        {
            switch (e)
            {
                case string s: text.Append(s).Append('\n'); break;
                case TextBlock t: text.Append(t.Text).Append('\n'); break;
                case Border b: Add(b.Child); break;
                case Microsoft.UI.Xaml.Controls.Panel p:
                    if (p is Grid g) foreach (var c in g.ColumnDefinitions) if (c.Width.IsStar) text.Append(Math.Round(c.Width.Value, 2)).Append(' ');
                    foreach (var child in p.Children) Add(child);
                    break;
                case ContentControl c: text.Append(c.IsEnabled ? '+' : '-').Append(Microsoft.UI.Xaml.Automation.AutomationProperties.GetItemStatus(c)).Append(c.Opacity); Add(c.Content); break;
                case ToggleSwitch t: text.Append(t.IsOn).Append(t.IsEnabled); break;
                case FontIcon i: text.Append(i.Glyph).Append(i.Opacity); break;
                case FrameworkElement f: text.Append(Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(f)); break;
            }
        }
        Add(element);
        return text.ToString();
    }

    /// <summary>Makes <paramref name="old"/>, which is on screen, show what <paramref name="next"/> shows, and swaps only the
    /// parts that differ. A download that moves every second then changes its words and its bar, and a switch or a button
    /// under the pointer stays the same control. False when the two don't match and the caller has to swap them.
    /// Set <see cref="FrameworkElement.Tag"/> on a row to what its buttons act on: rows for different things never match.</summary>
    static bool Settle(UIElement? old, UIElement? next)
    {
        if (old == null || next == null) return old == next;
        if (old.GetType() != next.GetType() || old is not FrameworkElement a || next is not FrameworkElement b || !Equals(a.Tag, b.Tag)) return false;
        if (a.Margin != b.Margin || !a.Width.Equals(b.Width) || !a.Height.Equals(b.Height) || a.MinHeight != b.MinHeight || a.MaxWidth != b.MaxWidth || a.Opacity != b.Opacity || a.Visibility != b.Visibility || a.HorizontalAlignment != b.HorizontalAlignment || a.VerticalAlignment != b.VerticalAlignment) return false;
        static bool Same(Brush? x, Brush? y) => x is SolidColorBrush p && y is SolidColorBrush q ? p.Color == q.Color && p.Opacity == q.Opacity : x == y;
        switch (a, b)
        {
            case (TextBlock x, TextBlock y):
                if (x.FontSize != y.FontSize || x.FontWeight.Weight != y.FontWeight.Weight || !Same(x.Foreground, y.Foreground) || x.TextWrapping != y.TextWrapping || x.MaxLines != y.MaxLines) return false;
                if (x.Text != y.Text) x.Text = y.Text;
                if (!Equals(ToolTipService.GetToolTip(x), ToolTipService.GetToolTip(y))) ToolTipService.SetToolTip(x, ToolTipService.GetToolTip(y));
                return true;
            case (Border x, Border y):
                if (!Same(x.Background, y.Background) || !Same(x.BorderBrush, y.BorderBrush)) return false;
                if (!Settle(x.Child, y.Child)) { var child = y.Child; y.Child = null; x.Child = child; }
                return true;
            case (Microsoft.UI.Xaml.Controls.Panel x, Microsoft.UI.Xaml.Controls.Panel y):
                if (x.Children.Count != y.Children.Count) return false;
                // Side by side is not one above the other.
                if (x is StackPanel p && y is StackPanel q && (p.Orientation != q.Orientation || p.Spacing != q.Spacing)) return false;
                if (x is Grid g && y is Grid h)
                {
                    if (g.ColumnDefinitions.Count != h.ColumnDefinitions.Count) return false;
                    for (int i = 0; i < g.ColumnDefinitions.Count; i++) if (g.ColumnDefinitions[i].Width != h.ColumnDefinitions[i].Width) g.ColumnDefinitions[i].Width = h.ColumnDefinitions[i].Width;
                }
                var parts = y.Children.ToArray();
                for (int i = 0; i < parts.Length; i++) if (!Settle(x.Children[i], parts[i])) { y.Children.Remove(parts[i]); x.Children[i] = parts[i]; }
                return true;
            // A control is kept whole or swapped whole, with what it does.
            case (Control, Control):
                return Seen(a) == Seen(b) && Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(a) == Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(b);
            case (Microsoft.UI.Xaml.Shapes.Shape x, Microsoft.UI.Xaml.Shapes.Shape y): return Same(x.Fill, y.Fill) && Same(x.Stroke, y.Stroke);
            case (FontIcon x, FontIcon y): return Same(x.Foreground, y.Foreground) && Seen(x) == Seen(y);
            default: return Seen(a) == Seen(b);
        }
    }
}
