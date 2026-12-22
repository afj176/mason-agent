using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Mason;

/// <summary>docs/design/design-canvas.md §6 and §7: the Look bar over the canvas and the Match list.</summary>
public sealed partial class MainWindow
{
    /// <summary>The Look bar. It shows <see cref="State"/> and reports each change; the Design tab sends it to the canvas and keeps it.</summary>
    sealed class LookBar
    {
        public required FrameworkElement View { get; init; }
        /// <summary>Draws the bar for a design system. The state stays when the same system is read again.</summary>
        public required Action<DesignLook> Show { get; init; }
        public required Action Reset { get; init; }
        public required Action Shuffle { get; init; }
        public required Func<DesignLookState> State { get; init; }
        /// <summary>Keep is off while a run works.</summary>
        public required Action<bool> Busy { get; init; }
    }

    static LookBar BuildLookBar(Action<bool> changed, Action<bool> before, Action keep)
    {
        var state = DesignLookState.None; DesignLook? look = null; bool busy = false, filling = false;
        TextBlock Caption(string text) => new() { Text = text, Style = Token("MasonCaptionSecondary") };
        Button Act(string text, string style) { var b = new Button { Content = text, Style = Token(style), Height = 32, FontSize = 13, Padding = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Bottom }; AutomationProperties.SetName(b, text); return b; }
        var wells = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Height = 32 };
        var colours = new StackPanel { Spacing = 4 }; colours.Children.Add(Caption(DesignLook.ColoursWord)); colours.Children.Add(wells);
        var shuffle = Act(DesignLook.Shuffle, "MasonToolButton"); ToolTipService.SetToolTip(shuffle, DesignLook.Shuffle + " · Space");
        var hold = Act(DesignLook.Before, "MasonToolButton"); var reset = Act(DesignLook.Reset, "MasonToolButton"); var keepButton = Act(DesignLook.Keep, "MasonPrimaryButton");
        var ownCorners = new TextBlock { Text = DesignLook.OwnCornersWord, Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center, Height = 24, Padding = new Thickness(0, 4, 0, 0) };
        (StackPanel View, Slider Slider) Scale(string name, double min, double max, double step, Func<double, DesignLookState> next)
        {
            var slider = new Slider { Minimum = min, Maximum = max, StepFrequency = step, SmallChange = step, LargeChange = step * 5, IsThumbToolTipEnabled = false, MinWidth = 104, Height = 32 };
            AutomationProperties.SetName(slider, name);
            slider.ValueChanged += (_, e) => { if (filling) return; state = next(Math.Round(e.NewValue, 3)); Ready(); changed(false); };
            var view = new StackPanel { Spacing = 4 }; view.Children.Add(Caption(name)); view.Children.Add(slider);
            return (view, slider);
        }
        var spacing = Scale(DesignLook.Spacing, .6, 1.6, .02, v => state with { Spacing = v });
        var corners = Scale(DesignLook.CornersWord, 0, 28, 1, v => state with { Corners = v == look!.Corner ? null : v });
        var titles = Scale(DesignLook.Titles, .75, 1.25, .01, v => state with { Titles = v });
        corners.View.Children.Add(ownCorners);

        void Ready() { reset.IsEnabled = hold.IsEnabled = state.Changed; keepButton.IsEnabled = state.Changed && !busy; }
        void Fill()
        {
            if (look == null) return;
            filling = true;
            colours.Visibility = shuffle.Visibility = look.Colours.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            spacing.View.Visibility = look.Spaces.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            titles.View.Visibility = look.Sizes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            corners.View.Visibility = look.Corners.Count > 0 || look.OwnCorners ? Visibility.Visible : Visibility.Collapsed;
            corners.Slider.Visibility = look.Corners.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ownCorners.Visibility = look.OwnCorners ? Visibility.Visible : Visibility.Collapsed;
            corners.Slider.Maximum = Math.Max(28, look.Corner);
            spacing.Slider.Value = state.Spacing; titles.Slider.Value = state.Titles; corners.Slider.Value = state.Corners ?? look.Corner;
            wells.Children.Clear();
            foreach (var family in look.Colours)
            {
                var hex = look.Shown(family, state); var colour = ParseColour(hex)!.Value;
                // The button's own states would grey the colour under the pointer, so the well is its content.
                var well = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(colour), BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(60, 128, 128, 128)) };
                var picker = new ColorPicker { Color = colour, IsAlphaEnabled = false, IsMoreButtonVisible = false, IsColorSliderVisible = true, IsHexInputVisible = true, ColorSpectrumShape = ColorSpectrumShape.Box };
                var button = new Button { Content = well, Style = Token("MasonQuietButton"), Padding = new Thickness(0), Width = 30, Height = 30, MinWidth = 0, Flyout = new Flyout { Content = picker } };
                void Name(string value) { AutomationProperties.SetName(button, family.Label + " colour, " + value); ToolTipService.SetToolTip(button, family.Label); }
                Name(hex);
                picker.ColorChanged += (_, e) =>
                {
                    var next = $"#{e.NewColor.R:x2}{e.NewColor.G:x2}{e.NewColor.B:x2}";
                    if (look.Shown(family, state) == next) return;
                    well.Background = new SolidColorBrush(e.NewColor); Name(next);
                    state = state with { Colours = new Dictionary<string, string>(state.Colours) { [family.Base] = next } };
                    Ready(); changed(false);
                };
                wells.Children.Add(button);
            }
            filling = false; Ready();
        }
        void Shuffled() { if (look == null || look.Colours.Count == 0) return; state = look.Shuffled(state, Random.Shared.NextDouble() * 360, Random.Shared.Next(4)); Fill(); changed(true); }
        shuffle.Click += (_, _) => Shuffled();
        reset.Click += (_, _) => { state = DesignLookState.None; Fill(); changed(true); };
        keepButton.Click += (_, _) => keep();
        // A button marks its own presses as handled, so holding is heard with handledEventsToo. Enter and Space hold too.
        bool held = false;
        void Hold(bool on) { if (held == on) return; held = on; before(on); }
        hold.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => Hold(true)), true);
        hold.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => Hold(false)), true);
        hold.PointerExited += (_, _) => Hold(false); hold.PointerCaptureLost += (_, _) => Hold(false); hold.LostFocus += (_, _) => Hold(false);
        hold.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, e) => { if (e.Key is VirtualKey.Space or VirtualKey.Enter) Hold(true); }), true);
        hold.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler((_, e) => { if (e.Key is VirtualKey.Space or VirtualKey.Enter) Hold(false); }), true);

        // One row while it fits; the sliders take a second row, and the buttons a third, as the tab narrows.
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 }; left.Children.Add(colours); left.Children.Add(shuffle);
        var middle = new Grid { ColumnSpacing = 18 };
        for (int i = 0; i < 3; i++) middle.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        int column = 0; foreach (var part in new[] { spacing.View, corners.View, titles.View }) { Grid.SetColumn(part, column++); middle.Children.Add(part); }
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right }; right.Children.Add(hold); right.Children.Add(reset); right.Children.Add(keepButton);
        var row = new Grid { ColumnSpacing = 22 };
        for (int i = 0; i < 3; i++) { row.RowDefinitions.Add(new() { Height = GridLength.Auto }); row.ColumnDefinitions.Add(new() { Width = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto }); }
        row.Children.Add(left); row.Children.Add(middle); row.Children.Add(right);
        var card = new Border { Child = row, Style = Token("MasonCard"), Padding = new Thickness(16, 10, 16, 12), Margin = new Thickness(16, 0, 16, 16), MaxWidth = 1000, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(card, DesignLook.Name);
        int shape = -1;
        void Arrange(double width)
        {
            int next = width >= 960 ? 0 : width >= 560 ? 1 : 2;
            if (next == shape) return; shape = next;
            void Put(FrameworkElement e, int r, int c, int span) { Grid.SetRow(e, r); Grid.SetColumn(e, c); Grid.SetColumnSpan(e, span); }
            Put(left, 0, 0, next == 2 ? 3 : 1); Put(middle, next == 0 ? 0 : 1, next == 0 ? 1 : 0, next == 0 ? 1 : 3); Put(right, next == 2 ? 2 : 0, next == 2 ? 0 : 2, next == 2 ? 3 : 1);
            middle.Margin = new Thickness(0, next == 0 ? 0 : 10, 0, 0); right.Margin = new Thickness(0, next == 2 ? 10 : 0, 0, 0);
        }
        card.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        Arrange(0);
        // Space anywhere on the bar shuffles, except on a control that has its own use for it.
        card.KeyDown += (_, e) => { if (e.Key == VirtualKey.Space && !e.Handled) { e.Handled = true; Shuffled(); } };
        return new LookBar
        {
            View = card, State = () => state, Shuffle = Shuffled, Show = next => { look = next; Fill(); }, Busy = on => { busy = on; Ready(); },
            Reset = () => { state = DesignLookState.None; Fill(); }
        };
    }

    /// <summary>The Match list: each finding with what settles it.</summary>
    static FrameworkElement MatchList(IReadOnlyList<DesignMatchFinding> findings, bool busy, Action<DesignMatchFinding, DesignMatchUse> use, Action<DesignMatchFinding> ask, Action<DesignMatchFinding> leave)
    {
        var list = new StackPanel { Width = 320, Spacing = 14 };
        foreach (var finding in findings)
        {
            var f = finding;
            var section = new StackPanel { Spacing = 4 };
            if (list.Children.Count > 0) { section.BorderThickness = new Thickness(0, 1, 0, 0); section.Padding = new Thickness(0, 14, 0, 0); section.BorderBrush = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]; }
            section.Children.Add(new TextBlock { Text = f.Title, Style = Token("MasonBodyStrong") });
            section.Children.Add(new TextBlock { Text = f.Detail, Style = Token("MasonBodySecondary"), TextWrapping = TextWrapping.Wrap });
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
            Button Act(string text, string style, Action act) { var b = new Button { Content = text, Style = Token(style), Height = 30, FontSize = 13, Padding = new Thickness(11, 0, 11, 0) }; AutomationProperties.SetName(b, text + ", " + f.Title); b.Click += (_, _) => act(); row.Children.Add(b); return b; }
            foreach (var u in f.Uses) Act(u.Label, u == f.Uses[0] ? "MasonPrimaryButton" : "MasonToolButton", () => use(f, u)).IsEnabled = !busy;
            if (f.Uses.Count == 0) Act(DesignMatch.Ask, "MasonToolButton", () => ask(f));
            Act(DesignMatch.Leave, "MasonQuietButton", () => leave(f));
            section.Children.Add(row);
            list.Children.Add(section);
        }
        return new ScrollViewer { Content = list, MaxHeight = 440, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
}
