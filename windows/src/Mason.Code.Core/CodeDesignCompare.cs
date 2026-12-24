using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Playwright;

namespace Mason.Code;

/// <summary>design-live.md §2 (Compare), §3 (the cropped pictures of an adjusted element), §6 (Capture a page…) and §7
/// (the frame with its marks): the renders behind them, in the same headless Edge as view_design.</summary>
public static partial class CodeDesignRender
{
    /// <summary>Elements Compare names: visible ones with words of their own, pictures, controls and boxes with a
    /// background or border; each with a short selector (".hero h1", "a.cta"), its words, box and colours.</summary>
    const string ElementsScript = """
        () => { const out = [];
          const cls = e => String(e.getAttribute('class') || '').trim().split(/\s+/).filter(Boolean)[0];
          const short = e => { if (e.id) return '#' + e.id; const t = e.tagName.toLowerCase(), c = cls(e);
            if (c) return (t === 'div' || t === 'span' ? '' : t) + '.' + c;
            for (let a = e.parentElement; a && a !== document.body; a = a.parentElement) { if (a.id) return '#' + a.id + ' ' + t; const ac = cls(a); if (ac) return '.' + ac + ' ' + t; }
            return t; };
          for (const e of document.querySelectorAll('body *')) {
            if (out.length >= 400) break;
            const t = e.tagName.toLowerCase(); if (t === 'script' || t === 'style' || (e.closest('svg') && t !== 'svg')) continue;
            const s = getComputedStyle(e), r = e.getBoundingClientRect();
            if (s.display === 'none' || s.visibility === 'hidden' || r.width <= 0 || r.height <= 0) continue;
            const own = [...e.childNodes].filter(n => n.nodeType === 3).map(n => n.textContent).join(' ').trim().replace(/\s+/g, ' ');
            const boxed = (s.backgroundColor !== 'rgba(0, 0, 0, 0)' && s.backgroundColor !== 'transparent') || (parseFloat(s.borderTopWidth) > 0 && s.borderTopStyle !== 'none');
            if (!own && !boxed && !/^(img|svg|button|input|a|select|textarea|video|canvas)$/.test(t)) continue;
            const words = (own || e.getAttribute('alt') || e.getAttribute('aria-label') || '').slice(0, 40);
            out.push({ s: short(e), t: words, x: r.left + scrollX, y: r.top + scrollY, w: r.width, h: r.height, c: s.color, b: s.backgroundColor });
          }
          return JSON.stringify(out); }
        """;

    static IReadOnlyList<DesignElement> Elements(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.EnumerateArray().Select(e => new DesignElement(e.GetProperty("s").GetString() ?? "", e.GetProperty("t").GetString() ?? "",
                e.GetProperty("x").GetDouble(), e.GetProperty("y").GetDouble(), e.GetProperty("w").GetDouble(), e.GetProperty("h").GetDouble(),
                e.GetProperty("c").GetString() ?? "", e.GetProperty("b").GetString() ?? "")).ToArray();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException) { return []; }
    }

    /// <summary>How long the preview may take for one step, such as opening the page. Checks shorten it.</summary>
    internal static TimeSpan Patience { get; set; } = TimeSpan.FromSeconds(20);

    static bool Loopback(Uri uri) => uri.Scheme is "http" or "https" && (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    /// <summary>A page at the frame's size: a project file in the sandbox (as frames are), or a loopback preview URL with
    /// everything else blocked. Returns its picture and its elements.</summary>
    static async Task<(byte[] Png, IReadOnlyList<DesignElement> Elements)> Shoot(IBrowser browser, string workspace, string target, int w, int h, CancellationToken ct)
    {
        if (!Uri.TryCreate(target, UriKind.Absolute, out var url) || url.Scheme == "file")
            return await Open(browser, workspace, target, w, h, 1, async v =>
            {
                var png = await v.Page.ScreenshotAsync(new() { Type = ScreenshotType.Png, Clip = new() { X = 0, Y = 0, Width = w, Height = h } });
                string json = "[]"; try { json = await v.Page.EvaluateAsync<string>(ElementsScript); } catch (PlaywrightException) { }
                return (png, Elements(json));
            }, ct);
        if (!Loopback(url)) throw new UnauthorizedAccessException("Compare opens the project's own preview only (localhost).");
        await using var context = await browser.NewContextAsync(new() { ViewportSize = new() { Width = w, Height = h }, ServiceWorkers = ServiceWorkerPolicy.Block, AcceptDownloads = false });
        await context.RouteAsync("**/*", async route =>
        {
            if (!Uri.TryCreate(route.Request.Url, UriKind.Absolute, out var u)) u = null;
            if (u?.Scheme is "data" or "blob") await route.ContinueAsync();
            // The browser itself reaches no address at all, this computer's included, so the preview's files are fetched for it.
            else try { if (u != null && await Fetch(route, u) is { } answer) await route.FulfillAsync(new() { Response = answer }); else await route.AbortAsync(); } catch (PlaywrightException) { }
        });
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout((float)Patience.TotalMilliseconds);
        await page.GotoAsync(url.ToString(), new() { WaitUntil = WaitUntilState.Load });
        try { await page.EvaluateAsync("() => document.fonts ? document.fonts.ready.then(() => true) : true"); } catch (PlaywrightException) { }
        await page.WaitForTimeoutAsync(400);
        var shot = await page.ScreenshotAsync(new() { Type = ScreenshotType.Png, Clip = new() { X = 0, Y = 0, Width = w, Height = h } });
        string elements = "[]"; try { elements = await page.EvaluateAsync<string>(ElementsScript); } catch (PlaywrightException) { }
        return (shot, Elements(elements));
    }

    /// <summary>The preview's answer to a request; null when the address, or one it redirects to, is not on this computer.</summary>
    static async Task<IAPIResponse?> Fetch(IRoute route, Uri url)
    {
        for (int hops = 0; hops < 6 && Loopback(url); hops++)
        {
            var answer = await route.FetchAsync(new() { Url = url.ToString(), MaxRedirects = 0 });
            if (answer.Status is not (301 or 302 or 303 or 307 or 308) || !answer.Headers.TryGetValue("location", out var next)) return answer;
            url = new Uri(url, next);
        }
        return null;
    }

    static readonly ConcurrentDictionary<string, Process> previews = new(StringComparer.OrdinalIgnoreCase);

    static async Task<bool> Answers(int port, CancellationToken ct)
    {
        try { using var client = new TcpClient(); using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct); wait.CancelAfter(600); await client.ConnectAsync("127.0.0.1", port, wait.Token); return true; }
        catch (Exception e) when (e is SocketException or OperationCanceledException or IOException) { return false; }
    }

    /// <summary>Starts the project's preview from its launch file when nothing answers on its port yet and the user lets it,
    /// and waits for it.</summary>
    static async Task EnsurePreview(string workspace, (string Url, string? Command, string[] Arguments, int Port) launch, Func<string, string[], Task<bool>> mayStart, CancellationToken ct)
    {
        if (launch.Port <= 0 || await Answers(launch.Port, ct)) return;
        if (launch.Command is not { Length: > 0 } command) throw new IOException("The preview is not running.");
        if (!previews.TryGetValue(workspace, out var running) || running.HasExited)
        {
            if (!await mayStart(command, launch.Arguments)) throw new IOException("The preview was not started.");
            var start = new ProcessStartInfo(CodeCommand.ResolveExecutable(command, workspace)) { WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in launch.Arguments) start.ArgumentList.Add(a);
            var process = Process.Start(start) ?? throw new IOException("The preview did not start.");
            process.OutputDataReceived += (_, _) => { }; process.ErrorDataReceived += (_, _) => { };
            process.BeginOutputReadLine(); process.BeginErrorReadLine();
            previews[workspace] = process;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { if (!process.HasExited) process.Kill(true); } catch (Exception) { } };
        }
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(40))
        {
            if (await Answers(launch.Port, ct)) return;
            await Task.Delay(250, ct);
        }
        throw new TimeoutException("The preview did not answer on port " + launch.Port + ".");
    }

    /// <summary>Compare: the frame and the built page at the frame's size, region by region. The built page is the page the
    /// run named or the one matching the frame's name, from the launch file's preview or as a project file. Throws
    /// InvalidOperationException with the empty-state words when there is no page to open.</summary>
    /// <param name="mayStart">Asked before the launch file's preview is started, with its program and arguments. Without it
    /// nothing is started, as in the agent's own check: that uses a preview already listening, else the project's page as a
    /// static file.</param>
    public static async Task<DesignCompareResult> Compare(string workspace, string frame, string? namedPage, CancellationToken ct, Func<string, string[], Task<bool>>? mayStart = null)
    {
        frame = CodeDesign.Normalize(frame);
        var folder = CodeDesign.FolderOf(workspace) ?? CodeDesign.Folder;
        if (!CodeDesign.IsFrame(frame, folder) || !File.Exists(Path.Combine(workspace, frame))) throw new ArgumentException(frame + " is not a frame in design/.");
        var (w, h) = SizeOf(workspace, frame, null);
        var file = DesignCompare.MatchingPage(workspace, frame, namedPage);
        var launch = DesignCompare.Launch(workspace);
        if (mayStart == null && launch is { } listening && (listening.Port <= 0 || !await Answers(listening.Port, ct)) && file != null) launch = null;
        string target, label, shown;
        if (launch is { } l)
        {
            var path = file != null ? DesignCompare.ServedPath(file) : namedPage is { Length: > 0 } && namedPage.StartsWith('/') ? namedPage : "/" + (Path.GetFileNameWithoutExtension(frame) is "home" or "index" ? "" : Path.GetFileNameWithoutExtension(frame));
            target = l.Url + path; shown = path == "/" ? "/" : path;
            label = new Uri(target).Authority + path;
            if (mayStart == null && (l.Port <= 0 || !await Answers(l.Port, ct))) throw new InvalidOperationException(CodeDesign.Words.CompareEmpty);
            try { if (mayStart != null) await EnsurePreview(workspace, l, mayStart, ct); }
            catch (Exception e) when (e is IOException or TimeoutException or System.ComponentModel.Win32Exception or InvalidOperationException) { throw new InvalidOperationException(CodeDesign.Words.CompareEmpty, e); }
        }
        else if (file != null) { target = file; shown = "/" + file; label = file; }
        else throw new InvalidOperationException(CodeDesign.Words.CompareEmpty);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        using var driver = await Playwright.CreateAsync();
        using var stop = deadline.Token.Register(driver.Dispose);
        await using var browser = await CodeIsolatedBrowser.Launch(driver);
        var (framePng, frameElements) = await Shoot(browser, workspace, frame, w, h, deadline.Token);
        (byte[] Png, IReadOnlyList<DesignElement> Elements) built;
        try { built = await Shoot(browser, workspace, target, w, h, deadline.Token); }
        // A server that takes the request and never answers ends in the second one.
        catch (Exception e) when (e is PlaywrightException or TimeoutException) { throw new InvalidOperationException(CodeDesign.Words.CompareEmpty, e); }
        var a = DesignPng.Decode(framePng); var b = DesignPng.Decode(built.Png);
        var regions = DesignCompare.Regions(a, b);
        var diffs = DesignCompare.Differences(regions, frameElements, built.Elements);
        var shownRegions = diffs.Select(d => new DesignCompare.Region(d.X, d.Y, d.W, d.H)).ToArray();
        return new(frame, shown, label, w, h, framePng, built.Png, DesignCompare.DifferencePicture(a, b, shownRegions), diffs);
    }

    /// <summary>Compare as the user opens it: the project's preview server may be started once the user lets it
    /// (docs/design/review-fixes.md §4).</summary>
    public static Task<DesignCompareResult> Compare(string settingsRoot, CodeSession session, string frame, string? namedPage, Func<CodeApproval, CancellationToken, Task<bool>> ask, CancellationToken ct) =>
        Compare(session.Workspace, frame, namedPage, ct, (command, arguments) => CodeProjectCommand.Preview(settingsRoot, session, command, arguments, ask, ct));

    /// <summary>Saves Compare's two pictures under .mason/out/design/ and returns their paths (for Fix the differences).</summary>
    public static (string Frame, string Built) SaveCompare(string workspace, DesignCompareResult result)
    {
        var dir = CodePaths.InMason(workspace, "out", "design");
        Directory.CreateDirectory(dir);
        var stem = CodeDesign.StemOf(result.Frame);
        File.WriteAllBytes(Path.Combine(dir, stem + "-frame.png"), result.FramePng);
        File.WriteAllBytes(Path.Combine(dir, stem + "-built.png"), result.BuiltPng);
        return (".mason/out/design/" + stem + "-frame.png", ".mason/out/design/" + stem + "-built.png");
    }

    /// <summary>§7: the frame with the marks drawn over it, saved as .mason/out/design/{stem}-drawing.png. Returns its path.</summary>
    public static async Task<string> MarkedPicture(string workspace, string frame, IReadOnlyList<DesignMark> marks, string colour, CancellationToken ct)
    {
        frame = CodeDesign.Normalize(frame);
        var (w, h) = SizeOf(workspace, frame, null);
        var svg = DesignMarks.Svg(marks, w, h, colour);
        var png = await WithFrame(workspace, frame, w, h, 1, async v =>
        {
            await v.Page.EvaluateAsync("(svg) => { const d = document.createElement('div'); d.innerHTML = svg; document.documentElement.appendChild(d.firstChild); }", svg);
            return await v.Page.ScreenshotAsync(new() { Type = ScreenshotType.Png, Clip = new() { X = 0, Y = 0, Width = w, Height = h } });
        }, ct);
        var dir = CodePaths.InMason(workspace, "out", "design");
        Directory.CreateDirectory(dir);
        var name = CodeDesign.StemOf(frame) + "-drawing.png";
        await File.WriteAllBytesAsync(Path.Combine(dir, name), png, ct);
        return ".mason/out/design/" + name;
    }

    /// <summary>§3: the visible frame before and after the element's adjustments, saved under .mason/out/design/. Returns both paths.</summary>
    public static async Task<(string Before, string After)> AdjustedPictures(string workspace, string frame, string tag, int index, IReadOnlyList<DesignAdjustment> list, int number, CancellationToken ct)
    {
        frame = CodeDesign.Normalize(frame);
        var (w, h) = SizeOf(workspace, frame, null);
        var styles = list.Select(a => new[] { a.Property, a.New }).ToArray();
        var (before, after) = await WithFrame(workspace, frame, w, h, 1, async v =>
        {
            const string Box = "([tag, index]) => { const e = document.getElementsByTagName(tag)[index]; if (!e) return null; const r = e.getBoundingClientRect(); return [Math.max(0, r.left - 8), Math.max(0, r.top - 8), r.width + 16, r.height + 16]; }";
            // Parity with macOS and Linux: the visible frame, scrolled so the element is in view.
            async Task<byte[]> Crop()
            {
                var box = await v.Page.EvaluateAsync<double[]?>(Box, new object[] { tag, index });
                if (box != null && box[1] + box[3] > h) await v.Page.EvaluateAsync("(y) => scrollTo(0, y)", Math.Max(0, box[1] - 40));
                return await v.Page.ScreenshotAsync(new() { Type = ScreenshotType.Png, Clip = new() { X = 0, Y = 0, Width = w, Height = h } });
            }
            var one = await Crop();
            await v.Page.EvaluateAsync("([tag, index, styles]) => { const e = document.getElementsByTagName(tag)[index]; if (e) for (const [p, value] of styles) e.style.setProperty(p, value); }", new object[] { tag, index, styles });
            await v.Page.WaitForTimeoutAsync(60);
            return (one, await Crop());
        }, ct);
        var dir = CodePaths.InMason(workspace, "out", "design");
        Directory.CreateDirectory(dir);
        var stem = CodeDesign.StemOf(frame) + "-adjust-" + number;
        await File.WriteAllBytesAsync(Path.Combine(dir, stem + "-before.png"), before, ct);
        await File.WriteAllBytesAsync(Path.Combine(dir, stem + "-after.png"), after, ct);
        return (".mason/out/design/" + stem + "-before.png", ".mason/out/design/" + stem + "-after.png");
    }

    /// <summary>§6 Capture a page…: a picture of the page at 1440×900, saved as design/assets/{name}-capture.png. Returns
    /// the project path. Only http and https pages are opened.</summary>
    public static async Task<string> CapturePage(string workspace, string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new ArgumentException("Give the page's address, such as http://localhost:5173/pricing.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        using var driver = await Playwright.CreateAsync();
        using var stop = deadline.Token.Register(driver.Dispose);
        await using var browser = await CodeIsolatedBrowser.Launch(driver);
        await using var context = await browser.NewContextAsync(new() { ViewportSize = new() { Width = 1440, Height = 900 }, ServiceWorkers = ServiceWorkerPolicy.Block, AcceptDownloads = false });
        var page = await context.NewPageAsync();
        await page.GotoAsync(uri.ToString(), new() { WaitUntil = WaitUntilState.Load, Timeout = 30000 });
        await page.WaitForTimeoutAsync(500);
        var png = await page.ScreenshotAsync(new() { Type = ScreenshotType.Png, FullPage = false });
        var assets = Path.Combine(workspace, CodeDesign.Folder, "assets");
        Directory.CreateDirectory(assets);
        var name = CodeDesign.FreeName(assets, DesignStart.CaptureName(uri.ToString()), ".png");
        await File.WriteAllBytesAsync(Path.Combine(assets, name), png, deadline.Token);
        CodeDesign.Raise(workspace, [CodeDesign.Folder + "/assets/" + name]);
        return CodeDesign.Folder + "/assets/" + name;
    }
}
