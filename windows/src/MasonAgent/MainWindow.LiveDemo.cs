using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace Mason;

/// <summary>
/// Opt-in timing for live runs (live-runs.md). With MASON_LIVE_TRACE set to a file, each live flush, each thread render
/// (and whether it rebuilt the thread), and each UI-thread stall over 40 ms are written with a Unix time in
/// milliseconds, so they line up with a stub server's log. Off unless the variable is set.
/// </summary>
internal static class LiveTrace
{
    static readonly StreamWriter? writer = Environment.GetEnvironmentVariable("MASON_LIVE_TRACE") is { Length: > 0 } path
        ? new StreamWriter(path, append: false) { AutoFlush = true } : null;
    static readonly double origin = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    static readonly Stopwatch clock = Stopwatch.StartNew();
    public static bool On => writer != null;
    public static void Log(string kind, string detail = "")
    {
        if (writer == null) return;
        lock (writer) writer.WriteLine($"{origin + clock.Elapsed.TotalMilliseconds:0.0} {kind} {detail}");
    }
}

public sealed partial class MainWindow
{
    // Set by the chat and code pages: type a message and send it as the Send button would.
    Func<string, Task>? liveDemoChat, liveDemoCode;

    /// <summary>
    /// MASON_LIVE_DEMO=chat|code sends one request at startup against the saved connection (a stub server in tests),
    /// optionally saves the window at the times in MASON_LIVE_DEMO_AT (seconds after sending) to MASON_LIVE_DEMO_SHOTS,
    /// and exits when the reply is finished. With MASON_LIVE_TRACE it also samples the UI thread every 16 ms.
    /// </summary>
    internal async Task LiveDemo(string kind)
    {
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d;
        AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(1600 * scale), (int)Math.Round(1000 * scale)));
        if (Environment.GetEnvironmentVariable("MASON_LIVE_DEMO_THEME") is "dark") root.RequestedTheme = ElementTheme.Dark;
        else if (Environment.GetEnvironmentVariable("MASON_LIVE_DEMO_THEME") is "light") root.RequestedTheme = ElementTheme.Light;
        await Task.Delay(2500);
        Microsoft.UI.Dispatching.DispatcherQueueTimer? sampler = null;
        if (LiveTrace.On)
        {
            long last = Stopwatch.GetTimestamp();
            sampler = DispatcherQueue.CreateTimer(); sampler.Interval = TimeSpan.FromMilliseconds(16); sampler.IsRepeating = true;
            sampler.Tick += (_, _) =>
            {
                long now = Stopwatch.GetTimestamp(); double gap = (now - last) * 1000d / Stopwatch.Frequency; last = now;
                if (gap > 40) LiveTrace.Log("stall", $"{gap:0}");
            };
            sampler.Start();
        }
        // The code page is built when it is first opened.
        if (kind == "code") { Navigate("Code"); await Task.Delay(2000); }
        string message = Environment.GetEnvironmentVariable("MASON_LIVE_DEMO_MESSAGE") ?? (kind == "chat" ? "Tell me about it" : "What is this project?");
        Func<string, Task>? Demo() => kind == "chat" ? liveDemoChat : liveDemoCode;
        for (int wait = 0; Demo() == null && wait < 60; wait++) await Task.Delay(250);
        var demo = Demo();
        if (demo == null) { LiveTrace.Log("error", kind + " page is not ready"); Application.Current.Exit(); return; }
        // The sample project and its session are opened first, so the trace times the run, not the setup.
        if (kind == "code") { await demo(""); await Task.Delay(1500); }
        LiveTrace.Log("send", kind);
        var sending = demo(message);
        var folder = Environment.GetEnvironmentVariable("MASON_LIVE_DEMO_SHOTS");
        var started = Stopwatch.StartNew(); int shot = 0;
        if (folder is { Length: > 0 } && Environment.GetEnvironmentVariable("MASON_LIVE_DEMO_AT") is { Length: > 0 } at)
        {
            Directory.CreateDirectory(folder);
            foreach (var when in at.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(t => double.Parse(t, System.Globalization.CultureInfo.InvariantCulture)))
            {
                var wait = TimeSpan.FromSeconds(when) - started.Elapsed;
                if (wait > TimeSpan.Zero) await Task.Delay(wait);
                LiveTrace.Log("shot", when.ToString(System.Globalization.CultureInfo.InvariantCulture));
                await SaveWindow(Path.Combine(folder, $"{kind}-{root.ActualTheme.ToString().ToLowerInvariant()}-{++shot}-{when:0.0}s.png"));
            }
        }
        try { await sending; } catch (Exception error) { LiveTrace.Log("error", error.Message.Replace('\n', ' ')); }
        LiveTrace.Log("done", kind);
        await Task.Delay(1200);
        if (folder is { Length: > 0 }) await SaveWindow(Path.Combine(folder, $"{kind}-{root.ActualTheme.ToString().ToLowerInvariant()}-done.png"));
        sampler?.Stop();
        Application.Current.Exit();
    }

    async Task SaveWindow(string path)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(root);
        var pixels = await bitmap.GetPixelsAsync();
        var bytes = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(pixels);
        // The Design canvas and the thread's live thumbnails are web views, drawn in from their own pictures.
        if (captureWebView != null && await captureWebView() is { } web) await Overlay(bytes, bitmap.PixelWidth, bitmap.PixelHeight, web.View, web.Png);
        foreach (var thumb in await ThumbPictures()) await Overlay(bytes, bitmap.PixelWidth, bitmap.PixelHeight, thumb.View, thumb.Png);
        if (captureFloating?.Invoke() is { } floating) await OverlayElement(bytes, bitmap.PixelWidth, bitmap.PixelHeight, floating);
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, bytes);
        await encoder.FlushAsync();
        stream.Seek(0);
        using var file = File.Create(path);
        await stream.AsStreamForRead().CopyToAsync(file);
    }
}
