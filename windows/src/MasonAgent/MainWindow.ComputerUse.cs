using System.Runtime.InteropServices;
using Mason.Code;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Mason;

/// <summary>
/// Computer use in the app (docs/design/computer-use.md §7): Settings › Computer use (board B), the one-app ask card
/// (board A), the strip "Mason is using Paint · Esc to stop" while Mason works (board C), and the step lines under
/// "Used Paint · n steps".
/// </summary>
public sealed partial class MainWindow
{
    FrameworkElement? computerSection;
    Action? refreshComputerSection;
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    const uint ExcludeFromCapture = 0x11, NoAffinity = 0;

    // ── Board B: Settings › Computer use ─────────────────────────────────────────────────────────────────────

    void OpenComputerSettings()
    {
        Navigate("Settings");
        refreshComputerSection?.Invoke();
        DispatcherQueue.TryEnqueue(() => computerSection?.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = !preferences.ReducedMotion }));
    }

    // ── The app's own icon ───────────────────────────────────────────────────────────────────────────────────
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHDefExtractIconW(string file, int index, uint flags, out IntPtr large, out IntPtr small, uint size);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SHGetFileInfoW(string path, uint attributes, ref ShellFileInfo info, uint size, uint flags);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct ShellFileInfo { public IntPtr Icon; public int Index; public uint Attributes; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string Type; }
    [DllImport("user32.dll")] static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int width, int height, uint step, IntPtr brush, uint flags);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr item);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapHeader header, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [StructLayout(LayoutKind.Sequential)] struct BitmapHeader { public int Size, Width, Height; public short Planes, BitCount; public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant; }
    static readonly Dictionary<string, byte[]?> iconPixels = new(StringComparer.OrdinalIgnoreCase);
    const int IconSize = 64;

    /// <summary>The program's own icon at 64 px (premultiplied BGRA), or null when it has none. App ids are the
    /// program's path, so the icon comes from the file, as File Explorer shows it.</summary>
    static byte[]? IconPixels(string path)
    {
        if (iconPixels.TryGetValue(path, out var known)) return known;
        byte[]? pixels = null;
        IntPtr icon = IntPtr.Zero;
        if (path.Length > 3 && File.Exists(path))
        {
            if (SHDefExtractIconW(path, 0, 0, out var large, out var small, IconSize) == 0) { icon = large; if (small != IntPtr.Zero) DestroyIcon(small); }
            // A Store app (an alias in WindowsApps, or a packaged program) has no icon resource; the shell still knows its icon.
            if (icon == IntPtr.Zero)
            {
                var info = new ShellFileInfo();
                if (SHGetFileInfoW(path, 0, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), 0x100) != IntPtr.Zero) icon = info.Icon;
            }
        }
        if (icon != IntPtr.Zero)
        {
            var dc = CreateCompatibleDC(IntPtr.Zero);
            var header = new BitmapHeader { Size = Marshal.SizeOf<BitmapHeader>(), Width = IconSize, Height = -IconSize, Planes = 1, BitCount = 32 };
            var bitmap = CreateDIBSection(dc, ref header, 0, out var bits, IntPtr.Zero, 0);
            try
            {
                if (bitmap != IntPtr.Zero)
                {
                    var old = SelectObject(dc, bitmap);
                    if (DrawIconEx(dc, 0, 0, icon, IconSize, IconSize, 0, IntPtr.Zero, 3))
                    {
                        pixels = new byte[IconSize * IconSize * 4];
                        Marshal.Copy(bits, pixels, 0, pixels.Length);
                        // An icon without an alpha channel draws fully transparent: give its drawn pixels full alpha.
                        bool anyAlpha = false; for (int i = 3; i < pixels.Length; i += 4) if (pixels[i] != 0) { anyAlpha = true; break; }
                        if (!anyAlpha) for (int i = 0; i < pixels.Length; i += 4) if (pixels[i] != 0 || pixels[i + 1] != 0 || pixels[i + 2] != 0) pixels[i + 3] = 255;
                        bool drawn = false; for (int i = 3; i < pixels.Length; i += 4) if (pixels[i] != 0) { drawn = true; break; }
                        if (!drawn) pixels = null;
                    }
                    SelectObject(dc, old);
                }
            }
            finally { if (bitmap != IntPtr.Zero) DeleteObject(bitmap); DeleteDC(dc); DestroyIcon(icon); }
        }
        iconPixels[path] = pixels;
        return pixels;
    }

    /// <summary>The app's icon, or a rounded square with its first letter when the program has none (or is gone).</summary>
    static FrameworkElement AppMark(string name, double size, string? path = null)
    {
        if (path != null && IconPixels(path) is { } pixels)
        {
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(IconSize, IconSize);
            using (var stream = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsStream(bitmap.PixelBuffer)) stream.Write(pixels, 0, pixels.Length);
            bitmap.Invalidate();
            var image = new Image { Source = bitmap, Width = size, Height = size, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAccessibilityView(image, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            return image;
        }
        var letter = new TextBlock { Text = name.Length > 0 ? char.ToUpperInvariant(name[0]).ToString() : "?", FontSize = size * 0.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Resource("TextOnAccentFillColorPrimaryBrush") };
        return new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size / 4), Background = Resource("AccentFillColorDefaultBrush"), Child = letter, VerticalAlignment = VerticalAlignment.Center };
    }

    FrameworkElement ComputerUseSettings()
    {
        string root = codeStore?.SettingsRoot ?? Store.Root;
        var panel = new StackPanel { Spacing = 6, MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 16, 0, 0) };
        AutomationProperties.SetName(panel, CodeComputerText.Title);
        computerSection = panel;
        var box = new StackPanel();
        panel.Children.Add(new TextBlock { Text = CodeComputerText.Title, Style = Token("MasonBodyStrong") });
        panel.Children.Add(new Border { Child = box, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Background = Resource("CardBackgroundFillColorDefaultBrush"), Padding = new Thickness(18, 14, 18, 14), Margin = new Thickness(0, 4, 0, 0) });
        var note = Muted(CodeComputerText.WindowsNote, 12); note.TextWrapping = TextWrapping.Wrap; note.Margin = new Thickness(0, 4, 0, 0);
        panel.Children.Add(note);

        void Save(Action save) { try { save(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _ = Notice("The setting could not be saved", e.Message); } Render(); }
        static FrameworkElement Line() => new Border { Height = 1, Background = Resource("DividerStrokeColorDefaultBrush"), Margin = new Thickness(0, 12, 0, 12) };
        FrameworkElement SwitchRow(string title, string detail, bool on, bool strong, Action<bool> changed)
        {
            var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            words.Children.Add(new TextBlock { Text = title, Style = Token(strong ? "MasonBodyStrong" : "MasonBody"), TextWrapping = TextWrapping.Wrap });
            var small = Muted(detail, 12); small.TextWrapping = TextWrapping.Wrap; words.Children.Add(small);
            var toggle = new ToggleSwitch { IsOn = on, OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(toggle, title);
            toggle.Toggled += (_, _) => changed(toggle.IsOn);
            var grid = new Grid { ColumnSpacing = 14 };
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            grid.Children.Add(words); Grid.SetColumn(toggle, 1); grid.Children.Add(toggle);
            return grid;
        }
        FrameworkElement AppList(string heading, string? detail, IReadOnlyList<CodeComputerApp> apps)
        {
            var list = new StackPanel { Spacing = 8 };
            list.Children.Add(new TextBlock { Text = heading, Style = Token("MasonBodyStrong") });
            if (detail != null) list.Children.Add(Muted(detail, 12));
            if (apps.Count == 0) list.Children.Add(Muted(CodeComputerText.NoApps, 12));
            foreach (var app in apps)
            {
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                var name = new TextBlock { Text = app.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                var target = app;
                var remove = Button(CodeComputerText.Remove, (_, _) => Save(() => CodeComputerSettings.Forget(root, target.Id)));
                AutomationProperties.SetName(remove, CodeComputerText.Remove + " " + app.Name);
                row.Children.Add(AppMark(app.Name, 20, app.Id)); Grid.SetColumn(name, 1); row.Children.Add(name); Grid.SetColumn(remove, 2); row.Children.Add(remove);
                list.Children.Add(row);
            }
            return list;
        }
        void Render()
        {
            box.Children.Clear();
            if (CodeComputerSettings.Problem(root) is { } problem) { box.Children.Add(UnreadSettings(problem)); return; }
            var saved = CodeComputerSettings.Load(root);
            box.Children.Add(SwitchRow(CodeComputerText.Switch, CodeComputerText.SwitchDetail, saved.Enabled, true, on => Save(() => CodeComputerSettings.SetEnabled(root, on))));
            box.Children.Add(Line());
            box.Children.Add(AppList(CodeComputerText.AlwaysAllowedHeading, null, saved.AlwaysAllowed));
            box.Children.Add(Line());
            box.Children.Add(AppList(CodeComputerText.DeniedHeading, CodeComputerText.DeniedDetail, saved.Denied));
            box.Children.Add(Line());
            box.Children.Add(SwitchRow(CodeComputerText.ShowHidden, CodeComputerText.ShowHiddenDetail, saved.ShowHiddenAppsAfter, false, on => Save(() => CodeComputerSettings.SetShowHiddenAppsAfter(root, on))));
        }
        refreshComputerSection = Render;
        Render();
        return panel;
    }

    // ── Board A: Let Mason use Paint? ────────────────────────────────────────────────────────────────────────

    /// <summary>One app per card: the title, the model's reason, the app's limit and any warning (amber), then
    /// Allow for this session (accented) · Always allow · Deny. <paramref name="choose"/> gets the index picked.</summary>
    static Border ComputerAskCard(CodeApproval request, Action<int> choose)
    {
        string title = CodeApprovalChoices.Title(request) ?? request.Description;
        string app = title.StartsWith("Let Mason use ", StringComparison.Ordinal) ? title[14..].TrimEnd('?') : title;
        var heading = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        heading.Children.Add(new TextBlock { Text = title, Style = Token("MasonBodyStrong"), TextWrapping = TextWrapping.Wrap });
        var reason = Muted(request.Detail, 12); reason.TextWrapping = TextWrapping.Wrap; heading.Children.Add(reason);
        var head = Row(AppMark(app, 32, request.Subject), heading); head.Spacing = 12;
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(head);
        if (request.Limit is { Length: > 0 } limit) body.Children.Add(new TextBlock { Text = limit, Style = Token("MasonBody"), TextWrapping = TextWrapping.Wrap });
        if (request.Warning is { Length: > 0 } warning) body.Children.Add(new TextBlock { Text = warning, Style = Token("MasonBody"), Foreground = Resource("SystemFillColorCautionBrush"), TextWrapping = TextWrapping.Wrap });
        var choices = CodeApprovalChoices.Of(request);
        var buttons = Row();
        for (int i = 0; i < choices.Length; i++)
        {
            int index = i;
            var button = Button(choices[i], (_, _) => choose(index), i == 0);
            AutomationProperties.SetName(button, choices[i] + " " + app);
            buttons.Children.Add(button);
        }
        body.Children.Add(buttons);
        var card = ChatSurface(body, new Thickness(18, 16, 18, 16));
        card.MaxWidth = 720; card.HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(card, title);
        return card;
    }

    // ── Board C: the strip ───────────────────────────────────────────────────────────────────────────────────

    Window? computerStrip; TextBlock? computerStripText; Guid computerStripSession;

    /// <summary>The pill: a dot, "Mason is using Paint" and an "Esc to stop" button. Its colours are theme resources,
    /// so it follows the theme of whatever holds it (the strip window takes Mason's current light or dark).</summary>
    static Border ComputerStripContent(string app, Action stop, out TextBlock text)
    {
        const string Xaml = """
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" Padding="12,4,5,4" CornerRadius="16" BorderThickness="1"
                    BorderBrush="{ThemeResource AccentFillColorDefaultBrush}" Background="{ThemeResource SolidBackgroundFillColorTertiaryBrush}"
                    HorizontalAlignment="Center" VerticalAlignment="Center">
              <StackPanel Orientation="Horizontal" Spacing="8" VerticalAlignment="Center">
                <Ellipse Width="8" Height="8" Fill="{ThemeResource AccentFillColorDefaultBrush}" VerticalAlignment="Center"/>
                <TextBlock FontSize="12.5" Foreground="{ThemeResource TextFillColorPrimaryBrush}" VerticalAlignment="Center" TextTrimming="CharacterEllipsis" MaxWidth="220"/>
                <Button FontSize="11.5" Padding="10,2,10,3" CornerRadius="11" MinHeight="0" BorderThickness="0" VerticalAlignment="Center"
                        Foreground="{ThemeResource TextFillColorPrimaryBrush}" Background="{ThemeResource ControlFillColorDefaultBrush}"/>
              </StackPanel>
            </Border>
            """;
        var pill = (Border)Microsoft.UI.Xaml.Markup.XamlReader.Load(Xaml);
        var row = (StackPanel)pill.Child;
        text = (TextBlock)row.Children[1]; text.Text = CodeComputerText.Strip(app);
        var button = (Button)row.Children[2]; button.Content = CodeComputerText.StripStop;
        button.Click += (_, _) => stop();
        AutomationProperties.SetName(button, "Stop Mason");
        return pill;
    }

    /// <summary>Shows or hides the strip, and keeps Mason's own windows out of screenshots while it works (§4.5).</summary>
    void ShowComputerStrip(Guid owner, string? app)
    {
        var main = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (app == null)
        {
            if (owner != computerStripSession && computerStrip != null) return;
            computerStrip?.AppWindow.Hide();
            SetWindowDisplayAffinity(main, NoAffinity);
            return;
        }
        computerStripSession = owner;
        SetWindowDisplayAffinity(main, ExcludeFromCapture);
        if (computerStrip == null)
        {
            var content = ComputerStripContent(app, () => CodeComputer.Stop(computerStripSession), out var text);
            computerStripText = text;
            var host = (Grid)Microsoft.UI.Xaml.Markup.XamlReader.Load("<Grid xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Background='{ThemeResource SolidBackgroundFillColorTertiaryBrush}'/>");
            host.Children.Add(content);
            content.BorderThickness = new Thickness(0);
            computerStrip = new Window { Content = host, Title = "Mason is using an app" };
            var window = computerStrip.AppWindow;
            if (window.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(true, false); presenter.IsAlwaysOnTop = true; presenter.IsResizable = false; presenter.IsMaximizable = false; presenter.IsMinimizable = false;
            }
            // Windows refuses this while Explorer isn't running; there is no taskbar to keep it out of then.
            try { window.IsShownInSwitchers = false; } catch (Exception e) when (e is NotImplementedException or COMException) { }
            var handle = WinRT.Interop.WindowNative.GetWindowHandle(computerStrip);
            int round = 2; DwmSetWindowAttribute(handle, 33, ref round, sizeof(int));
            // The strip stays out of Mason's own screenshots (board C).
            SetWindowDisplayAffinity(handle, ExcludeFromCapture);
            double scale = GetDpiForWindow(handle) / 96d;
            var area = DisplayArea.Primary.WorkArea;
            int width = (int)Math.Round(320 * scale), height = (int)Math.Round(36 * scale);
            window.MoveAndResize(new Windows.Graphics.RectInt32(area.X + (area.Width - width) / 2, area.Y + (int)Math.Round(10 * scale), width, height));
        }
        if (computerStripText != null) computerStripText.Text = CodeComputerText.Strip(app);
        // Board C: the strip follows Mason's current light or dark theme each time it shows.
        if (computerStrip.Content is FrameworkElement stripRoot) stripRoot.RequestedTheme = root.ActualTheme;
        computerStrip.AppWindow.Show(false);
    }

    void WatchComputerUse()
    {
        CodeComputer.Using += (owner, app) => DispatcherQueue.TryEnqueue(() =>
        {
            try { ShowComputerStrip(owner, app); }
            catch (Exception e) when (e is COMException or InvalidOperationException) { status.Text = e.Message; }
        });
    }

    // ── Steps: "Used Paint · 4 steps" opens to one line per action ──────────────────────────────────────────

    static FrameworkElement ComputerStepDetail(CodeActivity[] calls)
    {
        var list = new StackPanel { Padding = new Thickness(10, 6, 10, 6), Spacing = 3 };
        Image? picture = null;
        foreach (var call in calls)
        {
            if (CodeComputerResult.Read(call.Result) is not { } result)
            {
                if (call.State is "Failed" or "Denied") list.Children.Add(ComputerLine("✕", "SystemFillColorCriticalBrush", Clip(CodeActivityText.Result(call).ReplaceLineEndings(" "), 160), null, null));
                continue;
            }
            foreach (var step in result.Steps.Where(s => s.Action != CodeComputer.AccessTool || s.State == CodeComputerStep.Failed))
            {
                var (mark, brush) = step.State switch
                {
                    CodeComputerStep.Done => ("✓", "SystemFillColorSuccessBrush"),
                    CodeComputerStep.Failed => ("✕", "SystemFillColorCriticalBrush"),
                    _ => ("·", "TextFillColorTertiaryBrush")
                };
                string words = step.State == CodeComputerStep.NotRun ? step.Action + ": " + CodeComputerText.NotRun : step.Words;
                list.Children.Add(ComputerLine(mark, brush, words, step.Shot ?? (step == result.Steps.Last() ? result.Shot : null), path =>
                {
                    // The screenshot opens under the lines on click (board C).
                    if (picture == null) { picture = new Image { MaxHeight = 260, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) }; list.Children.Add(picture); }
                    try { picture.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(path)); picture.Visibility = Visibility.Visible; }
                    catch (UriFormatException) { picture.Visibility = Visibility.Collapsed; }
                }));
            }
        }
        return new Border { Child = list, Style = Token("MasonStepDetail") };
    }

    static FrameworkElement ComputerLine(string mark, string brush, string words, string? shot, Action<string>? show)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.Add(new TextBlock { Text = mark, FontSize = 12, Width = 12, Foreground = Resource(brush) });
        line.Children.Add(new TextBlock { Text = words, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1, IsTextSelectionEnabled = true });
        if (shot is { Length: > 0 } path && File.Exists(path) && show != null)
        {
            var link = CodeLink("Screenshot", (_, _) => show(path)); link.FontSize = 12; link.Padding = new Thickness(4, 0, 4, 0);
            AutomationProperties.SetName(link, "Show the screenshot after " + words);
            line.Children.Add(link);
        }
        return line;
    }
}
