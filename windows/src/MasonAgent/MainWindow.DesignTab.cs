using System.IO;
using System.Text.Json;
using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.System;
using Words = Mason.Code.CodeDesign.Words;

namespace Mason;

/// <summary>
/// The Design tab of the side panel (docs/design/design-tools.md §4.1–§4.6, board A–D): the second row (All frames ·
/// Desktop · Phone, Comment · Edit text · Knobs · Variants, zoom), the hint row, and the canvas, a web view showing
/// every frame of design/ in a sandboxed iframe on its own origin. Everything it shows is read from the one design
/// state (<see cref="DesignState"/>); everything it does is a change to a file under design/ or to the session.
/// </summary>
public sealed partial class MainWindow
{
    sealed class DesignPanel
    {
        public required Grid View { get; init; }
        /// <summary>The tab row's Export ⌄ and Build it, shown beside the close button while the tab is open.</summary>
        public required Button Export { get; init; }
        public required Button Build { get; init; }
        public DesignState? State { get; set; }
        /// <summary>Reads the state again for the current session and redraws what changed.</summary>
        public required Action<IReadOnlyList<string>?> Reload { get; init; }
        public required Action<string?> Focus { get; init; }
        /// <summary>Another session (or none) is shown.</summary>
        public required Action<CodeSession?> Show { get; init; }
        /// <summary>The window's theme changed.</summary>
        public required Action Theme { get; init; }
        public required Func<string?> Focused { get; init; }
        /// <summary>For review captures: the comment popover on the focused frame, and the canvas as a picture.</summary>
        public required Func<string, (FrameworkElement, FlyoutBase)?> CommentPopover { get; init; }
        public required Func<Task<(FrameworkElement View, byte[] Png)?>> Picture { get; init; }
        public required Action<bool> OpenKnobs { get; init; }
        public required Action<string> Mode { get; init; }
    }

    /// <summary>Set by the session page: imports a session `mason` handed over and opens it on the Design tab (§9.4).</summary>
    Action<string, string?>? designHandoff;

    /// <summary>`mason /design open` started or activated the app with --open-session FILE [--design FRAME].</summary>
    internal void OpenDesignHandoff(IReadOnlyList<string> args)
    {
        var (file, frame) = CodeDesignHandoff.Parse(args);
        if (file == null) return;
        Navigate("Code");
        designHandoff?.Invoke(file, frame);
    }

    sealed record DesignHost(Func<CodeSession?> Current, CodeStore Store, Action<string> Say, Action Changed, Action<string> SendRequest,
        Action<string> AskVariants, Action<CodeSession, string> Note, Func<bool> Busy)
    {
        /// <summary>run-fixes.md §6: Start a design sets the request box to "Design " with the cursor after it.</summary>
        public Action StartDesign { get; init; } = () => { };
    }

    DesignPanel BuildDesignPanel(DesignHost host)
    {
        var view = new Grid();
        CoreWebView2? core = null; bool ready = false;
        view.RowDefinitions.Add(new() { Height = GridLength.Auto });
        view.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        view.RowDefinitions.Add(new() { Height = GridLength.Auto });

        // ── the second row: filter or back, the tools, the zoom ─────────────────────────────────────────────────
        var segments = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
        var track = new Border { Child = segments, Style = Token("MasonSegmentTrack"), Height = 28, Padding = new Thickness(2), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(track, "Which frames");
        var back = new Button { Content = Words.Back, Style = Token("MasonQuietButton"), Height = 28, Padding = new Thickness(8, 0, 8, 0), FontSize = 12.5 };
        AutomationProperties.SetName(back, "Back to all frames");
        var focusName = new TextBlock { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var left = Row(track, back, focusName); left.Spacing = 8; left.VerticalAlignment = VerticalAlignment.Center;
        // The tools are buttons with the segmented control's selected look while active (board B).
        Button Tool(string label) { var t = new Button { Content = label, Style = Token("MasonQuietButton"), Height = 28, FontSize = 12.5, Padding = new Thickness(10, 0, 10, 0) }; AutomationProperties.SetName(t, label); return t; }
        var comment = Tool(Words.Comment); var editText = Tool(Words.EditText); var knobsToggle = Tool(Words.Knobs); var variants = Tool(Words.Variants);
        bool knobsOpen = false;
        void Look(Button tool, bool on) { tool.Style = Token(on ? "MasonSegmentSelected" : "MasonQuietButton"); AutomationProperties.SetName(tool, (string)tool.Content + (on ? ", on" : "")); }
        var tools = Row(comment, editText, knobsToggle, variants); tools.Spacing = 4; tools.VerticalAlignment = VerticalAlignment.Center;
        var helpers = new TextBlock { Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        var zoom = new Button { Content = "100%", Style = Token("MasonQuietButton"), Height = 28, FontSize = 12, MinWidth = 52, Padding = new Thickness(8, 0, 8, 0) };
        AutomationProperties.SetName(zoom, "Zoom");
        var zoomMenu = Fluent.Acrylic(new MenuFlyout());
        foreach (var (label, value) in new[] { ("Fit · F", "fit"), ("100% · Ctrl+0", "100"), ("Zoom in · Ctrl+=", "in"), ("Zoom out · Ctrl+−", "out") })
        { var item = new MenuFlyoutItem { Text = label }; var v = value; item.Click += (_, _) => Post(new { zoom = v }); zoomMenu.Items.Add(item); }
        zoom.Flyout = zoomMenu;
        var second = new Grid { ColumnSpacing = 10, Padding = new Thickness(14, 0, 10, 0) };
        second.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); second.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        second.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); second.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); second.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        second.Children.Add(left); Grid.SetColumn(tools, 1); second.Children.Add(tools);
        Grid.SetColumn(helpers, 3); second.Children.Add(helpers); Grid.SetColumn(zoom, 4); second.Children.Add(zoom);
        var secondRow = new Border { Child = second, Height = 44, Style = Token("MasonCardSection"), BorderThickness = new Thickness(0, 0, 0, 1) };
        view.Children.Add(secondRow);

        // ── the canvas, the knobs column and the empty state ──────────────────────────────────────────────────
        var body = new Grid();
        body.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetRow(body, 1); view.Children.Add(body);
        var canvas = new WebView2 { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, DefaultBackgroundColor = Microsoft.UI.Colors.Transparent };
        AutomationProperties.SetName(canvas, "Design canvas");
        body.Children.Add(canvas);
        var emptyTitle = new TextBlock { Text = Words.EmptyTitle, Style = Token("MasonSubtitle"), HorizontalAlignment = HorizontalAlignment.Center };
        var emptyBody = new TextBlock { Text = Words.EmptyBody, Style = Token("MasonBodySecondary"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 340, HorizontalAlignment = HorizontalAlignment.Center };
        var emptyPose = MascotImage(PoseListening, 72, "no designs yet"); emptyPose.HorizontalAlignment = HorizontalAlignment.Center;
        var empty = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        empty.Children.Add(emptyPose); empty.Children.Add(emptyTitle); empty.Children.Add(emptyBody);
        // run-fixes.md §6: a visible way in. Start a design (primary) beside Make a design system.
        var startDesign = new Button { Content = Words.StartDesign, Style = Token("MasonPrimaryButton"), Height = 32, FontSize = 13, Padding = new Thickness(14, 0, 14, 0) };
        var makeSystem = new Button { Content = Words.MakeSystem, Style = Token("MasonToolButton"), Height = 32, FontSize = 13, Padding = new Thickness(14, 0, 14, 0) };
        startDesign.Click += (_, _) => host.StartDesign();
        makeSystem.Click += (_, _) => { if (host.Busy()) { host.Say(Words.WaitForRun); return; } host.SendRequest(CodeDesign.SystemRequest); };
        AutomationProperties.SetName(startDesign, Words.StartDesign); AutomationProperties.SetName(makeSystem, Words.MakeSystem);
        var emptyActions = Row(startDesign, makeSystem); emptyActions.Spacing = 8; emptyActions.HorizontalAlignment = HorizontalAlignment.Center; emptyActions.Margin = new Thickness(0, 6, 0, 0);
        empty.Children.Add(emptyActions);
        body.Children.Add(empty);
        var problem = new TextBlock { Style = Token("MasonBodySecondary"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(18), Visibility = Visibility.Collapsed };
        body.Children.Add(problem);
        var knobRows = new StackPanel { Spacing = 10, Padding = new Thickness(14, 10, 14, 14) };
        var knobTitle = new TextBlock { Text = Words.Knobs, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var knobReset = new Button { Content = Words.Reset, Style = Token("MasonToolButton"), Height = 26, FontSize = 12 };
        var knobKeep = new Button { Content = Words.Keep, Style = Token("MasonPrimaryButton"), Height = 26, FontSize = 12 };
        var knobHead = new Grid { ColumnSpacing = 6, Padding = new Thickness(14, 0, 10, 0), Height = 40 };
        knobHead.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); knobHead.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); knobHead.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        knobHead.Children.Add(knobTitle); Grid.SetColumn(knobReset, 1); knobHead.Children.Add(knobReset); Grid.SetColumn(knobKeep, 2); knobHead.Children.Add(knobKeep);
        var knobPanel = new Grid { Width = 264, Visibility = Visibility.Collapsed };
        knobPanel.RowDefinitions.Add(new() { Height = GridLength.Auto }); knobPanel.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        knobPanel.Children.Add(new Border { Child = knobHead, Style = Token("MasonHeaderBar"), Height = 40 });
        var knobScroll = new ScrollViewer { Content = knobRows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; Grid.SetRow(knobScroll, 1); knobPanel.Children.Add(knobScroll);
        var knobEdge = new Border { Child = knobPanel, Style = Token("MasonSidebar"), BorderThickness = new Thickness(1, 0, 0, 0), Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(knobEdge, Words.Knobs);
        Grid.SetColumn(knobEdge, 1); body.Children.Add(knobEdge);

        // ── the hint row ─────────────────────────────────────────────────────────────────────────────────────
        var hint = new TextBlock { Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var showInFolder = CodeLink(Words.ShowInFolder, (_, _) => { });
        showInFolder.Visibility = Visibility.Collapsed; showInFolder.Padding = new Thickness(0); showInFolder.FontSize = 12;
        var hintLine = Row(hint, showInFolder); hintLine.Spacing = 10; hintLine.VerticalAlignment = VerticalAlignment.Center;
        var foot = new Border { Child = hintLine, Style = Token("MasonCardSection"), Height = 36, Padding = new Thickness(14, 0, 14, 0) };
        Grid.SetRow(foot, 2); view.Children.Add(foot);

        // ── the tab row's actions ────────────────────────────────────────────────────────────────────────────
        var export = new Button { Content = Words.Export, Style = Token("MasonToolButton") };
        AutomationProperties.SetName(export, "Export frames");
        var build = new Button { Content = Words.BuildIt, Style = Token("MasonPrimaryButton") };
        AutomationProperties.SetName(build, "Build this frame into the app");
        ToolTipService.SetToolTip(build, Words.ExportHint);

        DesignPanel panel = null!;
        CodeSession? shown = null;
        string filter = "all", mode = "";
        string? saved = null, exportHint = null;
        bool started = false, exportOpen = false;
        var origins = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var drawingShown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingKnobs = new Dictionary<string, (DesignKnob Knob, string Value)>(StringComparer.Ordinal);
        string? framesKey = null;

        void Post(object message)
        {
            if (core == null || !ready) return;
            try { core.PostWebMessageAsJson(JsonSerializer.Serialize(message)); } catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        string? Focused() => shown == null ? null : CodeDesign.Live(shown.Id).Focus;
        DesignFrame? FocusedFrame() => panel.State?.Frame(Focused());
        int Origin(string path) { if (!origins.TryGetValue(path, out var n)) origins[path] = n = origins.Count + 1; return n; }

        // Frames on disk plus any frame still being written for the first time.
        IReadOnlyList<DesignFrame> Frames()
        {
            var state = panel.State;
            if (state == null) return [];
            var list = state.Frames.ToList();
            foreach (var (path, partial) in state.Drawing)
                if (state.Frame(path) == null && CodeDesign.IsFrame(path, state.Folder ?? CodeDesign.Folder))
                    list.Add(CodeDesign.Describe(path, state.Folder ?? CodeDesign.Folder, partial));
            return list;
        }
        string? VariantsOf()
        {
            var focus = FocusedFrame()?.Path ?? Focused();
            if (focus == null || panel.State == null) return null;
            bool running = panel.State.Variants.Any(v => v.Frame.Equals(focus, StringComparison.OrdinalIgnoreCase));
            bool any = panel.State.Frames.Any(f => f.VariantOf != null && f.VariantOf.Equals(focus, StringComparison.OrdinalIgnoreCase));
            return running || any ? focus : null;
        }

        void SendTheme()
        {
            bool dark = view.ActualTheme == ElementTheme.Dark;
            var t = ThemePalette.Tokens(dark);
            string Hex(Windows.UI.Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            Post(new
            {
                theme = new Dictionary<string, string>
                {
                    ["--ink"] = "#" + t.Text.ToString("X6"), ["--muted"] = Hex(ThemePalette.Muted(dark)), ["--accent"] = "#" + t.Accent.ToString("X6"),
                    ["--on-accent"] = "#" + t.OnAccent.ToString("X6"), ["--line"] = "#" + t.Line.ToString("X6"), ["--card"] = "#" + t.Card.ToString("X6"), ["--bg"] = "transparent"
                },
                keep = Words.KeepThisOne
            });
        }

        void SendFrames(bool fit = false)
        {
            var frames = Frames();
            var list = frames.Select(f => new { path = f.Path, name = f.Name, w = f.Width, h = f.Height, kind = f.Kind, deck = f.Deck, variantOf = f.VariantOf, origin = CodeDesignCanvas.FrameOrigin(Origin(f.Path)) }).ToArray();
            var key = JsonSerializer.Serialize(list) + "|" + Focused() + "|" + VariantsOf();
            if (key == framesKey && !fit) return;
            framesKey = key;
            Post(new { frames = list, focus = Focused(), variantsOf = VariantsOf(), fit });
        }
        void SendDrawing() => Post(new { drawing = (panel.State?.Drawing.Keys ?? []).ToDictionary(k => k, _ => 1) });
        void SendPins()
        {
            var comments = panel.State?.Comments ?? [];
            Post(new { pins = comments.Select((c, i) => new { frame = c.Frame, n = i + 1, x = c.X, y = c.Y }).ToArray() });
        }
        void SendMode() => Post(new { mode = Focused() == null ? "" : mode });

        // ── what the rows say ────────────────────────────────────────────────────────────────────────────────
        void RenderRows()
        {
            var state = panel.State;
            var focus = FocusedFrame();
            string? variantsOf = VariantsOf();
            segments.Children.Clear();
            foreach (var (label, value) in new[] { (Words.AllFrames, "all"), (Words.Desktop, "desktop"), (Words.Phone, "phone") })
            {
                bool on = filter == value;
                var segment = new Button { Content = label, Style = Token(on ? "MasonSegmentSelected" : "MasonSegmentItem"), Height = 24, FontSize = 12, Padding = new Thickness(10, 0, 10, 0) };
                AutomationProperties.SetName(segment, label + (on ? ", selected" : ""));
                var v = value; segment.Click += (_, _) => { filter = v; RenderRows(); Post(new { filter = v }); };
                segments.Children.Add(segment);
            }
            bool focused = Focused() != null;
            track.Visibility = focused ? Visibility.Collapsed : Visibility.Visible;
            back.Visibility = focusName.Visibility = focused ? Visibility.Visible : Visibility.Collapsed;
            focusName.Text = variantsOf != null ? Words.VariantsHeader(Path.GetFileName(variantsOf)) : focus?.Name ?? Path.GetFileName(Focused() ?? "");
            comment.IsEnabled = editText.IsEnabled = focused && focus != null;
            variants.IsEnabled = focused && focus != null && focus.VariantOf == null && !host.Busy();
            if (!focused && mode.Length > 0) { mode = ""; SendMode(); }
            Look(comment, mode == "comment"); Look(editText, mode == "edit"); Look(knobsToggle, knobsOpen); Look(variants, variantsOf != null);
            int running = state?.Variants.Count(v => variantsOf != null && v.Frame.Equals(variantsOf, StringComparison.OrdinalIgnoreCase)) ?? 0;
            int helperCount = running > 0 ? running : state?.Frames.Count(f => variantsOf != null && f.VariantOf != null && f.VariantOf.Equals(variantsOf, StringComparison.OrdinalIgnoreCase)) ?? 0;
            helpers.Text = Words.Helpers(helperCount);
            helpers.Visibility = variantsOf != null && helperCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            int frames = Frames().Count;
            empty.Visibility = frames == 0 ? Visibility.Visible : Visibility.Collapsed;
            canvas.Visibility = frames == 0 ? Visibility.Collapsed : Visibility.Visible;
            export.IsEnabled = build.IsEnabled = state?.Frames.Count > 0;
            build.IsEnabled = build.IsEnabled && !host.Busy();
            RenderHint();
        }
        void RenderHint()
        {
            string? variantsOf = VariantsOf();
            hint.Text = saved ?? (exportOpen ? Words.ExportHint : variantsOf != null ? Words.VariantsHint(Path.GetFileName(variantsOf)) : Focused() != null ? Words.FocusHint : Words.CanvasHint);
            showInFolder.Visibility = saved != null ? Visibility.Visible : Visibility.Collapsed;
        }

        // ── the knobs column ─────────────────────────────────────────────────────────────────────────────────
        void RenderKnobs()
        {
            knobRows.Children.Clear();
            bool open = knobsOpen;
            knobEdge.Visibility = knobPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (!open || panel.State is not { } state) return;
            var focus = FocusedFrame();
            var knobs = focus != null ? state.Knobs(focus.Path) : state.Knobs("");
            if (focus == null) knobs = knobs.Where(k => k.Source == "tokens").ToArray();
            knobKeep.IsEnabled = knobReset.IsEnabled = pendingKnobs.Count > 0;
            if (knobs.Count == 0)
            {
                knobRows.Children.Add(new TextBlock { Text = "Ask Mason to add knobs, for example \"add knobs for spacing and accent\".", Style = Token("MasonBodySecondary"), TextWrapping = TextWrapping.Wrap });
                return;
            }
            string? group = null;
            foreach (var knob in knobs)
            {
                var heading = knob.Source == "tokens" ? Path.GetFileName(knob.File) : focus?.Name ?? "";
                if (heading != group) { group = heading; knobRows.Children.Add(new TextBlock { Text = heading, Style = Token("MasonGroupLabel") }); }
                var key = knob.File + "|" + knob.Variable;
                var value = pendingKnobs.TryGetValue(key, out var pending) ? pending.Value : knob.Value;
                var label = new TextBlock { Text = knob.Label, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                var shownValue = new TextBlock { Text = value, Style = Token("MasonMonoMuted"), VerticalAlignment = VerticalAlignment.Center };
                var line = new Grid { ColumnSpacing = 8 };
                line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                line.Children.Add(label); Grid.SetColumn(shownValue, 1); line.Children.Add(shownValue);
                var row = new StackPanel { Spacing = 4 };
                row.Children.Add(line);
                void Apply(string next)
                {
                    pendingKnobs[key] = (knob, next); shownValue.Text = next; knobKeep.IsEnabled = knobReset.IsEnabled = true;
                    Post(new { knob = knob.Variable, value = next, path = focus?.Path, all = knob.Source == "tokens" });
                }
                if (knob.Kind == "color" && ParseColour(value) is { } colour)
                {
                    var well = new Border { Width = 28, Height = 20, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(colour), BorderThickness = new Thickness(1), Style = Token("MasonInsetCard"), Padding = new Thickness(0) };
                    well.Background = new SolidColorBrush(colour);
                    var picker = new ColorPicker { Color = colour, IsAlphaEnabled = false, IsMoreButtonVisible = false, IsColorSliderVisible = true, IsHexInputVisible = true, ColorSpectrumShape = ColorSpectrumShape.Box };
                    picker.ColorChanged += (_, e) => { well.Background = new SolidColorBrush(e.NewColor); Apply($"#{e.NewColor.R:x2}{e.NewColor.G:x2}{e.NewColor.B:x2}"); };
                    var wellButton = new Button { Content = well, Padding = new Thickness(2), Style = Token("MasonQuietButton"), Flyout = new Flyout { Content = picker } };
                    AutomationProperties.SetName(wellButton, knob.Label + " colour, " + value);
                    line.Children.Remove(shownValue); var right = Row(shownValue, wellButton); right.Spacing = 6; Grid.SetColumn(right, 1); line.Children.Add(right);
                }
                else if (knob.Min is { } min && knob.Max is { } max && double.TryParse(System.Text.RegularExpressions.Regex.Match(value, @"-?\d*\.?\d+").Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number))
                {
                    bool small = max - min <= 8;
                    var slider = new Slider { Minimum = min, Maximum = max, Value = Math.Clamp(number, min, max), StepFrequency = small ? 0.05 : 1, SmallChange = small ? 0.05 : 1, IsThumbToolTipEnabled = false };
                    AutomationProperties.SetName(slider, knob.Label);
                    slider.ValueChanged += (_, e) => Apply(CodeDesign.WithUnit(knob.Value, e.NewValue));
                    row.Children.Add(slider);
                }
                knobRows.Children.Add(row);
            }
        }
        knobsToggle.Click += (_, _) => { knobsOpen = !knobsOpen; Look(knobsToggle, knobsOpen); RenderKnobs(); };
        knobReset.Click += (_, _) => { pendingKnobs.Clear(); Post(new { reset = 1 }); RenderKnobs(); };
        knobKeep.Click += (_, _) =>
        {
            if (host.Current() is not { } s || pendingKnobs.Count == 0) return;
            try { CodeDesign.EnsureIdle(s); } catch (InvalidOperationException e) { host.Say(e.Message); return; }
            var kept = new List<string>();
            foreach (var (knob, value) in pendingKnobs.Values.ToArray())
            {
                try
                {
                    var before = ReadDesignFile(s.Workspace, knob.File);
                    var file = CodeDesign.KeepKnob(s.Workspace, knob, value);
                    CodeDesign.NoteForModel(s, CodeDesign.Words.KnobKept(knob.Variable, value, file));
                    CodeDesign.Record(host.Store, s, file, before, ReadDesignFile(s.Workspace, file), "Kept " + knob.Label + " in " + file);
                    kept.Add(knob.Label);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { host.Say(e.Message); }
            }
            pendingKnobs.Clear(); Post(new { reset = 1 });
            host.Changed(); RenderKnobs();
        };

        // ── comment and edit text ────────────────────────────────────────────────────────────────────────────
        void SetMode(string next)
        {
            mode = mode == next ? "" : next;
            Look(comment, mode == "comment"); Look(editText, mode == "edit");
            SendMode();
        }
        comment.Click += (_, _) => SetMode("comment");
        editText.Click += (_, _) => SetMode("edit");
        void AddComment(CodeSession s, CodeDesignComment item)
        {
            s.DesignComments.Add(item);
            try { host.Store.Save(s); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { s.DesignComments.Remove(item); host.Say(e.Message); return; }
            panel.Reload(null); host.Changed();
        }
        (FrameworkElement, FlyoutBase)? Popover(string frame, string selector, string text, string description, double x, double y, double cx, double cy)
        {
            if (host.Current() is not { } s) return null;
            var note = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64, MaxHeight = 140, MaxLength = 2000, Width = 280 };
            AutomationProperties.SetName(note, Words.CommentOn(description));
            var cancel = new Button { Content = Words.Cancel, Style = Token("MasonToolButton"), Height = 28 };
            var add = new Button { Content = Words.Add, Style = Token("MasonPrimaryButton"), Height = 28, IsEnabled = false };
            note.TextChanged += (_, _) => add.IsEnabled = note.Text.Trim().Length > 0;
            var buttons = Row(cancel, add); buttons.HorizontalAlignment = HorizontalAlignment.Right;
            var content = new StackPanel { Spacing = 10 };
            content.Children.Add(new TextBlock { Text = Words.CommentOn(description), Style = Token("MasonBodyStrong"), TextWrapping = TextWrapping.Wrap, MaxWidth = 280 });
            content.Children.Add(note); content.Children.Add(buttons);
            var flyout = new Flyout { Content = content, Placement = FlyoutPlacementMode.Bottom };
            cancel.Click += (_, _) => flyout.Hide();
            void Add() { if (note.Text.Trim().Length == 0) return; flyout.Hide(); AddComment(s, new(Guid.NewGuid(), frame, selector, text, description, x, y, note.Text.Trim())); }
            add.Click += (_, _) => Add();
            note.KeyDown += (_, e) =>
            {
                bool ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                if (e.Key == VirtualKey.Enter && ctrl) { e.Handled = true; Add(); }
            };
            flyout.Opened += (_, _) => note.Focus(FocusState.Programmatic);
            flyout.ShowAt(canvas, new FlyoutShowOptions { Position = new Windows.Foundation.Point(Math.Max(0, cx), Math.Max(0, cy + 6)), Placement = FlyoutPlacementMode.Bottom });
            return (content, flyout);
        }
        void Edited(string frame, string old, string now, string selector, string description, double x, double y)
        {
            if (host.Current() is not { } s) return;
            try { CodeDesign.EnsureIdle(s); } catch (InvalidOperationException e) { host.Say(e.Message); Reload([frame]); return; }
            try
            {
                var before = ReadDesignFile(s.Workspace, frame);
                if (CodeDesign.EditText(s.Workspace, frame, old, now))
                {
                    CodeDesign.Record(host.Store, s, frame, before, ReadDesignFile(s.Workspace, frame), "Changed text in " + frame);
                    host.Note(s, Words.TextChanged(Path.GetFileName(frame), old, now));
                    host.Changed();
                    return;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { host.Say(e.Message); }
            // More than once (or nowhere): the change becomes a comment chip instead.
            host.Say(Words.Ambiguous(old));
            AddComment(s, new(Guid.NewGuid(), frame, selector, old, description, x, y, $"Change \"{old}\" to \"{now}\""));
            Reload([frame]);
        }

        // ── variants ─────────────────────────────────────────────────────────────────────────────────────────
        variants.Click += (_, _) => { if (FocusedFrame() is { VariantOf: null } f) host.AskVariants(f.Path); };

        // ── export ───────────────────────────────────────────────────────────────────────────────────────────
        string scope = "frame";
        var exportFlyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        var exportBody = new StackPanel { Spacing = 6, Width = 300 };
        exportFlyout.Content = exportBody;
        IReadOnlyList<DesignFrame> ExportFrames()
        {
            var state = panel.State; if (state == null) return [];
            var focus = FocusedFrame();
            return scope switch
            {
                "all" => state.Frames.Where(f => f.VariantOf == null).ToArray(),
                "deck" => (focus?.Deck ?? state.Frames.FirstOrDefault(f => f.Deck != null)?.Deck) is { } deck ? state.Frames.Where(f => f.Deck == deck).ToArray() : [],
                _ => focus != null ? [focus] : state.Frames.Take(1).ToArray()
            };
        }
        void RenderExport()
        {
            exportBody.Children.Clear();
            var choices = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
            bool hasDeck = panel.State?.Frames.Any(f => f.Deck != null) == true;
            foreach (var (label, value) in new[] { (Words.ThisFrame, "frame"), (Words.All, "all"), (Words.Deck, "deck") })
            {
                if (value == "deck" && !hasDeck) continue;
                bool on = scope == value;
                var segment = new Button { Content = label, Style = Token(on ? "MasonSegmentSelected" : "MasonSegmentItem"), Height = 24, FontSize = 12, Padding = new Thickness(10, 0, 10, 0) };
                var v = value; segment.Click += (_, _) => { scope = v; RenderExport(); };
                choices.Children.Add(segment);
            }
            exportBody.Children.Add(new Border { Child = choices, Style = Token("MasonSegmentTrack"), Height = 28, Padding = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 4) });
            var frames = ExportFrames();
            bool anySvg = frames.Any(f => f.Svg);
            foreach (var (name, detail) in Words.ExportRows)
            {
                var line = new Grid { ColumnSpacing = 10, Height = 36, Padding = new Thickness(10, 0, 6, 0) };
                line.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                line.Children.Add(new TextBlock { Text = name, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center });
                var note = new TextBlock { Text = detail, Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(note, 1); line.Children.Add(note);
                FrameworkElement row;
                if (name == "PNG")
                {
                    var one = new Button { Content = "1×", Style = Token("MasonToolButton"), Height = 26, FontSize = 12, Padding = new Thickness(10, 0, 10, 0) };
                    var two = new Button { Content = "2×", Style = Token("MasonToolButton"), Height = 26, FontSize = 12, Padding = new Thickness(10, 0, 10, 0) };
                    AutomationProperties.SetName(one, "Export PNG at 1×"); AutomationProperties.SetName(two, "Export PNG at 2×");
                    one.Click += (_, _) => _ = Export("png"); two.Click += (_, _) => _ = Export("png2");
                    var pair = Row(one, two); pair.Spacing = 4; Grid.SetColumn(pair, 2); line.Children.Add(pair);
                    row = new Border { Child = line, Style = Token("MasonAskRow"), Padding = new Thickness(0), Margin = new Thickness(0) };
                }
                else
                {
                    string format = name switch { "PDF" => "pdf", "SVG" => "svg", _ => "html" };
                    var button = new Button { Content = line, Padding = new Thickness(0), Height = 36, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Style = Token("MasonQuietButton") };
                    button.IsEnabled = frames.Count > 0 && (format != "svg" || anySvg);
                    AutomationProperties.SetName(button, "Export " + name + ", " + detail);
                    button.Click += (_, _) => _ = Export(format);
                    row = button;
                }
                exportBody.Children.Add(row);
            }
        }
        async Task Export(string format)
        {
            exportFlyout.Hide();
            if (host.Current() is not { } s) return;
            var frames = ExportFrames();
            if (format == "svg") frames = frames.Where(f => f.Svg).ToArray();
            if (frames.Count == 0) return;
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            saved = "Exporting…"; RenderHint();
            try
            {
                var result = await Task.Run(() => CodeDesignRender.Export(s.Workspace, frames, format, downloads, null, CancellationToken.None, free: true));
                var names = string.Join(", ", result.Files.Select(Path.GetFileName));
                saved = Words.Saved(names);
                var first = result.Files.FirstOrDefault();
                showInFolder.Tag = first;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or Microsoft.Playwright.PlaywrightException or TimeoutException or OperationCanceledException) { saved = e.Message; showInFolder.Tag = null; }
            RenderHint();
            showInFolder.Visibility = showInFolder.Tag is string ? Visibility.Visible : Visibility.Collapsed;
        }
        showInFolder.Click += (_, _) =>
        {
            if (showInFolder.Tag is not string file) return;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "/select,\"" + file + "\"") { UseShellExecute = true }); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { host.Say(e.Message); }
        };
        exportFlyout.Opening += (_, _) => { exportOpen = true; saved = null; RenderExport(); RenderHint(); };
        exportFlyout.Closed += (_, _) => { exportOpen = false; RenderHint(); };
        export.Flyout = exportFlyout;
        build.Click += (_, _) =>
        {
            var frame = FocusedFrame() ?? panel.State?.Frames.FirstOrDefault(f => f.VariantOf == null);
            if (frame == null || host.Busy()) return;
            host.SendRequest(CodeDesign.BuildRequest(frame.Path));
        };

        // ── focus ────────────────────────────────────────────────────────────────────────────────────────────
        void Focus(string? path)
        {
            if (shown == null) return;
            CodeDesign.Live(shown.Id).Focus = path == null ? null : CodeDesign.Normalize(path);
            if (path == null) mode = "";
            framesKey = null;
            Post(new { focusOnly = Focused(), variantsOf = VariantsOf() });
            SendMode(); RenderRows(); RenderKnobs();
        }
        back.Click += (_, _) => Focus(null);

        // ── the web view ─────────────────────────────────────────────────────────────────────────────────────
        async Task Initialize()
        {
            if (started) return;
            started = true;
            try
            {
                string folder = Path.Combine(Store.Root, "code-webview", CodeDesignCanvas.Domain);
                var env = await CoreWebView2Environment.CreateWithOptionsAsync(null, folder, null);
                await canvas.EnsureCoreWebView2Async(env);
                core = canvas.CoreWebView2 ?? throw new InvalidOperationException("The WebView2 runtime did not initialize.");
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.IsPasswordAutosaveEnabled = false;
                core.Settings.IsGeneralAutofillEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.NewWindowRequested += (_, args) => args.Handled = true;
                core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
                core.DownloadStarting += (_, args) => args.Cancel = true;
                core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
                static bool Ours(string uri) => Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme == "https" && (u.Host.Equals(CodeDesignCanvas.CanvasHost, StringComparison.OrdinalIgnoreCase) || CodeDesignCanvas.FrameIndex(u.Host) > 0) || uri == "about:blank" || uri.StartsWith("about:srcdoc", StringComparison.Ordinal);
                core.NavigationStarting += (_, args) => { if (!Ours(args.Uri)) args.Cancel = true; };
                core.FrameNavigationStarting += (_, args) => { if (!Ours(args.Uri)) args.Cancel = true; };
                core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
                core.WebResourceRequested += (_, args) =>
                {
                    var req = args.Request;
                    if (!Uri.TryCreate(req.Uri, UriKind.Absolute, out var uri) || req.Method is not ("GET" or "HEAD") || (shown == null && !uri.Host.Equals(CodeDesignCanvas.CanvasHost, StringComparison.OrdinalIgnoreCase)))
                    { args.Response = env.CreateWebResourceResponse(null, 403, "Forbidden", "Content-Security-Policy: default-src 'none'"); return; }
                    CodeDesignCanvas.Response answer;
                    try { answer = CodeDesignCanvas.Serve(shown?.Workspace ?? "", uri, CodeDesignCanvas.Page()); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { answer = new(404, [], "text/plain", "default-src 'none'"); }
                    var stream = new MemoryStream(req.Method == "HEAD" ? [] : answer.Body, false).AsRandomAccessStream();
                    args.Response = env.CreateWebResourceResponse(answer.Status == 200 ? stream : null, answer.Status, answer.Status switch { 200 => "OK", 403 => "Forbidden", _ => "Not Found" },
                        "Content-Type: " + answer.Type + "\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nContent-Security-Policy: " + answer.Policy);
                };
                core.WebMessageReceived += (_, args) =>
                {
                    if (!args.Source.StartsWith(CodeDesignCanvas.CanvasUrl, StringComparison.OrdinalIgnoreCase)) return;
                    JsonElement m;
                    try { using var doc = JsonDocument.Parse(args.WebMessageAsJson); m = doc.RootElement.Clone(); } catch (JsonException) { return; }
                    string S(string name) => m.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
                    bool Has(string name) => m.TryGetProperty(name, out var present);
                    double D(string name) => m.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : 0;
                    if (Has("ready")) { ready = true; framesKey = null; SendTheme(); SendFrames(fit: true); SendDrawing(); SendPins(); SendMode(); return; }
                    if (m.TryGetProperty("zoom", out var z) && z.ValueKind == JsonValueKind.Number) { zoom.Content = z.GetInt32() + "%"; return; }
                    if (m.TryGetProperty("focus", out var f)) { Focus(f.ValueKind == JsonValueKind.String ? f.GetString() : null); return; }
                    if (Has("keep")) { KeepVariant(S("keep")); return; }
                    if (Has("pick")) { Popover(S("pick"), S("selector"), S("text"), S("description"), D("x"), D("y"), D("cx"), D("cy")); return; }
                    if (Has("edit")) { Edited(S("edit"), S("old"), S("now"), S("selector"), S("description"), D("x"), D("y")); return; }
                };
                canvas.ActualThemeChanged += (_, _) => SendTheme();
                core.Navigate(CodeDesignCanvas.CanvasUrl);
            }
            catch (Exception error)
            {
                started = false;
                problem.Text = error.HResult == unchecked((int)0x80070002) ? "Install or repair the Microsoft Edge WebView2 Runtime, then open Design again." : "The design canvas could not start. " + error.Message;
                problem.Visibility = Visibility.Visible;
            }
        }
        canvas.Loaded += async (_, _) => await Initialize();

        void KeepVariant(string chosen)
        {
            if (host.Current() is not { } s) return;
            try
            {
                CodeDesign.EnsureIdle(s);
                var folder = CodeDesign.FolderOf(s.Workspace) ?? CodeDesign.Folder;
                var original = CodeDesign.Describe(chosen, folder, "").VariantOf;
                if (original == null) return;
                // Every file Keep this one can touch, before: so Changes and Undo cover it.
                var family = (panel.State?.Frames ?? []).Where(f => f.Path.Equals(original, StringComparison.OrdinalIgnoreCase) || (f.VariantOf?.Equals(original, StringComparison.OrdinalIgnoreCase) ?? false)).Select(f => f.Path).Append(original).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var before = family.ToDictionary(p => p, p => ReadDesignFile(s.Workspace, p), StringComparer.OrdinalIgnoreCase);
                var changed = CodeDesign.KeepVariant(s.Workspace, chosen);
                CodeDesign.NoteForModel(s, CodeDesign.Words.VariantKept(CodeDesign.Normalize(chosen), original));
                foreach (var path in changed) CodeDesign.Record(host.Store, s, path, before.GetValueOrDefault(path), ReadDesignFile(s.Workspace, path), "Kept " + Path.GetFileName(chosen) + " as " + Path.GetFileName(original));
                CodeDesign.Live(s.Id).ClearVariants(original);
                Focus(original);
                host.Changed();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { host.Say(e.Message); }
        }

        void Reload(IReadOnlyList<string>? paths)
        {
            var s = shown;
            panel.State = s == null ? null : DesignState.Load(s.Workspace, s);
            if (s == null) { RenderRows(); return; }
            var drawing = panel.State!.Drawing;
            SendFrames();
            // A frame being written is patched in place with its text so far; one that finished reloads from its file.
            // A part-written SVG is cut at its last whole tag and closed so it draws as it grows.
            foreach (var (path, partial) in drawing)
                Post(new { patch = path, html = path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ? CodeDesign.PartialSvg(partial) ?? "" : partial });
            var finished = drawingShown.Where(p => !drawing.ContainsKey(p)).ToList();
            var reload = (paths ?? []).Select(CodeDesign.Normalize).Where(p => !drawing.ContainsKey(p)).Concat(finished).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // A token file or anything a frame links (css, pictures) redraws every frame.
            if (reload.Any(p => panel.State.Frame(p) == null)) reload = reload.Concat(panel.State.Frames.Select(f => f.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (reload.Count > 0) Post(new { reload });
            drawingShown.Clear(); foreach (var p in drawing.Keys) drawingShown.Add(p);
            SendDrawing(); SendPins();
            RenderRows();
            if (knobsOpen && (paths == null || paths.Count > 0) && pendingKnobs.Count == 0) RenderKnobs();
        }

        void Show(CodeSession? next)
        {
            bool other = !ReferenceEquals(shown, next) || shown?.Workspace != next?.Workspace;
            shown = next;
            if (other) { origins.Clear(); drawingShown.Clear(); pendingKnobs.Clear(); framesKey = null; mode = ""; saved = null; }
            Reload(null);
            if (other) { framesKey = null; SendFrames(fit: true); }
        }

        panel = new DesignPanel
        {
            View = view, Export = export, Build = build,
            Reload = Reload, Focus = Focus, Show = Show, Theme = SendTheme, Focused = Focused,
            OpenKnobs = open => { knobsOpen = open; Look(knobsToggle, open); RenderKnobs(); },
            Mode = next => { mode = next; SendMode(); RenderRows(); },
            CommentPopover = description => Focused() is { } f ? Popover(f, "header > h1", "", description, 120, 64, 240, 220) : null,
            Picture = async () =>
            {
                if (core == null || canvas.Visibility != Visibility.Visible || view.Visibility != Visibility.Visible) return null;
                using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
                var bytes = new byte[stream.Size];
                stream.Seek(0);
                using (var reader = new Windows.Storage.Streams.DataReader(stream)) { await reader.LoadAsync((uint)stream.Size); reader.ReadBytes(bytes); reader.DetachStream(); }
                return (canvas, bytes);
            }
        };
        RenderRows();
        return panel;
    }

    static string? ReadDesignFile(string workspace, string relative)
    {
        try { var full = new CodeWorkspace(workspace).Resolve(CodeDesign.Normalize(relative)); return File.Exists(full) ? File.ReadAllText(full) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>#rgb, #rrggbb, #rrggbbaa or rgb()/rgba() as a colour; anything else (oklch, a var) has no well.</summary>
    static Windows.UI.Color? ParseColour(string value)
    {
        value = value.Trim();
        var hex = System.Text.RegularExpressions.Regex.Match(value, "^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$");
        if (hex.Success)
        {
            var h = hex.Groups[1].Value;
            if (h.Length == 3) h = string.Concat(h.Select(c => new string(c, 2)));
            byte P(int at) => Convert.ToByte(h.Substring(at, 2), 16);
            return Windows.UI.Color.FromArgb(h.Length == 8 ? P(6) : (byte)255, P(0), P(2), P(4));
        }
        var rgb = System.Text.RegularExpressions.Regex.Match(value, @"^rgba?\(\s*(\d{1,3})[\s,]+(\d{1,3})[\s,]+(\d{1,3})");
        if (rgb.Success) return Windows.UI.Color.FromArgb(255, (byte)Math.Min(255, int.Parse(rgb.Groups[1].Value)), (byte)Math.Min(255, int.Parse(rgb.Groups[2].Value)), (byte)Math.Min(255, int.Parse(rgb.Groups[3].Value)));
        return null;
    }

    /// <summary>"Drew N frames" (§9.3 thread cards): the same card as Ready to review, the design folder and system on
    /// its second line, a row per frame with its size, and Open in Design (primary).</summary>
    static FrameworkElement DesignFramesCard(IReadOnlyList<DesignFrame> frames, DesignSystem? system, Action<string?>? open)
    {
        var head = new Grid { ColumnSpacing = 12, Padding = new Thickness(14, 12, 14, 12) };
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var pose = MascotImage(PoseReview, 28, "drew frames"); pose.Height = 28; pose.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(pose);
        var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new TextBlock { Text = Words.Drew(frames.Count), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        words.Children.Add(new TextBlock { Text = Words.SystemLine(system), Style = Token("MasonCaptionSecondary") });
        Grid.SetColumn(words, 1); head.Children.Add(words);
        if (open != null)
        {
            var button = new Button { Content = Words.OpenInDesign, Style = Token("MasonPrimaryButton"), Height = 30, VerticalAlignment = VerticalAlignment.Center };
            button.Click += (_, _) => open(frames.Count == 1 ? frames[0].Path : null);
            Grid.SetColumn(button, 2); head.Children.Add(button);
        }
        var card = new StackPanel(); card.Children.Add(head);
        var list = new StackPanel { Padding = new Thickness(14, 2, 14, 2) };
        foreach (var frame in frames.Take(6))
        {
            var line = new Grid { ColumnSpacing = 10, MinHeight = 30 };
            line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var path = frame.Path;
            FrameworkElement name = open != null ? CodeLink(frame.Name, (_, _) => open(path)) : new TextBlock { Text = frame.Name };
            if (name is HyperlinkButton link) { link.Padding = new Thickness(0); link.Content = new TextBlock { Text = frame.Name, Style = Token("MasonFileLinkText") }; AutomationProperties.SetName(link, Words.OpenInDesign + ": " + frame.Name); ToolTipService.SetToolTip(link, frame.Path); }
            name.VerticalAlignment = VerticalAlignment.Center; line.Children.Add(name);
            var size = new TextBlock { Text = frame.Size, Style = Token("MasonMonoMuted"), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(size, 1); line.Children.Add(size);
            list.Children.Add(line);
        }
        if (frames.Count > 6) list.Children.Add(new TextBlock { Text = (frames.Count - 6) + " more frames", Style = Token("MasonCaptionTertiary"), Margin = new Thickness(0, 2, 0, 6) });
        card.Children.Add(new Border { Child = list, Style = Token("MasonCardSection") });
        var surface = new Border { Child = card, Style = Token("MasonResultCard") };
        AutomationProperties.SetName(surface, Words.Drew(frames.Count) + ", " + Words.SystemLine(system));
        return surface;
    }

    /// <summary>"Made the {name} design system": swatches (up to 5 colours with names), the type line, up to 3 component
    /// samples drawn from the tokens, and Open.</summary>
    static FrameworkElement DesignSystemCard(DesignSystem system, IReadOnlyList<DesignToken> tokens, Action? open)
    {
        var head = new Grid { ColumnSpacing = 12, Padding = new Thickness(14, 12, 14, 12) };
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var pose = MascotImage(PoseReview, 28, "made a design system"); pose.Height = 28; pose.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(pose);
        var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new TextBlock { Text = Words.MadeSystem(system.Name), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        words.Children.Add(new TextBlock { Text = Words.SystemFiles, Style = Token("MasonCaptionSecondary") });
        Grid.SetColumn(words, 1); head.Children.Add(words);
        if (open != null)
        {
            var button = new Button { Content = Words.Open, Style = Token("MasonPrimaryButton"), Height = 30, VerticalAlignment = VerticalAlignment.Center };
            button.Click += (_, _) => open();
            Grid.SetColumn(button, 2); head.Children.Add(button);
        }
        var card = new StackPanel(); card.Children.Add(head);
        var content = new StackPanel { Spacing = 12, Padding = new Thickness(14, 10, 14, 12) };
        var colours = tokens.Where(t => t.Kind == "color").Select(t => (t, c: ParseColour(t.Value))).Where(x => x.c != null).Take(5).ToArray();
        if (colours.Length > 0)
        {
            // Equal columns across the card's width, so every swatch fits; names wrap rather than clip.
            var swatches = new Grid { ColumnSpacing = 10 };
            for (int i = 0; i < colours.Length; i++)
            {
                var (token, colour) = colours[i];
                swatches.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                var sw = new StackPanel { Spacing = 4 };
                sw.Children.Add(new Border { Height = 36, CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(colour!.Value), BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 0, 0, 0)) });
                sw.Children.Add(new TextBlock { Text = CodeDesign.Label(token.Name), Style = Token("MasonCaptionSecondary"), TextWrapping = TextWrapping.Wrap });
                sw.Children.Add(new TextBlock { Text = token.Value, Style = Token("MasonMonoMuted"), FontSize = 11, TextWrapping = TextWrapping.WrapWholeWords });
                Grid.SetColumn(sw, i); swatches.Children.Add(sw);
            }
            content.Children.Add(swatches);
        }
        var family = tokens.FirstOrDefault(t => t.Name.Contains("font", StringComparison.OrdinalIgnoreCase) && !t.Name.Contains("size", StringComparison.OrdinalIgnoreCase) && !t.Name.Contains("weight", StringComparison.OrdinalIgnoreCase))?.Value;
        var familyName = family?.Split(',')[0].Trim().Trim('"', '\'');
        var type = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        foreach (var (word, size, weight) in new[] { ("Display", 22.0, Microsoft.UI.Text.FontWeights.SemiBold), ("Heading", 16.0, Microsoft.UI.Text.FontWeights.SemiBold), ("Body", 13.0, Microsoft.UI.Text.FontWeights.Normal) })
        {
            var t = new TextBlock { Text = word, FontSize = size, FontWeight = weight, VerticalAlignment = VerticalAlignment.Bottom };
            if (familyName is { Length: > 0 }) t.FontFamily = new FontFamily(familyName);
            type.Children.Add(t);
        }
        if (familyName is { Length: > 0 }) type.Children.Add(new TextBlock { Text = familyName, Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Bottom });
        content.Children.Add(type);
        // Up to three samples from the tokens: a button, a field and a card.
        var accent = colours.FirstOrDefault(x => x.t.Name.Contains("accent", StringComparison.OrdinalIgnoreCase) || x.t.Name.Contains("primary", StringComparison.OrdinalIgnoreCase) || x.t.Name.Contains("brand", StringComparison.OrdinalIgnoreCase)).c ?? colours.FirstOrDefault().c;
        var radiusToken = tokens.FirstOrDefault(t => t.Name.Contains("radius", StringComparison.OrdinalIgnoreCase))?.Value;
        double radius = double.TryParse(System.Text.RegularExpressions.Regex.Match(radiusToken ?? "6", @"\d*\.?\d+").Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var r) ? (radiusToken?.EndsWith("rem") == true ? r * 16 : r) : 6;
        if (accent is { } a)
        {
            var samples = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            bool light = a.R * 0.299 + a.G * 0.587 + a.B * 0.114 > 160;
            samples.Children.Add(new Border { CornerRadius = new CornerRadius(Math.Min(radius, 18)), Background = new SolidColorBrush(a), Padding = new Thickness(14, 6, 14, 6), Child = new TextBlock { Text = "Button", FontSize = 12, Foreground = new SolidColorBrush(light ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White) } });
            samples.Children.Add(new Border { CornerRadius = new CornerRadius(Math.Min(radius, 18)), BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(a), Padding = new Thickness(14, 6, 14, 6), Child = new TextBlock { Text = "Secondary", FontSize = 12, Foreground = new SolidColorBrush(a) } });
            samples.Children.Add(new Border { CornerRadius = new CornerRadius(Math.Min(radius, 18)), Style = Token("MasonInsetCard"), Padding = new Thickness(12, 6, 12, 6), Child = new TextBlock { Text = "Card", FontSize = 12 } });
            content.Children.Add(samples);
        }
        card.Children.Add(new Border { Child = content, Style = Token("MasonCardSection") });
        var surface = new Border { Child = card, Style = Token("MasonResultCard") };
        AutomationProperties.SetName(surface, Words.MadeSystem(system.Name));
        return surface;
    }

    /// <summary>The variants ask on the message box (§9.3): "How many variants of {frame}?" with 2, 3, 4 and a
    /// Direction (optional) field, in the same panel as other asks. 2–4 picks, Enter sends, Esc closes.</summary>
    static FrameworkElement VariantsAskPanel(string frame, Action<int, string> choose, Action close)
    {
        var root = new StackPanel { Spacing = 0 };
        var head = new Grid { ColumnSpacing = 10, Padding = new Thickness(14, 12, 8, 6) };
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var pose = MascotImage(PoseListening, 30, "listening"); pose.Height = 26; pose.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(pose);
        var title = new TextBlock { Text = Words.HowMany(Path.GetFileName(frame)), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(title, 1); head.Children.Add(title);
        var closeButton = new Button { Content = new FontIcon { Glyph = "", FontSize = 11 }, Style = Token("MasonQuietButton"), Width = 28, Height = 28, Padding = new Thickness(0) };
        AutomationProperties.SetName(closeButton, "Close"); ToolTipService.SetToolTip(closeButton, "Close · Esc");
        closeButton.Click += (_, _) => close();
        Grid.SetColumn(closeButton, 2); head.Children.Add(closeButton);
        root.Children.Add(head);
        var direction = new TextBox { PlaceholderText = Words.DirectionOptional, BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), FontSize = 14, VerticalAlignment = VerticalAlignment.Center, MaxLength = 600 };
        AutomationProperties.SetName(direction, Words.DirectionOptional);
        var list = new StackPanel { Spacing = 0, Padding = new Thickness(6, 0, 6, 0) };
        var rows = new List<(Button Button, Border Surface, TextBlock Number, FontIcon Arrow)>();
        int highlighted = 0;
        void Highlight(int index)
        {
            highlighted = index;
            for (int i = 0; i < rows.Count; i++)
            {
                bool on = i == index;
                rows[i].Surface.Style = Token(on ? "MasonAskRowOn" : "MasonAskRow");
                rows[i].Number.Style = Token(on ? "MasonAskNumberOn" : "MasonAskNumber");
                rows[i].Arrow.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        for (int i = 0; i < 3; i++)
        {
            int count = i + 2;
            var line = new Grid { ColumnSpacing = 12 };
            line.ColumnDefinitions.Add(new() { Width = new GridLength(12) }); line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var number = new TextBlock { Text = (i + 1).ToString(), Style = Token("MasonAskNumber") };
            line.Children.Add(number);
            var label = new TextBlock { Text = count.ToString(), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(label, 1); line.Children.Add(label);
            var arrow = new FontIcon { Glyph = "", Style = Token("MasonGlyphAccent"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(arrow, 2); line.Children.Add(arrow);
            var surface = new Border { Style = Token("MasonAskRow"), Child = line };
            var button = new Button { Content = surface, Height = 40, Padding = new Thickness(0), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
            AutomationProperties.SetName(button, count + " variants");
            int index = i;
            button.Click += (_, _) => choose(count, direction.Text.Trim());
            button.PointerEntered += (_, _) => Highlight(index);
            button.GotFocus += (_, _) => Highlight(index);
            rows.Add((button, surface, number, arrow));
            list.Children.Add(button);
        }
        root.Children.Add(list);
        var own = new Grid { ColumnSpacing = 10, MinHeight = 40 };
        own.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); own.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        own.Children.Add(new FontIcon { Glyph = "", Style = Token("MasonGlyphSecondary"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(direction, 1); own.Children.Add(direction);
        root.Children.Add(new Border { Style = Token("MasonAskOwnWords"), Child = own });
        root.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape) { close(); e.Handled = true; return; }
            if (e.Key == VirtualKey.Enter) { choose(highlighted + 2, direction.Text.Trim()); e.Handled = true; return; }
            if (direction.FocusState != FocusState.Unfocused) return;
            if (e.Key is VirtualKey.Down or VirtualKey.Up) { Highlight((highlighted + (e.Key == VirtualKey.Down ? 1 : 2)) % 3); rows[highlighted].Button.Focus(FocusState.Keyboard); e.Handled = true; return; }
            int n = e.Key >= VirtualKey.Number1 && e.Key <= VirtualKey.Number3 ? e.Key - VirtualKey.Number1 + 1 : e.Key >= VirtualKey.NumberPad1 && e.Key <= VirtualKey.NumberPad3 ? e.Key - VirtualKey.NumberPad1 + 1 : 0;
            if (n >= 1) { choose(n + 1, direction.Text.Trim()); e.Handled = true; }
        };
        Highlight(0);
        var surfaceAll = Fluent.Float(new Border { Child = root, Style = Token("MasonComposer"), BorderBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"] }, 8);
        surfaceAll.Loaded += (_, _) => rows[0].Button.Focus(FocusState.Programmatic);
        AutomationProperties.SetName(surfaceAll, Words.HowMany(Path.GetFileName(frame)));
        return surfaceAll;
    }
}
