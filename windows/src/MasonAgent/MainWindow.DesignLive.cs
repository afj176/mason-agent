using System.IO;
using System.Text.Json;
using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Ellipse = Microsoft.UI.Xaml.Shapes.Ellipse;
using Rectangle = Microsoft.UI.Xaml.Shapes.Rectangle;
using Windows.System;
using Words = Mason.Code.CodeDesign.Words;

namespace Mason;

/// <summary>
/// docs/design/design-live.md (boards F–N) on Windows: the Compare view (§2), the design-system review list (§4), the
/// Properties column of Select (§3), the adjustment bar and the Start a design panel above the message box (§3, §6),
/// the issues popover of a frame caption (§1), the version bar of History (§5) and the Draw tools (§7). Each is a view of
/// the one design state (<see cref="DesignState"/> and <see cref="DesignLive"/>) and changes it only through it.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>A theme brush for the window's own theme (Appearance can differ from the app's), not the app's default.</summary>
    static Brush ThemeBrush(string key) =>
        brushDark is bool dark && Themed(Application.Current.Resources, key, dark ? "Dark" : "Light") is Brush brush ? brush : (Brush)Application.Current.Resources[key];
    static bool? brushDark;
    static object? Themed(ResourceDictionary dictionary, string key, string theme)
    {
        if (dictionary.ThemeDictionaries.TryGetValue(theme, out var found) && found is ResourceDictionary themed && themed.TryGetValue(key, out var value)) return value;
        for (int i = dictionary.MergedDictionaries.Count - 1; i >= 0; i--) if (Themed(dictionary.MergedDictionaries[i], key, theme) is { } inner) return inner;
        return null;
    }
    void FollowBrushTheme() { void Set() => brushDark = root.ActualTheme == ElementTheme.Dark; root.ActualThemeChanged += (_, _) => Set(); Set(); }

    /// <summary>Set by the Design tab: a live thumbnail of a frame for the thread's Drawing row (§0).</summary>
    Func<string, FrameworkElement>? designThumbs;

    /// <summary>The design canvas's web view, locked down: only the canvas page and frames under design/ load (served
    /// by <see cref="CodeDesignCanvas.Serve"/>), no new windows, downloads, permissions or external schemes.</summary>
    static async Task<Microsoft.Web.WebView2.Core.CoreWebView2> StartDesignView(WebView2 web, Func<string?> workspace)
    {
        string folder = Path.Combine(Store.Root, "code-webview", CodeDesignCanvas.Domain);
        var env = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateWithOptionsAsync(null, folder, null);
        await web.EnsureCoreWebView2Async(env);
        var core = web.CoreWebView2 ?? throw new InvalidOperationException("The WebView2 runtime did not initialize.");
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.PermissionRequested += (_, args) => args.State = Microsoft.Web.WebView2.Core.CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, args) => args.Cancel = true;
        core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
        static bool Ours(string uri) => Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme == "https" && (u.Host.Equals(CodeDesignCanvas.CanvasHost, StringComparison.OrdinalIgnoreCase) || CodeDesignCanvas.FrameIndex(u.Host) > 0) || uri == "about:blank" || uri.StartsWith("about:srcdoc", StringComparison.Ordinal);
        core.NavigationStarting += (_, args) => { if (!Ours(args.Uri)) args.Cancel = true; };
        core.FrameNavigationStarting += (_, args) => { if (!Ours(args.Uri)) args.Cancel = true; };
        core.AddWebResourceRequestedFilter("*", Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext.All, Microsoft.Web.WebView2.Core.CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, args) =>
        {
            var req = args.Request;
            var root = workspace();
            if (!Uri.TryCreate(req.Uri, UriKind.Absolute, out var uri) || req.Method is not ("GET" or "HEAD") || (root == null && !uri.Host.Equals(CodeDesignCanvas.CanvasHost, StringComparison.OrdinalIgnoreCase)))
            { args.Response = env.CreateWebResourceResponse(null, 403, "Forbidden", "Content-Security-Policy: default-src 'none'"); return; }
            CodeDesignCanvas.Response answer;
            try { answer = CodeDesignCanvas.Serve(root ?? "", uri, CodeDesignCanvas.Page()); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { answer = new(404, [], "text/plain", "default-src 'none'"); }
            var stream = System.IO.WindowsRuntimeStreamExtensions.AsRandomAccessStream(new MemoryStream(req.Method == "HEAD" ? [] : answer.Body, false));
            args.Response = env.CreateWebResourceResponse(answer.Status == 200 ? stream : null, answer.Status, answer.Status switch { 200 => "OK", 403 => "Forbidden", _ => "Not Found" },
                "Content-Type: " + answer.Type + "\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nContent-Security-Policy: " + answer.Policy);
        };
        return core;
    }

    /// <summary>§0: a 96×60 live picture of a frame being drawn: the canvas page in thumb mode, redrawn on the design event
    /// (which the engine raises at most every 250 ms while text streams).</summary>
    FrameworkElement DesignThumb(string frame, Func<CodeSession?> current)
    {
        var web = new WebView2 { Width = 96, Height = 60, DefaultBackgroundColor = Microsoft.UI.Colors.White, IsHitTestVisible = false };
        var host = new Border { Width = 96, Height = 60, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), BorderBrush = ThemeBrush("CardStrokeColorDefaultBrush"), Child = web };
        AutomationProperties.SetName(host, Path.GetFileName(frame));
        Microsoft.Web.WebView2.Core.CoreWebView2? core = null; bool ready = false, finished = false;
        void Post(object m) { if (core != null && ready) try { core.PostWebMessageAsJson(JsonSerializer.Serialize(m)); } catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { } }
        void Send(bool reload)
        {
            if (current() is not { } s) return;
            var state = DesignState.Load(s.Workspace, s);
            var partial = state.Drawing.GetValueOrDefault(frame);
            var f = state.Frame(frame) ?? CodeDesign.Describe(frame, state.Folder ?? CodeDesign.Folder, partial ?? "");
            Post(new { frames = new[] { new { path = f.Path, name = f.Name, w = f.Width, h = f.Height, kind = f.Kind, origin = CodeDesignCanvas.FrameOrigin(1) } }, focus = (string?)null });
            if (partial != null) { Post(new { drawing = new Dictionary<string, string> { [frame] = "" }, writing = new Dictionary<string, string> { [frame] = Words.WritingStyles(Words.LinesOf(partial)) } }); Post(new { patch = frame, html = frame.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ? CodeDesign.PartialSvg(partial) ?? "" : CodeDesign.PartialHtml(partial) }); }
            else { Post(new { drawing = new Dictionary<string, string>() }); if (reload || !finished) { finished = true; Post(new { reload = new[] { frame } }); } }
        }
        Action<string, IReadOnlyList<string>> changed = (workspace, paths) => DispatcherQueue.TryEnqueue(() =>
        {
            if (current() is not { } s || !string.Equals(Path.GetFullPath(s.Workspace), workspace, StringComparison.OrdinalIgnoreCase)) return;
            if (paths.Any(p => CodeDesign.Normalize(p).Equals(frame, StringComparison.OrdinalIgnoreCase))) Send(false);
        });
        web.Loaded += async (_, _) =>
        {
            if (core != null) return;
            try
            {
                core = await StartDesignView(web, () => current()?.Workspace);
                core.WebMessageReceived += (_, args) =>
                {
                    if (!args.Source.StartsWith(CodeDesignCanvas.CanvasUrl, StringComparison.OrdinalIgnoreCase)) return;
                    if (args.WebMessageAsJson.Contains("\"ready\"")) { ready = true; Send(true); }
                };
                core.Navigate(CodeDesignCanvas.CanvasUrl + "?thumb=1");
                CodeDesign.Changed += changed;
            }
            catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException) { }
        };
        web.Unloaded += (_, _) => { CodeDesign.Changed -= changed; liveThumbs.Remove(web); };
        web.Loaded += (_, _) => { if (!liveThumbs.Contains(web)) liveThumbs.Add(web); };
        return host;
    }
    /// <summary>The thread's live thumbnails, for screen pictures (a render does not draw a web view).</summary>
    readonly List<WebView2> liveThumbs = [];
    async Task<List<(FrameworkElement View, byte[] Png)>> ThumbPictures()
    {
        var pictures = new List<(FrameworkElement, byte[])>();
        foreach (var web in liveThumbs.ToArray())
        {
            if (web.CoreWebView2 == null || web.ActualWidth < 1 || web.XamlRoot == null) continue;
            try
            {
                using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await web.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, stream);
                using var copy = new MemoryStream(); await stream.AsStreamForRead().CopyToAsync(copy);
                pictures.Add((web, copy.ToArray()));
            }
            catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        return pictures;
    }

    /// <summary>A segmented control (the app's track and items) that calls <paramref name="pick"/> with the value.</summary>
    static Border Segments(IReadOnlyList<(string Label, string Value)> items, string selected, Action<string> pick, double height = 28)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (label, value) in items)
        {
            bool on = value == selected;
            var b = new Button { Content = label, Style = Token(on ? "MasonSegmentSelected" : "MasonSegmentItem"), Height = height - 4, FontSize = 12, Padding = new Thickness(10, 0, 10, 0) };
            AutomationProperties.SetName(b, label + (on ? ", selected" : ""));
            var v = value; b.Click += (_, _) => pick(v);
            row.Children.Add(b);
        }
        return new Border { Child = row, Style = Token("MasonSegmentTrack"), Height = height, Padding = new Thickness(2), VerticalAlignment = VerticalAlignment.Center };
    }

    /// <summary>§0: the Design tab's label while Mason draws: "Design", a pulsing accent dot, and the frame count.</summary>
    static StackPanel DesignTabDrawing(int frames)
    {
        var dot = new Ellipse { Width = 7, Height = 7, Fill = ThemeBrush("AccentFillColorDefaultBrush"), VerticalAlignment = VerticalAlignment.Center };
        if (Fluent.MotionOn)
        {
            var pulse = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 1, To = 0.25, Duration = new Duration(TimeSpan.FromMilliseconds(700)), AutoReverse = true, RepeatBehavior = Microsoft.UI.Xaml.Media.Animation.RepeatBehavior.Forever };
            var board = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(pulse, dot); Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(pulse, "Opacity");
            board.Children.Add(pulse);
            dot.Loaded += (_, _) => board.Begin(); dot.Unloaded += (_, _) => board.Stop();
        }
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(new TextBlock { Text = "Design" }); row.Children.Add(dot); row.Children.Add(new TextBlock { Text = frames.ToString() });
        return row;
    }

    static Border NumberBadge(int n, double size = 20) =>
        new() { Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = ThemeBrush("SystemFillColorCriticalBrush"),
            Child = new TextBlock { Text = n.ToString(), FontSize = size * 0.55, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };

    // ── §2 Compare ──────────────────────────────────────────────────────────────────────────────────────────────
    sealed class DesignCompareView
    {
        public required Grid View { get; init; }
        public required Action<DesignCompareResult> Show { get; init; }
        /// <summary>The header and a line instead of the pictures: Comparing… or the empty state.</summary>
        public required Action<string, string> Message { get; init; }
        public DesignCompareResult? Result { get; set; }
    }

    DesignCompareView BuildCompareView(Action close, Action<DesignCompareResult> fix)
    {
        var view = new Grid { Visibility = Visibility.Collapsed };
        view.RowDefinitions.Add(new() { Height = GridLength.Auto }); view.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        view.RowDefinitions.Add(new() { Height = GridLength.Auto }); view.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var back = new Button { Content = Words.Back, Style = Token("MasonQuietButton"), Height = 28, Padding = new Thickness(8, 0, 8, 0), FontSize = 12.5 };
        AutomationProperties.SetName(back, "Back to all frames"); back.Click += (_, _) => close();
        var title = new TextBlock { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var modeHost = new ContentControl { VerticalAlignment = VerticalAlignment.Center };
        var percent = new TextBlock { Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center, MinWidth = 36, TextAlignment = TextAlignment.Right };
        var head = new Grid { ColumnSpacing = 10, Padding = new Thickness(14, 0, 14, 0) };
        foreach (var w in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) head.ColumnDefinitions.Add(new() { Width = w });
        head.Children.Add(back); Grid.SetColumn(title, 1); head.Children.Add(title); Grid.SetColumn(modeHost, 2); head.Children.Add(modeHost); Grid.SetColumn(percent, 3); head.Children.Add(percent);
        view.Children.Add(new Border { Child = head, Height = 44, Style = Token("MasonCardSection"), BorderThickness = new Thickness(0, 0, 0, 1) });

        var stage = new Grid { Padding = new Thickness(16, 12, 16, 12) };
        Grid.SetRow(stage, 1); view.Children.Add(stage);
        var message = new TextBlock { Style = Token("MasonBodySecondary"), TextWrapping = TextWrapping.Wrap, MaxWidth = 380, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center };

        // Board H: under the pictures, the numbered list (with Looks right and Fix the differences under it) and, beside
        // it in Side by side, the overlay of the built page over the frame with its opacity.
        var list = new StackPanel { Spacing = 0 };
        var listHead = new Grid { ColumnSpacing = 14 };
        foreach (var w in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star) }) listHead.ColumnDefinitions.Add(new() { Width = w });
        var count = new TextBlock { FontSize = 13.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var note = new TextBlock { Text = Words.CompareNote, Style = Token("MasonCaptionSecondary"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var looksRight = new Button { Content = Words.LooksRight, Style = Token("MasonToolButton"), Height = 32, Padding = new Thickness(20, 0, 20, 0) };
        var fixButton = new Button { Content = Words.FixDifferences, Style = Token("MasonPrimaryButton"), Height = 32, Padding = new Thickness(32, 0, 32, 0) };
        looksRight.Click += (_, _) => close();
        listHead.Children.Add(count); Grid.SetColumn(note, 1); listHead.Children.Add(note);
        var listScroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var listFrame = new Border { Child = listScroll, Style = Token("MasonCard"), Padding = new Thickness(0) };
        var actions = Row(looksRight, fixButton); actions.Spacing = 10; actions.HorizontalAlignment = HorizontalAlignment.Right;
        var listBox = new Grid { RowSpacing = 10 };
        foreach (var h in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto }) listBox.RowDefinitions.Add(new() { Height = h });
        listScroll.MaxHeight = 330;
        listBox.Children.Add(listHead); Grid.SetRow(listFrame, 1); listFrame.VerticalAlignment = VerticalAlignment.Top; listBox.Children.Add(listFrame); Grid.SetRow(actions, 2); listBox.Children.Add(actions);
        var overlayHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        var bottom = new Grid { ColumnSpacing = 20, Padding = new Thickness(16, 4, 16, 12) };
        bottom.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); bottom.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        bottom.Children.Add(listBox); Grid.SetColumn(overlayHost, 1); bottom.Children.Add(overlayHost);
        var listCard = new Border { Child = bottom };
        Grid.SetRow(listCard, 2); view.Children.Add(listCard);
        var hint = new TextBlock { Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var foot = new Border { Child = hint, Style = Token("MasonCardSection"), Height = 36, Padding = new Thickness(14, 0, 14, 0) };
        Grid.SetRow(foot, 3); view.Children.Add(foot);

        DesignCompareView self = null!;
        string mode = "side";
        double opacity = 0.5;
        // One picture with its numbered markers, at a given scale (markers keep their size).
        Grid Picture(byte[] png, DesignCompareResult r, double scale, byte[]? over = null, bool marks = true)
        {
            var box = new Grid { Width = r.Width * scale, Height = r.Height * scale, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            var image = new Image { Stretch = Stretch.Fill }; _ = Show(image, png); box.Children.Add(new Border { Child = image, BorderThickness = new Thickness(1), BorderBrush = ThemeBrush("CardStrokeColorDefaultBrush") });
            if (over != null) { var top = new Image { Stretch = Stretch.Fill, Opacity = opacity, Tag = "over" }; _ = Show(top, over); box.Children.Add(top); }
            if (!marks) return box;
            var markLayer = new Canvas();
            foreach (var d in r.Diffs)
            {
                var outline = new Rectangle { Width = Math.Max(6, d.W * scale), Height = Math.Max(6, d.H * scale), Stroke = ThemeBrush("SystemFillColorCriticalBrush"), StrokeThickness = 1.5, StrokeDashArray = [3, 2], RadiusX = 2, RadiusY = 2 };
                Canvas.SetLeft(outline, d.X * scale); Canvas.SetTop(outline, d.Y * scale); markLayer.Children.Add(outline);
                var badge = NumberBadge(d.Number); Canvas.SetLeft(badge, d.X * scale - 10); Canvas.SetTop(badge, d.Y * scale - 10); markLayer.Children.Add(badge);
            }
            box.Children.Add(markLayer);
            return box;
        }
        FrameworkElement OpacityRow(Grid picture, double width = 0)
        {
            var value = new TextBlock { Text = Math.Round(opacity * 100) + "%", Style = Token("MasonMonoMuted"), VerticalAlignment = VerticalAlignment.Center, MinWidth = 34 };
            var slider = new Slider { Minimum = 0, Maximum = 100, Value = opacity * 100, IsThumbToolTipEnabled = false, VerticalAlignment = VerticalAlignment.Center };
            if (width > 0) slider.Width = width;
            AutomationProperties.SetName(slider, Words.Opacity);
            slider.ValueChanged += (_, e) =>
            {
                opacity = e.NewValue / 100; value.Text = Math.Round(e.NewValue) + "%";
                foreach (var child in picture.Children) if (child is Image { Tag: "over" } top) top.Opacity = opacity;
            };
            var row = new Grid { ColumnSpacing = 14 };
            foreach (var w in new[] { GridLength.Auto, width > 0 ? GridLength.Auto : new GridLength(1, GridUnitType.Star), GridLength.Auto }) row.ColumnDefinitions.Add(new() { Width = w });
            row.Children.Add(new TextBlock { Text = Words.Opacity, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(slider, 1); row.Children.Add(slider); Grid.SetColumn(value, 2); row.Children.Add(value);
            return row;
        }
        void Render()
        {
            var r = self.Result; if (r == null) return;
            stage.Children.Clear();
            bool side = mode == "side";
            view.RowDefinitions[2].Height = side ? new GridLength(1.3, GridUnitType.Star) : GridLength.Auto;
            bottom.ColumnDefinitions[1].Width = side ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            if (!side) overlayHost.Content = null;
            double W = Math.Max(200, stage.ActualWidth - 32), H = Math.Max(160, stage.ActualHeight - 24 - 22);
            modeHost.Content = Segments([(Words.SideBySide, "side"), (Words.Overlay, "overlay"), (Words.Difference, "difference")], mode, v => { mode = v; Render(); });
            if (mode == "side")
            {
                double scale = Math.Min(1, Math.Min((W - 16) / 2 / r.Width, H / r.Height));
                percent.Text = Math.Round(scale * 100) + "%";
                var pair = new Grid { ColumnSpacing = 16, HorizontalAlignment = HorizontalAlignment.Center };
                pair.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); pair.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                StackPanel Column(string caption, byte[] png) { var s = new StackPanel { Spacing = 6 }; s.Children.Add(new TextBlock { Text = caption, Style = Token("MasonCaptionSecondary") }); s.Children.Add(Picture(png, r, scale)); return s; }
                var a = Column(Words.FrameLabel + " · " + Path.GetFileName(r.Frame), r.FramePng); var b = Column(Words.BuiltLabel + " · " + r.PageLabel, r.BuiltPng);
                pair.Children.Add(a); Grid.SetColumn(b, 1); pair.Children.Add(b);
                stage.Children.Add(pair);
                // Beside the list: the built page over the frame, with its opacity (board H).
                double ow = Math.Max(160, listCard.ActualWidth / 2 - 60), oh = Math.Max(120, listCard.ActualHeight - 120);
                double oscale = Math.Min(1, Math.Min(ow / r.Width, oh / r.Height));
                var over = Picture(r.FramePng, r, oscale, r.BuiltPng, marks: false); over.HorizontalAlignment = HorizontalAlignment.Center;
                var card = new StackPanel { Spacing = 10 };
                var overHead = Row(new TextBlock { Text = Words.Overlay, FontSize = 13.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }, new TextBlock { Text = Words.OverlayNote, Style = Token("MasonCaptionSecondary"), VerticalAlignment = VerticalAlignment.Bottom }); overHead.Spacing = 12;
                card.Children.Add(overHead); card.Children.Add(new Border { Child = over, Padding = new Thickness(0, 2, 0, 2) });
                card.Children.Add(OpacityRow(over));
                overlayHost.Content = new Border { Child = card, Style = Token("MasonCard"), Padding = new Thickness(14, 12, 14, 12), VerticalAlignment = VerticalAlignment.Top };
            }
            else
            {
                double scale = Math.Min(1, Math.Min(W / r.Width, H / r.Height));
                percent.Text = Math.Round(scale * 100) + "%";
                var one = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
                one.Children.Add(new TextBlock { Text = mode == "overlay" ? Words.Overlay + " · " + Words.OverlayNote : Words.Difference, Style = Token("MasonCaptionSecondary") });
                var picture = mode == "overlay" ? Picture(r.FramePng, r, scale, r.BuiltPng) : Picture(r.DifferencePng, r, scale);
                one.Children.Add(picture);
                stage.Children.Add(one);
                if (mode == "overlay")
                {
                    var card = OpacityRow(picture, 140);
                    var floating = Fluent.Float(new Border { Child = card, Style = Token("MasonCard"), Padding = new Thickness(12, 6, 12, 6), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top }, 6);
                    stage.Children.Add(floating);
                }
            }
        }
        void Fill(DesignCompareResult r)
        {
            title.Text = r.Header;
            count.Text = Words.Differences(r.Diffs.Count);
            list.Children.Clear();
            foreach (var d in r.Diffs)
            {
                // Board H: the number, the element in mono with its words, the detail under it, and the kind at the right.
                var line = new Grid { ColumnSpacing = 10, Padding = new Thickness(12, 8, 12, 8) };
                foreach (var w in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) line.ColumnDefinitions.Add(new() { Width = w });
                var badge = NumberBadge(d.Number); badge.VerticalAlignment = VerticalAlignment.Center; line.Children.Add(badge);
                var cut = d.Element.IndexOf(" “", StringComparison.Ordinal);
                var name = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
                name.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = cut > 0 ? d.Element[..cut] : d.Element, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12.5 });
                if (cut > 0) name.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = d.Element[cut..], FontSize = 12.5 });
                var words = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                words.Children.Add(name); words.Children.Add(new TextBlock { Text = d.Detail, Style = Token("MasonCaptionSecondary"), TextTrimming = TextTrimming.CharacterEllipsis });
                Grid.SetColumn(words, 1); line.Children.Add(words);
                var chip = new Border { Style = Token("MasonPill"), VerticalAlignment = VerticalAlignment.Center, Child = new TextBlock { Text = d.Kind, Style = Token("MasonPillText") } };
                Grid.SetColumn(chip, 2); line.Children.Add(chip);
                if (list.Children.Count > 0) list.Children.Add(new Border { Height = 1, Background = ThemeBrush("CardStrokeColorDefaultBrush"), Margin = new Thickness(12, 0, 12, 0) });
                list.Children.Add(line);
            }
            listCard.Visibility = Visibility.Visible;
            fixButton.IsEnabled = r.Diffs.Count > 0;
            hint.Text = Words.CompareHint(r.Width);
            Render();
        }
        fixButton.Click += (_, _) => { if (self.Result is { } r) fix(r); };
        stage.SizeChanged += (_, _) => Render();
        view.KeyDown += (_, e) => { if (e.Key == VirtualKey.Escape) { close(); e.Handled = true; } };
        self = new DesignCompareView
        {
            View = view,
            Show = r => { self.Result = r; Fill(r); },
            Message = (header, text) =>
            {
                self.Result = null; title.Text = header; percent.Text = ""; modeHost.Content = null;
                stage.Children.Clear(); message.Text = text; stage.Children.Add(message);
                listCard.Visibility = Visibility.Collapsed; hint.Text = "";
            }
        };
        return self;
    }

    // ── §4 the design-system review list ────────────────────────────────────────────────────────────────────────
    /// <summary>Board J: each proposed item with a sample and Keep / Drop; Keep all and Done finish the review.</summary>
    FrameworkElement DesignReviewView(DesignProposal proposal, Action back, Action<DesignProposal> changed, Action keepAll, Action done)
    {
        var view = new Grid();
        view.RowDefinitions.Add(new() { Height = GridLength.Auto }); view.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) }); view.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var backButton = new Button { Content = Words.Back, Style = Token("MasonQuietButton"), Height = 28, Padding = new Thickness(8, 0, 8, 0), FontSize = 12.5 };
        backButton.Click += (_, _) => back();
        var title = new TextBlock { Text = Words.ReadFromProject, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        int kept = proposal.Items.Count(i => i.Kept);
        var tally = new TextBlock { Text = Words.KeptOf(kept, proposal.Items.Count), Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center };
        var head = new Grid { ColumnSpacing = 10, Padding = new Thickness(14, 0, 14, 0) };
        foreach (var w in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) head.ColumnDefinitions.Add(new() { Width = w });
        head.Children.Add(backButton); Grid.SetColumn(title, 1); head.Children.Add(title); Grid.SetColumn(tally, 2); head.Children.Add(tally);
        view.Children.Add(new Border { Child = head, Height = 44, Style = Token("MasonCardSection"), BorderThickness = new Thickness(0, 0, 0, 1) });

        var rows = new StackPanel { Spacing = 4, Padding = new Thickness(16, 12, 16, 16), MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Stretch };
        if (proposal.Source.Length > 0) rows.Children.Add(new TextBlock { Text = "From " + proposal.Source, Style = Token("MasonCaptionSecondary"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
        var tokens = proposal.KeptTokens().Concat(proposal.Items.Where(i => i.Token != null).Select(i => (i.Token!, i.Value))).ToArray();
        foreach (var heading in DesignProposal.Groups.Select(g => g.Heading).Distinct())
        {
            var items = proposal.Items.Where(i => DesignProposal.Groups.FirstOrDefault(g => g.Key == i.Group).Heading == heading).ToArray();
            if (items.Length == 0) continue;
            rows.Children.Add(new TextBlock { Text = heading.ToUpperInvariant(), Style = Token("MasonGroupLabel"), Margin = new Thickness(0, 10, 0, 2) });
            foreach (var item in items)
            {
                var line = new Grid { ColumnSpacing = 12, MinHeight = 40, Padding = new Thickness(8, 4, 8, 4) };
                foreach (var w in new[] { new GridLength(56), new GridLength(1, GridUnitType.Star), GridLength.Auto }) line.ColumnDefinitions.Add(new() { Width = w });
                line.Children.Add(ReviewSample(item, tokens));
                var words = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                words.Children.Add(new TextBlock { Text = item.Name, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis });
                words.Children.Add(new TextBlock { Text = item.Detail, Style = Token("MasonMonoMuted"), FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis });
                Grid.SetColumn(words, 1); line.Children.Add(words);
                var choice = Segments([(Words.Keep, "keep"), (Words.Drop, "drop")], item.Kept ? "keep" : "drop", v => { item.Kept = v == "keep"; changed(proposal); });
                Grid.SetColumn(choice, 2); line.Children.Add(choice);
                var surface = new Border { Child = line, Style = Token("MasonInsetCard"), Opacity = item.Kept ? 1 : 0.55 };
                AutomationProperties.SetName(surface, item.Name + ", " + (item.Kept ? Words.Keep : Words.Drop));
                rows.Children.Add(surface);
            }
        }
        var scroll = new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(scroll, 1); view.Children.Add(scroll);
        var note = new TextBlock { Text = Words.ReviewNote, Style = Token("MasonCaptionSecondary"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var all = new Button { Content = Words.KeepAll, Style = Token("MasonToolButton"), Height = 30 }; all.Click += (_, _) => keepAll();
        var finish = new Button { Content = Words.Done, Style = Token("MasonPrimaryButton"), Height = 30 }; finish.Click += (_, _) => done();
        var foot = new Grid { ColumnSpacing = 8, Padding = new Thickness(14, 8, 14, 8) };
        foreach (var w in new[] { new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) foot.ColumnDefinitions.Add(new() { Width = w });
        foot.Children.Add(note); Grid.SetColumn(all, 1); foot.Children.Add(all); Grid.SetColumn(finish, 2); foot.Children.Add(finish);
        var footer = new Border { Child = foot, Style = Token("MasonCardSection"), BorderThickness = new Thickness(0, 1, 0, 0) };
        Grid.SetRow(footer, 2); view.Children.Add(footer);
        return view;
    }

    /// <summary>A small sample for a proposed item: a swatch, "Aa" in the font, a spacing bar, a rounded box, or the
    /// component drawn from the tokens.</summary>
    static FrameworkElement ReviewSample(DesignProposal.Item item, IReadOnlyList<(string Name, string Value)> tokens)
    {
        string Resolve(string value)
        {
            for (int i = 0; i < 4; i++)
            {
                var m = System.Text.RegularExpressions.Regex.Match(value, @"var\((--[\w-]+)");
                if (!m.Success) break;
                var hit = tokens.FirstOrDefault(t => t.Name == m.Groups[1].Value).Value;
                if (hit == null) break; value = hit;
            }
            return value;
        }
        var value = Resolve(item.Value);
        double Px(string v) => double.TryParse(System.Text.RegularExpressions.Regex.Match(v, @"\d*\.?\d+").Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) ? (v.Contains("rem") ? n * 16 : n) : 8;
        FrameworkElement sample = item.Group switch
        {
            "colours" when ParseColour(value) is { } c => new Border { Width = 40, Height = 28, CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(c), BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 0, 0, 0)) },
            "type" => new TextBlock { Text = "Aa", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontFamily = new FontFamily(value.Split(',')[0].Trim().Trim('"', '\'') is { Length: > 0 } f && !char.IsDigit(f[0]) ? f : "Segoe UI") },
            "spacing" => new Border { Width = Math.Clamp(Px(value), 2, 48), Height = 8, CornerRadius = new CornerRadius(2), Background = ThemeBrush("AccentFillColorDefaultBrush") },
            "radius" => new Border { Width = 36, Height = 26, CornerRadius = new CornerRadius(Math.Min(13, Px(value))), BorderThickness = new Thickness(1.5), BorderBrush = ThemeBrush("AccentFillColorDefaultBrush") },
            "shadow" => Fluent.Float(new Border { Width = 34, Height = 24, CornerRadius = new CornerRadius(4), Style = Token("MasonCard") }, 6),
            _ => new Border { CornerRadius = new CornerRadius(6), Background = ThemeBrush("AccentFillColorDefaultBrush"), Padding = new Thickness(8, 3, 8, 3),
                Child = new TextBlock { Text = item.Name.Split(' ')[0], FontSize = 10.5, Foreground = ThemeBrush("TextOnAccentFillColorPrimaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 44 } }
        };
        sample.HorizontalAlignment = HorizontalAlignment.Left; sample.VerticalAlignment = VerticalAlignment.Center;
        return sample;
    }

    /// <summary>Board J's thread card: "Design system to review", "15 items · 14 kept, 1 dropped", Open review.</summary>
    static FrameworkElement DesignReviewCard(DesignProposal proposal, Action open)
    {
        var head = new Grid { ColumnSpacing = 12, Padding = new Thickness(14, 12, 14, 12) };
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var pose = MascotImage(PoseReview, 28, "design system to review"); pose.Height = 28; pose.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(pose);
        var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new TextBlock { Text = Words.SystemToReview, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        words.Children.Add(new TextBlock { Text = Words.ReviewCount(proposal.Items.Count, proposal.Items.Count(i => i.Kept)), Style = Token("MasonCaptionSecondary") });
        Grid.SetColumn(words, 1); head.Children.Add(words);
        var button = new Button { Content = Words.OpenReview, Style = Token("MasonPrimaryButton"), Height = 30, VerticalAlignment = VerticalAlignment.Center };
        button.Click += (_, _) => open();
        Grid.SetColumn(button, 2); head.Children.Add(button);
        var swatches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Padding = new Thickness(14, 8, 14, 10) };
        var tokens = proposal.KeptTokens();
        foreach (var item in proposal.Items.Where(i => i.Group == "colours").Take(8)) { var s = ReviewSample(item, tokens); if (s is Border b) { b.Width = 28; b.Height = 20; } swatches.Children.Add(s); }
        var card = new StackPanel(); card.Children.Add(head);
        if (swatches.Children.Count > 0) card.Children.Add(new Border { Child = swatches, Style = Token("MasonCardSection") });
        var surface = new Border { Child = card, Style = Token("MasonResultCard") };
        AutomationProperties.SetName(surface, Words.SystemToReview + ", " + Words.ReviewCount(proposal.Items.Count, proposal.Items.Count(i => i.Kept)));
        return surface;
    }

    // ── §3 the Properties column ────────────────────────────────────────────────────────────────────────────────
    /// <summary>One selected element as the frame reports it: selector, words, tag and its index among that tag, box,
    /// computed values, the token each value comes from, and the frame's tokens.</summary>
    sealed record DesignSelected(string Selector, string Text, string Tag, int Index, int W, int H, Dictionary<string, string> Values, Dictionary<string, string> From, Dictionary<string, string> Tokens)
    {
        public static DesignSelected? Parse(JsonElement e)
        {
            static Dictionary<string, string> Map(JsonElement o, string name) => o.TryGetProperty(name, out var m) && m.ValueKind == JsonValueKind.Object
                ? m.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString() ?? "") : [];
            string S(string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
            int I(string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? (int)Math.Round(p.GetDouble()) : 0;
            var tag = S("tag");
            return tag.Length == 0 ? null : new(S("selector"), S("text"), tag, I("index"), I("w"), I("h"), Map(e, "values"), Map(e, "from"), Map(e, "tokens"));
        }
    }

    /// <summary>Board I's Properties column for the selected elements: Link to…, then Text, Box and Layout. Each value is
    /// an editable box offering the tokens first when the value comes from one; a changed value shows the old one struck
    /// through and a dot. <paramref name="change"/> gets (property, new value); <paramref name="linkTo"/> a frame.</summary>
    static void RenderProperties(StackPanel rows, string frame, IReadOnlyList<DesignSelected> selected, IReadOnlyList<DesignAdjustment> pending,
        IReadOnlyList<DesignFrame> frames, Action<string, string> change, Action<string> linkTo)
    {
        rows.Children.Clear();
        if (selected.Count == 0)
        {
            rows.Children.Add(new TextBlock { Text = Words.PickAnElement, Style = Token("MasonBodySecondary"), TextWrapping = TextWrapping.Wrap });
            return;
        }
        var first = selected[0];
        var name = selected.Count == 1 ? first.Selector + (first.Text.Length > 0 ? " · “" + first.Text + "”" : "") : selected.Count + " elements · " + string.Join(", ", selected.Take(3).Select(s => s.Selector));
        rows.Children.Add(new TextBlock { Text = name, Style = Token("MasonMono"), FontSize = 12, TextWrapping = TextWrapping.Wrap });
        var link = new DropDownButton { Content = Words.LinkTo, Style = Token("MasonToolButton"), Height = 28, FontSize = 12, Margin = new Thickness(0, 2, 0, 4) };
        var menu = Fluent.Acrylic(new MenuFlyout());
        foreach (var f in frames.Where(f => f.VariantOf == null && !f.Path.Equals(frame, StringComparison.OrdinalIgnoreCase) && !f.Svg))
        { var item = new MenuFlyoutItem { Text = f.Name }; var target = f.Path; item.Click += (_, _) => linkTo(target); menu.Items.Add(item); }
        link.Flyout = menu; link.IsEnabled = selected.Count == 1 && menu.Items.Count > 0;
        AutomationProperties.SetName(link, Words.LinkTo);
        rows.Children.Add(link);
        string? group = null;
        foreach (var (g, label, css) in DesignAdjust.Properties)
        {
            if (g != group) { group = g; rows.Children.Add(new TextBlock { Text = g.ToUpperInvariant(), Style = Token("MasonGroupLabel"), Margin = new Thickness(0, 8, 0, 0) }); }
            var computed = first.Values.GetValueOrDefault(css, "");
            var adjusted = pending.LastOrDefault(a => a.Tag == first.Tag && a.Index == first.Index && a.Property == css);
            var line = new Grid { ColumnSpacing = 8, MinHeight = 30 };
            foreach (var w in new[] { new GridLength(84), new GridLength(1, GridUnitType.Star) }) line.ColumnDefinitions.Add(new() { Width = w });
            var labelRow = Row(new TextBlock { Text = label, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
            labelRow.Spacing = 6;
            labelRow.Children.Insert(0, new Ellipse { Width = 6, Height = 6, Style = Token("MasonDotAccent"), VerticalAlignment = VerticalAlignment.Center, Opacity = adjusted != null ? 1 : 0 });
            line.Children.Add(labelRow);
            // Board I: a value field; an adjusted one has an accent edge and its old value struck through before the new one;
            // tokens are offered first (a ⌄ beside the value) when the value comes from one, and for colours.
            var from = first.From.GetValueOrDefault(css);
            var tokens = new List<string>();
            if (from != null) tokens.Add(from);
            if (from != null || css.Contains("color"))
                tokens.AddRange(first.Tokens.Keys.Where(k => k != from && TokenFits(k, css)).Take(12));
            static string Short(string v) => System.Text.RegularExpressions.Regex.Replace(v.StartsWith("var(", StringComparison.Ordinal) ? v[4..].TrimEnd(')') : v, @"(\d)px\b", "$1");
            var shown = Short(adjusted?.New ?? from ?? computed);
            var box = new TextBox { Text = shown, FontSize = 12, MinWidth = 0, MinHeight = 0, Height = 28, Padding = new Thickness(6, 4, 6, 0), BorderThickness = new Thickness(0), Background = null, VerticalAlignment = VerticalAlignment.Center };
            if (shown.StartsWith("--", StringComparison.Ordinal)) box.FontFamily = new FontFamily("Cascadia Mono, Consolas");
            AutomationProperties.SetName(box, label);
            string committed = shown;
            void Commit(string next)
            {
                next = next.Trim();
                if (next.Length == 0 || next == committed) return;
                committed = next;
                // A bare number (or numbers) for a length is in px, as the field shows it.
                bool unitless = css is "font-weight" or "opacity" or "z-index" or "flex-grow" or "flex-shrink";
                if (!unitless && System.Text.RegularExpressions.Regex.IsMatch(next, @"^-?\d+(\.\d+)?(\s+-?\d+(\.\d+)?)*$")) next = System.Text.RegularExpressions.Regex.Replace(next, @"-?\d+(\.\d+)?", m => m.Value == "0" ? "0" : m.Value + "px");
                change(css, next.StartsWith("--", StringComparison.Ordinal) ? "var(" + next + ")" : next);
            }
            box.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) { Commit(box.Text); e.Handled = true; } };
            box.LostFocus += (_, _) => Commit(box.Text);
            var field = new Grid { ColumnSpacing = 4 };
            field.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); field.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); field.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            if (adjusted != null)
                field.Children.Add(new TextBlock { Text = Short(adjusted.Old), Style = Token("MasonCaptionTertiary"), FontSize = 11.5, TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
            Grid.SetColumn(box, 1); field.Children.Add(box);
            if (tokens.Count > 0)
            {
                var pick = new DropDownButton { Content = "", Style = Token("MasonQuietButton"), Padding = new Thickness(4, 0, 4, 0), Height = 24, VerticalAlignment = VerticalAlignment.Center };
                AutomationProperties.SetName(pick, label + " tokens");
                var tokenMenu = new MenuFlyout();
                foreach (var t in tokens) { var item = new MenuFlyoutItem { Text = t }; var v = t; item.Click += (_, _) => { box.Text = v; Commit(v); }; tokenMenu.Items.Add(item); }
                pick.Flyout = tokenMenu;
                Grid.SetColumn(pick, 2); field.Children.Add(pick);
            }
            var edge = new Border { Child = field, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), Background = ThemeBrush("ControlFillColorDefaultBrush"),
                BorderBrush = adjusted != null ? ThemeBrush("AccentFillColorDefaultBrush") : ThemeBrush("ControlStrokeColorDefaultBrush") };
            Grid.SetColumn(edge, 1); line.Children.Add(edge);
            rows.Children.Add(line);
        }
        rows.Children.Add(new TextBlock { Text = Words.TokensFirst, Style = Token("MasonCaptionTertiary"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
    }

    static bool TokenFits(string token, string css)
    {
        var t = token.ToLowerInvariant();
        bool colour = t.Contains("color") || t.Contains("colour") || t.Contains("bg") || t.Contains("ink") || t.Contains("accent") || t.Contains("brand") || t.Contains("surface");
        if (css.Contains("color")) return colour;
        if (css is "font-family") return t.Contains("font") && !t.Contains("size") && !t.Contains("weight");
        if (css is "font-size") return t.Contains("size") || t.Contains("text-");
        if (css is "border-radius") return t.Contains("radius");
        if (css is "box-shadow") return t.Contains("shadow");
        if (css is "padding" or "margin" or "gap") return t.Contains("space") || t.Contains("gap") || t.Contains("pad");
        return false;
    }

    // ── §3 the adjustment bar above the message box ─────────────────────────────────────────────────────────────
    sealed class DesignAdjustBar
    {
        public required Border View { get; init; }
        public required Action<IReadOnlyList<DesignAdjustment>, bool, bool> Render { get; init; }
    }

    /// <summary>Board I: "3 adjustments · home.html", the note, and Before/After · Undo · Clear · Apply myself · Send to Mason.</summary>
    static DesignAdjustBar BuildAdjustBar(Action beforeAfter, Action undo, Action clear, Action applyMyself, Action send)
    {
        var title = new TextBlock { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var note = new TextBlock { Text = Words.AdjustNote, Style = Token("MasonCaptionTertiary"), TextTrimming = TextTrimming.CharacterEllipsis };
        var words = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center }; words.Children.Add(title); words.Children.Add(note);
        Button Quiet(string label, Action act) { var b = new Button { Content = label, Style = Token("MasonToolButton"), Height = 28, FontSize = 12.5, Padding = new Thickness(9, 0, 9, 0) }; b.Click += (_, _) => act(); AutomationProperties.SetName(b, label); return b; }
        var before = new ToggleButton { Content = Words.BeforeAfter, Style = Token("MasonChipToggle"), Height = 28, FontSize = 12.5, Padding = new Thickness(6, 0, 6, 0) };
        before.Click += (_, _) => beforeAfter();
        var undoButton = Quiet(Words.Undo, undo); var clearButton = Quiet(Words.Clear, clear); var apply = Quiet(Words.ApplyMyself, applyMyself);
        var sendButton = new Button { Content = Words.SendToMason, Style = Token("MasonPrimaryButton"), Height = 28, FontSize = 12.5, Padding = new Thickness(10, 0, 10, 0) }; sendButton.Click += (_, _) => send();
        var buttons = Row(before, undoButton, clearButton, apply, sendButton); buttons.Spacing = 4; buttons.VerticalAlignment = VerticalAlignment.Center;
        var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(12, 8, 10, 8) };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var icon = new FontIcon { Glyph = "", FontSize = 15, Style = Token("MasonGlyphAccent"), VerticalAlignment = VerticalAlignment.Center };
        // Board I: the dot and the title, the note under it, then the buttons on their own row (the composer is narrow).
        _ = icon; grid.ColumnDefinitions.Clear(); grid.Padding = new Thickness(12, 10, 8, 10); grid.RowSpacing = 8;
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto }); grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        words.Children.Clear();
        var head = Row(new Ellipse { Width = 7, Height = 7, Style = Token("MasonDotAccent"), VerticalAlignment = VerticalAlignment.Center }, title); head.Spacing = 8;
        words.Children.Add(head); note.Margin = new Thickness(15, 0, 0, 0); words.Children.Add(note);
        grid.Children.Add(words);
        var buttonRow = new ScrollViewer { Content = buttons, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Auto, VerticalScrollMode = ScrollMode.Disabled };
        Grid.SetRow(buttonRow, 1); grid.Children.Add(buttonRow);
        var view = new Border { Child = grid, Style = Token("MasonCard"), Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(view, "Adjustments");
        return new DesignAdjustBar
        {
            View = view,
            Render = (list, running, showing) =>
            {
                view.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                if (list.Count == 0) return;
                title.Text = Words.Adjustments(list.Count, list[0].Frame);
                before.IsChecked = !showing;
                apply.IsEnabled = sendButton.IsEnabled = !running;
            }
        };
    }

    // ── §1 the issues popover ───────────────────────────────────────────────────────────────────────────────────
    /// <summary>Board G: "2 issues · pricing.html", "From Mason's last look, 3:44 PM", the issues, and the hint.</summary>
    static Flyout IssuesFlyout(DesignCheck check, Action<string> show)
    {
        var content = new StackPanel { Spacing = 6, Width = 320 };
        content.Children.Add(new TextBlock { Text = Words.IssuesOf(check.Issues.Count, Path.GetFileName(check.Frame)), Style = Token("MasonBodyStrong") });
        if (check.At is { } at) content.Children.Add(new TextBlock { Text = Words.FromLastLook(at), Style = Token("MasonCaptionTertiary") });
        foreach (var issue in check.Issues)
        {
            var line = Row(new Ellipse { Width = 6, Height = 6, Fill = ThemeBrush("SystemFillColorCautionBrush"), VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = issue, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, MaxWidth = 280 });
            var button = new Button { Content = line, Style = Token("MasonQuietButton"), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(6, 4, 6, 4) };
            var text = issue; button.Click += (_, _) => show(text);
            content.Children.Add(button);
        }
        content.Children.Add(new TextBlock { Text = Words.IssueHint, Style = Token("MasonCaptionTertiary"), Margin = new Thickness(0, 4, 0, 0) });
        return new Flyout { Content = content, Placement = FlyoutPlacementMode.Bottom };
    }

    // ── §6 Start a design ───────────────────────────────────────────────────────────────────────────────────────
    sealed class DesignStartPanel
    {
        public required Border View { get; init; }
        public required Func<string, string> Request { get; init; }
        public required Action<CodeSession?> Open { get; init; }
        public required Action Close { get; init; }
        /// <summary>Adds a reference (and the page it was captured from), as Capture a page… does.</summary>
        public required Action<string, string?> Reference { get; init; }
        public bool IsOpen => View.Visibility == Visibility.Visible;
    }

    /// <summary>Board L: What, Look (with its note), Design system, References (Attach pictures, Capture a page…) and the
    /// note; the message box is Describe it. Send passes the choices with the request (<see cref="DesignStart"/>).</summary>
    DesignStartPanel BuildStartPanel(Action closed, Action<string> say, Action makeSystem)
    {
        string what = Words.Whats[0], look = Words.Finished; string? system = null;
        var references = new List<string>();
        var capturedFrom = new Dictionary<string, string>();
        CodeSession? owner = null;
        var root = new StackPanel { Spacing = 10, Padding = new Thickness(14, 12, 10, 12) };
        var view = new Border { Child = root, Style = Token("MasonCard"), Visibility = Visibility.Collapsed };
        void Surface() => view.Background = ThemeBrush("SolidBackgroundFillColorQuarternaryBrush");
        view.Loaded += (_, _) => Surface(); view.ActualThemeChanged += (_, _) => Surface();
        AutomationProperties.SetName(view, Words.StartDesign);
        void Render()
        {
            root.Children.Clear();
            var head = new Grid { ColumnSpacing = 10 };
            head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            head.Children.Add(Glyph("", 15));
            var title = new TextBlock { Text = Words.StartDesign, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(title, 1); head.Children.Add(title);
            var close = new Button { Content = new FontIcon { Glyph = "", FontSize = 11 }, Style = Token("MasonQuietButton"), Width = 28, Height = 28, Padding = new Thickness(0) };
            AutomationProperties.SetName(close, "Close"); close.Click += (_, _) => { view.Visibility = Visibility.Collapsed; closed(); };
            Grid.SetColumn(close, 2); head.Children.Add(close);
            root.Children.Add(head);
            FrameworkElement Line(string label, FrameworkElement value)
            {
                var g = new Grid { ColumnSpacing = 12, MinHeight = 30 };
                g.ColumnDefinitions.Add(new() { Width = new GridLength(110) }); g.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                g.Children.Add(new TextBlock { Text = label, Style = Token("MasonCaptionSecondary"), VerticalAlignment = VerticalAlignment.Center });
                Grid.SetColumn(value, 1); value.VerticalAlignment = VerticalAlignment.Center; g.Children.Add(value);
                return g;
            }
            var whats = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var w in Words.Whats)
            {
                // Board L: each choice is an outlined pill; the chosen one is filled with the accent tint.
                // The chip style draws no border, so the outline is a Border around it.
                bool on = w == what;
                var chip = new ToggleButton { Content = w, IsChecked = on, Style = Token("MasonChipToggle"), Height = 26, MinHeight = 26, FontSize = 12.5, CornerRadius = new CornerRadius(13), Padding = new Thickness(11, 0, 11, 0) };
                var v = w; chip.Click += (_, _) => { what = v; Render(); };
                Brush tint = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                if (on && ThemeBrush("AccentFillColorDefaultBrush") is SolidColorBrush accent) tint = new SolidColorBrush(Windows.UI.Color.FromArgb(0x24, accent.Color.R, accent.Color.G, accent.Color.B));
                var pill = new Border { Child = chip, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Background = tint,
                    BorderBrush = on ? ThemeBrush("AccentFillColorDefaultBrush") : new SolidColorBrush(ThemePalette.Line(brushDark == true)) };
                whats.Children.Add(pill);
            }
            root.Children.Add(Line(Words.What, new ScrollViewer { Content = whats, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Auto }));
            var looks = Row(Segments([(Words.Sketch, Words.Sketch), (Words.Finished, Words.Finished)], look, v => { look = v; Render(); }),
                new TextBlock { Text = Words.SketchNote, Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center });
            looks.Spacing = 10;
            root.Children.Add(Line(Words.Look, looks));
            var state = owner == null ? null : DesignState.Load(owner.Workspace, owner);
            var systems = state?.Systems ?? [];
            if (systems.Count == 0)
            {
                var make = CodeLink(Words.MakeOneFirst, (_, _) => makeSystem()); make.Padding = new Thickness(0);
                var none = Row(new TextBlock { Text = Words.NoneYet, FontSize = 13, VerticalAlignment = VerticalAlignment.Center }, make); none.Spacing = 10;
                system = null;
                root.Children.Add(Line(Words.DesignSystemWord, none));
            }
            else
            {
                system ??= state!.System?.Name ?? systems[0].Name;
                var box = new ComboBox { FontSize = 13, MinWidth = 180 };
                foreach (var s in systems) box.Items.Add(s.Name);
                box.Items.Add(Words.NoneYet);
                box.SelectedItem = system;
                box.SelectionChanged += (_, _) => system = box.SelectedItem as string == Words.NoneYet ? null : box.SelectedItem as string;
                AutomationProperties.SetName(box, Words.DesignSystemWord);
                var others = systems.Select(s => s.Name).Where(n => n != system).ToArray();
                var sys = Row(box); sys.Spacing = 10;
                if (others.Length > 0) sys.Children.Add(new TextBlock { Text = Words.AlsoInList(others), Style = Token("MasonCaptionTertiary"), VerticalAlignment = VerticalAlignment.Center });
                root.Children.Add(Line(Words.DesignSystemWord, sys));
            }
            var attach = new Button { Content = Row(Glyph("", 13), new TextBlock { Text = Words.AttachPictures }), Style = Token("MasonToolButton"), Height = 28, FontSize = 12.5 };
            attach.Click += async (_, _) => await AttachPictures();
            var capture = new Button { Content = Row(Glyph("", 13), new TextBlock { Text = Words.CapturePage }), Style = Token("MasonToolButton"), Height = 28, FontSize = 12.5 };
            var url = new TextBox { PlaceholderText = "http://localhost:5173/pricing", Width = 260, FontSize = 13 };
            var go = new Button { Content = "Capture", Style = Token("MasonPrimaryButton"), Height = 30 };
            var captureBody = Row(url, go); captureBody.Spacing = 6;
            var captureFlyout = new Flyout { Content = captureBody, Placement = FlyoutPlacementMode.Bottom };
            capture.Flyout = captureFlyout;
            go.Click += async (_, _) =>
            {
                if (owner == null || url.Text.Trim().Length == 0) return;
                captureFlyout.Hide(); say(Words.CapturePage);
                try { var path = await CodeDesignRender.CapturePage(owner.Workspace, url.Text.Trim(), CancellationToken.None); references.Add(path); capturedFrom[path] = url.Text.Trim(); say(Words.Captured(url.Text.Trim())); Render(); }
                catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Playwright.PlaywrightException or TimeoutException) { say(e.Message); }
            };
            var refs = Row(attach, capture); refs.Spacing = 6;
            root.Children.Add(Line(Words.References, new ScrollViewer { Content = refs, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Auto }));
            // Board L: each reference as a small card: its picture, name, folder (and the page it was captured from), ×.
            var cards = new StackPanel { Spacing = 6 };
            foreach (var r in references.ToArray())
            {
                var card = new Grid { ColumnSpacing = 10, Padding = new Thickness(4, 4, 6, 4) };
                var frame = new Border { Child = card, BorderBrush = ThemeBrush("CardStrokeColorDefaultBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), HorizontalAlignment = HorizontalAlignment.Left };
                card.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); card.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); card.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                var picture = new Image { Width = 52, Height = 32, Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill };
                try { if (owner != null && File.Exists(Path.Combine(owner.Workspace, r)) && System.Text.RegularExpressions.Regex.IsMatch(r, @"\.(png|jpe?g|gif|webp)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) picture.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(Path.GetFullPath(Path.Combine(owner.Workspace, r)))); }
                catch (Exception e) when (e is IOException or UriFormatException or ArgumentException) { }
                card.Children.Add(new Border { Child = picture, BorderBrush = ThemeBrush("CardStrokeColorDefaultBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(2) });
                var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                words.Children.Add(new TextBlock { Text = Path.GetFileName(r), FontSize = 12.5 });
                var where = r.Contains('/') ? r[..(r.LastIndexOf('/') + 1)] : "";
                words.Children.Add(new TextBlock { Text = capturedFrom.TryGetValue(r, out var from) ? Words.Captured(System.Text.RegularExpressions.Regex.Replace(from, "^[a-z]+://", "")) : where, Style = Token("MasonCaptionTertiary") });
                Grid.SetColumn(words, 1); card.Children.Add(words);
                var remove = new Button { Content = new FontIcon { Glyph = "", FontSize = 9 }, Style = Token("MasonQuietButton"), Width = 22, Height = 22, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
                AutomationProperties.SetName(remove, "Remove " + Path.GetFileName(r)); var path = r; remove.Click += (_, _) => { references.Remove(path); Render(); };
                Grid.SetColumn(remove, 2); card.Children.Add(remove);
                cards.Children.Add(frame);
            }
            if (references.Count > 0) root.Children.Add(Line("", cards));
            root.Children.Add(new TextBlock { Text = Words.StartNote, Style = Token("MasonCaptionTertiary"), TextWrapping = TextWrapping.Wrap });
        }
        async Task AttachPictures()
        {
            if (owner == null) return;
            try
            {
                var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(AppWindow.Id);
                foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".pdf" }) picker.FileTypeFilter.Add(ext);
                var files = await picker.PickMultipleFilesAsync();
                if (files == null) return;
                var assets = Path.Combine(owner.Workspace, CodeDesign.Folder, "assets");
                Directory.CreateDirectory(assets);
                foreach (var f in files)
                {
                    var full = Path.GetFullPath(f.Path);
                    // A picture inside the project is referenced where it is; one from outside is copied to design/assets/.
                    var root = Path.GetFullPath(owner.Workspace).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    string relative;
                    if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) relative = full[root.Length..].Replace('\\', '/');
                    else
                    {
                        var name = CodeDesign.FreeName(assets, Path.GetFileNameWithoutExtension(full), Path.GetExtension(full));
                        File.Copy(full, Path.Combine(assets, name));
                        relative = CodeDesign.Folder + "/assets/" + name;
                    }
                    if (!references.Contains(relative)) references.Add(relative);
                }
                Render();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException) { say(e.Message); }
        }
        return new DesignStartPanel
        {
            View = view,
            Request = describe => new DesignStart(what, look, system, references.ToArray(), describe).Request(),
            Open = session => { owner = session; what = Words.Whats[0]; look = Words.Finished; system = null; references.Clear(); capturedFrom.Clear(); Render(); view.Visibility = Visibility.Visible; },
            Close = () => { view.Visibility = Visibility.Collapsed; references.Clear(); capturedFrom.Clear(); },
            Reference = (path, from) => { if (!references.Contains(path)) references.Add(path); if (from != null) capturedFrom[path] = from; Render(); }
        };
    }

    // ── §5 the version bar ──────────────────────────────────────────────────────────────────────────────────────
    /// <summary>Board K: "Mason · 3:42 PM · Design the home page", Before/After, Name this version and Restore.</summary>
    static FrameworkElement VersionBar(DesignVersion version, bool showingNow, Action beforeAfter, Action<string?> name, Action restore)
    {
        var who = new TextBlock { Text = Words.VersionWhen(version) + (version.Request.Length > 0 ? " · " + version.Request : ""), FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var named = new TextBlock { Text = version.Name ?? "", Style = Token("MasonAccentText"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Visibility = version.Name is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed };
        var before = new ToggleButton { Content = Words.BeforeAfter, IsChecked = showingNow, Style = Token("MasonChipToggle"), Height = 28, FontSize = 12.5 };
        before.Click += (_, _) => beforeAfter();
        var nameButton = new Button { Content = Words.NameThisVersion, Style = Token("MasonToolButton"), Height = 28, FontSize = 12.5 };
        var box = new TextBox { Text = version.Name ?? "", Width = 220, MaxLength = 80, PlaceholderText = Words.NameThisVersion };
        var save = new Button { Content = "Save", Style = Token("MasonPrimaryButton"), Height = 30 };
        var body = Row(box, save); body.Spacing = 6;
        var flyout = new Flyout { Content = body, Placement = FlyoutPlacementMode.Bottom };
        save.Click += (_, _) => { flyout.Hide(); name(box.Text.Trim().Length == 0 ? null : box.Text.Trim()); };
        box.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) { e.Handled = true; flyout.Hide(); name(box.Text.Trim().Length == 0 ? null : box.Text.Trim()); } };
        flyout.Opened += (_, _) => box.Focus(FocusState.Programmatic);
        nameButton.Flyout = flyout;
        var restoreButton = new Button { Content = Words.Restore, Style = Token("MasonPrimaryButton"), Height = 28, FontSize = 12.5 };
        restoreButton.Click += (_, _) => restore();
        // Board K: no band; the line sits over the frame, as wide as the frame is shown (the host sets its side margins).
        var grid = new Grid { ColumnSpacing = 8, Padding = new Thickness(0, 14, 0, 4) };
        foreach (var w in new[] { new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto }) grid.ColumnDefinitions.Add(new() { Width = w });
        var left = Row(who, named); left.Spacing = 10; left.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(left);
        before.MinHeight = 26; before.Height = 26; before.Padding = new Thickness(10, 0, 10, 0);
        var beforeEdge = new Border { Child = before, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), BorderBrush = ThemeBrush("ControlStrokeColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(beforeEdge, 1); grid.Children.Add(beforeEdge); Grid.SetColumn(nameButton, 2); grid.Children.Add(nameButton); Grid.SetColumn(restoreButton, 3); grid.Children.Add(restoreButton);
        return grid;
    }

    // ── §7 the Draw tools ───────────────────────────────────────────────────────────────────────────────────────
    /// <summary>Board M: pen, arrow, box and eraser, the colour (Mason's accent), Clear, and the note.</summary>
    static FrameworkElement DrawTools(string tool, Action<string> pick, Action clear)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var bar = new Border { Child = tools, Style = Token("MasonCard"), Padding = new Thickness(4), CornerRadius = new CornerRadius(6) };
        row.Children.Add(bar);
        foreach (var (value, glyph, label) in new[] { ("pen", "", "Pen"), ("arrow", "", "Arrow"), ("box", "", "Box"), ("eraser", "", "Eraser") })
        {
            bool on = tool == value;
            var b = new Button { Content = new FontIcon { Glyph = glyph, FontSize = 14 }, Style = Token(on ? "MasonSegmentSelected" : "MasonQuietButton"), Width = 32, Height = 28, Padding = new Thickness(0) };
            AutomationProperties.SetName(b, label + (on ? ", selected" : "")); ToolTipService.SetToolTip(b, label);
            var v = value; b.Click += (_, _) => pick(v);
            tools.Children.Add(b);
        }
        var light = ThemePalette.Tokens(false).Accent;
        tools.Children.Add(new Ellipse { Width = 14, Height = 14, Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)(light >> 16), (byte)(light >> 8), (byte)light)), Margin = new Thickness(8, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        var clearButton = new Button { Content = Words.Clear, Style = Token("MasonQuietButton"), Height = 28, FontSize = 12.5, Padding = new Thickness(8, 0, 8, 0) };
        clearButton.Click += (_, _) => clear();
        tools.Children.Add(new Border { Width = 1, Height = 18, Background = ThemeBrush("CardStrokeColorDefaultBrush"), Margin = new Thickness(2, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center });
        tools.Children.Add(clearButton);
        var note = new TextBlock { Text = Words.PenNote, Style = Token("MasonCaptionSecondary"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(40, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        if (tool != "pen") note.Text = char.ToUpperInvariant(tool[0]) + tool[1..] + Words.PenNote[3..];
        row.Children.Add(note);
        return row;
    }
}
