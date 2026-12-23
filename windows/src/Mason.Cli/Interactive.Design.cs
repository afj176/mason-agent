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
        var checks = CodeDesign.Live(session.Id).Checks();
        foreach (var frame in drawn)
        {
            // design-live.md §1: each frame with its check state, as the app's Drew card shows it.
            var check = checks.GetValueOrDefault(frame.Path);
            var state = check == null ? "" : "  " + Term.Paint(check.State == "checked" ? Term.Green : check.State == "issues" ? Term.Yellow : Term.Dim, check.Caption);
            Term.Line("  " + Term.Paint(Term.Accent, "◆") + " " + CodeDesign.Words.CliDrew(frame) + state);
            if (check?.State == "issues") foreach (var issue in check.Issues) Term.Line(Term.Paint(Term.Dim, "      " + issue));
        }
        // design-live.md §0: once, after the first frame, how to watch it live in the app.
        if (!seeItLiveShown) { seeItLiveShown = true; Term.Line(Term.Paint(Term.Dim, "  " + CodeDesign.Words.SeeItLive(Path.GetFileName(drawn[0].Path)))); }
    }
    bool seeItLiveShown;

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
                    Term.Line(Term.Paint(Term.Dim, "  " + CodeDesign.Words.CliMore));
                    return;
                // design-live.md §5: a frame's versions, newest first; restore N writes one back as your change.
                case "history":
                {
                    if (words.Length < 2) throw new ArgumentException("Name a frame: /design history NAME.");
                    var frame = Frame(words[1]);
                    var versions = DesignVersions.List(scope.Root, frame.Path);
                    Term.Line("  " + Term.Paint(Term.Bold, frame.Name) + Term.Paint(Term.Dim, " · " + CodeDesign.Words.HistoryHead(versions.Count)));
                    for (int i = 0; i < versions.Count; i++)
                        Term.Line($"  {i + 1,3}  " + CodeDesign.Words.VersionWhen(versions[i]) + (versions[i].Request.Length > 0 ? Term.Paint(Term.Dim, " · " + versions[i].Request) : "") + (versions[i].Name is { Length: > 0 } named ? "  " + Term.Paint(Term.Accent, "◆ " + named) : ""));
                    if (versions.Count > 0) Term.Line(Term.Paint(Term.Dim, "  /design restore " + frame.Name + " N"));
                    return;
                }
                case "restore":
                {
                    if (words.Length < 3 || !int.TryParse(words[2], out var number)) throw new ArgumentException("Write it as /design restore NAME N, with N from /design history NAME.");
                    var frame = Frame(words[1]);
                    var versions = DesignVersions.List(scope.Root, frame.Path);
                    if (number < 1 || number > versions.Count) throw new ArgumentException("There is no version " + number + " of " + frame.Name + ".");
                    var version = versions[number - 1];
                    var full = Path.Combine(scope.Root, frame.Path);
                    var before = File.Exists(full) ? File.ReadAllText(full) : null;
                    var text = DesignVersions.Read(scope.Root, frame.Path, version.File);
                    File.WriteAllText(full, text);
                    CodeDesign.Record(store, session, frame.Path, before, text, CodeDesign.Words.Restored(frame.Path, version));
                    CodeDesign.NoteForModel(session, CodeDesign.Words.Restored(frame.Path, version));
                    try { store.Save(session); } catch (IOException) { }
                    Term.Line("  " + CodeDesign.Words.Restored(frame.Path, version));
                    return;
                }
                // §2: the frame and the built page, region by region.
                case "compare":
                {
                    if (words.Length < 2) throw new ArgumentException("Write it as /design compare NAME [PAGE].");
                    var frame = Frame(words[1]);
                    if (!Enter(host, session.Workspace)) return;
                    Term.Status("  " + Term.Spinner + " " + CodeDesign.Words.Comparing);
                    DesignCompareResult result;
                    try { result = await CodeDesignRender.Compare(host, session, frame.Path, words.Length > 2 ? words[2] : null, (request, token) => Task.FromResult(Approve(request, token)), CancellationToken.None); }
                    catch (InvalidOperationException) { Term.Status(""); Term.Line(Term.Paint(Term.Yellow, "  " + CodeDesign.Words.CompareEmpty)); return; }
                    finally { Term.Status(""); }
                    var (framePic, builtPic) = CodeDesignRender.SaveCompare(scope.Root, result);
                    Term.Line("  " + Term.Paint(Term.Bold, result.Header) + Term.Paint(Term.Dim, " · " + CodeDesign.Words.Differences(result.Diffs.Count)));
                    foreach (var d in result.Diffs) Term.Line($"  {d.Number,3}  {d.Element}  " + Term.Paint(Term.Dim, d.Kind + " · " + d.Detail));
                    Term.Line(Term.Paint(Term.Dim, "  Pictures: " + framePic + " · " + builtPic));
                    if (result.Diffs.Count > 0 && Term.Interactive)
                    {
                        Term.Line("  " + CodeDesign.Words.FixDifferences + "? (y/N)");
                        if ((Console.ReadLine()?.Trim() ?? "").StartsWith("y", StringComparison.OrdinalIgnoreCase)) await Send(result.FixRequest(framePic, builtPic));
                    }
                    return;
                }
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
                // design-live.md §4: "/design system read" reads the system from this project, for review in the app.
                case "system":
                    await Send(words.Length > 1 && words[1].Equals("read", StringComparison.OrdinalIgnoreCase) ? CodeDesign.Words.ReadRequest : CodeDesign.SystemRequest);
                    if (DesignProposal.Load(scope.Root) is { } proposal)
                        Term.Line("  " + CodeDesign.Words.SystemToReview + Term.Paint(Term.Dim, " · " + CodeDesign.Words.ReviewCount(proposal.Items.Count, proposal.Items.Count(i => i.Kept)) + " · /design open to review it in Mason"));
                    return;
                // design-live.md §6: the guided start as a short numbered prompt; Send passes the choices with the request.
                case "new":
                {
                    var choice = DesignStartPrompt.Ask(() => Console.ReadLine(), line => Term.Line("  " + line), state.Systems.Select(s => s.Name).ToArray());
                    if (choice == null) return;
                    var references = new List<string>();
                    foreach (var r in choice.References)
                    {
                        if (r.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || r.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            Term.Status("  " + Term.Spinner + " " + CodeDesign.Words.CapturePage);
                            try { references.Add(await CodeDesignRender.CapturePage(scope.Root, r, CancellationToken.None)); }
                            finally { Term.Status(""); }
                        }
                        else references.Add(r);
                    }
                    await Send((choice with { References = references }).Request());
                    return;
                }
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
