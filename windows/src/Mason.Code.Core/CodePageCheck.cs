using System.Text;
using System.Text.Json;

namespace Mason.Code;

/// <summary>browse_page (and the older check_page): loads one of the project's HTML pages in an isolated Edge, carries out
/// the model's steps in order and reports what happened in plain text, the same report macOS and Linux give.</summary>
public static class CodePageCheck
{
    public const int MaxSteps = 40, MaxControls = 60, MaxText = 4000;
    public static readonly string[] Actions = ["click", "fill", "expect_text", "expect_no_text", "expect_heading", "expect_canvas", "wait", "scroll", "press", "hover", "screenshot", "load", "look", "console", "capture"];
    /// <summary>The step actions browse_page offers (harness-like-codex-claude.md §3): every check_page step, with type as
    /// the name for fill, and capture (design-tools.md §3).</summary>
    public static readonly string[] Offered = ["load", "look", "click", "type", "scroll", "press", "hover", "screenshot", "console", "wait", "expect_text", "expect_no_text", "expect_heading", "expect_canvas", "capture"];

    public sealed record Step(string Action, string? Text, string? Selector, string? Value, int? Ms, string? Key = null, int? Dy = null);
    public sealed record StepResult(string Action, bool Ok, string Detail);
    public sealed record Result(bool Passed, IReadOnlyList<StepResult> Steps, IReadOnlyList<string> Errors, IReadOnlyList<string> Controls, string Title, string Text, string? Canvas)
    {
        /// <summary>computer-use.md §6: the page's console messages (log, warning, error…).</summary>
        public IReadOnlyList<string> Console { get; init; } = [];
        /// <summary>computer-use.md §6: the last screenshot step's picture, base64 PNG, for a model that reads images.</summary>
        public string? Screenshot { get; init; }
        /// <summary>design-tools.md §3: each capture step's result line and the element's HTML with its styles inlined.</summary>
        public IReadOnlyList<(string Line, string Html)> Captured { get; init; } = [];
    }

    /// <summary>Reads steps_json: a JSON array of steps, each {"action":...} with text or selector, value or ms as the action needs.</summary>
    public static Step[] ParseSteps(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        JsonDocument document;
        try { document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 }); }
        catch (JsonException) { throw new ArgumentException(Shape); }
        using (document) return ParseSteps(document.RootElement);
    }
    const string Shape = "steps must be a list of steps such as [{\"action\":\"click\",\"text\":\"Add\"},{\"action\":\"expect_text\",\"text\":\"Saved\"}]. Leave it out, or use [], to only load the page.";
    /// <summary>browse_page's steps: a list of {"action":…} objects (or the same list as JSON text, as check_page sent it).</summary>
    public static Step[] ParseSteps(JsonElement steps)
    {
        if (steps.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return [];
        if (steps.ValueKind == JsonValueKind.String) return ParseSteps(steps.GetString());
        if (steps.ValueKind != JsonValueKind.Array) throw new ArgumentException(Shape);
        if (steps.GetArrayLength() > MaxSteps) throw new ArgumentException($"Use at most {MaxSteps} steps in one browse_page call.");
        var parsed = new List<Step>();
        foreach (var item in steps.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("action", out var action) || action.ValueKind != JsonValueKind.String) throw new ArgumentException(Shape);
            var name = action.GetString()!;
            if (name == "type") name = "fill";
            if (!Actions.Contains(name)) throw new ArgumentException("Unknown browse_page action \"" + name + "\". Use " + string.Join(", ", Offered[..^1]) + " or " + Offered[^1] + ".");
            string? Text(string key) => item.TryGetProperty(key, out var v) ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null } : null;
            int? ms = item.TryGetProperty("ms", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out var value) ? value : null;
            int? dy = item.TryGetProperty("dy", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt32(out var down) ? down : null;
            var step = new Step(name, Text("text"), Text("selector"), Text("value"), ms, Text("key"), dy);
            if (name == "press" && string.IsNullOrWhiteSpace(step.Key)) throw new ArgumentException("The press step needs key, such as Enter, Tab or Control+A.");
            if (name == "hover" && string.IsNullOrWhiteSpace(step.Text) && string.IsNullOrWhiteSpace(step.Selector)) throw new ArgumentException("The hover step needs text or selector to name the element.");
            if (name is ("click" or "fill") && string.IsNullOrWhiteSpace(step.Text) && string.IsNullOrWhiteSpace(step.Selector))
                throw new ArgumentException($"The {(action.GetString() == "type" ? "type" : name)} step needs text or selector to name the element.");
            if (name == "capture" && string.IsNullOrWhiteSpace(step.Selector)) throw new ArgumentException("The capture step needs selector: the CSS selector of the element to capture.");
            if (name is ("expect_text" or "expect_no_text" or "expect_heading") && string.IsNullOrEmpty(step.Text))
                throw new ArgumentException($"The {name} step needs text.");
            parsed.Add(step);
        }
        return parsed.ToArray();
    }

    /// <summary>Runs one step in the page and returns {ok, detail} as JSON. expect_canvas is measured by the host instead.</summary>
    const string StepScript = """
        async (json) => {
          const s = JSON.parse(json), r = { ok: false, detail: '' };
          const sleep = ms => new Promise(done => setTimeout(done, ms));
          const body = () => String(document.body ? document.body.innerText : '');
          function find() {
            if (s.selector) { try { return document.querySelector(s.selector); } catch (e) { throw new Error('the selector is not valid CSS'); } }
            const want = String(s.text || '').trim().toLowerCase();
            const all = Array.from(document.querySelectorAll('button,a,input,select,textarea,label,summary,[role=button],[onclick],li,td,th,span,p,h1,h2,h3,h4,div'));
            const label = e => String(e.innerText || e.value || e.placeholder || e.getAttribute('aria-label') || '').trim().toLowerCase();
            return all.filter(e => label(e) === want)[0] || all.filter(e => e.children.length === 0 && label(e).indexOf(want) >= 0)[0] || null;
          }
          try {
            if (s.action === 'click') { const e = find(); if (!e) throw new Error('nothing on the page matches'); e.click(); await sleep(300); r.ok = true; }
            else if (s.action === 'fill') {
              let t = find(); if (!t) throw new Error('nothing on the page matches');
              if (t.tagName === 'LABEL' && t.control) t = t.control;
              t.focus(); t.value = String(s.value == null ? '' : s.value);
              t.dispatchEvent(new Event('input', { bubbles: true })); t.dispatchEvent(new Event('change', { bubbles: true })); r.ok = true;
            }
            else if (s.action === 'expect_text') { r.ok = body().indexOf(String(s.text)) >= 0; if (!r.ok) r.detail = 'the page does not show it'; }
            else if (s.action === 'expect_no_text') { r.ok = body().indexOf(String(s.text)) < 0; if (!r.ok) r.detail = 'the page shows it'; }
            else if (s.action === 'expect_heading') {
              const want = String(s.text).trim();
              r.ok = Array.from(document.querySelectorAll('h1,h2,h3,h4,h5,h6,[role=heading]')).some(e => e.getClientRects().length > 0 && String(e.innerText || '').trim() === want);
              if (!r.ok) r.detail = 'no visible heading reads exactly that';
            }
            else if (s.action === 'wait') { await sleep(Math.min(Number(s.ms) || 500, 5000)); r.ok = true; }
            else if (s.action === 'scroll') {
              const e = (s.text || s.selector) ? find() : null;
              if ((s.text || s.selector) && !e) throw new Error('nothing on the page matches');
              if (e) e.scrollIntoView({ block: 'center' }); else window.scrollBy(0, Number(s.dy) || 600);
              await sleep(200); r.ok = true; r.detail = 'at ' + Math.round(window.scrollY) + ' px';
            }
            else throw new Error('unknown action');
          } catch (e) { r.detail = String(e && e.message || e); }
          return JSON.stringify(r);
        }
        """;

    /// <summary>What the page shows after the steps: title, visible text, up to 60 controls and how many canvases it has.</summary>
    const string StateScript = """
        () => {
          const controls = Array.from(document.querySelectorAll('button,a[href],input:not([type=hidden]):not([type=password]),select,textarea,[role=button]'))
            .filter(e => e.getClientRects().length > 0).slice(0, 60).map(e => {
              const kind = e.tagName.toLowerCase(), selector = e.id ? '#' + e.id : kind + (e.name ? '[name="' + e.name + '"]' : '');
              return selector + ' | ' + kind + ' | ' + String(e.getAttribute('aria-label') || e.innerText || e.placeholder || e.value || e.name || e.type || '').trim().replace(/\s+/g, ' ').slice(0, 80);
            });
          return JSON.stringify({ title: document.title || '', text: String(document.body ? document.body.innerText : '').slice(0, 6000), controls, canvases: document.querySelectorAll('canvas').length });
        }
        """;

    public static async Task<Result> Run(CodeWorkspace scope, string path, IReadOnlyList<Step> steps, CancellationToken ct, bool saveCaptures = true)
    {
        var captured = new List<(string Line, string Html)>();
        if (Uri.TryCreate(path, UriKind.Absolute, out var address) && address.Scheme is "http" or "https")
            throw new ArgumentException("browse_page opens the project's own pages: give url as the page's workspace path, such as index.html.");
        if (Path.GetExtension(path).ToLowerInvariant() is not (".html" or ".htm")) throw new ArgumentException("browse_page needs the path of an HTML file in the project, such as index.html.");
        var relative = scope.Relative(scope.Resolve(path));
        if (!File.Exists(scope.Resolve(relative))) throw new FileNotFoundException($"{relative} was not found in the project. Create it first or check the path.");
        var errors = new List<string>();
        var results = new List<StepResult>();
        string title = "", text = "", canvas = "";
        string[] controls = [];
        bool canvasMeasured = false;
        string? shot = null;
        var console = new List<string>();
        try { await CodeIsolatedBrowser.Interact(scope, relative, async (page, token) =>
        {
            async Task<StepResult> Do(Step step)
            {
                token.ThrowIfCancellationRequested();
                StepResult done;
                if (step.Action == "press")
                {
                    try { await page.Keyboard.PressAsync(step.Key!); await page.WaitForTimeoutAsync(200); done = new(step.Action, true, step.Key!); }
                    catch (Exception e) when (Failure(e)) { done = new(step.Action, false, e.Message.Split('\n')[0]); }
                }
                else if (step.Action == "hover")
                {
                    var target = step.Selector is { Length: > 0 } css ? page.Locator(css).First : page.GetByText(step.Text!).First;
                    try { await target.HoverAsync(new() { Timeout = 2200 }); await page.WaitForTimeoutAsync(200); done = new(step.Action, true, ""); }
                    catch (Exception e) when (Failure(e)) { done = new(step.Action, false, "nothing on the page matches"); }
                }
                else if (step.Action == "screenshot")
                {
                    var png = await page.ScreenshotAsync(new() { Type = Microsoft.Playwright.ScreenshotType.Png });
                    shot = Convert.ToBase64String(png);
                    done = new(step.Action, true, "1280 px wide");
                }
                else if (step.Action == "load")
                {
                    try { await page.ReloadAsync(); done = new(step.Action, true, ""); }
                    catch (Exception e) when (Failure(e)) { done = new(step.Action, false, e.Message.Split('\n')[0]); }
                }
                else if (step.Action == "look")
                {
                    using var seen = JsonDocument.Parse(await page.EvaluateAsync<string>(StateScript));
                    var shows = (seen.RootElement.GetProperty("text").GetString() ?? "").Trim().ReplaceLineEndings(" ");
                    done = new(step.Action, true, "shows: " + (shows.Length == 0 ? "(nothing)" : shows.Length > 300 ? shows[..300] + "…" : shows));
                }
                else if (step.Action == "capture")
                {
                    using var got = JsonDocument.Parse(await page.EvaluateAsync<string>(CodeDesignRender.CaptureScript, step.Selector!));
                    if (got.RootElement.TryGetProperty("error", out var problem)) done = new(step.Action, false, problem.GetString() ?? "");
                    else
                    {
                        var (html, saved) = CodeDesignRender.SaveCaptured(scope, CodeIsolatedBrowser.Origin, got.RootElement.GetProperty("html").GetString() ?? "",
                            got.RootElement.GetProperty("pictures").EnumerateArray().Select(p => p.GetString() ?? ""), saveCaptures);
                        var line = $"Captured {step.Selector}: {got.RootElement.GetProperty("count").GetInt32()} elements, {saved} pictures saved to design/assets/";
                        captured.Add((line, html.Length > 60_000 ? html[..60_000] + "…" : html));
                        done = new(step.Action, true, line);
                    }
                }
                else if (step.Action == "console")
                {
                    string[] said; lock (console) said = console.ToArray();
                    done = new(step.Action, true, said.Length == 0 ? "no messages" : string.Join(" | ", said.TakeLast(10)));
                }
                else if (step.Action == "expect_canvas")
                {
                    var (ok, detail) = await Canvas(page);
                    canvasMeasured = true; canvas = detail;
                    done = new(step.Action, ok, detail);
                }
                else
                {
                    var json = JsonSerializer.Serialize(new { action = step.Action, text = step.Text, selector = step.Selector, value = step.Value, ms = step.Ms });
                    using var reply = JsonDocument.Parse(await page.EvaluateAsync<string>(StepScript, json));
                    done = new(step.Action, reply.RootElement.GetProperty("ok").GetBoolean(), reply.RootElement.GetProperty("detail").GetString() ?? "");
                }
                return done;
            }
            // The page a click leads to can arrive a moment after the click is done: it is named once it is there.
            int acted = -1; string before = "";
            void Arrived()
            {
                if (acted >= 0 && results[acted] is { Ok: true, Detail: "" } earlier && Where(page) != before)
                    results[acted] = Away(page) ? earlier with { Ok = false, Detail = CodeIsolatedBrowser.Left } : earlier with { Detail = "the page is now " + Where(page) };
                acted = -1;
            }
            foreach (var step in steps)
            {
                StepResult done; string was = page.Url;
                if (step.Action is "click" or "fill" or "press") { Arrived(); acted = results.Count; before = Where(page); }
                try { done = await Do(step); }
                catch (Exception e) when (Failure(e))
                {
                    if (!CodeToolFailure.Moved(e)) done = new(step.Action, false, CodeToolFailure.Words(e));
                    else
                    {
                        // docs/design/review-fixes.md §7: a link took the page elsewhere while the step ran. A step that acts did
                        // its work; one that reads is done again on the page that is there now.
                        await Settle(page);
                        if (step.Action is "click" or "fill" or "press") done = new(step.Action, true, page.Url == was ? "" : "the page is now " + Where(page));
                        else
                            for (int attempt = 0; ; attempt++)
                                try { done = await Do(step); break; }
                                catch (Exception again) when (Failure(again))
                                {
                                    // The page it went to can still be on its way.
                                    if (attempt == 1 || !CodeToolFailure.Moved(again)) { done = new(step.Action, false, CodeToolFailure.Words(again)); break; }
                                    await Settle(page);
                                }
                    }
                }
                // What the browser shows in place of another site is not a page of the project.
                if (done.Ok && Away(page)) done = new(step.Action, false, CodeIsolatedBrowser.Left);
                results.Add(done);
                if (!done.Ok) break;
            }
            string? shown = null;
            for (int attempt = 0; shown == null && attempt < 3 && !Away(page); attempt++)
                try { shown = await page.EvaluateAsync<string>(StateScript); }
                catch (Exception e) when (Failure(e))
                {
                    if (attempt == 2 || !CodeToolFailure.Moved(e)) { errors.Add(CodeToolFailure.Words(e)); return ""; }
                    await Settle(page);
                }
            Arrived();
            if (shown == null || Away(page)) return "";
            using var state = JsonDocument.Parse(shown);
            title = state.RootElement.GetProperty("title").GetString() ?? "";
            text = state.RootElement.GetProperty("text").GetString() ?? "";
            controls = state.RootElement.GetProperty("controls").EnumerateArray().Select(c => c.GetString() ?? "").Take(MaxControls).ToArray();
            if (!canvasMeasured && state.RootElement.GetProperty("canvases").GetInt32() > 0) canvas = (await Canvas(page)).Detail;
            return "";
        }, ct, scriptErrors: errors, console: console); }
        // What the steps before it found is worth more than the reason the visit ended.
        catch (Exception e) when (results.Count > 0 && !ct.IsCancellationRequested && (Failure(e) || e is OperationCanceledException)) { errors.Add(CodeToolFailure.Words(e)); }
        if (results.Any(r => r.Detail == CodeIsolatedBrowser.Left)) errors.Remove(CodeIsolatedBrowser.Left); // the step says it
        if (text.Length > MaxText) text = text[..MaxText] + "…";
        string[] messages; lock (console) messages = console.ToArray();
        return new(errors.Count == 0 && results.All(r => r.Ok), results, errors, controls, title, text, canvas.Length == 0 ? null : canvas) { Console = messages, Screenshot = shot, Captured = captured };
    }

    static bool Failure(Exception error) => error is Microsoft.Playwright.PlaywrightException or TimeoutException;
    /// <summary>Waits until the page that replaced the last one has loaded.</summary>
    internal static async Task Settle(Microsoft.Playwright.IPage page)
    {
        try { await page.WaitForLoadStateAsync(Microsoft.Playwright.LoadState.Load, new() { Timeout = 10000 }); }
        catch (Exception e) when (Failure(e)) { }
    }
    static bool Away(Microsoft.Playwright.IPage page) => !page.Url.StartsWith(CodeIsolatedBrowser.Origin + "/", StringComparison.Ordinal);
    static string Where(Microsoft.Playwright.IPage page) => Away(page) ? page.Url : Uri.UnescapeDataString(page.Url[(CodeIsolatedBrowser.Origin.Length + 1)..]);

    static async Task<(bool Ok, string Detail)> Canvas(Microsoft.Playwright.IPage page)
    {
        // Give requestAnimationFrame loops time to draw, then count the colours each visible canvas shows.
        await page.WaitForTimeoutAsync(1500);
        try { return (true, CodeIsolatedBrowser.CanvasVerdict(await page.EvaluateAsync<string>(CodeIsolatedBrowser.CanvasSample), 1280)); }
        catch (InvalidDataException e) { return (false, e.Message); }
    }

    /// <summary>The plain-text report the model reads.</summary>
    public static string Report(Result result, string path)
    {
        var lines = new StringBuilder();
        lines.Append(result.Passed ? "PASSED: " : "FAILED: ").Append(path);
        if (result.Title.Length > 0) lines.Append("  ·  title: ").Append(result.Title);
        lines.Append('\n');
        for (int i = 0; i < result.Steps.Count; i++)
        {
            var step = result.Steps[i];
            lines.Append(i + 1).Append(". ").Append(step.Action).Append(": ")
                .Append(step.Ok ? "ok" + (step.Detail.Length > 0 ? " (" + step.Detail + ")" : "") : "FAILED" + (step.Detail.Length > 0 ? " (" + step.Detail + ")" : "")).Append('\n');
        }
        if (result.Errors.Count > 0) { lines.Append("Script errors:\n"); foreach (var e in result.Errors) lines.Append("  ").Append(e).Append('\n'); }
        if (result.Console.Count > 0) { lines.Append("Console:\n"); foreach (var c in result.Console) lines.Append("  ").Append(c).Append('\n'); }
        if (result.Controls.Count > 0) { lines.Append("Controls (selector | kind | label):\n"); foreach (var c in result.Controls) lines.Append("  ").Append(c).Append('\n'); }
        if (result.Canvas != null) lines.Append("Canvas: ").Append(result.Canvas).Append('\n');
        foreach (var (line, html) in result.Captured) lines.Append(line).Append('\n').Append(html).Append('\n');
        lines.Append("What the page shows:\n").Append(result.Text.Trim().Length == 0 ? "  (nothing)" : result.Text.Trim());
        return lines.ToString();
    }
}
