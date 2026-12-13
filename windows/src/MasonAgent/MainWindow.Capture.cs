using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace Mason;

/// <summary>
/// Design review captures. With MASON_UI_CAPTURE set to a folder, Mason renders each page and Models section in
/// light and dark to PNG files there and then exits. Use with MASON_DATA_HOME pointing at a throwaway profile.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>Further screens (settings pages, dialogs) register themselves here for review captures.</summary>
    readonly List<(string Name, Action Open)> extraCaptures = [];
    // The Appearance flyout, captured on its own because popups are not part of the window's render.
    Microsoft.UI.Xaml.Controls.Button? appearanceButton; FrameworkElement? appearancePanel;
    /// <summary>A flyout a capture opened (its content panel), drawn on its own like the appearance flyout.</summary>
    (FrameworkElement Panel, Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase Flyout)? captureFlyout;
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr window);

    internal async Task CaptureForReview(string folder)
    {
        Directory.CreateDirectory(folder);
        // RenderTargetBitmap cannot draw the Mica backdrop; stand in the theme's solid base colour, which Mica approximates.
        var backdrop = (Microsoft.UI.Xaml.Controls.Border)Microsoft.UI.Xaml.Markup.XamlReader.Load("<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='{ThemeResource SolidBackgroundFillColorBaseBrush}'/>");
        Microsoft.UI.Xaml.Controls.Grid.SetRowSpan(backdrop, Math.Max(1, root.RowDefinitions.Count)); root.Children.Insert(0, backdrop);
        // Lay out at 1600×1000 effective pixels whatever the display scaling, so captures match the published screenshots;
        // MASON_UI_CAPTURE_SIZE ("1440x900") draws them at a mockup's size instead.
        var size = (Environment.GetEnvironmentVariable("MASON_UI_CAPTURE_SIZE") ?? "").Split('x') is [var across, var down] && int.TryParse(across, out var w) && int.TryParse(down, out var h) ? (W: w, H: h) : (W: 1600, H: 1000);
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d;
        AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(size.W * scale), (int)Math.Round(size.H * scale)));
        await Task.Delay(1500);
        var shots = new List<(string Name, Action Go)>
        {
            ("code", () => Navigate("Code")),
            ("chat", () => Navigate("Chat")),
            ("web-search", OpenSearchSettings),
        };
        foreach (var (name, open) in extraCaptures) shots.Add((name, open));
        // MASON_UI_CAPTURE_ONLY ("code-session,code-changes") captures just those screens. Some captures change the session
        // (a new empty session, an opened settings tab), so the README and site shots are taken on their own.
        if (Environment.GetEnvironmentVariable("MASON_UI_CAPTURE_ONLY") is { Length: > 0 } only)
        {
            var wanted = only.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            shots = shots.Where(s => wanted.Contains(s.Name)).ToList();
        }
        // MASON_UI_CAPTURE_FAMILIES ("all" or a comma list such as "kiln,retro-neon") also captures each theme family;
        // without it only the current family is captured, under the original file names.
        var familyList = Environment.GetEnvironmentVariable("MASON_UI_CAPTURE_FAMILIES");
        var families = string.IsNullOrWhiteSpace(familyList) ? [ThemePalette.Current]
            : familyList.Trim().Equals("all", StringComparison.OrdinalIgnoreCase) ? Mason.Code.ThemeFamilies.All.ToList()
            : familyList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Mason.Code.ThemeFamilies.Find).Distinct().ToList();
        bool named = !string.IsNullOrWhiteSpace(familyList);
        foreach (var family in families)
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            if (family != ThemePalette.Current) ApplyThemeFamily(family);
            root.RequestedTheme = theme; brushDark = theme == ElementTheme.Dark;
            // Settings opens in the centre now, so it is captured as a page.
            var settingsShot = Environment.GetEnvironmentVariable("MASON_UI_CAPTURE_ONLY") is { Length: > 0 } listed && !listed.Contains("settings", StringComparison.OrdinalIgnoreCase)
                ? shots : shots.Append(("settings", () => Navigate("Settings")));
            foreach (var (name, go) in settingsShot)
            {
                // A chip or update-card preview belongs to its own capture; the screens after it show the real state.
                if (!name.StartsWith("chip-") && chipPreview != null) { chipPreview = null; titleModelShown = ""; UpdateTitleModel(); }
                if (!name.StartsWith("update-") && updatePreview) { updatePreview = false; updateStage = UpdateStage.None; ShowUpdateNotice(); }
                captureFlyout = null;
                try { go(); } catch (Exception error) { File.WriteAllText(Path.Combine(folder, name + "-error.txt"), error.ToString()); continue; }
                // The Design canvas loads its frames (and Compare renders its pictures) before the shot.
                await Task.Delay(name == "design-compare" ? 9000 : name.StartsWith("design-") ? 2500 : 900);
                var bitmap = new RenderTargetBitmap();
                // A popup is not part of the window's render: the appearance flyout, or one a capture opened, is drawn alone.
                var popup = name == "appearance" && appearancePanel != null ? (appearancePanel, appearanceButton?.Flyout) : captureFlyout is { } opened ? (opened.Panel, opened.Flyout) : ((FrameworkElement?)null, (Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase?)null);
                bool flyout = popup.Item1 != null;
                // The flyout's acrylic is not part of a render, so the panel stands on the flyout's fallback colour.
                if (flyout && popup.Item1 is Microsoft.UI.Xaml.Controls.Panel surface)
                    surface.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(theme == ElementTheme.Dark ? ThemePalette.Card(true) : Microsoft.UI.Colors.White);
                await bitmap.RenderAsync(flyout ? popup.Item1 : root);
                if (flyout && popup.Item1 is Microsoft.UI.Xaml.Controls.Panel shown) shown.ClearValue(Microsoft.UI.Xaml.Controls.Panel.BackgroundProperty);
                if (flyout) popup.Item2?.Hide();
                var pixels = await bitmap.GetPixelsAsync();
                var bytes = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(pixels);
                // A web view is not part of a render either: the Design canvas is drawn in from its own picture.
                if (!flyout && captureWebView != null && await captureWebView() is { } web) await Overlay(bytes, bitmap.PixelWidth, bitmap.PixelHeight, web.View, web.Png);
                if (!flyout) foreach (var thumb in await ThumbPictures()) await Overlay(bytes, bitmap.PixelWidth, bitmap.PixelHeight, thumb.View, thumb.Png);
                // An open menu is drawn over the window where it opened, then closed.
                if (!flyout) foreach (var open in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)) { if (open.Child is FrameworkElement menu) await OverlayMenu(bytes, bitmap.PixelWidth, bitmap.PixelHeight, menu, theme == ElementTheme.Dark); open.IsOpen = false; }
                if (!flyout && captureFloating?.Invoke() is { } floating) await OverlayElement(bytes, bitmap.PixelWidth, bitmap.PixelHeight, floating);
                var path = Path.Combine(folder, named ? $"{name}-{family.Slug}-{theme.ToString().ToLowerInvariant()}.png" : $"{name}-{theme.ToString().ToLowerInvariant()}.png");
                using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, bytes);
                await encoder.FlushAsync();
                stream.Seek(0);
                using var file = File.Create(path);
                await stream.AsStreamForRead().CopyToAsync(file);
            }
        }
        Application.Current.Exit();
    }

    /// <summary>The Design canvas's picture, for captures (set by the session page).</summary>
    Func<Task<(FrameworkElement View, byte[] Png)?>>? captureWebView;

    /// <summary>The Design tab's floating controls, for captures (set by the session page).</summary>
    Func<FrameworkElement?>? captureFloating;

    /// <summary>Draws an open menu: its surface (the presenter itself has no render of its own), then what is in it.</summary>
    async Task OverlayMenu(byte[] target, int width, int height, FrameworkElement presenter, bool dark)
    {
        if (presenter.ActualWidth <= 0) return;
        double k = width / root.ActualWidth; var at = presenter.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point(0, 0));
        double x0 = at.X * k, y0 = at.Y * k, w = presenter.ActualWidth * k, h = presenter.ActualHeight * k, r = 12 * k;
        Windows.UI.Color card = ThemePalette.Card(dark), line = InkColor(Ink.Line, dark);
        for (int y = (int)y0; y < Math.Min(height, y0 + h); y++)
            for (int x = (int)x0; x < Math.Min(width, x0 + w); x++)
            {
                double dx = Math.Max(0, Math.Max(x0 + r - x, x - (x0 + w - 1 - r))), dy = Math.Max(0, Math.Max(y0 + r - y, y - (y0 + h - 1 - r))), far = Math.Sqrt(dx * dx + dy * dy);
                if (x < 0 || y < 0 || far > r) continue;
                var colour = far > r - 1.5 || x - x0 < 1.5 || x0 + w - 1 - x < 1.5 || y - y0 < 1.5 || y0 + h - 1 - y < 1.5 ? line : card;
                int t = (y * width + x) * 4; target[t] = colour.B; target[t + 1] = colour.G; target[t + 2] = colour.R; target[t + 3] = 255;
            }
        for (DependencyObject? part = presenter; part is FrameworkElement element; part = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(part) > 0 ? Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(part, 0) : null)
            if (await OverlayElement(target, width, height, element)) return;
    }

    /// <summary>Draws a XAML element that floats over a web view on top of the web view's picture. Returns whether it had one.</summary>
    async Task<bool> OverlayElement(byte[] target, int width, int height, FrameworkElement element)
    {
        if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.XamlRoot == null) return false;
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0) return false;
        var pixels = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(await bitmap.GetPixelsAsync());
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
        var png = new byte[stream.Size]; stream.Seek(0);
        using (var reader = new Windows.Storage.Streams.DataReader(stream)) { await reader.LoadAsync((uint)stream.Size); reader.ReadBytes(png); reader.DetachStream(); }
        await Overlay(target, width, height, element, png); return true;
    }

    /// <summary>Draws a web view's own picture over its place in a window render (premultiplied BGRA, source over).</summary>
    async Task Overlay(byte[] target, int width, int height, FrameworkElement view, byte[] png)
    {
        if (view.ActualWidth <= 0 || root.ActualWidth <= 0) return;
        double k = width / root.ActualWidth;
        var at = view.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point(0, 0));
        int x0 = (int)Math.Round(at.X * k), y0 = (int)Math.Round(at.Y * k), w = (int)Math.Round(view.ActualWidth * k), h = (int)Math.Round(view.ActualHeight * k);
        if (w <= 0 || h <= 0) return;
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(png)); stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, new BitmapTransform { ScaledWidth = (uint)w, ScaledHeight = (uint)h, InterpolationMode = BitmapInterpolationMode.Fant }, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        var source = data.DetachPixelData();
        for (int y = 0; y < h; y++)
        {
            int ty = y0 + y; if (ty < 0 || ty >= height) continue;
            for (int x = 0; x < w; x++)
            {
                int tx = x0 + x; if (tx < 0 || tx >= width) continue;
                int s = (y * w + x) * 4, t = (ty * width + tx) * 4;
                int a = source[s + 3];
                for (int c = 0; c < 4; c++) target[t + c] = (byte)Math.Min(255, source[s + c] + target[t + c] * (255 - a) / 255);
            }
        }
    }
}
