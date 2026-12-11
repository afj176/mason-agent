using System.Diagnostics;
using Mason.Code;



/// <summary>Design in mason (docs/design/design-tools.md §5, board E): /design lists frames, open hands this session to
/// Mason Agent, system and variants run requests, export writes files; a run that draws frames prints where each
/// picture was saved.</summary>
internal sealed partial class Interactive
{
    /// <summary>After a run: "Drew design/home.html · 1440×900 · picture: .mason/out/home.png" for each frame it wrote.</summary>
    void DrewLines(CodeTurn request)
    {
        // §4.1 in the terminal: each finished ```svg block in this request's replies is saved as .mason/out/reply-N.svg.
        var replies = session.Turns.Where(t => t.Role == "assistant").ToList();
        int at = session.Turns.IndexOf(request);
        foreach (var reply in session.Turns.Skip(at + 1).TakeWhile(t => t.Role != "user").Where(t => t.Role == "assistant"))
            try { foreach (var saved in CodeDesign.SaveSvgBlocks(scope.Root, reply.Text, replies.IndexOf(reply) + 1)) Term.Line("  " + Term.Paint(Term.Accent, "◆") + " Saved " + saved); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Term.Line(Term.Paint(Term.Yellow, "  " + e.Message)); }
        if (!request.Edits.Any(e => CodeDesign.InDesign(e.Path))) return;
        var drawn = CodeDesign.Drawn(DesignState.Load(scope.Root, session), request);
        if (drawn.Count == 0) return;
        try { CodeDesignRender.Pictures(scope.Root, drawn, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception e) when (e is IOException or InvalidDataException or FileNotFoundException or Microsoft.Playwright.PlaywrightException or TimeoutException)
        { Term.Line(Term.Paint(Term.Yellow, "  The pictures could not be rendered: " + e.Message.Split('\n')[0])); }
        Term.Line();
        foreach (var frame in drawn) Term.Line("  " + Term.Paint(Term.Accent, "◆") + " " + CodeDesign.Words.CliDrew(frame));
    }

    /// <summary>The app's copy of this session, when Mason Agent changed it since (design comments, knob keeps, Build it).</summary>
    void TakeFromApp()
    {
        if (CodeDesignHandoff.Newer(DataHome(), session) is not { } newer) return;
        int comments = newer.DesignComments.Count;
        CodeDesignHandoff.Take(session, newer);
        try { store.Save(session); } catch (IOException) { }
        Term.Line(Term.Paint(Term.Dim, "  Picked up this session from Mason Agent" + (comments > 0 ? " · " + (comments == 1 ? "1 comment" : comments + " comments") + " to send" : "")));
    }

    async Task Design(string rest)
    {
        TakeFromApp();
        var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string verb = words.Length == 0 ? "" : words[0].ToLowerInvariant();
        var state = DesignState.Load(scope.Root, session);
        DesignFrame Frame(string name) => CodeDesign.Find(state, name) ?? throw new ArgumentException("No frame called " + name + " in design/. /design lists them.");
        try
        {
            switch (verb)
            {
                case "":
                    foreach (var line in CodeDesign.Listing(state).Split('\n')) Term.Line("  " + (line.StartsWith("  ") ? line[2..] : Term.Paint(Term.Bold, line)));
                    Term.Line(Term.Paint(Term.Dim, "  " + CodeDesign.Words.CliHelp));
                    return;
                case "open":
                {
                    if (words.Length < 2) throw new ArgumentException("Name a frame: /design open NAME.");
                    var frame = Frame(words[1]);
                    store.Save(session);
                    var file = CodeDesignHandoff.Export(session, Path.Combine(DataHome(), "handoff"));
                    var app = AgentProgram() ?? throw new FileNotFoundException("Mason Agent was not found beside mason. Install Mason, or set MASON_AGENT_EXE.");
                    var start = new ProcessStartInfo(app) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(app)! };
                    foreach (var argument in CodeDesignHandoff.Arguments(file, frame.Path)) start.ArgumentList.Add(argument);
                    Process.Start(start)?.Dispose();
                    Term.Line("  " + CodeDesign.Words.CliOpened(frame.Name));
                    return;
                }
                case "system":
                    await Send(CodeDesign.SystemRequest);
                    return;
                // run-fixes.md §6: the prompt line starts as "Design ", the cursor after it, as Start a design does in the app.
                case "new":
                    Term.Line(Term.Paint(Term.Dim, "  " + CodeDesign.Words.StartText + "· " + CodeDesign.Words.StartPlaceholder));
                    // The trailing space stays (Term.Type(string) trims), so what is typed next follows "Design ".
                    if (Term.Interactive) Term.Type(CodeDesign.Words.StartText.Select(c => new ConsoleKeyInfo(c, 0, false, false, false)));
                    return;
                case "variants":
                {
                    if (words.Length < 2) throw new ArgumentException("Write it as /design variants NAME N, for example /design variants home 3.");
                    var frame = Frame(words[1]);
                    int count = words.Length > 2 && int.TryParse(words[2], out var n) ? n : 3;
                    if (count is < 2 or > 4) throw new ArgumentException("Make 2 to 4 variants.");
                    string direction = words.Length > 3 ? string.Join(' ', words[3..]) : "";
                    Term.Line(Term.Paint(Term.Dim, "  " + CodeDesign.Words.VariantsHeader(frame.Name) + " · " + CodeDesign.Words.Helpers(count)));
                    await Send(CodeEngine.VariantsRequest(frame.Path, count, direction), custom: engine => engine.Variants(session, frame.Path, count, direction, run?.Token ?? CancellationToken.None));
                    var made = DesignState.Load(scope.Root, session).Frames.Where(f => f.VariantOf != null && f.VariantOf.Equals(frame.Path, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (made.Length > 0)
                    {
                        await CodeDesignRender.Pictures(scope.Root, made, CancellationToken.None);
                        foreach (var v in made) Term.Line("  " + Term.Paint(Term.Accent, "◆") + " " + CodeDesign.Words.CliDrew(v));
                        Term.Line(Term.Paint(Term.Dim, "  " + CodeDesign.Words.VariantsHint(frame.Name) + " · /design keep NAME"));
                    }
                    return;
                }
                case "keep":
                {
                    if (words.Length < 2) throw new ArgumentException("Name the variant to keep: /design keep home.v2.");
                    var chosen = Frame(words[1]);
                    var changed = CodeDesign.KeepVariant(scope.Root, chosen.Path);
                    foreach (var path in changed.Where(p => !p.StartsWith(CodeDesign.Folder + "/old/", StringComparison.OrdinalIgnoreCase)))
                        CodeDesign.Record(store, session, path, null, File.Exists(Path.Combine(scope.Root, path)) ? File.ReadAllText(Path.Combine(scope.Root, path)) : null);
                    Term.Line("  " + CodeDesign.Words.VariantsHint(chosen.VariantOf ?? chosen.Name));
                    return;
                }
                case "export":
                {
                    if (words.Length < 2) throw new ArgumentException("Write it as /design export NAME png|pdf|svg|html.");
                    var format = words.Length > 2 ? words[2].ToLowerInvariant() : "png";
                    if (format == "png@2x" || format == "png2x") format = "png2";
                    // A deck folder exports all its slides; one frame exports itself.
                    var deck = state.Frames.Where(f => f.Deck != null && (f.Deck.Equals(CodeDesign.Normalize(words[1]).TrimEnd('/'), StringComparison.OrdinalIgnoreCase) || f.Deck.EndsWith("/" + words[1].TrimEnd('/'), StringComparison.OrdinalIgnoreCase))).ToArray();
                    IReadOnlyList<DesignFrame> frames = deck.Length > 0 ? deck : words[1] is "all" or "*" ? state.Frames : [Frame(words[1])];
                    Term.Status("  " + Term.Spinner + " Exporting…");
                    DesignExport done;
                    try { done = await CodeDesignRender.Export(scope.Root, frames, format, Path.Combine(scope.Root, ".mason", "out"), null, CancellationToken.None); }
                    finally { Term.Status(""); }
                    foreach (var path in done.Files)
                        Term.Line("  Saved .mason/out/" + Path.GetFileName(path) + (format == "pdf" ? " · " + done.Pages + (done.Pages == 1 ? " page" : " pages") : ""));
                    return;
                }
                default:
                    Term.Line(Term.Paint(Term.Dim, "  " + CodeDesign.Words.CliHelp));
                    return;
            }
        }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or Microsoft.Playwright.PlaywrightException)
        { Term.Line(Term.Paint(Term.Yellow, "  " + e.Message.Split('\n')[0])); }
    }

    /// <summary>Mason Agent beside mason (the installed payload), else MASON_AGENT_EXE.</summary>
    static string? AgentProgram()
    {
        if (Environment.GetEnvironmentVariable("MASON_AGENT_EXE") is { Length: > 0 } set && File.Exists(set)) return set;
        foreach (var dir in new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "..") })
        {
            var candidate = Path.GetFullPath(Path.Combine(dir, "MasonAgent.exe"));
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
