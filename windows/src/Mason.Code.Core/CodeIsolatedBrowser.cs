using System.Collections.Concurrent;
using Microsoft.Playwright;

namespace Mason.Code;

/// <summary>A project page in a disposable offline headless Edge with a fresh profile, for the browser tools the model
/// calls (check_page, browse_page). Only files of the workspace, or a preview server's responses, reach the page.</summary>
internal static class CodeIsolatedBrowser
{
    internal const string Origin = "https://workspace.mason.invalid";
    const string Policy = "default-src 'none'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'none'; frame-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; worker-src 'none'; sandbox allow-scripts allow-same-origin";
    static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"]="text/html", [".htm"]="text/html", [".js"]="text/javascript", [".mjs"]="text/javascript",
        [".css"]="text/css", [".png"]="image/png", [".jpg"]="image/jpeg", [".jpeg"]="image/jpeg",
        [".webp"]="image/webp", [".gif"]="image/gif", [".svg"]="image/svg+xml", [".ico"]="image/x-icon",
        [".woff"]="font/woff", [".woff2"]="font/woff2"
    };

    /// <summary>Runs before the page's own scripts: WebGL keeps its last frame so it can be read back, and Mason notes whether WebGL was available at all.
    /// The same script is used by macOS and Linux (their harness injects it).</summary>
    internal const string CanvasReadback = """
        (()=>{const g=HTMLCanvasElement.prototype.getContext;HTMLCanvasElement.prototype.getContext=function(t,o){
        const gl=/^(?:webgl2?|experimental-webgl)$/.test(String(t));if(gl)o=Object.assign({},o,{preserveDrawingBuffer:true});
        const c=g.call(this,t,o);if(gl&&window.__masonWebgl!=='ok')window.__masonWebgl=c?'ok':'unavailable';return c;};})();
        """;
    /// <summary>Colours (to 5 bits a channel, at most 64 counted) in each visible canvas, as JSON.</summary>
    internal const string CanvasSample = """
        () => { const out=[]; for (const c of document.querySelectorAll('canvas')) { const r=c.getBoundingClientRect(), st=getComputedStyle(c);
          if (r.width<2||r.height<2||st.visibility==='hidden'||st.display==='none') continue;
          const w=Math.min(c.width,256), h=Math.min(c.height,256); if(!w||!h){out.push({id:c.id||'',colors:0});continue;}
          const t=document.createElement('canvas'); t.width=w; t.height=h; const g=t.getContext('2d');
          try { g.drawImage(c,0,0,w,h); } catch(e) { out.push({id:c.id||'',colors:0,error:String(e)}); continue; }
          const d=g.getImageData(0,0,w,h).data, s=new Set(); for(let i=0;i<d.length&&s.size<64;i+=4) s.add((d[i]>>3)<<10|(d[i+1]>>3)<<5|(d[i+2]>>3));
          out.push({id:c.id||'',colors:s.size}); }
          return JSON.stringify({webgl:window.__masonWebgl||'',canvases:out}); }
        """;

    /// <summary>Passes when a visible canvas shows at least two colours; a canvas cleared to one colour draws nothing.</summary>
    internal static string CanvasVerdict(string sample, int width)
    {
        using var json = System.Text.Json.JsonDocument.Parse(sample);
        var webgl = json.RootElement.GetProperty("webgl").GetString();
        var canvases = json.RootElement.GetProperty("canvases").EnumerateArray().Select(c => (Id: c.GetProperty("id").GetString() ?? "", Colors: c.GetProperty("colors").GetInt32())).ToArray();
        if (webgl == "unavailable") throw new InvalidDataException("The page asked for WebGL and the check browser could not provide it, so the canvas could not be checked.");
        if (canvases.Length == 0) throw new InvalidDataException($"No visible canvas at {width}px.");
        var best = canvases.MaxBy(c => c.Colors);
        string name = best.Id.Length > 0 ? "canvas #" + best.Id : "the canvas";
        if (best.Colors < 2) throw new InvalidDataException($"{char.ToUpper(name[0]) + name[1..]} shows a single colour at {width}px: nothing visible is drawn.");
        return $"{name} draws {(best.Colors >= 64 ? "64+" : best.Colors.ToString())} colours";
    }

    static string Url(CodeWorkspace scope,string path) => Origin + "/" + string.Join("/",scope.Relative(scope.Resolve(path)).Split('/').Select(Uri.EscapeDataString));

    /// <summary>Opens the page at 1280 px and hands it to <paramref name="act"/>. With <paramref name="scriptErrors"/>,
    /// the page's errors are collected there instead of ending the visit.</summary>
    internal static async Task<string> Interact(CodeWorkspace scope,string path,Func<IPage,CancellationToken,Task<string>> act,CancellationToken ct,CodePreviewServer? live=null,List<string>? scriptErrors=null,List<string>? console=null)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        using var driver=await Playwright.CreateAsync();
        using var stop=deadline.Token.Register(driver.Dispose);
        await using var browser=await Launch(driver);
        return await Visit(browser,scope,path,1280,act,deadline.Token,live,scriptErrors,console);
    }

    /// <summary>What a visit says when the page went to another site: only the project's own pages are read.</summary>
    internal const string Left = "The page navigated away from the project.";

    /// <summary>Checks put another program in Edge's place.</summary>
    internal static string? Program { get; set; }
    internal static async Task<IBrowser> Launch(IPlaywright driver)
    {
        var edge = Program ?? new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles }
            .Select(folder => Path.Combine(Environment.GetFolderPath(folder), "Microsoft", "Edge", "Application", "msedge.exe")).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("Microsoft Edge is required to open a page in the isolated browser.");
        var options = new BrowserTypeLaunchOptions { ExecutablePath = edge, Headless = true, ChromiumSandbox = true, Timeout = 15000,
            Args = ["--disable-extensions", "--disable-background-networking", "--disable-sync", "--disable-quic", "--disable-features=ExternalProtocolDialogShowAlwaysOpenCheckbox",
                "--force-webrtc-ip-handling-policy=disable_non_proxied_udp", "--proxy-server=http://discard.invalid:9", "--proxy-bypass-list=<-loopback>", "--host-resolver-rules=MAP * ~NOTFOUND",
                // WebGL draws in software, the same on every computer. Without a GPU (a VM, a CI runner) Edge otherwise
                // falls back to Windows' WARP renderer, which leaves a WebGL canvas one colour, so a page that draws
                // would be reported as blank. Only the project's own pages are opened here, offline.
                "--use-angle=swiftshader", "--enable-unsafe-swiftshader"] };
        try { return await driver.Chromium.LaunchAsync(options); }
        // Its own words are about a closed page, with the whole command line under them.
        catch (Exception e) when (e is PlaywrightException or TimeoutException) { throw new IOException("Microsoft Edge could not be started, so the page was not opened.", e); }
    }

    /// <summary>One visit of a page in a fresh offline context at the given width.</summary>
    internal static async Task<string> Visit(IBrowser browser, CodeWorkspace scope, string path, int width, Func<IPage,CancellationToken,Task<string>> act, CancellationToken ct, CodePreviewServer? live=null, List<string>? scriptErrors=null, List<string>? console=null)
    {
        var url=live!=null && path=="/"?Origin+"/":Url(scope,path);
        var allScript=new ConcurrentQueue<string>();
        await using var context = await browser.NewContextAsync(new() { Offline = true, ServiceWorkers = ServiceWorkerPolicy.Block,
            AcceptDownloads = false, ViewportSize = new() { Width = width, Height = 850 } });
        var errors = new ConcurrentQueue<string>();
        var staticFiles = new ConcurrentDictionary<string,string>(StringComparer.Ordinal);
        string? scriptFailure = null;
        void Record(string error) { if (errors.IsEmpty) errors.Enqueue(error); }
        long served = 0;
        int requests = 0;
        await context.RouteWebSocketAsync("**/*", socket => socket.CloseAsync());
        await context.RouteAsync("**/*", async route =>
        {
            try
            {
                var request = route.Request;
                var uri = new Uri(request.Url);
                if (Interlocked.Increment(ref requests) > 150 || uri.GetLeftPart(UriPartial.Authority) != Origin ||
                    request.Frame.ParentFrame != null || live==null && request.Method!="GET")
                    throw new InvalidDataException("Page requested a resource outside the isolated page.");
                if(live!=null)
                {
                    var response=await live.Request(request,uri,ct);
                    if(Interlocked.Add(ref served,response.Body.Length)>16*1024*1024) throw new InvalidDataException("App exceeded response budget.");
                    response.Headers["Content-Security-Policy"]=Policy.Replace("connect-src 'none'","connect-src 'self'").Replace("form-action 'none'","form-action 'self'").Replace("sandbox allow-scripts","sandbox allow-forms allow-scripts");
                    response.Headers["X-Content-Type-Options"]="nosniff";
                    await route.FulfillAsync(new(){Status=response.Status,BodyBytes=response.Body,Headers=response.Headers});
                    return;
                }
                var file = scope.Resolve(Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')));
                if (!Types.TryGetValue(Path.GetExtension(file), out var type)) throw new InvalidDataException("Unsupported browser asset type.");
                using Stream input = File.OpenRead(file);
                if (input.Length > 4*1024*1024 || Interlocked.Add(ref served, input.Length) > 16*1024*1024)
                    throw new InvalidDataException("Page exceeded the asset budget.");
                var bytes = new byte[checked((int)input.Length)];
                await input.ReadExactlyAsync(bytes);
                staticFiles[uri.GetLeftPart(UriPartial.Path)]=scope.Relative(file);
                await route.FulfillAsync(new() { Status = 200, BodyBytes = bytes, ContentType = type,
                    Headers = new Dictionary<string,string> { // Permit the fixture's submit listener to run. form-action 'none' still blocks navigation.
                        ["Content-Security-Policy"] = Policy, ["X-Content-Type-Options"]="nosniff", ["Referrer-Policy"]="no-referrer" } });
            }
            catch (Exception e)
            {
                Record(e.Message);
                try { await route.AbortAsync(); } catch (PlaywrightException) { }
            }
        });
        await context.AddInitScriptAsync(CanvasReadback);
        var page = await context.NewPageAsync();
        page.Dialog += async (_,dialog) => { try{await dialog.DismissAsync();}catch(PlaywrightException){} };
        // Edge can omit the stack for a parse error. The runtime event still carries the
        // resource URL and zero-based line/column separately from the exception stack.
        var runtime=await context.NewCDPSessionAsync(page);
        runtime.Event("Runtime.exceptionThrown").OnEvent+=(_,data)=>{
            if(data is not {} json || !json.TryGetProperty("exceptionDetails",out var details))return;
            var source=details;
            if(details.TryGetProperty("stackTrace",out var stack) && stack.TryGetProperty("callFrames",out var frames) && frames.GetArrayLength()>0)
                source=frames[0];
            string? known=null;
            if(source.TryGetProperty("url",out var name) && Uri.TryCreate(name.GetString(),UriKind.Absolute,out var uri))
                staticFiles.TryGetValue(uri.GetLeftPart(UriPartial.Path),out known);
            var where=known??path;
            if(source.TryGetProperty("lineNumber",out var line) && source.TryGetProperty("columnNumber",out var column))
                where+=$":{line.GetInt32()+1}:{column.GetInt32()+1}";
            var message=details.TryGetProperty("exception",out var ex) && ex.TryGetProperty("description",out var description)
                ? description.GetString() : details.GetProperty("text").GetString();
            var reason=(message??"Uncaught error").Split('\n')[0].Trim();
            allScript.Enqueue($"JavaScript error at {where}: {reason}");
            Interlocked.CompareExchange(ref scriptFailure,$"JavaScript error at {where}: {reason}",null);
        };
        await runtime.SendAsync("Runtime.enable");
        page.PageError+=(_,message)=>Record("JavaScript error: "+message);
        // computer-use.md §6: check_page reports the page's console messages too.
        // Edge's notice about Mason's own sandbox policy (Policy above) is not the page's; everything else is reported.
        if(console!=null)page.Console+=(_,message)=>{if(message.Type=="warning" && message.Text.Contains("sandbox attribute",StringComparison.Ordinal))return;lock(console)if(console.Count<40)console.Add(message.Type+": "+(message.Text.Length>300?message.Text[..300]+"…":message.Text));};
        page.Popup += (_, _) => Record("Unexpected popup in the isolated browser.");
        page.SetDefaultTimeout(2200);
        string? stuck=null;
        await using var watch=new CodePageWatch(page,runtime,said=>stuck=said);
        try { await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.Load, Timeout = 15000 }); }
        catch(PlaywrightException e) when(errors.TryPeek(out var cause)) {
            throw new InvalidDataException("Page load failed: "+cause,e);
        }
        void ThrowPageErrors()
        {
            if(stuck!=null)throw new InvalidDataException(stuck);
            if(scriptFailure!=null)throw new InvalidDataException(scriptFailure);
            if (errors.TryPeek(out var error)) throw new InvalidDataException(error);
        }
        if(scriptErrors==null)ThrowPageErrors();
        string observed;
        try { observed=await act(page,ct); }
        catch(Exception) when(scriptErrors==null && !ct.IsCancellationRequested && (stuck??scriptFailure)!=null) { throw new InvalidDataException(stuck??scriptFailure); }
        bool away = page.Url != url && (!Uri.TryCreate(page.Url,UriKind.Absolute,out var final) || final.GetLeftPart(UriPartial.Authority)!=Origin);
        if (away && scriptErrors == null) throw new InvalidDataException(Left);
        if (away) scriptErrors!.Add(Left);
        if(scriptErrors!=null){
            if(stuck!=null)scriptErrors.Add(stuck);
            scriptErrors.AddRange(allScript.Distinct().Take(20));
            scriptErrors.AddRange(errors.Where(e=>allScript.IsEmpty || !e.StartsWith("JavaScript error",StringComparison.Ordinal)));
        }
        else ThrowPageErrors();
        return observed;
    }
}
