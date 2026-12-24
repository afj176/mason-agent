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
        /// <summary>Controls that float over the canvas (the Draw tools): a screen picture draws them after the canvas.</summary>
        public required Func<FrameworkElement> Floating { get; init; }
        public required Action<bool> OpenKnobs { get; init; }
        public required Action<string> Mode { get; init; }
        /// <summary>design-live.md §8: ▶ Play in the tab row, left of Export.</summary>
        public required Button Play { get; init; }
        /// <summary>§3: the adjustment bar, shown above the message box.</summary>
        public required FrameworkElement AdjustBar { get; init; }
        /// <summary>§2: Compare for a frame (the page the run named, or null for the matching one).</summary>
        public required Action<string, string?> Compare { get; init; }
        /// <summary>A comment on an element is open.</summary>
        public required Func<bool> Commenting { get; init; }
        /// <summary>§4: the review list of the proposed design system, when there is one.</summary>
        public required Action OpenReview { get; init; }
        /// <summary>§5, §7, §8 for review captures: open History, choose a draw tool, open Play.</summary>
        public required Action<bool> History { get; init; }
        public required Action<bool> Flow { get; init; }
        /// <summary>Shows By size ("size") or By page ("page").</summary>
        public required Action<string> Arrange { get; init; }
        /// <summary>design-canvas.md §6 to §8 for review captures: Look with a shuffle, the Match list, and a page at a width.</summary>
        public required Action<bool> LookOpen { get; init; }
        public required Func<(FrameworkElement, FlyoutBase)?> MatchOpen { get; init; }
        public required Action<int> Stretch { get; init; }
        public required Action<string?> PlayFrom { get; init; }
        /// <summary>§3 for review captures: select an element of the focused frame by tag and index.</summary>
        public required Action<string, int> Pick { get; init; }
        /// <summary>The window's width changed: the side panel shows the canvas or the Compare view.</summary>
        public required Func<bool> CompareOpen { get; init; }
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
        /// <summary>Asks in the conversation, as for a command the model runs (Compare's server).</summary>
        public Func<CodeSession, CodeApproval, CancellationToken, Task<bool>> Ask { get; init; } = (_, _, _) => Task.FromResult(false);
        /// <summary>run-fixes.md §6: Start a design sets the request box to "Design " with the cursor after it.</summary>
        public Action StartDesign { get; init; } = () => { };
        /// <summary>design-canvas.md §7: adds a line to the message box, for the user to send.</summary>
        public Action<string> AddToMessage { get; init; } = _ => { };
    }

    DesignPanel BuildDesignPanel(DesignHost host)
    {
        var view = new Grid();
        CoreWebView2? core = null; bool ready = false;
        view.RowDefinitions.Add(new() { Height = GridLength.Auto });
        view.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        view.RowDefinitions.Add(new() { Height = GridLength.Auto });

        // ── the second row: filter or back, the tools, the zoom ─────────────────────────────────────────────────
        var views = new StackPanel { Orientation = Orientation.Horizontal };
        var viewTrack = new Border { Child = views, Style = Token("MasonSegmentTrack"), Height = 28, Padding = new Thickness(2), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(viewTrack, "Canvas view");
        var back = new Button { Content = Words.Back, Style = Token("MasonQuietButton"), Height = 28, Padding = new Thickness(8, 0, 8, 0), FontSize = 12.5 };
        AutomationProperties.SetName(back, "Back to all frames");
        var focusName = new TextBlock { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        // design-canvas.md §8: the sizes of the open page.
        var sizes = new StackPanel { Orientation = Orientation.Horizontal };
        var sizeTrack = new Border { Child = sizes, Style = Token("MasonSegmentTrack"), Height = 28, Padding = new Thickness(2), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(sizeTrack, "Page size");
        var left = Row(viewTrack, back, focusName, sizeTrack); left.Spacing = 8; left.VerticalAlignment = VerticalAlignment.Center;
        // The tools are buttons with the segmented control's selected look while active (board B).
        Button Tool(string label) { var t = new Button { Content = label, Style = Token("MasonQuietButton"), Height = 28, FontSize = 12.5, Padding = new Thickness(10, 0, 10, 0) }; AutomationProperties.SetName(t, label); return t; }
        // design-live.md (boards I, M, K): Select · Comment · Edit text · Draw · Knobs · Variants, History at the right.
        var select = Tool(Words.Select); var comment = Tool(Words.Comment); var editText = Tool(Words.EditText); var draw = Tool(Words.Draw);
        var knobsToggle = Tool(Words.Knobs); var variants = Tool(Words.Variants); var historyToggle = Tool(Words.History);
        ToolTipService.SetToolTip(select, Words.Select + " · S"); ToolTipService.SetToolTip(draw, Words.Draw + " · D");
        bool knobsOpen = false, historyOpen = false;
        void Look(Button tool, bool on) { tool.Style = Token(on ? "MasonSegmentSelected" : "MasonQuietButton"); AutomationProperties.SetName(tool, (string)tool.Content + (on ? ", on" : "")); }
        var tools = Row(select, comment, editText, draw, knobsToggle, variants); tools.Spacing = 4; tools.VerticalAlignment = VerticalAlignment.Center;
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
        var rightTools = Row(helpers, historyToggle); rightTools.Spacing = 8; rightTools.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(rightTools, 3); second.Children.Add(rightTools); Grid.SetColumn(zoom, 4); second.Children.Add(zoom);
        // design-canvas.md §2: By size and By page have a card size instead of a zoom; the canvas says which size it chose.
        var cardSize = new Slider { Minimum = 60, Maximum = 190, StepFrequency = 2, Width = 96, VerticalAlignment = VerticalAlignment.Center, IsThumbToolTipEnabled = false, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 6, 0) };
        AutomationProperties.SetName(cardSize, CodeDesignBoard.CardSize); ToolTipService.SetToolTip(cardSize, CodeDesignBoard.CardSize);
        bool cardSizeShown = false;
        cardSize.ValueChanged += (_, e) => { if (!cardSizeShown) Post(new { cardSize = e.NewValue }); };
        Grid.SetColumn(cardSize, 4); second.Children.Add(cardSize);
        // design-canvas.md §6 and §7: Match beside the card size, and Look at the end of the row.
        var match = Tool(DesignMatch.AllMatch); match.Visibility = Visibility.Collapsed; rightTools.Children.Insert(1, match);
        var lookToggle = Tool(DesignLook.Name); lookToggle.Visibility = Visibility.Collapsed;
        second.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); Grid.SetColumn(lookToggle, 5); second.Children.Add(lookToggle);
        second.RowDefinitions.Add(new() { Height = new GridLength(43) }); second.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var secondRow = new Border { Child = second, MinHeight = 44, Style = Token("MasonCardSection"), BorderThickness = new Thickness(0, 0, 0, 1) };
        view.Children.Add(secondRow);
        // The open page's tools take a line of their own when the tab is too narrow for one.
        void ArrangeTools()
        {
            bool below = tools.Children.OfType<Button>().Count(b => b.Visibility == Visibility.Visible) > 1 && second.ActualWidth > 0 && second.ActualWidth < 960;
            Grid.SetRow(tools, below ? 1 : 0); Grid.SetColumn(tools, below ? 0 : 1); Grid.SetColumnSpan(tools, below ? 6 : 1);
            tools.Margin = below ? new Thickness(-8, 0, 0, 8) : new Thickness(0);
        }
        second.SizeChanged += (_, _) => ArrangeTools();

        // ── the canvas, the knobs column and the empty state ──────────────────────────────────────────────────
        var body = new Grid();
        body.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(body, 1); view.Children.Add(body);
        // §5: the version bar over the canvas while History shows a version.
        var versionHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch };
        body.Children.Add(versionHost);
        // Board K: the version line spans the focused frame as the canvas fits it (about 7% in from each side).
        body.SizeChanged += (_, e) => versionHost.Margin = new Thickness(Math.Max(16, e.NewSize.Width * 0.07), 0, Math.Max(16, e.NewSize.Width * 0.07), 0);
        var canvas = new WebView2 { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, DefaultBackgroundColor = Microsoft.UI.Colors.Transparent };
        AutomationProperties.SetName(canvas, "Design canvas");
        Grid.SetRow(canvas, 1); body.Children.Add(canvas);
        var emptyTitle = new TextBlock { Text = Words.EmptyTitle, Style = Token("MasonSubtitle"), HorizontalAlignment = HorizontalAlignment.Center };
        var emptyBody = new TextBlock { Text = Words.EmptyBody, Style = Token("MasonBodySecondary"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 340, HorizontalAlignment = HorizontalAlignment.Center };
        var emptyPose = MascotImage(PoseListening, 72, "no designs yet"); emptyPose.HorizontalAlignment = HorizontalAlignment.Center;
        var empty = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        empty.Children.Add(emptyPose); empty.Children.Add(emptyTitle); empty.Children.Add(emptyBody);
        // run-fixes.md §6: a visible way in. Start a design (primary) beside Make a design system.
        var startDesign = new Button { Content = Words.StartDesign, Style = Token("MasonPrimaryButton"), Height = 32, FontSize = 13, Padding = new Thickness(14, 0, 14, 0) };
        var makeSystem = new Button { Content = Words.MakeSystem, Style = Token("MasonToolButton"), Height = 32, FontSize = 13, Padding = new Thickness(14, 0, 14, 0) };
        startDesign.Click += (_, _) => host.StartDesign();
        // design-live.md §4: a project with code gets a first step, Read it from this project.
        makeSystem.Click += (_, _) =>
        {
            if (host.Busy()) { host.Say(Words.WaitForRun); return; }
            if (host.Current() is { } s && DesignProposal.ProjectHasCode(s.Workspace))
            {
                var menu = Fluent.Acrylic(new MenuFlyout());
                var read = new MenuFlyoutItem { Text = Words.ReadFromProject }; read.Click += (_, _) => host.SendRequest(Words.ReadRequest);
                var describe = new MenuFlyoutItem { Text = Words.DescribeSystem }; describe.Click += (_, _) => host.SendRequest(CodeDesign.SystemRequest);
                menu.Items.Add(read); menu.Items.Add(describe);
                menu.ShowAt(makeSystem);
                return;
            }
            host.SendRequest(CodeDesign.SystemRequest);
        };
        AutomationProperties.SetName(startDesign, Words.StartDesign); AutomationProperties.SetName(makeSystem, Words.MakeSystem);
        var emptyActions = Row(startDesign, makeSystem); emptyActions.Spacing = 8; emptyActions.HorizontalAlignment = HorizontalAlignment.Center; emptyActions.Margin = new Thickness(0, 6, 0, 0);
        empty.Children.Add(emptyActions);
        Grid.SetRow(empty, 1); body.Children.Add(empty);
        var problem = new TextBlock { Style = Token("MasonBodySecondary"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(18), Visibility = Visibility.Collapsed };
        Grid.SetRow(problem, 1); body.Children.Add(problem);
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
        Grid.SetColumn(knobEdge, 1); Grid.SetRowSpan(knobEdge, 2); body.Children.Add(knobEdge);
        // §3: the Properties column of Select, in the same place as Knobs.
        var propRows = new StackPanel { Spacing = 6, Padding = new Thickness(14, 10, 14, 14) };
        var propPanel = new Grid { Width = 280 };
        propPanel.RowDefinitions.Add(new() { Height = GridLength.Auto }); propPanel.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var propHead = new Grid { Padding = new Thickness(14, 0, 10, 0), Height = 40 };
        propHead.Children.Add(new TextBlock { Text = Words.Properties, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        propPanel.Children.Add(new Border { Child = propHead, Style = Token("MasonHeaderBar"), Height = 40 });
        var propScroll = new ScrollViewer { Content = propRows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; Grid.SetRow(propScroll, 1); propPanel.Children.Add(propScroll);
        var propEdge = new Border { Child = propPanel, Style = Token("MasonSidebar"), BorderThickness = new Thickness(1, 0, 0, 0), Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(propEdge, Words.Properties);
        Grid.SetColumn(propEdge, 1); Grid.SetRowSpan(propEdge, 2); body.Children.Add(propEdge);

        // ── the hint row ─────────────────────────────────────────────────────────────────────────────────────
        var hint = new TextBlock { Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var showInFolder = CodeLink(Words.ShowInFolder, (_, _) => { });
        showInFolder.Visibility = Visibility.Collapsed; showInFolder.Padding = new Thickness(0); showInFolder.FontSize = 12;
        // §7, board M: the Draw tools sit above the frame at its left while Draw is on; the hint row explains Draw.
        var drawHost = new ContentControl { VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(16, 12, 16, 0), Visibility = Visibility.Collapsed };
        // What floats over the canvas. Empty parts let the pointer through to it.
        var floating = new Grid(); floating.Children.Add(drawHost);
        Grid.SetRow(floating, 1); body.Children.Add(floating);
        var hintLine = Row(hint, showInFolder); hintLine.Spacing = 10; hintLine.VerticalAlignment = VerticalAlignment.Center;
        var foot = new Border { Child = hintLine, Style = Token("MasonCardSection"), Height = 36, Padding = new Thickness(14, 0, 14, 0) };
        Grid.SetRow(foot, 2); view.Children.Add(foot);

        // ── the tab row's actions ────────────────────────────────────────────────────────────────────────────
        var export = new Button { Content = Words.Export, Style = Token("MasonToolButton") };
        AutomationProperties.SetName(export, "Export frames");
        var build = new Button { Content = Words.BuildIt, Style = Token("MasonPrimaryButton") };
        AutomationProperties.SetName(build, "Build this frame into the app");
        ToolTipService.SetToolTip(build, Words.ExportHint);
        var play = new Button { Content = "▶ " + Words.Play, Style = Token("MasonToolButton") };
        AutomationProperties.SetName(play, Words.Play);

        DesignPanel panel = null!;
        CodeSession? shown = null; CancellationTokenSource? compareAsk = null;
        bool flow = false;
        string? source = null;
        string canvasView = "size", mode = "", drawTool = "pen";
        // §3 the selected elements of the focused frame; §5 the version History shows (null: now) and Before/After;
        // §8 whether Play is open; §2/§4 the Compare view and the review list over the canvas.
        var selected = new List<DesignSelected>();
        string? shownVersion = null; bool versionNow = false, playing = false, reviewOpen = false;
        DesignAdjustBar adjustBar = null!;
        var reviewHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, Visibility = Visibility.Collapsed };
        DesignCompareView compareView = null!;
        compareView = BuildCompareView(() => CloseCompare(), r => FixDifferences(r));
        Grid.SetRowSpan(compareView.View, 3); view.Children.Add(compareView.View);
        Grid.SetRowSpan(reviewHost, 3); view.Children.Add(reviewHost);
        string? saved = null, exportHint = null;
        bool started = false, exportOpen = false;
        var origins = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var drawingShown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingKnobs = new Dictionary<string, (DesignKnob Knob, string Value)>(StringComparer.Ordinal);
        string? framesKey = null;
        // design-canvas.md §6 and §7: the look being tried, the system it changes, what each page's parts measure, and the findings.
        bool lookOpen = false; DesignLook? look = null; string? lookKey = null; LookBar lookBar = null!;
        var parts = new Dictionary<string, DesignParts>(StringComparer.Ordinal);
        IReadOnlyList<DesignMatchFinding> findings = [];
        var matchFlyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };

        void Post(object message)
        {
            if (core == null || !ready) return;
            try { core.PostWebMessageAsJson(JsonSerializer.Serialize(message)); } catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        string? Focused() => shown == null ? null : CodeDesign.Live(shown.Id).Focus;
        DesignFrame? FocusedFrame() => panel.State?.Frame(Focused());
        int Origin(string path) { if (!origins.TryGetValue(path, out var n)) origins[path] = n = origins.Count + 1; return n; }

        // Frames on disk plus any frame still being written for the first time.
        IReadOnlyList<DesignFrame> Frames() => panel.State is { } state ? CodeDesignBoard.Frames(state) : [];
        // design-canvas.md §1 and §4: the cards in canvas order, with the places a run has promised.
        IReadOnlyList<DesignCard> Cards() => panel.State is { } state
            ? CodeDesignBoard.Cards(Frames(), state.Folder ?? CodeDesign.Folder, DesignLinks.Start(state)?.Path, CodeDesignBoard.Places(state)) : [];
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
                    ["--on-accent"] = "#" + t.OnAccent.ToString("X6"), ["--line"] = "#" + t.Line.ToString("X6"), ["--card"] = "#" + t.Card.ToString("X6"), ["--bg"] = "transparent",
                    ["--warn"] = Hex(ThemePalette.Caution(dark)), ["--ok"] = Hex(ThemePalette.Success(dark)),
                    // Draw marks sit on frames, which are light pages: the saturated light-theme accent in both app themes.
                    ["--mark"] = "#" + ThemePalette.Tokens(false).Accent.ToString("X6")
                },
                keep = Words.KeepThisOne
            });
        }

        void SendFrames(bool fit = false)
        {
            var frames = Frames();
            var list = frames.Select(f => new { path = f.Path, name = f.Name, w = f.Width, h = f.Height, kind = f.Kind, deck = f.Deck, variantOf = f.VariantOf, origin = CodeDesignCanvas.FrameOrigin(Origin(f.Path)) }).ToArray();
            var cards = Cards().Select(c => new { path = c.Path, w = c.Width, h = c.Height, group = c.Group, unit = c.Unit, page = c.Page, size = c.Size, title = c.Title, waiting = c.Waiting }).ToArray();
            bool busy = host.Busy();
            var key = JsonSerializer.Serialize(list) + JsonSerializer.Serialize(cards) + busy + "|" + Focused() + "|" + VariantsOf();
            if (key == framesKey && !fit) return;
            framesKey = key;
            Post(new { frames = list, cards, busy, view = canvasView, flow, source, focus = Focused(), variantsOf = VariantsOf(), fit });
        }
        // §0: each frame being drawn with its caption, "Drawing home.html · 212 lines".
        void SendDrawing()
        {
            var drawing = panel.State?.Drawing ?? new Dictionary<string, string>();
            Post(new
            {
                drawing = drawing.ToDictionary(p => p.Key, p => Words.DrawingLine(Path.GetFileName(p.Key), Words.LinesOf(p.Value))),
                writing = drawing.ToDictionary(p => p.Key, p => Words.WritingStyles(Words.LinesOf(p.Value)))
            });
        }
        // §1: each frame's check state as its caption shows it.
        void SendChecks() => Post(new { checks = (panel.State?.Checks ?? new Dictionary<string, DesignCheck>()).ToDictionary(p => p.Key, p => new { state = p.Value.State, text = p.Value.Caption }) });
        // §8: the links between frames, and the start frame Play opens.
        void SendLinks()
        {
            if (panel.State is not { } state) return;
            var links = DesignLinks.All(state);
            Post(new { links = links.Select(l => new { from = l.From, to = l.To, text = l.Text, missing = l.Missing, warning = Words.MissingLink(l.To) }).ToArray(), start = DesignLinks.Start(state)?.Path, startWord = Words.StartWord });
            play.IsEnabled = DesignLinks.Start(state) != null;
        }
        // §7: the marks on each frame.
        void SendMarks()
        {
            var marks = panel.State?.Marks ?? new Dictionary<string, IReadOnlyList<DesignMark>>();
            Post(new { clearMarks = 1 });
            foreach (var (frame, list) in marks) Post(new { marks = frame, list = list.Select(m => new { kind = m.Kind, points = m.Points, around = m.Around, from = m.From, to = m.To,
                els = m.Elements?.Select(x => new { s = x.Selector, t = x.Text, x = x.X, y = x.Y, w = x.Width, h = x.Height }) }).ToArray() });
        }
        // §5: the focused frame's versions, newest first, with Now first.
        void SendHistory()
        {
            var focus = FocusedFrame();
            if (!historyOpen || focus == null || shown == null) { Post(new { history = (object?)null }); versionHost.Content = null; return; }
            var versions = DesignVersions.List(shown.Workspace, focus.Path);
            // Board K: Now is the frame as it is; when the newest version is that same page it is shown as Now (who, when
            // and what was asked under it) rather than twice.
            var rest = versions.AsEnumerable();
            DesignVersion? same = null;
            try
            {
                if (versions.Count > 0 && File.ReadAllText(Path.Combine(shown.Workspace, focus.Path)) == DesignVersions.Read(shown.Workspace, focus.Path, versions[0].File)) { same = versions[0]; rest = versions.Skip(1); }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
            var items = new List<object> { new { file = "", label = Words.Now, name = (string?)null, now = true, who = same == null ? "" : Words.VersionWhen(same), request = same?.Request ?? "" } };
            items.AddRange(rest.Select(v => (object)new { file = v.File, label = Words.VersionWhen(v), name = v.Name, now = false, who = Words.VersionWhen(v), request = v.Request }));
            Post(new { history = new { path = focus.Path, head = Words.HistoryHead(versions.Count), items, shown = versionNow ? null : shownVersion } });
            var version = shownVersion == null ? null : versions.FirstOrDefault(v => v.File == shownVersion);
            versionHost.Content = version == null ? null : VersionBar(version, versionNow,
                () => { versionNow = !versionNow; SendHistory(); },
                name => { try { DesignVersions.Name(shown.Workspace, focus.Path, version.File, name); } catch (Exception e) when (CodeSavedFile.Failed(e)) { host.Say(e.Message); } SendHistory(); },
                () => Restore(focus.Path, version));
        }
        void SendPins()
        {
            var comments = panel.State?.Comments ?? [];
            Post(new { pins = comments.Select((c, i) => new { frame = c.Frame, n = i + 1, x = c.X, y = c.Y }).ToArray() });
        }
        void SendMode() => Post(new { mode = Focused() == null ? "" : mode, props = DesignAdjust.Properties.Select(p => p.Css).ToArray() });

        // ── what the rows say ────────────────────────────────────────────────────────────────────────────────
        void SetView(bool useFlow, string? from = null)
        {
            flow = useFlow;
            source = from;
            RenderRows();
            Post(new { flow, source, view = canvasView });
        }
        void RenderRows()
        {
            var state = panel.State;
            var focus = FocusedFrame();
            string? variantsOf = VariantsOf();
            views.Children.Clear();
            foreach (var (name, kind) in new[] { (CodeDesignBoard.BySize, "size"), (CodeDesignBoard.ByPage, "page"), (CodeDesignBoard.Flow, "flow") })
            {
                bool isFlow = kind == "flow", active = isFlow ? flow : !flow && canvasView == kind;
                var item = new Button { Content = name, Style = Token(active ? "MasonSegmentSelected" : "MasonSegmentItem"), Height = 24, Padding = new Thickness(12, 0, 12, 0), FontSize = 12 };
                AutomationProperties.SetName(item, name + (active ? ", selected" : ""));
                item.Click += (_, _) => { if (!isFlow) canvasView = kind; SetView(isFlow); };
                views.Children.Add(item);
            }
            bool focused = Focused() != null;
            viewTrack.Visibility = focused ? Visibility.Collapsed : Visibility.Visible;
            bool onBoard = !focused && !flow; int frameCount = Frames().Count;
            zoom.Visibility = onBoard ? Visibility.Collapsed : Visibility.Visible;
            cardSize.Visibility = onBoard && Frames().Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            RenderSizes(); RenderMatch(); ArrangeTools();
            lookToggle.Visibility = look is { Any: true } && frameCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            Look(lookToggle, lookOpen); lookBar.Busy(host.Busy());
            back.Content = "‹ " + (flow ? CodeDesignBoard.Flow : canvasView == "page" ? CodeDesignBoard.ByPage : CodeDesignBoard.BySize);
            foreach (var editTool in new[] { select, comment, editText, draw, variants })
                editTool.Visibility = focused ? Visibility.Visible : Visibility.Collapsed;
            back.Visibility = focusName.Visibility = focused ? Visibility.Visible : Visibility.Collapsed;
            focusName.Text = variantsOf != null ? Words.VariantsHeader(Path.GetFileName(variantsOf)) : focus?.Name ?? Path.GetFileName(Focused() ?? "");
            select.IsEnabled = comment.IsEnabled = editText.IsEnabled = draw.IsEnabled = focused && focus != null;
            variants.IsEnabled = focused && focus != null && focus.VariantOf == null && !host.Busy();
            historyToggle.Visibility = focused && focus != null ? Visibility.Visible : Visibility.Collapsed;
            if (!focused && mode.Length > 0) { mode = ""; SendMode(); }
            if (!focused && historyOpen) { historyOpen = false; shownVersion = null; versionNow = false; SendHistory(); }
            Look(select, mode == "select"); Look(comment, mode == "comment"); Look(editText, mode == "edit"); Look(draw, mode == "draw");
            Look(knobsToggle, knobsOpen && mode != "select"); Look(variants, variantsOf != null); Look(historyToggle, historyOpen);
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
            bool drawing = mode == "draw" && Focused() != null && saved == null && !exportOpen;
            drawHost.Visibility = drawing ? Visibility.Visible : Visibility.Collapsed;
            if (drawing) drawHost.Content = DrawTools(drawTool, t => { drawTool = t; Post(new { tool = t }); RenderHint(); }, ClearMarks);
            var state = panel.State;
            bool links = state != null && DesignLinks.All(state).Count > 0;
            hint.Text = drawing ? Words.DrawHint : saved ?? (exportOpen ? Words.ExportHint : variantsOf != null ? Words.VariantsHint(Path.GetFileName(variantsOf))
                : mode == "select" && Focused() != null ? Words.SelectHint
                : historyOpen && Focused() != null ? Words.HistoryHint
                : Focused() != null ? Words.FocusHint
                : flow ? (links ? "Flow · Click a link count to trace that page · F to fit" : state?.DeferMissingLinks == true ? "Flow · Links appear as pages finish" : "No links between these pages")
                : CodeDesignBoard.Hint);
            hint.Visibility = Visibility.Visible;
            showInFolder.Visibility = saved != null ? Visibility.Visible : Visibility.Collapsed;
        }

        // ── design-canvas.md §6 Look ─────────────────────────────────────────────────────────────────────────
        void ReadLook()
        {
            if (panel.State is not { } state) { look = null; return; }
            look = DesignLook.Of(state);
            if (look == null || !look.Any) { if (lookOpen) OpenLook(false); }
            else if (lookOpen) { lookBar.Show(look); if (lookBar.State().Changed) SendLook(false); }
        }
        void SendLook(bool wave) { if (look != null) Post(new { look = look.Changes(lookBar.State()).ToDictionary(v => v.Name, v => v.Value), wave }); }
        void OpenLook(bool open)
        {
            if (open && look is not { Any: true }) return;
            lookOpen = open;
            if (open) { if (knobsOpen) { knobsOpen = false; pendingKnobs.Clear(); Post(new { reset = 1 }); RenderKnobs(); } lookBar.Show(look!); }
            else { if (lookBar.State().Changed) Post(new { look = new Dictionary<string, string>(), wave = true }); lookBar.Reset(); }
            lookBar.View.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            SendCover();
            RenderRows();
        }
        void KeepLook()
        {
            if (host.Current() is not { } s || look == null || panel.State?.System?.TokensCss is not { } file) return;
            var values = look.Changes(lookBar.State());
            if (values.Count == 0) return;
            try
            {
                CodeDesign.EnsureIdle(s);
                var before = ReadDesignFile(s.Workspace, file);
                // The pages keep the values they show until they are read again with the file's own.
                Post(new { look = new Dictionary<string, string>(), kept = 1 });
                lookBar.Reset();
                int kept = CodeDesign.KeepLook(s.Workspace, file, values);
                host.Note(s, DesignLook.Note(values, file));
                CodeDesign.Record(host.Store, s, file, before, ReadDesignFile(s.Workspace, file), DesignLook.Kept(kept, Path.GetFileName(file)));
                host.Say(DesignLook.Kept(kept, Path.GetFileName(file)));
                OpenLook(false); host.Changed();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { host.Say(e.Message); }
        }
        lookBar = BuildLookBar(wave => SendLook(wave), on => Post(new { before = on }), () => KeepLook());
        floating.Children.Add(lookBar.View);
        // The canvas keeps what it shows clear of the bar.
        void SendCover() => Post(new { looking = lookOpen ? Math.Round(lookBar.View.ActualHeight + 16) : 0 });
        lookBar.View.SizeChanged += (_, _) => { if (lookOpen) SendCover(); };
        lookToggle.Click += (_, _) => OpenLook(!lookOpen);

        // ── §7 Match ─────────────────────────────────────────────────────────────────────────────────────────
        void ReadMatch()
        {
            var cards = Cards();
            findings = panel.State is { } state && !host.Busy() ? DesignMatch.Of(state, cards, parts, look) : [];
            RenderMatch();
        }
        void RenderMatch()
        {
            // Said once every page that can be compared has been measured.
            var groups = Cards().Where(c => c.Size != null && !c.Waiting).GroupBy(c => c.Group).Where(g => g.Count() > 1).ToArray();
            bool ready = groups.Length > 0 && groups.All(g => g.All(c => parts.ContainsKey(c.Path)));
            match.Visibility = ready && Focused() == null && !flow && !host.Busy() ? Visibility.Visible : Visibility.Collapsed;
            match.Content = findings.Count > 0 ? DesignMatch.Count(findings.Count) : DesignMatch.AllMatch;
            match.IsHitTestVisible = match.IsTabStop = findings.Count > 0;
            match.Style = Token("MasonQuietButton");
            if (findings.Count > 0) match.Foreground = new SolidColorBrush(ThemePalette.Caution(view.ActualTheme == ElementTheme.Dark)); else match.ClearValue(Control.ForegroundProperty);
            AutomationProperties.SetName(match, (string)match.Content);
            if (matchFlyout.IsOpen) { if (findings.Count == 0) matchFlyout.Hide(); else FillMatch(); }
        }
        void FillMatch()
        {
            matchFlyout.Content = MatchList(findings, host.Busy(), UseMatch, f => { matchFlyout.Hide(); host.AddToMessage(f.Request); },
                f => { if (shown == null) return; try { DesignMatch.LeaveIt(shown.Workspace, f.Key); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { host.Say(e.Message); } ReadMatch(); });
            Post(new { odd = findings.SelectMany(f => f.Odd).Distinct().ToArray() });
        }
        void UseMatch(DesignMatchFinding finding, DesignMatchUse use)
        {
            if (host.Current() is not { } s) return;
            try
            {
                CodeDesign.EnsureIdle(s);
                foreach (var path in use.Paths)
                {
                    if (ReadDesignFile(s.Workspace, path) is not { } before) continue;
                    var after = DesignMatch.UseTitle(before, use.Token);
                    if (after == before) continue;
                    CodeDesign.WriteFrame(s.Workspace, path, after);
                    CodeDesign.Record(host.Store, s, path, before, after, "Matched the title size");
                }
                host.Note(s, DesignMatch.Matched(use.Px, use.Paths.Count) + " " + string.Join(", ", use.Paths) + " now use " + use.Token + ".");
                host.Say(DesignMatch.Matched(use.Px, use.Paths.Count));
                matchFlyout.Hide(); host.Changed();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or InvalidDataException) { host.Say(e.Message); }
        }
        match.Click += (_, _) => { if (findings.Count == 0) return; FillMatch(); matchFlyout.ShowAt(match); };
        matchFlyout.Closed += (_, _) => Post(new { odd = Array.Empty<string>() });

        // ── §8 the sizes of the open page ────────────────────────────────────────────────────────────────────
        void RenderSizes()
        {
            sizes.Children.Clear();
            var cards = Cards(); var card = cards.FirstOrDefault(c => c.Path == FocusedFrame()?.Path);
            var same = card?.Page == null || VariantsOf() != null ? [] : cards.Where(c => c.Page == card.Page && c.Size != null && !c.Waiting).ToArray();
            sizeTrack.Visibility = same.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (same.Length > 1) foreach (var c in same)
            {
                bool on = c.Path == card!.Path;
                var item = new Button { Content = c.Size, Style = Token(on ? "MasonSegmentSelected" : "MasonSegmentItem"), Height = 24, Padding = new Thickness(10, 0, 10, 0), FontSize = 12 };
                AutomationProperties.SetName(item, c.Size + (on ? ", selected" : ""));
                item.Click += (_, _) => { if (!on) Focus(c.Path); };
                sizes.Children.Add(item);
            }
        }

        // ── the knobs column ─────────────────────────────────────────────────────────────────────────────────
        void RenderKnobs()
        {
            knobRows.Children.Clear();
            bool open = knobsOpen && mode != "select";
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
        knobsToggle.Click += (_, _) => { if (lookOpen) OpenLook(false); knobsOpen = !knobsOpen; Look(knobsToggle, knobsOpen); RenderKnobs(); };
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
            if (mode != "select") { selected.Clear(); Post(new { unpick = 1 }); }
            SendMode(); RenderRows(); RenderKnobs(); RenderProps();
        }
        select.Click += (_, _) => SetMode("select");
        comment.Click += (_, _) => SetMode("comment");
        editText.Click += (_, _) => SetMode("edit");
        draw.Click += (_, _) => { SetMode("draw"); Post(new { tool = drawTool }); };
        historyToggle.Click += (_, _) => { historyOpen = !historyOpen; shownVersion = null; versionNow = false; SendHistory(); RenderRows(); };

        // ── §3 select and adjust ─────────────────────────────────────────────────────────────────────────────
        DesignLive? Live() => shown == null ? null : CodeDesign.Live(shown.Id);
        void RenderProps()
        {
            bool open = mode == "select" && Focused() != null;
            propEdge.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (!open || panel.State is not { } state || Focused() is not { } frame) return;
            RenderProperties(propRows, frame, selected, state.Adjustments.Where(a => a.Frame.Equals(frame, StringComparison.OrdinalIgnoreCase)).ToArray(), state.Frames,
                (css, value) => Adjust(frame, css, value), target => LinkTo(frame, target));
        }
        void SendAdjust()
        {
            if (Live() is not { } live) return;
            var list = live.Adjustments();
            foreach (var frame in list.Select(a => a.Frame).Append(Focused() ?? "").Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
                Post(new { adjust = frame, list = list.Where(a => a.Frame.Equals(frame, StringComparison.OrdinalIgnoreCase)).Select(a => new { tag = a.Tag, index = a.Index, prop = a.Property, value = a.New }).ToArray(), show = live.ShowAdjustments });
        }
        void Adjust(string frame, string css, string value)
        {
            if (Live() is not { } live || shown == null) return;
            foreach (var s in selected)
                live.Adjust(new DesignAdjustment(frame, s.Selector, s.Text, s.Tag, s.Index, css, s.Values.GetValueOrDefault(css, ""), value));
            live.ShowAdjustments = true;
            CodeDesign.RaiseLive(shown.Workspace);
        }
        void LinkTo(string frame, string target)
        {
            if (host.Current() is not { } s || selected.FirstOrDefault() is not { } element) return;
            try
            {
                CodeDesign.EnsureIdle(s);
                var before = ReadDesignFile(s.Workspace, frame) ?? "";
                var relative = Path.GetRelativePath(Path.GetDirectoryName(frame.Replace('/', Path.DirectorySeparatorChar)) ?? "", target.Replace('/', Path.DirectorySeparatorChar)).Replace('\\', '/');
                var after = DesignAdjust.LinkTo(before, element.Tag, element.Index, relative);
                if (after == before) return;
                File.WriteAllText(new CodeWorkspace(s.Workspace).Resolve(frame), after);
                CodeDesign.Record(host.Store, s, frame, before, after, "Linked " + element.Selector + " to " + Path.GetFileName(target));
                host.Note(s, Words.Linked(frame, DesignAdjust.Element(new(frame, element.Selector, element.Text, element.Tag, element.Index, "", "", "")), target));
                host.Changed();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { host.Say(e.Message); }
        }
        // The bar above the message box (board I).
        adjustBar = BuildAdjustBar(
            beforeAfter: () => { if (Live() is { } live && shown != null) { live.ShowAdjustments = !live.ShowAdjustments; CodeDesign.RaiseLive(shown.Workspace); } },
            undo: () => { if (Live() is { } live && shown != null) { live.UndoAdjustment(); CodeDesign.RaiseLive(shown.Workspace); } },
            clear: () => { if (Live() is { } live && shown != null) { live.ClearAdjustments(); CodeDesign.RaiseLive(shown.Workspace); } },
            applyMyself: ApplyMyself,
            send: () => _ = SendAdjustments());
        void ApplyMyself()
        {
            if (host.Current() is not { } s || Live() is not { } live) return;
            try
            {
                CodeDesign.EnsureIdle(s);
                foreach (var group in live.Adjustments().GroupBy(a => a.Frame, StringComparer.OrdinalIgnoreCase))
                {
                    var before = ReadDesignFile(s.Workspace, group.Key) ?? "";
                    var after = DesignAdjust.ApplyMyself(before, group.ToArray());
                    if (after == before) continue;
                    File.WriteAllText(new CodeWorkspace(s.Workspace).Resolve(group.Key), after);
                    CodeDesign.Record(host.Store, s, group.Key, before, after, Words.Applied(group.Key, group.Count()));
                    host.Note(s, Words.Applied(group.Key, group.Count()) + ": " + string.Join("; ", group.Select(a => DesignAdjust.Element(a) + " " + a.Property + " " + a.Old + " → " + a.New)));
                }
                live.ClearAdjustments(); CodeDesign.RaiseLive(s.Workspace);
                host.Changed();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { host.Say(e.Message); }
        }
        async Task SendAdjustments()
        {
            if (host.Current() is not { } s || Live() is not { } live || host.Busy()) return;
            var list = live.Adjustments();
            if (list.Count == 0) return;
            var pictures = new Dictionary<string, (string Before, string After)>();
            int n = 0;
            foreach (var element in list.GroupBy(a => (a.Frame, a.Selector, a.Tag, a.Index)))
            {
                try { pictures[element.Key.Frame + "|" + element.Key.Selector + "|" + element.Key.Index] = await CodeDesignRender.AdjustedPictures(s.Workspace, element.Key.Frame, element.Key.Tag, element.Key.Index, element.ToArray(), ++n, CancellationToken.None); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or Microsoft.Playwright.PlaywrightException or TimeoutException) { }
            }
            var request = DesignAdjust.Request(list, pictures);
            live.ClearAdjustments(); CodeDesign.RaiseLive(s.Workspace);
            host.SendRequest(request);
        }

        // ── §7 draw ──────────────────────────────────────────────────────────────────────────────────────────
        void ClearMarks() { if (Live() is { } live && shown != null) { live.ClearMarks(); CodeDesign.RaiseLive(shown.Workspace); } }

        // ── §5 history ───────────────────────────────────────────────────────────────────────────────────────
        void Restore(string frame, DesignVersion version)
        {
            if (host.Current() is not { } s) return;
            try
            {
                CodeDesign.EnsureIdle(s);
                var before = ReadDesignFile(s.Workspace, frame);
                var text = DesignVersions.Read(s.Workspace, frame, version.File);
                File.WriteAllText(new CodeWorkspace(s.Workspace).Resolve(frame), text);
                CodeDesign.Record(host.Store, s, frame, before, text, Words.Restored(frame, version));
                host.Note(s, Words.Restored(frame, version));
                shownVersion = null; versionNow = false;
                host.Changed(); Reload([frame]); SendHistory();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { host.Say(e.Message); }
        }

        // ── §2 compare and §4 the review list ────────────────────────────────────────────────────────────────
        void Overlays()
        {
            bool over = compareView.View.Visibility == Visibility.Visible || reviewOpen;
            secondRow.Visibility = body.Visibility = foot.Visibility = over ? Visibility.Collapsed : Visibility.Visible;
            reviewHost.Visibility = reviewOpen ? Visibility.Visible : Visibility.Collapsed;
        }
        void CloseCompare()
        {
            compareAsk?.Cancel();
            compareView.View.Visibility = Visibility.Collapsed;
            if (Live() is { } live) live.Compare = null;
            Overlays();
        }
        async Task OpenCompare(string frame, string? page)
        {
            if (shown == null) return;
            var s = shown; if (!await TrustFolder(s.Workspace) || shown != s) return;
            compareView.View.Visibility = Visibility.Visible; Overlays();
            if (CodeDesign.Live(s.Id).Compare is { } ready && ready.Frame.Equals(CodeDesign.Normalize(frame), StringComparison.OrdinalIgnoreCase)) { compareView.Show(ready); return; }
            void Say(string words) { if (shown == s) compareView.Message(Words.CompareHeader(Path.GetFileName(frame), page is { Length: > 0 } ? "/" + page.TrimStart('/') : "/"), words); }
            // docs/design/review-fixes.md §4: the project's server starts when the user lets it, like any command.
            async Task<bool> MayStart(CodeApproval request)
            {
                bool yes = false;
                await OnUiAsync(async () =>
                {
                    if (shown != s || compareView.View.Visibility != Visibility.Visible) return;
                    using var closed = compareAsk = new CancellationTokenSource();
                    Say(Words.CompareAsks);
                    try { yes = await host.Ask(s, request, closed.Token); } catch (OperationCanceledException) { } finally { compareAsk = null; }
                    Say(Words.Comparing);
                });
                return yes;
            }
            Say(Words.Comparing);
            try
            {
                var result = await Task.Run(() => CodeDesignRender.Compare(Store.Root, s, frame, page, (request, _) => MayStart(request), CancellationToken.None));
                CodeDesign.Live(s.Id).Compare = result;
                if (shown == s && compareView.View.Visibility == Visibility.Visible) compareView.Show(result);
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or ArgumentException or UnauthorizedAccessException or Microsoft.Playwright.PlaywrightException or TimeoutException or InvalidDataException)
            { if (shown == s) compareView.Message(Words.CompareHeader(Path.GetFileName(frame), page ?? "/"), e is InvalidOperationException ? Words.CompareEmpty : Words.CompareEmpty + " " + e.Message); }
        }
        void FixDifferences(DesignCompareResult result)
        {
            if (host.Busy()) { host.Say(Words.WaitForRun); return; }
            if (host.Current() is not { } s) return;
            try
            {
                var (framePic, builtPic) = CodeDesignRender.SaveCompare(s.Workspace, result);
                CloseCompare();
                host.SendRequest(result.FixRequest(framePic, builtPic));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { host.Say(e.Message); }
        }
        void RenderReview()
        {
            var proposal = panel.State?.Proposal;
            if (!reviewOpen || proposal == null || shown == null) { reviewOpen = reviewOpen && proposal != null; reviewHost.Content = null; Overlays(); return; }
            var s = shown;
            reviewHost.Content = DesignReviewView(proposal,
                back: () => { reviewOpen = false; RenderReview(); },
                changed: p => { try { p.Save(s.Workspace); } catch (Exception e) when (CodeSavedFile.Failed(e)) { host.Say(e.Message); } },
                keepAll: () => { foreach (var i in proposal.Items) i.Kept = true; try { proposal.Save(s.Workspace); } catch (Exception e) when (CodeSavedFile.Failed(e)) { host.Say(e.Message); } },
                done: () =>
                {
                    if (host.Current() is not { } owner) return;
                    try
                    {
                        CodeDesign.EnsureIdle(owner);
                        var folder = CodeDesign.FolderOf(owner.Workspace) ?? CodeDesign.Folder;
                        var files = new[] { folder + "/DESIGN.md", folder + "/tokens.css" };
                        var before = files.ToDictionary(f => f, f => ReadDesignFile(owner.Workspace, f));
                        var written = proposal.Finish(owner.Workspace);
                        foreach (var f in written) CodeDesign.Record(host.Store, owner, f, before.GetValueOrDefault(f), ReadDesignFile(owner.Workspace, f), "Kept " + proposal.Items.Count(i => i.Kept) + " design-system items");
                        host.Note(owner, Words.ReviewCount(proposal.Items.Count, proposal.Items.Count(i => i.Kept)) + " · wrote " + string.Join(", ", written));
                        reviewOpen = false; host.Changed(); RenderReview();
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { host.Say(e.Message); }
                });
            Overlays();
        }
        bool AddComment(CodeSession s, CodeDesignComment item)
        {
            s.DesignComments.Add(item);
            try { host.Store.Save(s); } catch (Exception e) when (CodeSavedFile.Failed(e)) { s.DesignComments.Remove(item); host.Say(e.Message); return false; }
            panel.Reload(null); host.Changed(); return true;
        }
        // A click beside a comment closes it. Its words are there again when the same element is chosen (docs/design/review-fixes.md §25).
        var unfinished = new Dictionary<(Guid Session, string Frame, string Selector), string>(); Flyout? commenting = null;
        (FrameworkElement, FlyoutBase)? Popover(string frame, string selector, string text, string description, double x, double y, double cx, double cy)
        {
            if (host.Current() is not { } s) return null;
            var note = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64, MaxHeight = 140, MaxLength = 2000, Width = 280 };
            AutomationProperties.SetName(note, Words.CommentOn(description));
            var cancel = new Button { Content = Words.Cancel, Style = Token("MasonToolButton"), Height = 28 };
            var about = (s.Id, frame, selector); note.Text = unfinished.GetValueOrDefault(about, ""); bool done = false;
            var add = new Button { Content = Words.Add, Style = Token("MasonPrimaryButton"), Height = 28, IsEnabled = note.Text.Trim().Length > 0 };
            note.TextChanged += (_, _) => add.IsEnabled = note.Text.Trim().Length > 0;
            var buttons = Row(cancel, add); buttons.HorizontalAlignment = HorizontalAlignment.Right;
            var content = new StackPanel { Spacing = 10 };
            content.Children.Add(new TextBlock { Text = Words.CommentOn(description), Style = Token("MasonBodyStrong"), TextWrapping = TextWrapping.Wrap, MaxWidth = 280 });
            content.Children.Add(note); content.Children.Add(buttons);
            var flyout = new Flyout { Content = content, Placement = FlyoutPlacementMode.Bottom };
            void Close() { done = true; flyout.Hide(); }
            cancel.Click += (_, _) => Close();
            void Add() { if (note.Text.Trim().Length > 0 && AddComment(s, new(Guid.NewGuid(), frame, selector, text, description, x, y, Typed(note).Trim()))) Close(); }
            add.Click += (_, _) => Add();
            OnEnter(note, (control, _) => { if (!control) return null; Add(); return Task.CompletedTask; });
            flyout.Opened += (_, _) => { note.Focus(FocusState.Programmatic); note.SelectionStart = note.Text.Length; };
            commenting = flyout;
            flyout.Closed += (_, _) => { if (commenting == flyout) commenting = null; if (done || note.Text.Trim().Length == 0) unfinished.Remove(about); else unfinished[about] = note.Text; };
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
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(CodePrograms.Explorer, "/select,\"" + file + "\"") { UseShellExecute = true }); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { host.Say(e.Message); }
        };
        exportFlyout.Opening += (_, _) => { exportOpen = true; saved = null; RenderExport(); RenderHint(); };
        exportFlyout.Closed += (_, _) => { exportOpen = false; RenderHint(); };
        export.Flyout = exportFlyout;
        build.Click += (_, _) =>
        {
            var frame = FocusedFrame() ?? panel.State?.Frames.FirstOrDefault(f => f.VariantOf == null);
            if (frame == null) return;
            if (host.Busy()) { host.Say(Words.WaitForRun); return; }
            host.SendRequest(CodeDesign.BuildRequest(frame.Path));
        };

        // ── focus ────────────────────────────────────────────────────────────────────────────────────────────
        void Focus(string? path)
        {
            if (shown == null) return;
            var before = Focused();
            CodeDesign.Live(shown.Id).Focus = path == null ? null : CodeDesign.Normalize(path);
            if (path == null) mode = "";
            if (!string.Equals(before, Focused(), StringComparison.OrdinalIgnoreCase)) { selected.Clear(); shownVersion = null; versionNow = false; if (path == null) historyOpen = false; }
            framesKey = null;
            Post(new { focusOnly = Focused(), variantsOf = VariantsOf() });
            SendMode(); SendHistory(); RenderRows(); RenderKnobs(); RenderProps();
        }
        back.Click += (_, _) => Focus(null);

        // ── the web view ─────────────────────────────────────────────────────────────────────────────────────
        async Task Initialize()
        {
            if (started) return;
            started = true;
            try
            {
                core = await StartDesignView(canvas, () => shown?.Workspace);
                core.WebMessageReceived += (_, args) =>
                {
                    if (!args.Source.StartsWith(CodeDesignCanvas.CanvasUrl, StringComparison.OrdinalIgnoreCase)) return;
                    JsonElement m;
                    try { using var doc = JsonDocument.Parse(args.WebMessageAsJson); m = doc.RootElement.Clone(); } catch (JsonException) { return; }
                    string S(string name) => m.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
                    bool Has(string name) => m.TryGetProperty(name, out var present);
                    double D(string name) => m.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : 0;
                    if (Has("ready")) { ready = true; framesKey = null; SendTheme(); Post(new { gripWord = DesignMatch.Stretch }); SendFrames(fit: true); SendDrawing(); SendPatches();SendPins(); SendMode(); SendChecks(); SendLinks(); SendMarks(); SendAdjust(); SendHistory(); return; }
                    // design-live.md §1: a caption's issues; §3: the elements Select picked; §7: the marks drawn;
                    // §5: a version chosen in the strip; §8: Play left; S and D from the canvas; Esc from a frame.
                    // design-canvas.md §6 and §7: Space while Look is open, and what a page's parts measure.
                    if (Has("shuffle")) { if (lookOpen) lookBar.Shuffle(); return; }
                    if (Has("closeLook")) { OpenLook(false); return; }
                    if (Has("parts"))
                    {
                        double? N(string name) => m.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : null;
                        parts[S("parts")] = new(N("title"), N("header"), (int)D("headerLinks"), N("footer"), (int)D("footerLinks"), N("button"));
                        ReadMatch(); return;
                    }
                    if (Has("cardSize")) { cardSizeShown = true; cardSize.Value = D("cardSize"); cardSizeShown = false; return; }
                    // design-canvas.md §5: draw every page that lacks this size, or the one whose empty slot was clicked.
                    if (Has("drawMissing"))
                    {
                        if (host.Busy()) { host.Say(Words.WaitForRun); return; }
                        var cards = Cards(); var size = S("drawMissing"); var lacking = CodeDesignBoard.Missing(cards, size);
                        if (Has("page")) lacking = lacking.Where(c => c.Page == S("page")).ToArray();
                        if (lacking.Count > 0) host.SendRequest(CodeDesignBoard.DrawRequest(cards, size, lacking));
                        return;
                    }
                    if (Has("flowFrom") && panel.State?.Frame(S("flowFrom")) is { } from) { SetView(true, from.Path); return; }
                    if (Has("issues"))
                    {
                        if (panel.State?.CheckOf(S("issues")) is { } check)
                        {
                            Flyout? flyout = null;
                            flyout = IssuesFlyout(check, _ => { flyout?.Hide(); Focus(check.Frame); });
                            flyout.ShowAt(canvas, new FlyoutShowOptions { Position = new Windows.Foundation.Point(Math.Max(0, D("cx")), Math.Max(0, D("cy") + 4)), Placement = FlyoutPlacementMode.Bottom });
                        }
                        return;
                    }
                    if (Has("select"))
                    {
                        if (m.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                        { selected.Clear(); foreach (var item in items.EnumerateArray()) if (DesignSelected.Parse(item) is { } one) selected.Add(one); }
                        RenderProps(); return;
                    }
                    if (Has("marks"))
                    {
                        if (Live() is { } live && shown != null && m.TryGetProperty("list", out var marks) && marks.ValueKind == JsonValueKind.Array)
                        {
                            var frame = S("marks");
                            string? O(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                            static double Num(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : 0;
                            List<MarkElement>? Elements(JsonElement e) => e.TryGetProperty("els", out var els) && els.ValueKind == JsonValueKind.Array
                                ? els.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).Select(x => new MarkElement(O(x, "s") ?? "", O(x, "t") ?? "", Num(x, "x"), Num(x, "y"), Num(x, "w"), Num(x, "h"))).ToList() : null;
                            var list = marks.EnumerateArray().Select(e => new DesignMark(frame, O(e, "kind") ?? "pen",
                                e.TryGetProperty("points", out var pts) && pts.ValueKind == JsonValueKind.Array ? pts.EnumerateArray().Select(p => p.EnumerateArray().Select(v => v.GetDouble()).ToArray()).Where(p => p.Length >= 2).ToList() : [],
                                O(e, "around"), O(e, "from"), O(e, "to")) { Elements = Elements(e) }).ToArray();
                            live.SetMarks(frame, list); live.MarksSent = false;
                            CodeDesign.RaiseLive(shown.Workspace);
                        }
                        return;
                    }
                    if (Has("version")) { shownVersion = m.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.String ? file.GetString() : null; versionNow = false; SendHistory(); return; }
                    if (m.TryGetProperty("play", out var playing0) && playing0.ValueKind == JsonValueKind.Null) { playing = false; RenderRows(); return; }
                    if (Has("played")) return;
                    if (Has("tool")) { var t = S("tool"); if (mode != t) { SetMode(t); if (t == "draw") Post(new { tool = drawTool }); } return; }
                    if (Has("esc")) { if (mode.Length > 0) SetMode(mode); else if (historyOpen) { historyOpen = false; SendHistory(); RenderRows(); } else Focus(null); return; }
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

        // The frames being written, patched in place with their text so far (also when the canvas page has just loaded:
        // the tab opens on the first streamed bytes, before the canvas is ready).
        void SendPatches()
        {
            foreach (var (path, partial) in panel.State?.Drawing ?? new Dictionary<string, string>())
                Post(new { patch = path, html = path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ? CodeDesign.PartialSvg(partial) ?? "" : CodeDesign.PartialHtml(partial) });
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
            // design-live.md §0: HTML is cut at its last whole tag, so a half-written tag never shows as text.
            SendPatches();
            var finished = drawingShown.Where(p => !drawing.ContainsKey(p)).ToList();
            // Check and activity notifications update captions without reloading the page under inspection.
            var reload = (paths ?? []).Select(CodeDesign.Normalize).Where(p => p != CodeDesign.LivePath && !drawing.ContainsKey(p)).Concat(finished).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // A token file or anything a frame links (css, pictures) redraws every frame.
            if (reload.Any(p => panel.State.Frame(p) == null)) reload = reload.Concat(panel.State.Frames.Select(f => f.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (reload.Count > 0) Post(new { reload });
            // Look and Match follow the files; a caption's change does not reread them.
            var files = string.Join("|", panel.State.Frames.Select(f => f.Path)) + "|" + panel.State.System?.TokensCss;
            if (reload.Count > 0 || files != lookKey) { lookKey = files; ReadLook(); foreach (var gone in parts.Keys.Where(p => panel.State.Frame(p) == null).ToArray()) parts.Remove(gone); }
            ReadMatch();
            drawingShown.Clear(); foreach (var p in drawing.Keys) drawingShown.Add(p);
            SendDrawing(); SendPins(); SendChecks(); SendLinks(); SendMarks(); SendAdjust();
            if (historyOpen && (paths == null || paths.Any(p => p.Equals(Focused(), StringComparison.OrdinalIgnoreCase)))) SendHistory();
            RenderRows(); RenderProps();
            var live = Live();
            adjustBar.Render(panel.State.Adjustments, host.Busy(), live?.ShowAdjustments ?? true);
            if (reviewOpen) RenderReview();
            if (knobsOpen && (paths == null || paths.Count > 0) && pendingKnobs.Count == 0) RenderKnobs();
        }

        void Show(CodeSession? next)
        {
            bool other = !ReferenceEquals(shown, next) || shown?.Workspace != next?.Workspace, project = shown?.Workspace != next?.Workspace;
            shown = next;
            if (other) { compareAsk?.Cancel(); if (lookOpen) OpenLook(false); if (project) { parts.Clear(); Post(new { project = 1 }); } findings = []; look = null; lookKey = null; flow = false; source = null; canvasView = "size"; Post(new { cardSize = (object?)null }); origins.Clear(); drawingShown.Clear(); pendingKnobs.Clear(); framesKey = null; mode = ""; saved = null; selected.Clear(); historyOpen = false; shownVersion = null; reviewOpen = false; compareView.View.Visibility = Visibility.Collapsed; if (playing) { playing = false; Post(new { play = (object?)null }); } Overlays(); }
            Reload(null);
            if (other) { framesKey = null; SendFrames(fit: true); }
        }

        // §8: Play opens the start frame (or the one given) full size; Back and Esc leave.
        void PlayFrom(string? frame)
        {
            if (panel.State is not { } state) return;
            var start = frame != null ? state.Frame(frame) : DesignLinks.Start(state);
            if (start == null) return;
            if (Focused() != null) Focus(null);
            playing = true;
            Post(new { play = new { start = start.Path, back = Words.BackWord, title = "Play · ", esc = Words.EscToLeave, hint = Words.LinksMove } });
        }
        play.Click += (_, _) => PlayFrom(null);
        // §0: the thread's live thumbnail of a frame being drawn, from the same canvas page.
        designThumbs = frame => DesignThumb(frame, () => shown);
        FollowBrushTheme();

        panel = new DesignPanel
        {
            View = view, Export = export, Build = build, Play = play, AdjustBar = adjustBar.View,
            Reload = Reload, Focus = Focus, Show = Show, Theme = SendTheme, Focused = Focused,
            OpenKnobs = open => { knobsOpen = open; Look(knobsToggle, open); RenderKnobs(); },
            Mode = next => { mode = next; if (next != "select") selected.Clear(); SendMode(); if (next == "draw") Post(new { tool = drawTool }); RenderRows(); RenderKnobs(); RenderProps(); },
            Compare = (frame, page) => _ = OpenCompare(frame, page), Commenting = () => commenting != null,
            OpenReview = () => { reviewOpen = panel.State?.Proposal != null; RenderReview(); },
            History = open => { historyOpen = open; shownVersion = null; versionNow = false; if (open && Focused() is { } f && shown != null) shownVersion = DesignVersions.List(shown.Workspace, f).Skip(1).FirstOrDefault()?.File; SendHistory(); RenderRows(); },
            Flow = enabled => SetView(enabled), Arrange = kind => { canvasView = kind; SetView(false); }, PlayFrom = PlayFrom,
            Pick = (tag, index) => { if (Focused() is { } f) Post(new { pickTag = new { frame = f, tag, index } }); },
            CompareOpen = () => compareView.View.Visibility == Visibility.Visible,
            CommentPopover = description => Focused() is { } f ? Popover(f, "header > h1", "", description, 120, 64, 240, 220) : null,
            Picture = async () =>
            {
                // A collapsed canvas (Compare or the review over it) has no picture to take: WebView2 would never answer.
                if (core == null || canvas.Visibility != Visibility.Visible || view.Visibility != Visibility.Visible || body.Visibility != Visibility.Visible) return null;
                using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
                var bytes = new byte[stream.Size];
                stream.Seek(0);
                using (var reader = new Windows.Storage.Streams.DataReader(stream)) { await reader.LoadAsync((uint)stream.Size); reader.ReadBytes(bytes); reader.DetachStream(); }
                return (canvas, bytes);
            },
            Floating = () => lookOpen ? lookBar.View : drawHost,
            LookOpen = open => { OpenLook(open); if (open) lookBar.Shuffle(); },
            MatchOpen = () => { if (findings.Count == 0) return null; FillMatch(); matchFlyout.ShowAt(match); return ((FrameworkElement)matchFlyout.Content, matchFlyout); },
            Stretch = width => Post(new { stretch = width })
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
    static FrameworkElement DesignFramesCard(IReadOnlyList<DesignFrame> frames, DesignSystem? system, Action<string?>? open, IReadOnlyDictionary<string, DesignCheck>? checks = null)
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
            // design-live.md §1, board G: name, size, then the check state at the right (✓ Checked, 2 issues, Not checked).
            if (checks != null && frames.Any(f => checks.ContainsKey(f.Path))) { line.ColumnDefinitions.Add(new() { Width = new GridLength(96) }); line.ColumnSpacing = 24; }
            if (checks?.GetValueOrDefault(frame.Path) is { } check)
            {
                var state = new TextBlock { Text = check.Caption, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center,
                    Style = Token(check.State == "checked" ? "MasonPillTextSuccess" : check.State == "issues" ? "MasonPillTextCaution" : "MasonCaptionTertiary") };
                FrameworkElement shown = check.State == "issues" ? new Border { Style = Token("MasonPillCaution"), Child = state, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center } : state;
                state.HorizontalAlignment = HorizontalAlignment.Right; shown.HorizontalAlignment = HorizontalAlignment.Right;
                if (check.State == "issues") ToolTipService.SetToolTip(shown, string.Join("\n", check.Issues));
                Grid.SetColumn(shown, 2); line.Children.Add(shown);
            }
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
    static FrameworkElement VariantsAskPanel(string frame, bool keyboard, Action<int, string> choose, Action close)
    {
        long since = Environment.TickCount64; bool Seen() => Environment.TickCount64 - since >= CodeSessionQuestions.GlanceMilliseconds;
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
            button.Click += (_, _) => { if (Seen()) choose(count, direction.Text.Trim()); };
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
            if (e.Key == VirtualKey.Enter) { if (Seen()) choose(highlighted + 2, direction.Text.Trim()); e.Handled = true; return; }
            if (direction.FocusState != FocusState.Unfocused) return;
            if (e.Key is VirtualKey.Down or VirtualKey.Up) { Highlight((highlighted + (e.Key == VirtualKey.Down ? 1 : 2)) % 3); rows[highlighted].Button.Focus(FocusState.Keyboard); e.Handled = true; return; }
            int n = e.Key >= VirtualKey.Number1 && e.Key <= VirtualKey.Number3 ? e.Key - VirtualKey.Number1 + 1 : e.Key >= VirtualKey.NumberPad1 && e.Key <= VirtualKey.NumberPad3 ? e.Key - VirtualKey.NumberPad1 + 1 : 0;
            if (n >= 1) { if (Seen()) choose(n + 1, direction.Text.Trim()); e.Handled = true; }
        };
        Highlight(0);
        var surfaceAll = Fluent.Float(new Border { Child = root, Style = Token("MasonComposer"), BorderBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"] }, 8);
        surfaceAll.Loaded += (_, _) => { since = Environment.TickCount64; if (keyboard) rows[0].Button.Focus(FocusState.Programmatic); };
        AutomationProperties.SetName(surfaceAll, Words.HowMany(Path.GetFileName(frame)));
        return surfaceAll;
    }
}
