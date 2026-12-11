using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Mason.Code;

/// <summary>What view_design saw: the report text the model reads and the picture (base64 PNG).</summary>
public sealed record DesignView(string Text, string Png, IReadOnlyList<string> Console, IReadOnlyList<string> Overflow, IReadOnlyList<string> Blocked, int Width, int Height)
{
    /// <summary>"What it shows": the frame (or the region and what is inside it) in words, from the same render.</summary>
    public string Described { get; init; } = "";
    /// <summary>"No element matches … Looked at the whole frame." when the region matched nothing; else null.</summary>
    public string? Missed { get; init; }
    /// <summary>design-live.md §4: "Off-system: #ff4d9d (2 elements), font Comic Sans", or "".</summary>
    public string OffSystem { get; init; } = "";
    /// <summary>§8: "Link to checkout.html: no such frame" for each link to a frame that does not exist.</summary>
    public IReadOnlyList<string> MissingLinks { get; init; } = [];
}

/// <summary>What an export wrote.</summary>
public sealed record DesignExport(IReadOnlyList<string> Files, int Pages)
{
    /// <summary>The file named in "Saved {file}": the one file, or the folder they went to.</summary>
    public string Shown => Files.Count == 1 ? Path.GetFileName(Files[0]) : Path.GetFileName(Path.GetDirectoryName(Files[0]) ?? "");
}

/// <summary>Renders design frames in a sandboxed headless Edge (the browser browse_page uses): view_design, the CLI's
/// pictures and the one exporter the tab, the card and /design export share (design-tools.md §3, §4.6, §6).
/// Frames load only files under design/; anything else is blocked and reported.</summary>
public static partial class CodeDesignRender
{
    const string Origin = "https://design.mason.invalid";
    /// <summary>run-fixes.md §5.3: everything from the frame's own origin loads (@import, url(), links, fonts, pictures and
    /// fetches of local files); only what would leave it is stopped.</summary>
    const string Policy = "default-src 'none'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; media-src 'self' data: blob:; connect-src 'self'; frame-src 'self'; object-src 'none'; base-uri 'self'; form-action 'none'; worker-src 'none'";
    /// <summary>The origin frames are served from; never listed as blocked.</summary>
    public static string FrameOrigin => Origin;
    static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html", [".htm"] = "text/html", [".js"] = "text/javascript", [".mjs"] = "text/javascript", [".css"] = "text/css",
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".webp"] = "image/webp", [".gif"] = "image/gif",
        [".svg"] = "image/svg+xml", [".ico"] = "image/x-icon", [".woff"] = "font/woff", [".woff2"] = "font/woff2", [".ttf"] = "font/ttf", [".otf"] = "font/otf",
        [".json"] = "application/json", [".mp4"] = "video/mp4", [".webm"] = "video/webm"
    };
    public static string Mime(string path) => Types.TryGetValue(Path.GetExtension(path), out var t) ? t : "application/octet-stream";

    /// <summary>run-fixes.md §5.1: lists elements whose visible part is past the frame, outermost first, as "{selector} is
    /// {N}px wider than the frame". Each box is first cut by every ancestor that clips (overflow hidden, clip, auto or
    /// scroll, and clip-path: inset); hidden, transparent and empty boxes never count.</summary>
    const string OverflowScript = """
        (width) => {
          const out = [], seen = [];
          const name = e => { if (e.id) return '#' + e.id; let s = e.tagName.toLowerCase(); const c = String(e.className && e.className.baseVal !== undefined ? e.className.baseVal : e.className || '').trim().split(/\s+/).filter(Boolean)[0]; if (c) s += '.' + c; return s; };
          const px = v => { const n = parseFloat(v); return isFinite(n) ? n : 0; };
          const clipOf = (a, st, r) => {
            let x0 = r.left, x1 = r.right, cut = false;
            if (/(hidden|clip|auto|scroll)/.test(st.overflowX) || /(hidden|clip|auto|scroll)/.test(st.overflow)) cut = true;
            const m = /^inset\(([^)]*)\)/.exec(st.clipPath || '');
            if (m) { const p = m[1].split(/\s+round\s+/)[0].trim().split(/\s+/); const top = p[0], right = p[1] ?? top, left = p[3] ?? right;
              const v = (s, w) => s && s.endsWith('%') ? w * px(s) / 100 : px(s);
              x0 = Math.max(x0, r.left + v(left, r.width)); x1 = Math.min(x1, r.right - v(right, r.width)); cut = true; }
            return cut ? [x0, x1] : null;
          };
          for (const e of document.querySelectorAll('body *')) {
            if (out.length >= 12) break;
            const st = getComputedStyle(e);
            if (st.display === 'none' || st.visibility === 'hidden' || st.visibility === 'collapse') continue;
            const r = e.getBoundingClientRect(); if (r.width <= 0 || r.height <= 0) continue;
            if (st.position === 'fixed' && r.right <= width + 1) continue;
            let x0 = r.left, x1 = r.right, faded = false;
            for (let a = e; a && a !== document.documentElement; a = a.parentElement) {
              const s = a === e ? st : getComputedStyle(a);
              if (px(s.opacity) === 0 && s.opacity !== '') { faded = true; break; }
              if (a === e) continue;
              if (s.position === 'fixed') break;
              const c = clipOf(a, s, a.getBoundingClientRect()); if (c) { x0 = Math.max(x0, c[0]); x1 = Math.min(x1, c[1]); }
            }
            if (faded || x1 - x0 <= 0) continue;
            const over = Math.round(Math.max(x1 - width, -x0));
            if (over <= 1) continue;
            if (seen.some(p => p.contains(e))) continue;
            seen.push(e); out.push(name(e) + ' is ' + over + 'px wider than the frame');
          }
          return JSON.stringify(out);
        }
        """;

    /// <summary>A short description for models that do not read images: the visible text by region, with colours.
    /// run-fixes.md §5.2, §5.4: with a region, only that element and what is inside it, its own size and position first;
    /// aria-hidden decoration with a visible box is listed and marked "(decoration)".</summary>
    const string DescribeScript = """
        (region) => {
          const lines = [], bg = e => getComputedStyle(e).backgroundColor;
          const body = document.body; if (!body) return '';
          let root = null;
          if (region) { try { root = document.querySelector(region); } catch (e) { root = null; } }
          const box = e => { const r = e.getBoundingClientRect(); return Math.round(r.left) + ',' + Math.round(r.top) + ' ' + Math.round(r.width) + '×' + Math.round(r.height); };
          const shown = e => { const r = e.getBoundingClientRect(); if (r.width <= 0 || r.height <= 0) return false; const s = getComputedStyle(e); return s.display !== 'none' && s.visibility !== 'hidden' && parseFloat(s.opacity) !== 0; };
          const decoration = e => !!e.closest('[aria-hidden="true"]');
          const words = e => String(e.innerText || e.getAttribute('alt') || e.getAttribute('aria-label') || e.value || '').trim().replace(/\s+/g, ' ').slice(0, 70);
          const line = e => { const t = words(e); return e.tagName.toLowerCase() + (e.id ? '#' + e.id : '') + ' at ' + box(e) + (t ? ' "' + t + '"' : '') + (bg(e) !== 'rgba(0, 0, 0, 0)' ? ' on ' + bg(e) : '') + (decoration(e) ? ' (decoration)' : ''); };
          if (root) {
            const c = String(root.className && root.className.baseVal !== undefined ? root.className.baseVal : root.className || '').trim().split(/\s+/).filter(Boolean)[0];
            lines.push(region + ' (' + root.tagName.toLowerCase() + (c ? '.' + c : '') + ') at ' + box(root) + (bg(root) !== 'rgba(0, 0, 0, 0)' ? ' on ' + bg(root) : '') + (decoration(root) ? ' (decoration)' : ''));
          } else lines.push('Page background ' + (bg(body) === 'rgba(0, 0, 0, 0)' ? bg(document.documentElement) : bg(body)) + ', text ' + getComputedStyle(body).color + ', font ' + getComputedStyle(body).fontFamily.split(',')[0]);
          const scope = root || document;
          const blocks = Array.from(scope.querySelectorAll('header,nav,main,section,article,aside,footer,form,h1,h2,h3,p,button,a,img,svg,input,[aria-hidden="true"]'))
            .filter(e => shown(e) && !(e.parentElement && e.parentElement.closest('svg') && e.tagName.toLowerCase() !== 'svg'))
            .slice(0, root ? 30 : 40);
          for (const e of blocks) lines.push((root ? '  ' : '') + line(e));
          return lines.join('\n');
        }
        """;
    /// <summary>What view_design says when <c>region</c> matches nothing; the whole frame is looked at instead.</summary>
    public static string NoRegion(string region) => "No element matches " + region + ". Looked at the whole frame.";

    /// <summary>design-live.md §4: the colours (text with words of its own, backgrounds, borders) and fonts the frame
    /// uses, each with how many elements use it.</summary>
    const string UsedScript = """
        () => { const colors = {}, fonts = {}; const add = (o, k) => { if (k) o[k] = (o[k] || 0) + 1; };
          for (const e of document.querySelectorAll('body, body *')) {
            if (e.closest('svg') && e.tagName.toLowerCase() !== 'svg') continue;
            const s = getComputedStyle(e), r = e.getBoundingClientRect();
            if (s.display === 'none' || s.visibility === 'hidden' || r.width <= 0 || r.height <= 0) continue;
            if ([...e.childNodes].some(n => n.nodeType === 3 && n.textContent.trim())) { add(colors, s.color); add(fonts, s.fontFamily); }
            if (s.backgroundColor && s.backgroundColor !== 'rgba(0, 0, 0, 0)' && s.backgroundColor !== 'transparent') add(colors, s.backgroundColor);
            if (parseFloat(s.borderTopWidth) > 0 && s.borderTopStyle !== 'none') add(colors, s.borderTopColor);
          }
          return JSON.stringify({ colors, fonts }); }
        """;

    /// <summary>The off-system line for what a frame uses, against the design system in use.</summary>
    static string OffSystemOf(string workspace, string used)
    {
        try
        {
            using var json = JsonDocument.Parse(used);
            Dictionary<string, int> Read(string name) => json.RootElement.TryGetProperty(name, out var o) && o.ValueKind == JsonValueKind.Object
                ? o.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.TryGetInt32(out var n) ? n : 1) : [];
            var tokens = DesignState.Load(workspace).Tokens;
            return tokens.Count == 0 ? "" : DesignOffSystem.Line(Read("colors"), Read("fonts"), tokens);
        }
        catch (JsonException) { return ""; }
    }

    sealed record Visit(IPage Page, IBrowserContext Context, List<string> Console, List<string> Blocked);

    static async Task<T> WithFrame<T>(string workspace, string frame, int width, int height, float scale, Func<Visit, Task<T>> act, CancellationToken ct, string? body = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        using var driver = await Playwright.CreateAsync();
        using var stop = deadline.Token.Register(driver.Dispose);
        await using var browser = await CodeIsolatedBrowser.Launch(driver);
        return await Open(browser, workspace, frame, width, height, scale, act, deadline.Token, body);
    }

    static async Task<T> Open<T>(IBrowser browser, string workspace, string frame, int width, int height, float scale, Func<Visit, Task<T>> act, CancellationToken ct, string? body = null)
    {
        var scope = new CodeWorkspace(workspace);
        await using var context = await browser.NewContextAsync(new() { Offline = true, ServiceWorkers = ServiceWorkerPolicy.Block, AcceptDownloads = false,
            ViewportSize = new() { Width = width, Height = height }, DeviceScaleFactor = scale });
        var blocked = new List<string>(); var console = new List<string>();
        long served = 0;
        await context.RouteWebSocketAsync("**/*", async socket => { lock (blocked) if (blocked.Count < 20) blocked.Add(socket.Url); await socket.CloseAsync(); });
        await context.RouteAsync("**/*", async route =>
        {
            var url = route.Request.Url;
            try
            {
                var uri = new Uri(url);
                if (uri.GetLeftPart(UriPartial.Authority) != Origin) throw new UnauthorizedAccessException(url);
                var relative = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
                if (body != null && relative == "__mason_pages.html") { await route.FulfillAsync(new() { Status = 200, Body = body, ContentType = "text/html", Headers = new Dictionary<string, string> { ["Content-Security-Policy"] = Policy } }); return; }
                // run-fixes.md §5.3: any project file on the frame's own origin loads, however it is referenced (a
                // stylesheet one folder up, an @import, a font); a missing one is a 404, never "blocked".
                string full;
                try { full = scope.Resolve(relative); }
                catch (CodeWorkspacePathException) { await route.FulfillAsync(new() { Status = 404, Body = "" }); return; }
                if (!File.Exists(full)) { await route.FulfillAsync(new() { Status = 404, Body = "" }); return; }
                var bytes = await File.ReadAllBytesAsync(full, ct);
                if (Interlocked.Add(ref served, bytes.Length) > 48 * 1024 * 1024) throw new InvalidDataException("budget");
                await route.FulfillAsync(new() { Status = 200, BodyBytes = bytes, ContentType = Mime(full),
                    Headers = new Dictionary<string, string> { ["Content-Security-Policy"] = Policy, ["X-Content-Type-Options"] = "nosniff" } });
            }
            catch (Exception e) when (e is UnauthorizedAccessException or CodeWorkspacePathException or InvalidDataException or UriFormatException)
            {
                // Only a request leaving the frame's origin is listed as blocked.
                if (!url.StartsWith(Origin + "/", StringComparison.OrdinalIgnoreCase)) lock (blocked) if (blocked.Count < 20 && !blocked.Contains(url)) blocked.Add(url);
                try { await route.AbortAsync(); } catch (PlaywrightException) { }
            }
        });
        // The policy stops a network fetch before it is requested; the page reports each one so it is named.
        await context.AddInitScriptAsync("document.addEventListener('securitypolicyviolation',e=>{const u=String(e.blockedURI||'');if(/^(https?|wss?|ftp):/i.test(u)&&!u.startsWith(location.origin+'/'))console.debug('__mason_blocked '+u);});");
        var page = await context.NewPageAsync();
        page.Dialog += async (_, d) => { try { await d.DismissAsync(); } catch (PlaywrightException) { } };
        page.Console += (_, m) => {
            if (m.Text.StartsWith("__mason_blocked ", StringComparison.Ordinal)) { var u = m.Text[16..]; if (u.StartsWith(Origin + "/", StringComparison.OrdinalIgnoreCase)) return; lock (blocked) if (blocked.Count < 20 && !blocked.Contains(u)) blocked.Add(u); return; } if (m.Type is "error" or "warning" && !m.Text.Contains("net::ERR", StringComparison.Ordinal) && !m.Text.Contains("Content Security Policy", StringComparison.Ordinal)) lock (console) if (console.Count < 20) console.Add(m.Type + ": " + (m.Text.Length > 300 ? m.Text[..300] + "…" : m.Text)); };
        page.PageError += (_, m) => { lock (console) if (console.Count < 20) console.Add("error: " + m.Split('\n')[0]); };
        // A busy computer can take several seconds over a screenshot; a frame that never draws still ends.
        page.SetDefaultTimeout(20000);
        var target = body != null ? Origin + "/__mason_pages.html" : Origin + "/" + string.Join("/", CodeDesign.Normalize(frame).Split('/').Select(Uri.EscapeDataString));
        try { await page.GotoAsync(target, new() { WaitUntil = WaitUntilState.Load, Timeout = 15000 }); }
        catch (PlaywrightException e) { lock (console) console.Add("error: the frame did not load: " + e.Message.Split('\n')[0]); }
        try { await page.EvaluateAsync("() => document.fonts ? document.fonts.ready.then(() => true) : true"); } catch (PlaywrightException) { }
        await page.WaitForTimeoutAsync(250);
        return await act(new(page, context, console, blocked));
    }

    static (int W, int H) SizeOf(string workspace, string frame, string? size)
    {
        if (size is { Length: > 0 } && Regex.Match(size, @"^\s*(\d+)\s*[x×]\s*(\d+)\s*$") is { Success: true } m)
            return (Math.Clamp(int.Parse(m.Groups[1].Value), 16, 4096), Math.Clamp(int.Parse(m.Groups[2].Value), 16, 4096));
        if (size is { Length: > 0 } && CodeDesign.Presets.FirstOrDefault(p => p.Name.Equals(size.Trim(), StringComparison.OrdinalIgnoreCase)) is { Name: not null } preset) return (preset.Width, preset.Height);
        if (size is { Length: > 0 }) throw new ArgumentException("size is WxH, such as 390x844, or a preset: Desktop, Tablet, Phone or Slide.");
        var folder = CodeDesign.FolderOf(workspace) ?? CodeDesign.Folder;
        var text = File.ReadAllText(new CodeWorkspace(workspace).Resolve(frame));
        var described = CodeDesign.Describe(frame, folder, text);
        return (described.Width, described.Height);
    }

    /// <summary>view_design: renders a frame and reports "{path} · {W}×{H}", console lines, overflow and blocked fetches.</summary>
    public static async Task<DesignView> View(string workspace, string path, string? size, string? region, CancellationToken ct)
    {
        path = CodeDesign.Normalize(new CodeWorkspace(workspace).Alias(path) ?? path);
        var folder = CodeDesign.FolderOf(workspace) ?? CodeDesign.Folder;
        if (!CodeDesign.IsFrame(path, folder)) throw new ArgumentException("view_design renders a frame: an .html or .svg file under design/, such as design/home.html.");
        if (!File.Exists(new CodeWorkspace(workspace).Resolve(path))) throw new FileNotFoundException(path + " does not exist yet. Write it first.");
        var (w, h) = SizeOf(workspace, path, size);
        return await WithFrame(workspace, path, w, h, 1, async visit =>
        {
            string[] overflow = [];
            try { overflow = JsonSerializer.Deserialize<string[]>(await visit.Page.EvaluateAsync<string>(OverflowScript, w)) ?? []; } catch (PlaywrightException) { }
            byte[]? png = null; string? missed = null; string? described = null;
            if (region is { Length: > 0 })
            {
                // run-fixes.md §5.2: the picture is cropped to the element's box; a selector that matches nothing looks at
                // the whole frame and says so.
                bool matches;
                try { matches = await visit.Page.EvaluateAsync<bool>("(s) => { try { return !!document.querySelector(s); } catch (e) { return false; } }", region); }
                catch (PlaywrightException) { matches = false; }
                if (matches)
                    try { png = await visit.Page.Locator(region).First.ScreenshotAsync(new() { Type = ScreenshotType.Png, Timeout = 4000 }); }
                    catch (PlaywrightException) { matches = false; }
                if (!matches) missed = NoRegion(region);
            }
            png ??= await visit.Page.ScreenshotAsync(new() { Type = ScreenshotType.Png, Clip = new() { X = 0, Y = 0, Width = w, Height = h } });
            try { described = await visit.Page.EvaluateAsync<string>(DescribeScript, missed == null ? region ?? "" : ""); } catch (PlaywrightException) { }
            string offSystem = "";
            try { offSystem = OffSystemOf(workspace, await visit.Page.EvaluateAsync<string>(UsedScript)); } catch (PlaywrightException) { }
            IReadOnlyList<string> links = [];
            try { if (!path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) links = DesignLinks.Missing(workspace, path, File.ReadAllText(new CodeWorkspace(workspace).Resolve(path))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            string[] console, blocked;
            lock (visit.Console) console = visit.Console.ToArray();
            lock (visit.Blocked) blocked = visit.Blocked.ToArray();
            var text = new StringBuilder();
            text.Append(path).Append(" · ").Append(w).Append('×').Append(h).Append('\n');
            if (missed != null) text.Append(missed).Append('\n');
            text.Append(console.Length == 0 ? "Console: none\n" : "Console:\n" + string.Concat(console.Select(c => "  " + c + "\n")));
            text.Append(overflow.Length == 0 ? "Overflow: none" : "Overflow:\n" + string.Join("\n", overflow.Select(o => "  " + o)));
            foreach (var url in blocked) text.Append('\n').Append("Blocked: ").Append(url).Append(" (frames load only local files)");
            if (offSystem.Length > 0) text.Append('\n').Append(offSystem);
            foreach (var link in links) text.Append('\n').Append(link);
            return new DesignView(text.ToString(), Convert.ToBase64String(png), console, overflow, blocked, w, h) { Described = described ?? "", Missed = missed, OffSystem = offSystem, MissingLinks = links };
        }, ct);
    }

    /// <summary>For models that do not read images: what the frame shows, region by region; with <paramref name="region"/>,
    /// only that element and what is inside it.</summary>
    public static async Task<string> Describe(string workspace, string path, CancellationToken ct, string? region = null)
    {
        var (w, h) = SizeOf(workspace, path, null);
        return await WithFrame(workspace, path, w, h, 1, async visit =>
        {
            try { return await visit.Page.EvaluateAsync<string>(DescribeScript, region ?? ""); } catch (PlaywrightException) { return ""; }
        }, ct);
    }

    // ── export (§4.6): one exporter for the tab, the card and /design export ─────────────────────────
    public static readonly string[] Formats = ["png", "png2", "pdf", "svg", "html"];

    /// <summary>Writes the frames in one format to <paramref name="outDir"/>: PNG (1× or 2×, one file per frame), PDF (one
    /// page per frame or slide), SVG (SVG frames as they are) or standalone HTML (one file each, assets inlined).</summary>
    public static async Task<DesignExport> Export(string workspace, IReadOnlyList<DesignFrame> frames, string format, string outDir, string? pdfName, CancellationToken ct, bool free = false)
    {
        format = format.Trim().ToLowerInvariant();
        if (!Formats.Contains(format)) throw new ArgumentException("Export as png, pdf, svg or html.");
        if (frames.Count == 0) throw new ArgumentException("There is no frame to export.");
        Directory.CreateDirectory(outDir);
        var written = new List<string>();
        // free: never over an existing file (Downloads): name-2.png, name-3.png…
        string Target(string name) => Path.Combine(outDir, free ? CodeDesign.FreeName(outDir, Path.GetFileNameWithoutExtension(name), Path.GetExtension(name)) : name);
        if (format == "svg")
        {
            var svgs = frames.Where(f => f.Svg).ToArray();
            if (svgs.Length == 0) throw new ArgumentException("SVG exports SVG frames only; this is an HTML frame. Use png, pdf or html.");
            foreach (var f in svgs) { var to = Target(f.Stem + ".svg"); File.Copy(new CodeWorkspace(workspace).Resolve(f.Path), to, true); written.Add(to); }
            return new(written, 0);
        }
        if (format == "html")
        {
            foreach (var f in frames)
            {
                var to = Target(f.Stem + (f.Svg ? ".svg" : ".html"));
                await File.WriteAllTextAsync(to, f.Svg ? File.ReadAllText(new CodeWorkspace(workspace).Resolve(f.Path)) : Standalone(workspace, f.Path), ct);
                written.Add(to);
            }
            return new(written, 0);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(6));
        using var driver = await Playwright.CreateAsync();
        using var stop = deadline.Token.Register(driver.Dispose);
        await using var browser = await CodeIsolatedBrowser.Launch(driver);
        if (format is "png" or "png2")
        {
            float scale = format == "png2" ? 2 : 1;
            foreach (var f in frames)
            {
                var png = await Open(browser, workspace, f.Path, f.Width, f.Height, scale, v => v.Page.ScreenshotAsync(new() { Type = ScreenshotType.Png, Clip = new() { X = 0, Y = 0, Width = f.Width, Height = f.Height } }), deadline.Token);
                var to = Target(f.Stem + (scale == 2 ? "@2x" : "") + ".png");
                await File.WriteAllBytesAsync(to, png, deadline.Token); written.Add(to);
            }
            return new(written, 0);
        }
        // PDF: one page per frame or slide, each the frame's own size. Pages are the frames as rendered.
        var pages = new List<(string Png, int W, int H)>();
        foreach (var f in frames)
        {
            var png = await Open(browser, workspace, f.Path, f.Width, f.Height, 2, v => v.Page.ScreenshotAsync(new() { Type = ScreenshotType.Png, Clip = new() { X = 0, Y = 0, Width = f.Width, Height = f.Height } }), deadline.Token);
            pages.Add((Convert.ToBase64String(png), f.Width, f.Height));
        }
        var html = new StringBuilder("<!doctype html><html><head><style>@page{margin:0}html,body{margin:0;padding:0}");
        for (int i = 0; i < pages.Count; i++) html.Append($"@page p{i}{{size:{pages[i].W}px {pages[i].H}px}}.p{i}{{page:p{i};width:{pages[i].W}px;height:{pages[i].H}px}}");
        html.Append("div{break-after:page;overflow:hidden}div:last-child{break-after:auto}img{display:block;width:100%;height:100%}</style></head><body>");
        for (int i = 0; i < pages.Count; i++) html.Append($"<div class=\"p{i}\"><img src=\"data:image/png;base64,{pages[i].Png}\"></div>");
        html.Append("</body></html>");
        var name = pdfName ?? (frames.Count == 1 ? frames[0].Stem : frames.Select(f => f.Deck).Distinct().Count() == 1 && frames[0].Deck != null ? CodeDesign.StemOf(frames[0].Deck! + ".x") : "design") + ".pdf";
        var pdf = await Open(browser, workspace, frames[0].Path, pages[0].W, pages[0].H, 1, v => v.Page.PdfAsync(new() { PrintBackground = true, PreferCSSPageSize = true }), deadline.Token, html.ToString());
        var target = Target(name);
        await File.WriteAllBytesAsync(target, pdf, deadline.Token);
        written.Add(target);
        return new(written, pages.Count);
    }

    /// <summary>Counts a PDF's pages (its /Type /Page objects).</summary>
    public static int PdfPages(byte[] pdf) => Regex.Matches(Encoding.Latin1.GetString(pdf), @"/Type\s*/Page(?![a-zA-Z])").Count;

    /// <summary>One self-contained HTML file: linked stylesheets and scripts inlined, pictures and fonts as data URLs,
    /// and any reference that would leave the file removed.</summary>
    public static string Standalone(string workspace, string frame)
    {
        var scope = new CodeWorkspace(workspace);
        frame = CodeDesign.Normalize(frame);
        var folder = Path.GetDirectoryName(frame)!.Replace('\\', '/');
        var html = File.ReadAllText(scope.Resolve(frame));
        string? Local(string from, string url)
        {
            if (Regex.IsMatch(url, @"^(data:|#|about:)", RegexOptions.IgnoreCase)) return null;
            if (Regex.IsMatch(url, @"^[a-z][a-z0-9+.-]*:|^//", RegexOptions.IgnoreCase)) return "";
            var clean = url.Split('?', '#')[0];
            try
            {
                var full = Path.GetFullPath(Path.Combine(scope.Root, from.Replace('/', Path.DirectorySeparatorChar), Uri.UnescapeDataString(clean).Replace('/', Path.DirectorySeparatorChar)));
                var relative = scope.Relative(full);
                return File.Exists(scope.Resolve(relative)) ? relative : "";
            }
            catch (Exception e) when (e is CodeWorkspacePathException or ArgumentException or IOException) { return ""; }
        }
        string DataUrl(string relative) => "data:" + Mime(relative) + ";base64," + Convert.ToBase64String(File.ReadAllBytes(scope.Resolve(relative)));
        string Css(string from, string css) => Regex.Replace(css, @"url\(\s*(['""]?)([^'"")]+)\1\s*\)", m =>
        {
            var local = Local(from, m.Groups[2].Value.Trim());
            return local == null ? m.Value : local.Length == 0 ? "url()" : "url(\"" + DataUrl(local) + "\")";
        });
        string CssFile(string relative)
        {
            var css = File.ReadAllText(scope.Resolve(relative));
            var dir = Path.GetDirectoryName(relative)!.Replace('\\', '/');
            css = Regex.Replace(css, @"@import\s+(?:url\()?\s*['""]?([^'"")\s;]+)['""]?\s*\)?\s*;", m => Local(dir, m.Groups[1].Value) is { Length: > 0 } inner ? CssFile(inner) : "");
            return Css(dir, css);
        }
        html = Regex.Replace(html, @"<link\b[^>]*>", m =>
        {
            var tag = m.Value;
            if (!Regex.IsMatch(tag, @"rel\s*=\s*['""]?[^'"">]*stylesheet", RegexOptions.IgnoreCase))
                return Regex.IsMatch(tag, @"rel\s*=\s*['""]?(preconnect|dns-prefetch|preload|prefetch)", RegexOptions.IgnoreCase) || Regex.IsMatch(tag, @"href\s*=\s*['""]?(https?:)?//", RegexOptions.IgnoreCase) ? "" : tag;
            var href = Regex.Match(tag, @"href\s*=\s*(['""])(.*?)\1", RegexOptions.IgnoreCase);
            if (!href.Success) return "";
            return Local(folder, href.Groups[2].Value) is { Length: > 0 } local ? "<style>\n" + CssFile(local) + "\n</style>" : "";
        }, RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"<script\b([^>]*)\bsrc\s*=\s*(['""])(.*?)\2([^>]*)>\s*</script>", m =>
            Local(folder, m.Groups[3].Value) is { Length: > 0 } local ? "<script" + m.Groups[1].Value + m.Groups[4].Value + ">\n" + File.ReadAllText(scope.Resolve(local)).Replace("</script", "<\\/script") + "\n</script>" : "", RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"<style\b([^>]*)>(.*?)</style>", m => "<style" + m.Groups[1].Value + ">" + Css(folder, m.Groups[2].Value) + "</style>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        html = Regex.Replace(html, @"\b(src|poster|href|xlink:href)\s*=\s*(['""])(.*?)\2", m =>
        {
            if (m.Groups[1].Value.Equals("href", StringComparison.OrdinalIgnoreCase) && !Regex.IsMatch(m.Groups[3].Value, @"\.(png|jpe?g|gif|webp|svg|ico)$", RegexOptions.IgnoreCase))
                return Regex.IsMatch(m.Groups[3].Value, @"^[a-z][a-z0-9+.-]*:|^//", RegexOptions.IgnoreCase) && !m.Groups[3].Value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && !m.Groups[3].Value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? m.Groups[1].Value + "=\"#\"" : m.Value;
            var local = Local(folder, m.Groups[3].Value);
            return local == null ? m.Value : local.Length == 0 ? m.Groups[1].Value + "=\"\"" : m.Groups[1].Value + "=\"" + DataUrl(local) + "\"";
        }, RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"\bstyle\s*=\s*(['""])(.*?)\1", m => "style=" + m.Groups[1].Value + Css(folder, m.Groups[2].Value) + m.Groups[1].Value, RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return html;
    }

    /// <summary>Whether HTML refers to anything outside itself (a link, script, picture, font or url() that is not a
    /// data URL or an in-page anchor).</summary>
    public static bool HasExternalReferences(string html) =>
        Regex.IsMatch(html, @"\b(src|href|poster|xlink:href)\s*=\s*(['""])(?!data:|#|\2|mailto:)[^'""]+\2", RegexOptions.IgnoreCase)
        || Regex.IsMatch(html, @"url\(\s*['""]?(?!data:|['""]?\))[^)'""]+", RegexOptions.IgnoreCase)
        || Regex.IsMatch(html, @"@import", RegexOptions.IgnoreCase);

    /// <summary>The CLI's pictures: each frame rendered at 1× to .mason/out/{stem}.png.</summary>
    public static Task<DesignExport> Pictures(string workspace, IReadOnlyList<DesignFrame> frames, CancellationToken ct) =>
        Export(workspace, frames, "png", Path.Combine(workspace, ".mason", "out"), null, ct);

    // ── browse_page capture (§3) ───────────────────────────────────────────────────────────────────
    /// <summary>Clones the element with its computed styles inlined (only where they differ from the element's defaults),
    /// and lists the pictures it uses.</summary>
    internal const string CaptureScript = """
        (selector) => {
          let root; try { root = document.querySelector(selector); } catch (e) { return JSON.stringify({ error: 'the selector is not valid CSS' }); }
          if (!root) return JSON.stringify({ error: 'nothing on the page matches' });
          const sandbox = document.createElement('div'); sandbox.style.cssText = 'all:initial;position:absolute;left:-99999px;top:0;'; document.body.appendChild(sandbox);
          const defaults = {}, pictures = [];
          const base = tag => { if (!defaults[tag]) { const d = document.createElement(tag); sandbox.appendChild(d); const s = getComputedStyle(d), o = {}; for (const p of s) o[p] = s.getPropertyValue(p); defaults[tag] = o; } return defaults[tag]; };
          const all = [root, ...root.querySelectorAll('*')].slice(0, 600);
          const clone = root.cloneNode(true), copies = [clone, ...clone.querySelectorAll('*')].slice(0, 600);
          all.forEach((e, i) => {
            const c = copies[i]; if (!c) return;
            const s = getComputedStyle(e), d = base(e.tagName.toLowerCase()), parts = [];
            for (const p of s) { const v = s.getPropertyValue(p); if (v !== d[p] && !p.startsWith('--') && !/^(inline-size|block-size|transition|animation)/.test(p)) parts.push(p + ':' + v); }
            c.setAttribute('style', parts.join(';')); c.removeAttribute('class');
            if (e.tagName === 'IMG' && e.currentSrc) { pictures.push(e.currentSrc); c.setAttribute('src', e.currentSrc); c.removeAttribute('srcset'); }
            const bg = s.backgroundImage; const m = bg && bg.match(/url\("?([^")]+)"?\)/); if (m) pictures.push(m[1]);
          });
          sandbox.remove();
          return JSON.stringify({ html: clone.outerHTML, count: all.length, pictures: [...new Set(pictures)] });
        }
        """;

    /// <summary>Saves the pictures a capture uses under design/assets/ and points the HTML at them. Pictures that are
    /// project files or data URLs are saved; anything else is left out.</summary>
    internal static (string Html, int Saved) SaveCaptured(CodeWorkspace scope, string origin, string html, IEnumerable<string> pictures, bool write)
    {
        int saved = 0;
        var assets = Path.Combine(scope.Root, CodeDesign.Folder, "assets");
        foreach (var url in pictures.Take(60))
        {
            byte[]? bytes = null; string name;
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var m = Regex.Match(url, @"^data:image/(\w+)[^,]*;base64,(.+)$", RegexOptions.Singleline);
                if (!m.Success) continue;
                try { bytes = Convert.FromBase64String(m.Groups[2].Value); } catch (FormatException) { continue; }
                name = "captured-" + CodeProtocol.Hash(bytes)[..10] + "." + (m.Groups[1].Value == "svg+xml" ? "svg" : m.Groups[1].Value);
            }
            else if (url.StartsWith(origin + "/", StringComparison.OrdinalIgnoreCase))
            {
                try { var full = scope.Resolve(Uri.UnescapeDataString(new Uri(url).AbsolutePath.TrimStart('/'))); if (!File.Exists(full)) continue; bytes = File.ReadAllBytes(full); name = Path.GetFileName(full); }
                catch (Exception e) when (e is CodeWorkspacePathException or IOException or UriFormatException or UnauthorizedAccessException) { continue; }
            }
            else continue;
            if (write)
            {
                Directory.CreateDirectory(assets);
                File.WriteAllBytes(Path.Combine(assets, name), bytes);
            }
            html = html.Replace(url, "assets/" + name);
            saved++;
        }
        return (html, saved);
    }
}
