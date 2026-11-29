using System.Collections.Concurrent;
using Microsoft.Playwright;

namespace Mason.Code;

internal static class CodeBrowserVerification
{
    sealed class ScriptFailure(string message, string? path,int? line,string error) : Exception(message)
    {
        public string? Path {get;}=path;
        public int? Line {get;}=line;
        public string Error {get;}=error;
    }
    const string Origin = "https://workspace.mason.invalid";
    const string Policy = "default-src 'none'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'none'; frame-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; worker-src 'none'; sandbox allow-scripts allow-same-origin";
    static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"]="text/html", [".htm"]="text/html", [".js"]="text/javascript", [".mjs"]="text/javascript",
        [".css"]="text/css", [".png"]="image/png", [".jpg"]="image/jpeg", [".jpeg"]="image/jpeg",
        [".webp"]="image/webp", [".gif"]="image/gif", [".svg"]="image/svg+xml", [".ico"]="image/x-icon",
        [".woff"]="font/woff", [".woff2"]="font/woff2"
    };

    internal sealed record Candidate(string Path,byte[] Content);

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

    public static async Task<Dictionary<AcceptanceCheck, AcceptanceResult>> Run(CodeWorkspace scope, AcceptanceCheck[] checks, CancellationToken ct,Candidate? candidate=null)
    {
        var results = new Dictionary<AcceptanceCheck, AcceptanceResult>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(checks.Any(c=>c.Application!=null)?TimeSpan.FromMinutes(6):TimeSpan.FromMinutes(2));
        try
        {
            using var driver = await Playwright.CreateAsync();
            using var stop = deadline.Token.Register(driver.Dispose);
            deadline.Token.ThrowIfCancellationRequested();
            await using var browser = await Launch(driver);
            foreach (var check in checks)
            {
                try
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    var url = Url(scope, check.Path);
                    string observed="";
                    foreach (var width in new[] { 390, 1280 })
                        observed=await Observe(browser, scope, check, url, width,deadline.Token,candidate:candidate);
                    results[check] = new(check, true, $"{check.Path} · Edge {browser.Version} · 390px and 1280px · {observed}");
                }
                catch (Exception e) when (!deadline.IsCancellationRequested) { results[check] = Failed(check, e); }
            }
        }
        catch (Exception e)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var c in checks) results.TryAdd(c, Failed(c, deadline.IsCancellationRequested ? new TimeoutException("Browser verification exceeded its time budget.") : e));
        }
        return results;
    }

    static string Url(CodeWorkspace scope,string path) => Origin + "/" + string.Join("/",scope.Relative(scope.Resolve(path)).Split('/').Select(Uri.EscapeDataString));

    public static async Task<DesktopFrame> CaptureVerifiedState(CodeWorkspace scope,AcceptanceCheck check,CancellationToken ct)
    {
        using var driver=await Playwright.CreateAsync();using var stop=ct.Register(driver.Dispose);await using var browser=await Launch(driver);
        DesktopFrame? frame=null;
        await Observe(browser,scope,check,Url(scope,check.Path),1280,ct,capture:value=>frame=value);
        return frame??throw new InvalidDataException("No visual evidence was captured.");
    }

    internal static async Task<string> Interact(CodeWorkspace scope,string path,Func<IPage,CancellationToken,Task<string>> act,CancellationToken ct,CodePreviewServer? live=null,string? application=null,List<string>? scriptErrors=null)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        using var driver=await Playwright.CreateAsync();
        using var stop=deadline.Token.Register(driver.Dispose);
        await using var browser=await Launch(driver);
        var url=live!=null && path=="/"?Origin+"/":Url(scope,path);
        return await Observe(browser,scope,new AcceptanceCheck(1,"Interactive project browser","browser_flow",path,"",""){Application=application},url,1280,deadline.Token,act,live,scriptErrors:scriptErrors);
    }

    static Task<IBrowser> Launch(IPlaywright driver)
    {
            var edge = new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles }
                .Select(folder => Path.Combine(Environment.GetFolderPath(folder), "Microsoft", "Edge", "Application", "msedge.exe")).FirstOrDefault(File.Exists)
                ?? throw new FileNotFoundException("Microsoft Edge is required for browser acceptance checks.");
            return driver.Chromium.LaunchAsync(new() { ExecutablePath = edge, Headless = true, ChromiumSandbox = true, Timeout = 15000,
                Args = ["--disable-extensions", "--disable-background-networking", "--disable-sync", "--disable-quic", "--disable-features=ExternalProtocolDialogShowAlwaysOpenCheckbox",
                    "--force-webrtc-ip-handling-policy=disable_non_proxied_udp", "--proxy-server=http://discard.invalid:9", "--proxy-bypass-list=<-loopback>", "--host-resolver-rules=MAP * ~NOTFOUND"] });
    }
    static AcceptanceResult Failed(AcceptanceCheck c, Exception e)
    {
        var reason = e.Message.Split('\n')[0].Trim();
        var assertion = c.Kind == "browser_click" ? $"click '{c.Target}' and observe new visible text '{c.Expected}'" : c.Expected;
        var script=e as ScriptFailure;
        return new(c,false,$"{c.Path} · {assertion} · {reason[..Math.Min(350,reason.Length)]}") {ScriptPath=script?.Path,ScriptLine=script?.Line,ScriptError=script?.Error};
    }

    static async Task<string> Observe(IBrowser browser, CodeWorkspace scope, AcceptanceCheck check, string url, int width,CancellationToken ct,Func<IPage,CancellationToken,Task<string>>? interact=null,CodePreviewServer? live=null,Candidate? candidate=null,Action<DesktopFrame>? capture=null,List<string>? scriptErrors=null)
    {
        // With scriptErrors, errors are collected and reported instead of ending the observation (check_page reports them).
        var allScript=new ConcurrentQueue<string>();
        await using var app=check.Application==null?null:await CodeVerificationApp.Start(scope,check.Application,ct,candidate);
        await using var context = await browser.NewContextAsync(new() { Offline = true, ServiceWorkers = ServiceWorkerPolicy.Block,
            AcceptDownloads = false, ViewportSize = new() { Width = width, Height = 850 } });
        var errors = new ConcurrentQueue<string>();
        var staticFiles = new ConcurrentDictionary<string,string>(StringComparer.Ordinal);
        ScriptFailure? scriptFailure = null;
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
                    request.Frame.ParentFrame != null || app==null && live==null && (request.Method!="GET" || check.Kind!="browser_flow" && request.IsNavigationRequest && request.Url != url))
                    throw new InvalidDataException("Page requested a resource outside the isolated verification page.");
                if(app!=null || live!=null)
                {
                    var response=live!=null?await live.Request(request,uri,ct):await app!.Request(request,uri,ct);
                    if(Interlocked.Add(ref served,response.Body.Length)>16*1024*1024) throw new InvalidDataException("App exceeded response budget.");
                    response.Headers["Content-Security-Policy"]=Policy.Replace("connect-src 'none'","connect-src 'self'").Replace("form-action 'none'","form-action 'self'").Replace("sandbox allow-scripts","sandbox allow-forms allow-scripts");
                    response.Headers["X-Content-Type-Options"]="nosniff";
                    await route.FulfillAsync(new(){Status=response.Status,BodyBytes=response.Body,Headers=response.Headers});
                    return;
                }
                var path = scope.Resolve(Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')));
                if (!Types.TryGetValue(Path.GetExtension(path), out var type)) throw new InvalidDataException("Unsupported browser asset type.");
                var relative=scope.Relative(path);
                using Stream input = candidate!=null && relative.Equals(candidate.Path,StringComparison.OrdinalIgnoreCase)
                    ? new MemoryStream(candidate.Content,false) : File.OpenRead(path);
                if (input.Length > 4*1024*1024 || Interlocked.Add(ref served, input.Length) > 16*1024*1024)
                    throw new InvalidDataException("Page exceeded the verification asset budget.");
                var bytes = new byte[checked((int)input.Length)];
                await input.ReadExactlyAsync(bytes);
                staticFiles[uri.GetLeftPart(UriPartial.Path)]=scope.Relative(path);
                await route.FulfillAsync(new() { Status = 200, BodyBytes = bytes, ContentType = type,
                    Headers = new Dictionary<string,string> { ["Content-Security-Policy"] = Policy, ["X-Content-Type-Options"]="nosniff", ["Referrer-Policy"]="no-referrer" } });
            }
            catch (Exception e)
            {
                Record(e.Message);
                try { await route.AbortAsync(); } catch (PlaywrightException) { }
            }
        });
        if (check.Kind == "browser_canvas" || interact != null) await context.AddInitScriptAsync(CanvasReadback);
        var page = await context.NewPageAsync();
        string? dialogMessage=null;
        string? suppressedDialog=null;
        page.Console += (_,entry) => {
            if(entry.Text.Contains("allow-modals",StringComparison.OrdinalIgnoreCase))
                suppressedDialog=entry.Text[..Math.Min(entry.Text.Length,250)];
        };
        page.Dialog += async (_,dialog) => { dialogMessage=dialog.Message[..Math.Min(160,dialog.Message.Length)]; try{await dialog.DismissAsync();}catch(PlaywrightException){} };
        // Edge can omit the stack for a parse error. The runtime event still carries the
        // resource URL and zero-based line/column separately from the exception stack.
        var runtime=await context.NewCDPSessionAsync(page);
        runtime.Event("Runtime.exceptionThrown").OnEvent+=(_,data)=>{
            if(data is not {} json || !json.TryGetProperty("exceptionDetails",out var details))return;
            var source=details;
            if(details.TryGetProperty("stackTrace",out var stack) && stack.TryGetProperty("callFrames",out var frames) && frames.GetArrayLength()>0)
                source=frames[0];
            string? path=null;
            if(source.TryGetProperty("url",out var name) && Uri.TryCreate(name.GetString(),UriKind.Absolute,out var uri))
                staticFiles.TryGetValue(uri.GetLeftPart(UriPartial.Path),out path);
            var where=path??check.Path;
            int? sourceLine=null;
            if(source.TryGetProperty("lineNumber",out var line) && source.TryGetProperty("columnNumber",out var column))
            {
                sourceLine=line.GetInt32()+1;
                where+=$":{sourceLine}:{column.GetInt32()+1}";
            }
            var message=details.TryGetProperty("exception",out var ex) && ex.TryGetProperty("description",out var description)
                ? description.GetString() : details.GetProperty("text").GetString();
            var reason=(message??"Uncaught error").Split('\n')[0].Trim();
            allScript.Enqueue($"JavaScript error at {where}: {reason}");
            Interlocked.CompareExchange(ref scriptFailure,new ScriptFailure($"JavaScript error at {where}: {reason}",path??(app==null?check.Path:null),sourceLine,reason[..Math.Min(240,reason.Length)]),null);
        };
        await runtime.SendAsync("Runtime.enable");
        page.PageError+=(_,message)=>Record("JavaScript error: "+message);
        page.Popup += (_, _) => Record("Unexpected popup during browser verification.");
        page.SetDefaultTimeout(2200);
        try { await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.Load, Timeout = 15000 }); }
        catch(PlaywrightException e) when(errors.TryPeek(out var cause)) {
            throw new InvalidDataException("Page load failed: "+cause,e);
        }
        if(scriptErrors==null){
            if(scriptFailure!=null)throw scriptFailure;
            if (errors.TryPeek(out var loadError)) throw new InvalidDataException(loadError);
        }
        ILocator VisibleText() => page.GetByText(check.Expected, new() { Exact = true }).Filter(new() { Visible = true });
        string observed=check.Expected;
        if(interact!=null) observed=await interact(page,ct);
        else switch (check.Kind)
        {
            case "browser_load": break;
            case "browser_flow":
                try { observed=await BrowserContract.Observe(page,check.Steps!,ct,app); }
                catch(Exception) when(!ct.IsCancellationRequested && scriptFailure!=null) {throw scriptFailure;}
                break;
            case "browser_layout":
                if (!await page.Locator("body").IsVisibleAsync() || string.IsNullOrWhiteSpace(await page.Locator("body").InnerTextAsync()) ||
                    !await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= innerWidth + 1"))
                    throw new InvalidDataException($"Page was empty or overflowed horizontally at {width}px.");
                break;
            case "browser_heading":
                await page.GetByRole(AriaRole.Heading, new() { Name = check.Expected, Exact = true }).First.WaitForAsync();
                break;
            case "browser_click":
                if (await VisibleText().CountAsync() != 0) throw new InvalidDataException($"The expected result '{check.Expected}' was already visible before the click.");
                var control = page.GetByRole(AriaRole.Button, new() { Name = check.Target, Exact = true })
                    .Or(page.GetByRole(AriaRole.Link, new() { Name = check.Target, Exact = true }));
                // A bare number n (2–20) after clicking is a count: click n times, then look. "Click Add → 2" means two clicks.
                int clicks = CodeAcceptance.ClicksFor(check.Expected);
                try { for (int n = 0; n < clicks; n++) await control.ClickAsync(); }
                catch (Exception e) when (e is TimeoutException or PlaywrightException) { throw new InvalidDataException($"No unique clickable button or link named '{check.Target}' at {width}px."); }
                try { await VisibleText().First.WaitForAsync(); }
                catch (TimeoutException) {
                    if(scriptFailure!=null)throw scriptFailure;
                    var body=System.Text.RegularExpressions.Regex.Replace(await page.Locator("body").InnerTextAsync(),@"\s+"," ").Trim();
                    throw new InvalidDataException($"Clicked '{check.Target}' {(clicks == 1 ? "once" : clicks + " times")} at {width}px. The page never displayed '{check.Expected}'."+
                    (dialogMessage!=null?$" JavaScript dialog: '{dialogMessage}'. The check requires visible text in the page.":
                     suppressedDialog!=null?" JavaScript dialog blocked by browser: "+suppressedDialog:"")+
                    (errors.TryPeek(out var scriptError)?" Page error: "+scriptError:"")+
                    $" Visible page text: {body[..Math.Min(300,body.Length)]}."); }
                break;
            case "browser_text":
                await VisibleText().First.WaitForAsync();
                break;
            case "browser_canvas":
                // Give requestAnimationFrame loops time to draw, then count the colours each visible canvas shows.
                await page.WaitForTimeoutAsync(1500);
                observed = CanvasVerdict(await page.EvaluateAsync<string>(CanvasSample), width);
                break;
            default: throw new InvalidDataException("Unknown browser acceptance operation.");
        }
        if (page.Url != url && (check.Kind!="browser_flow" || !Uri.TryCreate(page.Url,UriKind.Absolute,out var final) || final.GetLeftPart(UriPartial.Authority)!=Origin)) throw new InvalidDataException("The page navigated away from the verification target.");
        if(scriptErrors!=null){
            scriptErrors.AddRange(allScript.Distinct().Take(20));
            scriptErrors.AddRange(errors.Where(e=>allScript.IsEmpty || !e.StartsWith("JavaScript error",StringComparison.Ordinal)));
        }
        else{
            if(scriptFailure!=null)throw scriptFailure;
            if (errors.TryPeek(out var error)) throw new InvalidDataException(error);
        }
        if(capture!=null){
            var bytes=await page.ScreenshotAsync(new(){Type=ScreenshotType.Jpeg,Quality=70,Timeout=6000});
            if(bytes.Length>2*1024*1024)throw new InvalidDataException("Visual evidence exceeds 2 MiB.");
            capture(new(width,850,CodeProtocol.Hash(bytes),Convert.ToBase64String(bytes)));
        }
        return app==null ? observed : observed+" · app: "+app.Observations;
    }
}

