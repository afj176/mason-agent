using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Mason.Code;

// docs/design/design-live.md (round 2): live drawing, checked frames, versions, select and adjust, a design system read
// from the code, a guided start, drawing on frames, linked screens and Play. Everything here is part of the one design
// state per project and session (design-tools.md §4.7, §9.1): files under design/ and .mason/, plus DesignLive for
// what lives only in the session, and every change raises the one design event.

/// <summary>§1: what Mason knows about one frame in this session: when it was last written and looked at, and what the
/// last look found. It lives in the design state (DesignLive), never on disk.</summary>
public sealed record DesignCheck(string Frame)
{
    public long Written { get; init; }
    public long Viewed { get; init; }
    public DateTimeOffset? At { get; init; }
    public IReadOnlyList<string> Overflow { get; init; } = [];
    public IReadOnlyList<string> Console { get; init; } = [];
    public IReadOnlyList<string> Blocked { get; init; } = [];
    /// <summary>The model's own verdict on view_design: no issues for "ok", otherwise one issue per line.</summary>
    public IReadOnlyList<string> Verdict { get; init; } = [];
    public IReadOnlyList<string> OffSystem { get; init; } = [];
    public IReadOnlyList<string> Links { get; init; } = [];
    /// <summary>Whether the model was given the picture (it reads images), not only the description.</summary>
    public bool Picture { get; init; }
    /// <summary>Looked at after its last write.</summary>
    public bool Looked => Viewed > 0 && Viewed >= Written;
    /// <summary>What is still open from the last look: overflow, console errors, the verdict's issues, off-system colours
    /// and fonts, and links to missing frames.</summary>
    public IReadOnlyList<string> Issues => !Looked ? [] :
        Overflow.Concat(Console.Where(c => c.StartsWith("error", StringComparison.OrdinalIgnoreCase))).Concat(Verdict).Concat(OffSystem).Concat(Links).ToArray();
    // Transient presentation only. A failed or cancelled render must leave the previous result intact.
    public string? Activity { get; init; }
    public string State => Activity != null ? "active" : !Looked ? (Viewed > 0 ? "stale" : "unchecked") : Issues.Count == 0 ? "checked" : "issues";
    public string Caption => Activity ?? State switch { "checked" => CodeDesign.Words.Checked, "issues" => CodeDesign.Words.Issues(Issues.Count), "stale" => "Needs recheck", _ => CodeDesign.Words.NotChecked };

    // Some models supply the intent of the upcoming inspection instead of findings.
    static readonly Regex StatusNote = new(@"^(?:(?:ok|looks good|no issues(?: found)?|all clear|fixed|resolved)[.!]?|(?:re-?checking|checking|verifying|inspecting)\b(?!.*(?:[:;]|\b(?:but|still|failed|broken|missing|overflows?|clipped)\b)).*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static IReadOnlyList<string> ParseVerdict(string? verdict)
    {
        if (verdict == null) return [];
        var text = verdict.Trim();
        if (text.Length == 0 || Regex.IsMatch(text, @"^ok[.!]?$", RegexOptions.IgnoreCase)) return [];
        return text.Replace("\r", "").Split('\n').Select(l => Regex.Replace(l.Trim(), @"^([-*•]|\d+[.)])\s*", "").Trim()).Where(l => l.Length > 0 && !StatusNote.IsMatch(l)).Take(20).ToArray();
    }
}

/// <summary>§3: one pending adjustment: a property of one element of a frame, old → new. Shown live, written only when
/// sent (or applied by the user).</summary>
public sealed record DesignAdjustment(string Frame, string Selector, string Text, string Tag, int Index, string Property, string Old, string New);

/// <summary>§7: a mark drawn over a frame. Points are in the frame's own pixels; the element names come from the frame
/// (the element the mark goes around, starts on and ends on).</summary>
public sealed record DesignMark(string Frame, string Kind, IReadOnlyList<double[]> Points, string? Around, string? From, string? To)
{
    /// <summary>The frame's elements the mark touches (selector, own words, box), in the points' coordinates: what the
    /// mark-naming rule reads. Null for marks made before it was measured; those use Around, From and To.</summary>
    public IReadOnlyList<MarkElement>? Elements { get; init; }
}

/// <summary>One element of a frame for naming marks: its selector, its own words and its box in frame CSS px.</summary>
public sealed record MarkElement(string Selector, string Text, double X, double Y, double Width, double Height);

/// <summary>§8: a link from one frame to another, with the words on it.</summary>
public sealed record DesignLink(string From, string To, string Text, bool Missing);

/// <summary>§5: one saved version of a frame (index.json, shared with macOS and Linux).</summary>
public sealed record DesignVersion(
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("at")] DateTimeOffset At,
    [property: JsonPropertyName("who")] string Who,
    [property: JsonPropertyName("request")] string Request,
    [property: JsonPropertyName("name")] string? Name)
{
    public string WhoWord => Who == "you" ? "You" : "Mason";
}

public sealed partial class DesignLive
{
    long sequence;
    readonly Dictionary<string, DesignCheck> checks = new(StringComparer.OrdinalIgnoreCase);
    readonly List<DesignAdjustment> adjustments = [];
    readonly Dictionary<string, List<DesignMark>> marks = new(StringComparer.OrdinalIgnoreCase);
    int openedFor = -1;

    readonly Dictionary<string, int> checking = new(StringComparer.OrdinalIgnoreCase);
    public void Checking(string frame, bool started)
    {
        lock (gate)
        {
            var count = checking.GetValueOrDefault(frame) + (started ? 1 : -1);
            if (count > 0) checking[frame] = count;
            else checking.Remove(frame);
        }
    }

    public Dictionary<string, DesignCheck> Checks()
    {
        lock (gate)
        {
            var snapshot = new Dictionary<string, DesignCheck>(checks, StringComparer.OrdinalIgnoreCase);
            foreach (var path in checking.Keys)
                snapshot[path] = (snapshot.GetValueOrDefault(path) ?? new DesignCheck(path)) with { Activity = "Checking…" };
            return snapshot;
        }
    }
    public DesignCheck? Check(string frame) { lock (gate) return checks.GetValueOrDefault(CodeDesign.Normalize(frame)); }

    /// <summary>A run wrote the frame: its last look is now out of date.</summary>
    public void Wrote(string frame)
    {
        frame = CodeDesign.Normalize(frame);
        lock (gate) checks[frame] = (checks.GetValueOrDefault(frame) ?? new DesignCheck(frame)) with { Written = ++sequence };
    }

    /// <summary>view_design looked at the frame: what it found and the model's verdict.</summary>
    public DesignCheck Viewed(string frame, DesignView seen, string? verdict, bool picture)
    {
        frame = CodeDesign.Normalize(frame);
        lock (gate)
        {
            var next = (checks.GetValueOrDefault(frame) ?? new DesignCheck(frame)) with
            {
                Viewed = ++sequence, At = DateTimeOffset.Now, Overflow = seen.Overflow, Console = seen.Console, Blocked = seen.Blocked,
                Verdict = DesignCheck.ParseVerdict(verdict), OffSystem = seen.OffSystem.Length > 0 ? [seen.OffSystem] : [], Links = seen.MissingLinks, Picture = picture
            };
            checks[frame] = next;
            return next;
        }
    }

    /// <summary>The frames written but not looked at since, of <paramref name="frames"/>.</summary>
    public IReadOnlyList<string> NotLooked(IEnumerable<string> frames)
    {
        lock (gate) return frames.Select(CodeDesign.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).Where(f => checks.GetValueOrDefault(f) is not { Looked: true }).ToArray();
    }

    /// <summary>§0: the Design tab opens on the first streamed bytes of a request's first frame, once per request (even if
    /// the panel was closed earlier in the session; once the user closes it again, it stays closed for that request).</summary>
    public bool OpenForDrawing(int request) { lock (gate) { if (openedFor == request) return false; openedFor = request; return true; } }

    // ── §3 adjustments ─────────────────────────────────────────────────────────────────────────────────────────────
    public IReadOnlyList<DesignAdjustment> Adjustments() { lock (gate) return adjustments.ToArray(); }
    /// <summary>Sets a property of an element; the same property again replaces the new value and keeps the first old one.
    /// A value set back to the old one drops the adjustment.</summary>
    public void Adjust(DesignAdjustment adjustment)
    {
        lock (gate)
        {
            int at = adjustments.FindIndex(a => a.Frame.Equals(adjustment.Frame, StringComparison.OrdinalIgnoreCase) && a.Selector == adjustment.Selector && a.Index == adjustment.Index && a.Tag == adjustment.Tag && a.Property == adjustment.Property);
            if (at >= 0)
            {
                var merged = adjustments[at] with { New = adjustment.New };
                adjustments.RemoveAt(at);
                if (merged.New.Trim() != merged.Old.Trim()) adjustments.Add(merged);
            }
            else if (adjustment.New.Trim() != adjustment.Old.Trim()) adjustments.Add(adjustment);
        }
    }
    /// <summary>Undo: the newest adjustment goes.</summary>
    public DesignAdjustment? UndoAdjustment() { lock (gate) { if (adjustments.Count == 0) return null; var last = adjustments[^1]; adjustments.RemoveAt(adjustments.Count - 1); return last; } }
    public void ClearAdjustments() { lock (gate) adjustments.Clear(); }
    /// <summary>Before/After: off shows the frame as it is written.</summary>
    public bool ShowAdjustments { get; set; } = true;

    // ── §7 marks ───────────────────────────────────────────────────────────────────────────────────────────────────
    public IReadOnlyDictionary<string, IReadOnlyList<DesignMark>> Marks() { lock (gate) return marks.ToDictionary(p => p.Key, p => (IReadOnlyList<DesignMark>)p.Value.ToArray(), StringComparer.OrdinalIgnoreCase); }
    public void SetMarks(string frame, IReadOnlyList<DesignMark> list) { lock (gate) { if (list.Count == 0) marks.Remove(CodeDesign.Normalize(frame)); else marks[CodeDesign.Normalize(frame)] = list.ToList(); } }
    public void ClearMarks() { lock (gate) marks.Clear(); }
    /// <summary>Marks sent with the running request: shown until the answering run ends, as comment pins are.</summary>
    public bool MarksSent { get; set; }

    // ── §2 compare ─────────────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>The latest Compare of a frame with its built page.</summary>
    public DesignCompareResult? Compare { get; set; }
}

public static partial class CodeDesign
{
    /// <summary>The design event's path for changes to the session's own design state (adjustments, marks, checks,
    /// compare): every view reads it again, and no frame reloads for it.</summary>
    public const string LivePath = ".mason/design-live";
    public static void RaiseLive(string workspace) => Raise(workspace, [LivePath]);

    /// <summary>A frame part-written in HTML, cut at its last whole tag (§0), so the canvas draws what is written so far.</summary>
    public static string PartialHtml(string text)
    {
        int end = text.LastIndexOf('>');
        if (end < 0) return "";
        var cut = text[..(end + 1)];
        // A tag cut inside an attribute value or a comment would swallow the rest: drop an open comment.
        if (Regex.IsMatch(cut, @"<!--(?!.*-->)", RegexOptions.Singleline)) cut = cut[..cut.LastIndexOf("<!--", StringComparison.Ordinal)];
        return cut;
    }

    /// <summary>A request's title, as versions show it: the first line, at most 60 characters.</summary>
    public static string RequestTitle(string? request)
    {
        var line = (request ?? "").Replace("\r", "").Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
        return line.Length > 60 ? line[..59].TrimEnd() + "…" : line;
    }

    public static partial class Words
    {
        // §0 live
        /// <summary>§0: the note on a frame whose part written so far shows nothing yet: "Writing the styles · 34 lines".</summary>
        public static string WritingStyles(int lines) => "Writing the styles · " + lines.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + (lines == 1 ? " line" : " lines");
        public static int LinesOf(string text) => Math.Max(1, text.Count(c => c == '\n') + 1);
        public static string DrawingLine(string name, int lines) => $"Drawing {name} · " + lines.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + (lines == 1 ? " line" : " lines");
        public static string DrewFrame(string name) => "Drew " + name;
        public static string SeeItLive(string name) => "See it live: /design open " + name;
        public const string FocusIt = "Click to focus it in Design";
        // §1 check
        public const string Checked = "✓ Checked", NotChecked = "Not checked", IssueHint = "Click an issue to show it on the frame",
            CheckedHint = "Frames in design/ · captions show what Mason checked · Ctrl+wheel to zoom · F to fit";
        public static string Issues(int n) => n == 1 ? "1 issue" : n + " issues";
        public static string IssuesOf(int n, string name) => Issues(n) + " · " + name;
        public static string FromLastLook(DateTimeOffset at) => "From Mason's last look, " + at.ToLocalTime().ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
        public static string LookFirst(IEnumerable<string> frames) =>
            "Look at the frames you changed before you finish: " + string.Join(", ", frames.Select(Path.GetFileName)) + ". Use view_design, compare each with the request and design/DESIGN.md, and fix what does not match.";
        // §2 compare
        public const string Compare = "Compare", SideBySide = "Side by side", Overlay = "Overlay", Difference = "Difference",
            FixDifferences = "Fix the differences", LooksRight = "Looks right", Opacity = "Opacity",
            CompareEmpty = "Mason could not open the built page. Set it in Preview, then Compare again.",
            CompareNote = "Mason compared the two pictures region by region", OverlayNote = "the built page over the frame",
            FrameLabel = "Frame", BuiltLabel = "Built page", Comparing = "Comparing…",
            CompareAsks = "Mason asks in the conversation before it starts the project’s server.";
        public static string CompareHeader(string frame, string page) => $"Compare · {frame} with {page}";
        public static string Differences(int n) => n == 1 ? "1 difference" : n + " differences";
        public static string CompareHint(int width) => $"Side by side: both at {width} wide · Overlay and Difference use the same two pictures · Esc closes Compare";
        public static string Compared(string frame, string page, int n) => $"Compared {frame} with {page} · " + Differences(n);
        // §3 select
        public const string Select = "Select", BeforeAfter = "Before/After", Undo = "Undo", Clear = "Clear", SendToMason = "Send to Mason",
            ApplyMyself = "Apply myself", LinkTo = "Link to…", Properties = "Properties", AdjustNote = "Shown live on the frame. Nothing is written until sent.",
            TokensFirst = "Tokens are offered first when a value comes from one.",
            SelectHint = "Select: click an element, or drag to select several · S · changes apply live and stay pending",
            TextGroup = "Text", BoxGroup = "Box", LayoutGroup = "Layout", PickAnElement = "Click an element of the frame to see its properties.";
        public static string Adjustments(int n, string frame) => (n == 1 ? "1 adjustment · " : n + " adjustments · ") + Path.GetFileName(frame);
        public static string Applied(string frame, int n) => $"You adjusted {Path.GetFileName(frame)} yourself: " + (n == 1 ? "1 change" : n + " changes");
        public static string Linked(string frame, string element, string target) => $"You linked {element} in {Path.GetFileName(frame)} to {Path.GetFileName(target)}";
        // §4 system
        public const string ReadFromProject = "Read it from this project", Drop = "Drop", KeepAll = "Keep all", Done = "Done",
            SystemToReview = "Design system to review", OpenReview = "Open review", ReviewNote = "Only kept items are written to DESIGN.md and tokens.css.",
            ReviewHint = "Make a design system · Read it from this project · Keep or Drop each item, then Done",
            ReadRequest = "Make a design system. Read it from this project.", DescribeSystem = "Describe it";
        public static string KeptOf(int kept, int all) => $"{kept} of {all} kept";
        public static string ReviewCount(int all, int kept) => $"{all} items · {kept} kept, {all - kept} dropped";
        public static string OffSystem(IEnumerable<string> parts) => "Off-system: " + string.Join(", ", parts);
        // §5 history
        public const string History = "History", Restore = "Restore", NameThisVersion = "Name this version", Now = "Now",
            HistoryHint = "History: click a version to show it · Restore writes it back as your change · named versions are kept";
        public static string HistoryHead(int n) => "History · newest first · " + (n == 1 ? "1 version" : n + " versions");
        public static string VersionWhen(DesignVersion v) => v.WhoWord + " · " + v.At.ToLocalTime().ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
        public static string Restored(string frame, DesignVersion v) => $"You restored {Path.GetFileName(frame)} to the version from " + v.At.ToLocalTime().ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
        // §6 start
        public const string What = "What", Look = "Look", DesignSystemWord = "Design system", References = "References", DescribeIt = "Describe it",
            Sketch = "Sketch", Finished = "Finished", NoneYet = "None yet", MakeOneFirst = "Make one first", AttachPictures = "Attach pictures",
            CapturePage = "Capture a page…", DescribePlaceholder = "What should it be for, and who will use it?",
            SketchNote = "Sketch is a rough wireframe in greys", StartNote = "Send passes these choices with the request; Mason skips the questions they answer.";
        public static readonly string[] Whats = ["A page", "An app screen", "Slides", "A logo or icon", "Something else"];
        public static string AlsoInList(IEnumerable<string> names) => "Also in the list: " + string.Join(" · ", names);
        public static string Captured(string from) => "design/assets/ · captured from " + from;
        // §7 draw
        public const string Draw = "Draw", PenNote = "Pen · marks sit over the frame and are not part of it",
            DrawHint = "Draw: pen, arrow, box and eraser · D · marks go with your next message and clear when the run ends";
        public static string DrawingChip(string frame) => "Drawing · " + Path.GetFileName(frame) + " ×";
        public static string MarkCount(int n) => n == 1 ? "1 mark" : n + " marks";
        // §8 play
        public const string Play = "Play", EscToLeave = "Esc to leave", LinksMove = "Links move between frames", BackWord = "‹ Back", StartWord = "start";
        public static string MissingLink(string target) => $"Link to {Path.GetFileName(target)}: no such frame";
        public static string PlayHeader(string frame) => "Play · " + Path.GetFileName(frame);
        public static string PlayHint(string start) => $"Pages · Click a link count to see its flow · Play opens {Path.GetFileName(start)} full size";
        public const string CliMore = "/design new · /design history NAME · /design restore NAME N · /design compare NAME [PAGE]";
    }
}

/// <summary>§5: versions of each frame in .mason/design-versions/&lt;frame path, / as __&gt;/, as
/// &lt;yyyyMMdd-HHmmss-fff&gt;-&lt;mason|you&gt;.html (or .svg), with index.json (file, at, who, request, name). The 50 newest are
/// kept; named versions are never pruned. Git stays clean because none of it is under design/.</summary>
public static class DesignVersions
{
    public const int Kept = 50;
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly object gate = new();

    static string FolderOf(string workspace, string frame) => CodePaths.InMason(workspace, "design-versions", CodeDesign.Normalize(frame).Replace("/", "__"));
    static string FileOf(string workspace, string frame, string file) => CodePaths.InMason(workspace, "design-versions", CodeDesign.Normalize(frame).Replace("/", "__"), file);
    /// <summary>A name Mason gives a version. The list lies in the project, and what else it names is not Mason's to open or to delete.</summary>
    static bool IsVersion(string? file) => file != null && Regex.IsMatch(file, @"\A[0-9]{8}-[0-9]{6}-[0-9]{3}-(you|mason)\.(html|svg)\z");

    /// <summary>Newest first.</summary>
    public static IReadOnlyList<DesignVersion> List(string workspace, string frame)
    {
        try
        {
            var index = IndexOf(workspace, frame);
            if (!File.Exists(index)) return [];
            return NewestFirst(JsonSerializer.Deserialize<List<DesignVersion>>(File.ReadAllText(index)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    static string IndexOf(string workspace, string frame) => FileOf(workspace, frame, "index.json");
    static DesignVersion[] NewestFirst(List<DesignVersion>? all) => (all ?? []).Where(v => IsVersion(v?.File)).OrderByDescending(v => v.At).ThenByDescending(v => v.File, StringComparer.Ordinal).ToArray();

    public static string Read(string workspace, string frame, string file)
    {
        if (!IsVersion(file)) throw new ArgumentException("Not a version of " + frame + ".");
        return File.ReadAllText(FileOf(workspace, frame, file));
    }

    /// <summary>Saves a version (unless it is the same as the newest) and prunes the old ones. Returns it, or null when
    /// nothing was saved.</summary>
    public static DesignVersion? Save(string workspace, string frame, string content, string who, string request, DateTimeOffset? at = null)
    {
        frame = CodeDesign.Normalize(frame);
        lock (gate)
        {
            try
            {
                var folder = FolderOf(workspace, frame);
                var list = NewestFirst(CodeSavedFile.ReadOrPutAside<List<DesignVersion>>(IndexOf(workspace, frame))).ToList();
                if (list.Count > 0)
                {
                    try { if (File.ReadAllText(Path.Combine(folder, list[0].File)) == content) return null; }
                    catch (IOException) { }
                }
                Directory.CreateDirectory(folder);
                var when = (at ?? DateTimeOffset.UtcNow).ToUniversalTime();
                var ext = frame.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ? ".svg" : ".html";
                string name;
                while (true)
                {
                    name = when.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture) + "-" + (who == "you" ? "you" : "mason") + ext;
                    if (!File.Exists(Path.Combine(folder, name))) break;
                    when = when.AddMilliseconds(1);
                }
                File.WriteAllText(Path.Combine(folder, name), content);
                var version = new DesignVersion(name, when, who == "you" ? "you" : "mason", CodeDesign.RequestTitle(request), null);
                list.Insert(0, version);
                Write(workspace, frame, Prune(folder, list));
                return version;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>Keeps the 50 newest and every named one; deletes the files of the rest.</summary>
    static List<DesignVersion> Prune(string folder, List<DesignVersion> newestFirst)
    {
        var keep = newestFirst.Where((v, i) => i < Kept || v.Name != null).ToList();
        foreach (var gone in newestFirst.Except(keep))
            try { File.Delete(Path.Combine(folder, gone.File)); } catch (IOException) { }
        return keep;
    }

    static void Write(string workspace, string frame, IEnumerable<DesignVersion> list) =>
        File.WriteAllText(IndexOf(workspace, frame), JsonSerializer.Serialize(list.OrderBy(v => v.At).Select(v => new Dictionary<string, object?>
        {
            ["file"] = v.File, ["at"] = v.At.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture),
            ["who"] = v.Who, ["request"] = v.Request, ["name"] = v.Name
        }), Json));

    /// <summary>Name this version: a named version is never pruned.</summary>
    public static void Name(string workspace, string frame, string file, string? name)
    {
        lock (gate)
        {
            var list = List(workspace, frame).Select(v => v.File == file ? v with { Name = name is { Length: > 0 } ? name.Trim() : null } : v).ToList();
            if (!list.Any(v => v.File == file)) throw new ArgumentException("No such version of " + frame + ".");
            Write(workspace, frame, list);
        }
        CodeDesign.Raise(workspace, [CodeDesign.LivePath]);
    }
}

/// <summary>§3 Select and adjust: the request words, and Apply myself (an inline style on the element in the source).</summary>
public static class DesignAdjust
{
    /// <summary>The properties column: group, label, CSS property.</summary>
    public static readonly (string Group, string Label, string Css)[] Properties =
    [
        ("Text", "Font", "font-family"), ("Text", "Size", "font-size"), ("Text", "Weight", "font-weight"), ("Text", "Line height", "line-height"), ("Text", "Colour", "color"),
        ("Box", "Width", "width"), ("Box", "Height", "height"), ("Box", "Padding", "padding"), ("Box", "Margin", "margin"), ("Box", "Gap", "gap"),
        ("Box", "Radius", "border-radius"), ("Box", "Border", "border"), ("Box", "Background", "background-color"), ("Box", "Shadow", "box-shadow"), ("Box", "Opacity", "opacity"),
        ("Layout", "Display", "display"), ("Layout", "Direction", "flex-direction"), ("Layout", "Align", "align-items"), ("Layout", "Justify", "justify-content"),
    ];

    public static string Element(DesignAdjustment a) => a.Selector + (a.Text.Length > 0 ? " “" + a.Text + "”" : "");

    /// <summary>Send to Mason: each element (selector and text) and each property old → new, with the cropped pictures
    /// named so they go with the request.</summary>
    public static string Request(IReadOnlyList<DesignAdjustment> list, IReadOnlyDictionary<string, (string Before, string After)>? pictures = null)
    {
        var lines = new List<string>();
        foreach (var frame in list.GroupBy(a => a.Frame, StringComparer.OrdinalIgnoreCase))
        {
            lines.Add($"Make these adjustments to {frame.Key} in its source, using the design tokens where they exist:");
            foreach (var element in frame.GroupBy(a => (a.Selector, a.Index, a.Tag, a.Text)))
            {
                var first = element.First();
                lines.Add("- " + Element(first) + ": " + string.Join("; ", element.Select(a => a.Property + " " + a.Old + " → " + a.New)));
                if (pictures != null && pictures.TryGetValue(first.Frame + "|" + first.Selector + "|" + first.Index, out var p))
                    lines.Add("  Before: @" + p.Before + " · After: @" + p.After);
            }
        }
        return string.Join("\n", lines);
    }

    /// <summary>The element's nth opening tag in the source (comments, scripts and styles skipped), or -1.</summary>
    public static int FindTag(string html, string tag, int index)
    {
        int n = 0;
        foreach (Match m in Regex.Matches(html, @"<!--.*?-->|<script\b.*?</script\s*>|<style\b.*?</style\s*>|<([a-zA-Z][\w-]*)\b", RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            if (!m.Groups[1].Success)
            {
                // A script or style element still counts as its own tag.
                var own = Regex.Match(m.Value, @"^<(script|style)\b", RegexOptions.IgnoreCase);
                if (own.Success && own.Groups[1].Value.Equals(tag, StringComparison.OrdinalIgnoreCase)) { if (n == index) return m.Index; n++; }
                continue;
            }
            if (!m.Groups[1].Value.Equals(tag, StringComparison.OrdinalIgnoreCase)) continue;
            if (n == index) return m.Index;
            n++;
        }
        return -1;
    }

    /// <summary>Sets one attribute on the opening tag at <paramref name="at"/>.</summary>
    public static string SetAttribute(string html, int at, string name, string value)
    {
        int end = TagEnd(html, at);
        var tag = html[at..end];
        var attribute = new Regex(@"\s" + Regex.Escape(name) + @"\s*=\s*(""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.IgnoreCase);
        var encoded = value.Replace("\"", "&quot;");
        string next = attribute.IsMatch(tag) ? attribute.Replace(tag, " " + name + "=\"" + encoded + "\"", 1)
            : tag.EndsWith("/>") ? tag[..^2].TrimEnd() + " " + name + "=\"" + encoded + "\" />" : tag[..^1] + " " + name + "=\"" + encoded + "\">";
        return html[..at] + next + html[end..];
    }

    static int TagEnd(string html, int at)
    {
        char quote = '\0';
        for (int i = at; i < html.Length; i++)
        {
            char c = html[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c == '>') return i + 1;
        }
        throw new InvalidDataException("The element's tag is not closed in the source.");
    }

    static string Attribute(string tag, string name) =>
        Regex.Match(tag, @"\s" + Regex.Escape(name) + @"\s*=\s*(""([^""]*)""|'([^']*)'|([^\s>]+))", RegexOptions.IgnoreCase) is { Success: true } m
            ? (m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Value) : "";

    /// <summary>Apply myself: each element's adjustments become its inline style in the source (an existing declaration of
    /// the same property is replaced). Values may be tokens (var(--x)).</summary>
    public static string ApplyMyself(string html, IReadOnlyList<DesignAdjustment> list)
    {
        foreach (var element in list.GroupBy(a => (a.Tag, a.Index)).OrderByDescending(g => g.Key.Index))
        {
            int at = FindTag(html, element.Key.Tag, element.Key.Index);
            if (at < 0) throw new InvalidDataException($"Could not find {element.First().Selector} in the source.");
            if (element.Any(a => a.New.IndexOfAny([';', '{', '}', '<', '>', '"']) >= 0)) throw new ArgumentException("A value cannot contain ; { } < > or \".");
            var tag = html[at..TagEnd(html, at)];
            var style = Attribute(tag, "style");
            var parts = style.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            foreach (var a in element)
            {
                parts.RemoveAll(p => p.Split(':')[0].Trim().Equals(a.Property, StringComparison.OrdinalIgnoreCase));
                parts.Add(a.Property + ": " + a.New.Trim());
            }
            html = SetAttribute(html, at, "style", string.Join("; ", parts));
        }
        return html;
    }

    /// <summary>Link to…: the element (or the link around it) gets an href to the frame; any other element is made to go
    /// there when clicked.</summary>
    public static string LinkTo(string html, string tag, int index, string target)
    {
        int at = FindTag(html, tag, index);
        if (at < 0) throw new InvalidDataException("Could not find the element in the source.");
        if (target.IndexOfAny(['"', '\'', '<', '>']) >= 0) throw new ArgumentException("Not a frame name.");
        return tag.Equals("a", StringComparison.OrdinalIgnoreCase) ? SetAttribute(html, at, "href", target) : SetAttribute(html, at, "onclick", "location.href='" + target + "'");
    }
}

/// <summary>§7 Draw: the marks described by element, for the request (models without vision still get them).</summary>
public static class DesignMarks
{
    // The mark-naming rule, the same on the three platforms (Linux core/design_live.cpp describe_marks).
    readonly record struct Box(double Left, double Top, double Right, double Bottom) { public double Area => Math.Max(0, Right - Left) * Math.Max(0, Bottom - Top); }
    static Box BoxOf(IReadOnlyList<double[]> points) => new(points.Min(p => p[0]), points.Min(p => p[1]), points.Max(p => p[0]), points.Max(p => p[1]));
    static string Named(MarkElement e) => e.Selector.Length == 0 ? "an element" : e.Selector;
    static string At(double x, double y) => (int)x + "," + (int)y;

    /// <summary>The element a point is on: the smallest one whose box holds it.</summary>
    public static MarkElement? AtPoint(IReadOnlyList<MarkElement> elements, double x, double y)
    {
        MarkElement? best = null;
        foreach (var e in elements)
        {
            if (x < e.X || y < e.Y || x >= e.X + e.Width || y >= e.Y + e.Height) continue;
            if (best == null || e.Width * e.Height < best.Width * best.Height) best = e;
        }
        return best;
    }

    /// <summary>The element a mark goes around: at least 70% of it inside the box and at most 1.2× the box's area;
    /// one with words beats one without, then the largest; else the element at the box's centre.</summary>
    static MarkElement? Enclosed(IReadOnlyList<MarkElement> elements, Box box)
    {
        MarkElement? best = null;
        foreach (var e in elements)
        {
            double w = Math.Min(box.Right, e.X + e.Width) - Math.Max(box.Left, e.X), h = Math.Min(box.Bottom, e.Y + e.Height) - Math.Max(box.Top, e.Y);
            double inside = w > 0 && h > 0 ? w * h : 0, area = Math.Max(1, e.Width * e.Height);
            if (inside < 0.7 * area || area > box.Area * 1.2) continue;
            if (best == null || ((e.Text.Length == 0) == (best.Text.Length == 0) ? area > best.Width * best.Height : e.Text.Length > 0)) best = e;
        }
        return best ?? AtPoint(elements, (box.Left + box.Right) / 2, (box.Top + box.Bottom) / 2);
    }

    /// <summary>A pen stroke is closed (a circle) when it has more than 4 points and its ends are closer than 35% of its
    /// bounding box's diagonal.</summary>
    public static bool Closed(IReadOnlyList<double[]> points)
    {
        if (points.Count <= 4) return false;
        var box = BoxOf(points);
        double gap = Math.Sqrt(Math.Pow(points[0][0] - points[^1][0], 2) + Math.Pow(points[0][1] - points[^1][1], 2));
        double size = Math.Sqrt(Math.Pow(box.Right - box.Left, 2) + Math.Pow(box.Bottom - box.Top, 2));
        return size > 0 && gap < size * 0.35;
    }

    /// <summary>One mark in words: "arrow from A to B", "arrow pointing at B", "arrow to X,Y", "box around E", "box at
    /// X,Y", "circle around E", "circle at X,Y", "line over E" or "line at X,Y".</summary>
    public static string Describe(DesignMark mark) =>
        mark.Elements != null ? Describe(mark, mark.Elements) : DescribeNamed(mark);

    public static string Describe(DesignMark mark, IReadOnlyList<MarkElement> elements)
    {
        if (mark.Points.Count == 0) return "";
        var box = BoxOf(mark.Points);
        if (mark.Kind == "arrow")
        {
            var from = AtPoint(elements, mark.Points[0][0], mark.Points[0][1]);
            var to = AtPoint(elements, mark.Points[^1][0], mark.Points[^1][1]);
            return from != null && to != null && !ReferenceEquals(from, to) ? "arrow from " + Named(from) + " to " + Named(to)
                : to != null ? "arrow pointing at " + Named(to) : "arrow to " + At(mark.Points[^1][0], mark.Points[^1][1]);
        }
        if (mark.Kind == "box") return Enclosed(elements, box) is { } inside ? "box around " + Named(inside) : "box at " + At(box.Left, box.Top);
        if (Closed(mark.Points)) return Enclosed(elements, box) is { } around ? "circle around " + Named(around) : "circle at " + At(box.Left, box.Top);
        return AtPoint(elements, (box.Left + box.Right) / 2, (box.Top + box.Bottom) / 2) is { } under ? "line over " + Named(under) : "line at " + At(box.Left, box.Top);
    }

    /// <summary>A mark without measured elements, named from what the frame said was around, at the start and at the end.</summary>
    static string DescribeNamed(DesignMark mark)
    {
        if (mark.Points.Count == 0) return "";
        var box = BoxOf(mark.Points);
        return mark.Kind switch
        {
            "arrow" => mark.From is { Length: > 0 } f && mark.To is { Length: > 0 } t && f != t ? "arrow from " + f + " to " + t
                : mark.To is { Length: > 0 } to ? "arrow pointing at " + to : "arrow to " + At(mark.Points[^1][0], mark.Points[^1][1]),
            "box" => mark.Around is { Length: > 0 } a ? "box around " + a : "box at " + At(box.Left, box.Top),
            _ => Closed(mark.Points) ? (mark.Around is { Length: > 0 } c ? "circle around " + c : "circle at " + At(box.Left, box.Top))
                : (mark.Around ?? mark.From) is { Length: > 0 } under ? "line over " + under : "line at " + At(box.Left, box.Top)
        };
    }

    /// <summary>The words that go with the request: "The user drew on FRAME: mark; mark" for each frame with marks.</summary>
    public static string Text(IReadOnlyDictionary<string, IReadOnlyList<DesignMark>> marks, IReadOnlyDictionary<string, string>? pictures = null)
    {
        var lines = new List<string>();
        foreach (var (frame, list) in marks.Where(m => m.Value.Count > 0))
        {
            var said = list.Select(Describe).Where(s => s.Length > 0).ToArray();
            if (said.Length == 0) continue;
            lines.Add("The user drew on " + frame + ": " + string.Join("; ", said) + (pictures != null && pictures.TryGetValue(frame, out var p) ? " (the frame with the marks: @" + p + ")" : ""));
        }
        return string.Join("\n", lines);
    }

    /// <summary>The marks as SVG over the frame, for the picture that goes with the message.</summary>
    public static string Svg(IReadOnlyList<DesignMark> marks, int width, int height, string colour)
    {
        static string N(double v) => v.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        var svg = new StringBuilder($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"{height}\" viewBox=\"0 0 {width} {height}\" style=\"position:fixed;left:0;top:0;pointer-events:none;z-index:2147483647\" fill=\"none\" stroke=\"{colour}\" stroke-width=\"4\" stroke-linecap=\"round\" stroke-linejoin=\"round\">");
        foreach (var m in marks)
        {
            if (m.Points.Count == 0) continue;
            if (m.Kind == "box" && m.Points.Count >= 2)
            {
                var (a, b) = (m.Points[0], m.Points[^1]);
                svg.Append($"<rect x=\"{N(Math.Min(a[0], b[0]))}\" y=\"{N(Math.Min(a[1], b[1]))}\" width=\"{N(Math.Abs(a[0] - b[0]))}\" height=\"{N(Math.Abs(a[1] - b[1]))}\" rx=\"6\"/>");
            }
            else
            {
                svg.Append("<path d=\"M").Append(string.Join(" L", m.Points.Select(p => N(p[0]) + " " + N(p[1])))).Append("\"/>");
                if (m.Kind == "arrow" && m.Points.Count >= 2)
                {
                    var (a, b) = (m.Points[^2], m.Points[^1]);
                    double angle = Math.Atan2(b[1] - a[1], b[0] - a[0]), l = 18;
                    svg.Append($"<path d=\"M{N(b[0] - l * Math.Cos(angle - 0.5))} {N(b[1] - l * Math.Sin(angle - 0.5))} L{N(b[0])} {N(b[1])} L{N(b[0] - l * Math.Cos(angle + 0.5))} {N(b[1] - l * Math.Sin(angle + 0.5))}\"/>");
                }
            }
        }
        return svg.Append("</svg>").ToString();
    }
}

/// <summary>§8: links between frames: normal links (&lt;a href="shop.html"&gt;) and a click that goes to a frame.</summary>
public static class DesignLinks
{
    static readonly Regex Anchor = new(@"<a\b([^>]*)>(.*?)</a\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    static readonly Regex Go = new(@"<([a-zA-Z][\w-]*)\b([^>]*?)\bonclick\s*=\s*(""[^""]*""|'[^']*')([^>]*)>(.*?)</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    static readonly Regex Href = new(@"\bhref\s*=\s*(""([^""]*)""|'([^']*)')", RegexOptions.IgnoreCase);

    /// <summary>The frame a link target names, relative to the frame's folder, or null (a page outside design/, a site,
    /// an anchor).</summary>
    public static string? Target(string frame, string href)
    {
        href = href.Trim();
        if (href.Length == 0 || href.StartsWith('#') || Regex.IsMatch(href, @"^[a-z][a-z0-9+.-]*:|^//", RegexOptions.IgnoreCase)) return null;
        var clean = Uri.UnescapeDataString(href.Split('?', '#')[0]);
        if (!Regex.IsMatch(clean, @"\.(html?|svg)$", RegexOptions.IgnoreCase)) return null;
        var folder = CodeDesign.Normalize(frame);
        folder = folder.Contains('/') ? folder[..folder.LastIndexOf('/')] : "";
        var parts = (clean.StartsWith('/') ? clean.TrimStart('/') : (folder.Length > 0 ? folder + "/" : "") + clean).Split('/').ToList();
        var stack = new List<string>();
        foreach (var p in parts) { if (p is "" or ".") continue; if (p == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); continue; } stack.Add(p); }
        return string.Join("/", stack);
    }

    static string Words(string inner) => Regex.Replace(Regex.Replace(inner, "<[^>]+>", " "), @"\s+", " ").Trim() is var t && t.Length > 30 ? t[..29] + "…" : Regex.Replace(Regex.Replace(inner, "<[^>]+>", " "), @"\s+", " ").Trim();

    /// <summary>The links of one frame, in order, each target once.</summary>
    public static IReadOnlyList<DesignLink> Of(string frame, string html, Func<string, bool> exists)
    {
        var found = new List<DesignLink>();
        void Add(string href, string inner)
        {
            if (Target(frame, href) is not { } to || to.Equals(CodeDesign.Normalize(frame), StringComparison.OrdinalIgnoreCase)) return;
            if (found.Any(l => l.To.Equals(to, StringComparison.OrdinalIgnoreCase))) return;
            found.Add(new(CodeDesign.Normalize(frame), to, Words(inner), !exists(to)));
        }
        html = Regex.Replace(html, @"<!--.*?-->|<script\b.*?</script\s*>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match m in Anchor.Matches(html)) if (Href.Match(m.Groups[1].Value) is { Success: true } h) Add(h.Groups[2].Success ? h.Groups[2].Value : h.Groups[3].Value, m.Groups[2].Value);
        foreach (Match m in Go.Matches(html))
            if (Regex.Match(m.Groups[3].Value, @"location(?:\.href)?\s*=\s*['""]?([^'"";\s]+)") is { Success: true } g) Add(g.Groups[1].Value, m.Groups[5].Value);
        return found;
    }

    /// <summary>The links of every frame in the state.</summary>
    public static IReadOnlyList<DesignLink> All(DesignState state)
    {
        var all = new List<DesignLink>();
        foreach (var f in state.Frames.Where(f => f.VariantOf == null && !f.Svg))
        {
            if (state.Drawing.ContainsKey(f.Path)) continue;
            try
            {
                var links = Of(f.Path, File.ReadAllText(Path.Combine(state.Workspace, f.Path)), to => state.Frame(to) != null);
                all.AddRange(links.Where(l => !state.Drawing.ContainsKey(l.To) && !(l.Missing && state.DeferMissingLinks)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return all;
    }

    /// <summary>view_design's lines for links to frames that do not exist.</summary>
    public static IReadOnlyList<string> Missing(string workspace, string frame, string html) =>
        Of(frame, html, to => File.Exists(Path.Combine(workspace, to.Replace('/', Path.DirectorySeparatorChar)))).Where(l => l.Missing).Select(l => CodeDesign.Words.MissingLink(l.To)).ToArray();

    /// <summary>Play's start: home.html, else the first frame (pages before slides).</summary>
    public static DesignFrame? Start(DesignState state) =>
        state.Frames.FirstOrDefault(f => f.Name.Equals("home.html", StringComparison.OrdinalIgnoreCase) && f.VariantOf == null)
        ?? state.Frames.FirstOrDefault(f => f.Name.Equals("index.html", StringComparison.OrdinalIgnoreCase) && f.VariantOf == null)
        ?? state.Frames.FirstOrDefault(f => f.VariantOf == null && f.Kind == "page") ?? state.Frames.FirstOrDefault(f => f.VariantOf == null);
}

/// <summary>§4: colours and fonts a frame uses that are not in the design system.</summary>
public static class DesignOffSystem
{
    /// <summary>#rrggbb for a CSS colour (hex or rgb/rgba), or null (transparent, a keyword, oklch…).</summary>
    public static string? Hex(string value)
    {
        value = value.Trim().ToLowerInvariant();
        var hex = Regex.Match(value, "^#([0-9a-f]{3}|[0-9a-f]{6})([0-9a-f]{2})?$");
        if (hex.Success)
        {
            var h = hex.Groups[1].Value;
            if (h.Length == 3) h = string.Concat(h.Select(c => new string(c, 2)));
            if (hex.Groups[2].Success && hex.Groups[2].Value == "00") return null;
            return "#" + h;
        }
        var rgb = Regex.Match(value, @"^rgba?\(\s*(\d{1,3})[\s,]+(\d{1,3})[\s,]+(\d{1,3})(?:\s*[,/]\s*([\d.]+%?))?\s*\)$");
        if (!rgb.Success) return null;
        if (rgb.Groups[4].Success && (rgb.Groups[4].Value is "0" or "0%" || rgb.Groups[4].Value.StartsWith("0.0") && double.Parse(rgb.Groups[4].Value.TrimEnd('%'), System.Globalization.CultureInfo.InvariantCulture) == 0)) return null;
        return "#" + string.Concat(new[] { 1, 2, 3 }.Select(i => Math.Min(255, int.Parse(rgb.Groups[i].Value)).ToString("x2")));
    }

    static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase) { "serif", "sans-serif", "monospace", "cursive", "fantasy", "system-ui", "ui-sans-serif", "ui-serif", "ui-monospace", "ui-rounded", "emoji", "math", "fangsong", "inherit", "initial", "-apple-system", "blinkmacsystemfont" };
    static IEnumerable<string> Families(string stack) => stack.Split(',').Select(f => f.Trim().Trim('"', '\'').Trim()).Where(f => f.Length > 0);

    /// <summary>"Off-system: #ff4d9d (2 elements), font Comic Sans", or "" when everything is in the system. Default black
    /// text and transparent are never counted (white is: a white background in a system without white is off-system);
    /// with no colour tokens, colours are not judged.</summary>
    public static string Line(IReadOnlyDictionary<string, int> colours, IReadOnlyDictionary<string, int> fonts, IReadOnlyList<DesignToken> tokens)
    {
        var known = tokens.Select(t => Hex(t.Value)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var knownFonts = tokens.Where(t => t.Name.Contains("font", StringComparison.OrdinalIgnoreCase) || t.Kind == "other").SelectMany(t => Families(t.Value)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>();
        if (known.Count > 0)
            foreach (var (colour, count) in colours.Select(c => (Hex(c.Key), c.Value)).Where(c => c.Item1 != null).GroupBy(c => c.Item1!).Select(g => (g.Key, g.Sum(x => x.Value))).OrderByDescending(c => c.Item2).ThenBy(c => c.Key, StringComparer.Ordinal))
                if (colour != "#000000" && !known.Contains(colour)) parts.Add(colour + " (" + count + (count == 1 ? " element)" : " elements)"));
        if (knownFonts.Count > 0)
            foreach (var font in fonts.Keys.Select(f => Families(f).FirstOrDefault() ?? "").Where(f => f.Length > 0 && !Generic.Contains(f)).Distinct(StringComparer.OrdinalIgnoreCase))
                if (!knownFonts.Contains(font)) parts.Add("font " + font);
        return parts.Count == 0 ? "" : CodeDesign.Words.OffSystem(parts.Take(6));
    }
}

/// <summary>§4: a design system read from the project, item by item, for Keep or Drop (.mason/design-proposal.json,
/// shared with macOS and Linux). Only kept items are written to DESIGN.md and tokens.css, in the open DESIGN.md layout.</summary>
/// <summary>§4: a design system read from the project, waiting for review. The model writes it as
/// .mason/design-proposal/DESIGN.md and tokens.css (the same files as a system, outside design/); each token and each
/// component of DESIGN.md is an item to Keep or Drop. Done writes only the kept items into design/ and removes the
/// proposal folder (the same format on every platform). Keep/Drop choices live in the design state, not on disk.</summary>
public sealed class DesignProposal
{
    public sealed class Item
    {
        public string Group { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Token { get; set; }
        public string Value { get; set; } = "";
        public string Note { get; set; } = "";
        public Dictionary<string, string>? Tokens { get; set; }
        public bool Kept { get; set; } = true;
        /// <summary>"--color-accent · #3b5bdb · 38 uses".</summary>
        public string Detail => string.Join(" · ", new[] { Token ?? "", Value, Note }.Where(s => s.Trim().Length > 0));
        public string Key => Group + "|" + (Token ?? Name);
    }
    public string Source { get; set; } = "";
    public string Name { get; set; } = "";
    public string Purpose { get; set; } = "";
    public List<Item> Items { get; set; } = [];
    string designMd = "";

    public const string File = ".mason/design-proposal";
    public static bool Within(string relative) => relative.Equals(File, StringComparison.OrdinalIgnoreCase) || relative.StartsWith(File + "/", StringComparison.OrdinalIgnoreCase);
    public static readonly (string Key, string Heading)[] Groups = [("colours", "Colours"), ("type", "Type"), ("spacing", "Spacing"), ("radius", "Radius and shadow"), ("shadow", "Radius and shadow"), ("components", "Components")];

    static string PathOf(string workspace) => CodePaths.InMason(workspace, "design-proposal");
    // Dropped items per project (the design state is per process; nothing is written until Done).
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>> dropped = new(StringComparer.OrdinalIgnoreCase);

    static string GroupOf(string token, string value)
    {
        var t = token.ToLowerInvariant();
        if (t.Contains("shadow") || t.Contains("elevation")) return "shadow";
        if (t.Contains("radius") || t.Contains("round")) return "radius";
        if (t.Contains("font") || t.Contains("text") || t.Contains("line-height") || t.Contains("leading") || t.Contains("type") || t.Contains("weight")) return "type";
        if (t.Contains("space") || t.Contains("gap") || t.Contains("pad") || t.Contains("margin") || t.Contains("size") || t.Contains("width")) return "spacing";
        if (DesignOffSystem.Hex(value) != null || t.Contains("color") || t.Contains("colour") || Regex.IsMatch(value, @"^(#|rgb|hsl|oklch)", RegexOptions.IgnoreCase)) return "colours";
        return "spacing";
    }

    public static DesignProposal? Load(string workspace)
    {
        try
        {
            var folder = PathOf(workspace);
            var tokensFile = System.IO.Path.Combine(folder, "tokens.css");
            var mdFile = System.IO.Path.Combine(folder, "DESIGN.md");
            if (!System.IO.File.Exists(tokensFile) && !System.IO.File.Exists(mdFile)) return null;
            var p = new DesignProposal();
            var md = System.IO.File.Exists(mdFile) ? System.IO.File.ReadAllText(mdFile) : "";
            p.designMd = md;
            p.Name = Regex.Match(md, @"^#\s+(.+?)(\s+design system)?\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase) is { Success: true } h ? h.Groups[1].Value.Trim() : "";
            p.Source = Regex.Match(md, @"^(?:Source|From|Read from):\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase) is { Success: true } s ? s.Groups[1].Value.Trim() : "";
            if (System.IO.File.Exists(tokensFile))
                foreach (Match m in Regex.Matches(Regex.Replace(System.IO.File.ReadAllText(tokensFile), @"/\*.*?\*/", "", RegexOptions.Singleline), @"(--[\w-]+)\s*:\s*([^;{}]+);"))
                {
                    var token = m.Groups[1].Value; var value = m.Groups[2].Value.Trim();
                    if (p.Items.Any(i => i.Token == token)) continue;
                    // A note for the token from DESIGN.md: the rest of the line that names it.
                    var note = Regex.Match(md, "^.*" + Regex.Escape(token) + @"[`*]*\s*(?:[:·—-]\s*)?(.*)$", RegexOptions.Multiline) is { Success: true } n ? Regex.Replace(n.Groups[1].Value, @"[`*]", "").Trim() : "";
                    if (note.Contains(value, StringComparison.OrdinalIgnoreCase)) note = note.Replace(value, "", StringComparison.OrdinalIgnoreCase).Trim(' ', '·', ',', '—', '-');
                    p.Items.Add(new Item { Group = GroupOf(token, value), Name = CodeDesign.Label(token), Token = token, Value = value, Note = note });
                }
            // A spacing scale and a set of radii are one item each (Scale 4 · 8 · 12, Radius 6 · 8 · 14).
            foreach (var (group, name) in new[] { ("spacing", "Scale"), ("radius", "Radius") })
            {
                var members = p.Items.Where(i => i.Group == group).ToList();
                if (members.Count < 2) continue;
                int at = p.Items.IndexOf(members[0]);
                p.Items.RemoveAll(members.Contains);
                p.Items.Insert(at, new Item
                {
                    Group = group, Name = name, Token = null,
                    Value = string.Join(" · ", members.Select(m => Regex.Replace(m.Value, @"px\b", ""))),
                    Tokens = members.ToDictionary(m => m.Token!, m => m.Value)
                });
            }
            // Components: the bullets under DESIGN.md's Components heading.
            var components = Regex.Match(md, @"^##\s+Components\s*$(.*?)(?=^##\s|\z)", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (components.Success)
                foreach (Match b in Regex.Matches(components.Groups[1].Value, @"^\s*[-*]\s+(.+)$", RegexOptions.Multiline))
                {
                    var line = Regex.Replace(b.Groups[1].Value, @"[`*]", "").Trim();
                    var parts = line.Split([':', '—'], 2);
                    p.Items.Add(new Item { Group = "components", Name = parts[0].Trim(), Note = parts.Length > 1 ? parts[1].Trim() : "" });
                }
            var gone = dropped.GetValueOrDefault(Key(workspace));
            if (gone != null) foreach (var i in p.Items) i.Kept = !gone.Contains(i.Key);
            return p.Items.Count == 0 ? null : p;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
    static string Key(string workspace) => System.IO.Path.GetFullPath(workspace).TrimEnd('\\', '/');
    /// <summary>Records the Keep/Drop choices in the design state and raises the one design event.</summary>
    public void Save(string workspace)
    {
        dropped[Key(workspace)] = Items.Where(i => !i.Kept).Select(i => i.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        CodeDesign.RaiseLive(workspace);
    }

    /// <summary>The CSS variables of the kept items.</summary>
    public IReadOnlyList<(string Name, string Value)> KeptTokens()
    {
        var all = new List<(string, string)>();
        foreach (var item in Items.Where(i => i.Kept && i.Group != "components"))
        {
            if (item.Token is { Length: > 2 } t && t.StartsWith("--") && item.Value.Trim().Length > 0) all.Add((t.Trim(), item.Value.Trim()));
            foreach (var (k, v) in item.Tokens ?? []) if (k.StartsWith("--") && v.Trim().Length > 0) all.Add((k.Trim(), v.Trim()));
        }
        return all.Where(t => t.Item2.IndexOfAny([';', '{', '}']) < 0).GroupBy(t => t.Item1).Select(g => g.First()).ToArray();
    }

    public string TokensCss() => ":root {\n" + string.Concat(KeptTokens().Select(t => "  " + t.Name + ": " + t.Value + ";\n")) + "}\n";

    /// <summary>DESIGN.md with only the kept items: the proposal's own text with the lines naming a dropped token or
    /// component removed; when the proposal had no DESIGN.md, one in the open layout.</summary>
    public string DesignMd()
    {
        if (designMd.Trim().Length > 0)
        {
            var gone = Items.Where(i => !i.Kept).ToArray();
            var lines = designMd.Replace("\r\n", "\n").Split('\n').Where(line =>
                !gone.Any(i => i.Token != null ? line.Contains(i.Token, StringComparison.Ordinal)
                    : i.Tokens is { Count: > 0 } set ? set.Keys.Any(k => line.Contains(k, StringComparison.Ordinal))
                    : Regex.IsMatch(line, @"^\s*[-*]\s+[`*]*" + Regex.Escape(i.Name) + @"\b", RegexOptions.IgnoreCase)));
            return string.Join("\n", lines);
        }
        return OpenLayout();
    }
    string OpenLayout()
    {
        var name = Name.Trim().Length > 0 ? Name.Trim() : "Project";
        var md = new StringBuilder($"# {name} design system\n\n## Purpose\n\n");
        md.Append(Purpose.Trim().Length > 0 ? Purpose.Trim() : "Read from this project's own styles and components" + (Source.Trim().Length > 0 ? ": " + Source.Trim() : "") + ".").Append("\n\n");
        void Section(string heading, IEnumerable<Item> items)
        {
            var list = items.Where(i => i.Kept).ToArray();
            md.Append("## ").Append(heading).Append("\n\n");
            if (list.Length == 0) { md.Append("None kept.\n\n"); return; }
            foreach (var i in list) md.Append("- **").Append(i.Name.Trim()).Append("**").Append(i.Detail.Length > 0 ? ": " + i.Detail : "").Append('\n');
            md.Append('\n');
        }
        Section("Colours", Items.Where(i => i.Group == "colours"));
        Section("Type", Items.Where(i => i.Group == "type"));
        Section("Spacing", Items.Where(i => i.Group is "spacing" or "radius" or "shadow"));
        Section("Components", Items.Where(i => i.Group == "components"));
        md.Append("## Do and don't\n\n- Do use the variables in tokens.css for every colour, size and radius.\n- Don't add colours or fonts that are not listed here.\n");
        return md.ToString();
    }

    /// <summary>Done: writes design/DESIGN.md and design/tokens.css from the kept items and removes the proposal. Returns
    /// the two paths.</summary>
    public string[] Finish(string workspace) => Finish(workspace, out _);

    /// <summary>Done, as the user's change: both files are in Changes, and Undo can bring them back.</summary>
    public string[] Finish(CodeStore store, CodeSession session)
    {
        var written = Finish(session.Workspace, out var before);
        foreach (var path in written) CodeDesign.Record(store, session, path, before[path], CodeDesign.TextOf(session.Workspace, path), "Kept " + Items.Count(i => i.Kept) + " design-system items");
        return written;
    }

    string[] Finish(string workspace, out Dictionary<string, string?> before)
    {
        string[] written = ["design/DESIGN.md", "design/tokens.css"];
        // Unless both can be read, neither is written.
        before = written.ToDictionary(path => path, path => CodeDesign.TextOf(workspace, path, write: true));
        CodeDesign.Write(workspace, written[0], DesignMd());
        CodeDesign.Write(workspace, written[1], TokensCss());
        try { Directory.Delete(PathOf(workspace), recursive: true); } catch (IOException) { }
        dropped.TryRemove(Key(workspace), out _);
        CodeDesign.Raise(workspace, written.Append(CodeDesign.LivePath).ToArray());
        return written;
    }

    /// <summary>Whether the project has code of its own to read a system from (anything beyond design/ and dot folders).</summary>
    public static bool ProjectHasCode(string workspace)
    {
        try
        {
            return Directory.EnumerateFiles(workspace, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 4, AttributesToSkip = FileAttributes.Hidden | FileAttributes.ReparsePoint })
                .Select(f => System.IO.Path.GetRelativePath(workspace, f).Replace('\\', '/'))
                .Take(4000).Any(p => !p.StartsWith("design/", StringComparison.OrdinalIgnoreCase) && !p.StartsWith('.') && !p.Contains("/.") && !p.StartsWith("node_modules/")
                    && System.IO.Path.GetExtension(p).ToLowerInvariant() is ".css" or ".scss" or ".less" or ".js" or ".jsx" or ".ts" or ".tsx" or ".vue" or ".svelte" or ".html" or ".htm" or ".xaml" or ".swift" or ".kt" or ".dart" or ".cs" or ".cpp");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

/// <summary>§6: the guided start's choices, passed with the request.</summary>
public sealed record DesignStart(string What, string Look, string? System, IReadOnlyList<string> References, string Describe)
{
    static string Noun(string what) => what switch { "A page" => "a page", "An app screen" => "an app screen", "Slides" => "slides", "A logo or icon" => "a logo or icon", _ => "something" };

    /// <summary>"Design a page: …" then Look, Design system and References lines. It starts with "Design " so it is design
    /// work from the first step, and the skill skips the questions these lines answer.</summary>
    public string Request()
    {
        var lines = new List<string> { "Design " + Noun(What) + (Describe.Trim().Length > 0 ? ": " + Describe.Trim() : ".") };
        lines.Add("Look: " + (Look == CodeDesign.Words.Sketch ? "sketch (a rough wireframe in greys)" : "finished"));
        lines.Add("Design system: " + (System is { Length: > 0 } s ? s : "none yet"));
        if (References.Count > 0) lines.Add("References: " + string.Join(" ", References.Select(r => r.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? r : "@" + (r.Contains(' ') ? "\"" + r + "\"" : r))));
        return string.Join("\n", lines);
    }

    /// <summary>The name a captured page is saved as under design/assets/.</summary>
    public static string CaptureName(string url)
    {
        var slug = Regex.Replace(Regex.Replace(url, @"^[a-z]+://", "", RegexOptions.IgnoreCase), @"[^A-Za-z0-9]+", "-").Trim('-').ToLowerInvariant();
        var parts = slug.Split('-', StringSplitOptions.RemoveEmptyEntries);
        // localhost-5173-pricing → pricing; a bare host keeps its name.
        var tail = parts.Where(p => !p.All(char.IsDigit) && p is not ("localhost" or "www" or "http" or "https" or "html" or "127" or "0")).LastOrDefault() ?? "page";
        return (tail.Length > 40 ? tail[..40] : tail) + "-capture";
    }
}

/// <summary>§6 in the CLI: `/design new` asks the panel's choices as a short numbered prompt. Enter takes the first
/// choice; a reference that is a web address is captured by the caller.</summary>
public static class DesignStartPrompt
{
    public static DesignStart? Ask(Func<string?> read, Action<string> write, IReadOnlyList<string> systems)
    {
        static string Numbered(IEnumerable<string> choices) => string.Join("  ", choices.Select((c, i) => (i + 1) + " " + c));
        int Pick(string label, IReadOnlyList<string> choices, out bool ended)
        {
            write(label + "  " + Numbered(choices));
            var typed = read(); ended = typed == null;
            return int.TryParse(typed?.Trim(), out var n) && n >= 1 && n <= choices.Count ? n - 1 : 0;
        }
        var what = CodeDesign.Words.Whats[Pick(CodeDesign.Words.What, CodeDesign.Words.Whats, out var end)];
        if (end) return null;
        var look = new[] { CodeDesign.Words.Sketch, CodeDesign.Words.Finished }[Pick(CodeDesign.Words.Look, [CodeDesign.Words.Sketch, CodeDesign.Words.Finished], out end)];
        if (end) return null;
        string? system = null;
        if (systems.Count > 0)
        {
            var list = systems.Append(CodeDesign.Words.NoneYet).ToArray();
            int n = Pick(CodeDesign.Words.DesignSystemWord, list, out end);
            if (end) return null;
            system = n < systems.Count ? systems[n] : null;
        }
        else write(CodeDesign.Words.DesignSystemWord + "  " + CodeDesign.Words.NoneYet + " · /design system to " + CodeDesign.Words.MakeOneFirst.ToLowerInvariant());
        write(CodeDesign.Words.References + "  pictures or a page address, separated by spaces · Enter for none");
        var refs = read(); if (refs == null) return null;
        write(CodeDesign.Words.DescribeIt + "  " + CodeDesign.Words.DescribePlaceholder);
        var describe = read(); if (describe == null) return null;
        return new DesignStart(what, look, system, refs.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), describe.Trim());
    }
}

/// <summary>PNG pictures without any image library: decode 8-bit pictures to RGBA and encode RGBA (Compare's pictures).</summary>
public static class DesignPng
{
    public sealed record Picture(int Width, int Height, byte[] Rgba);

    static int Big(byte[] b, int at) => (b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3];

    public static Picture Decode(byte[] png)
    {
        if (png.Length < 33 || png[0] != 0x89 || png[1] != 'P') throw new InvalidDataException("Not a PNG picture.");
        int pos = 8, w = 0, h = 0, depth = 0, type = 0, interlace = 0;
        byte[]? palette = null, alpha = null;
        var data = new MemoryStream();
        while (pos + 8 <= png.Length)
        {
            int length = Big(png, pos); var kind = Encoding.ASCII.GetString(png, pos + 4, 4); int at = pos + 8;
            if (at + length > png.Length) break;
            switch (kind)
            {
                case "IHDR": w = Big(png, at); h = Big(png, at + 4); depth = png[at + 8]; type = png[at + 9]; interlace = png[at + 12]; break;
                case "PLTE": palette = png[at..(at + length)]; break;
                case "tRNS": alpha = png[at..(at + length)]; break;
                case "IDAT": data.Write(png, at, length); break;
            }
            if (kind == "IEND") break;
            pos = at + length + 4;
        }
        if (depth != 8 || interlace != 0) throw new InvalidDataException("Only 8-bit, non-interlaced PNG pictures can be compared.");
        int channels = type switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw new InvalidDataException("Unknown PNG colour type.") };
        int stride = w * channels;
        var raw = new byte[(stride + 1) * h];
        data.Position = 0;
        using (var z = new ZLibStream(data, CompressionMode.Decompress)) z.ReadExactly(raw);
        var rgba = new byte[w * h * 4];
        var prev = new byte[stride]; var row = new byte[stride];
        for (int y = 0; y < h; y++)
        {
            int filter = raw[y * (stride + 1)];
            Array.Copy(raw, y * (stride + 1) + 1, row, 0, stride);
            for (int i = 0; i < stride; i++)
            {
                int left = i >= channels ? row[i - channels] : 0, up = prev[i], corner = i >= channels ? prev[i - channels] : 0;
                row[i] = (byte)(row[i] + filter switch
                {
                    1 => left, 2 => up, 3 => (left + up) / 2,
                    4 => Paeth(left, up, corner), _ => 0
                });
            }
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4, s = x * channels;
                switch (type)
                {
                    case 6: rgba[o] = row[s]; rgba[o + 1] = row[s + 1]; rgba[o + 2] = row[s + 2]; rgba[o + 3] = row[s + 3]; break;
                    case 2: rgba[o] = row[s]; rgba[o + 1] = row[s + 1]; rgba[o + 2] = row[s + 2]; rgba[o + 3] = 255; break;
                    case 0: rgba[o] = rgba[o + 1] = rgba[o + 2] = row[s]; rgba[o + 3] = 255; break;
                    case 4: rgba[o] = rgba[o + 1] = rgba[o + 2] = row[s]; rgba[o + 3] = row[s + 1]; break;
                    case 3:
                        int p = row[s] * 3;
                        if (palette != null && p + 2 < palette.Length) { rgba[o] = palette[p]; rgba[o + 1] = palette[p + 1]; rgba[o + 2] = palette[p + 2]; }
                        rgba[o + 3] = alpha != null && row[s] < alpha.Length ? alpha[row[s]] : (byte)255; break;
                }
            }
            (prev, row) = (row, prev);
        }
        return new(w, h, rgba);
    }

    static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    static readonly uint[] Table = Enumerable.Range(0, 256).Select(n => { uint c = (uint)n; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; return c; }).ToArray();
    static uint Crc(byte[] bytes, int start, int length) { uint c = 0xFFFFFFFFu; for (int i = start; i < start + length; i++) c = Table[(c ^ bytes[i]) & 0xFF] ^ (c >> 8); return c ^ 0xFFFFFFFFu; }

    public static byte[] Encode(Picture picture)
    {
        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string kind, byte[] body)
        {
            var bytes = new byte[body.Length + 4];
            Encoding.ASCII.GetBytes(kind).CopyTo(bytes, 0); body.CopyTo(bytes, 4);
            output.Write([(byte)(body.Length >> 24), (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length]);
            output.Write(bytes);
            uint crc = Crc(bytes, 0, bytes.Length);
            output.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
        }
        int w = picture.Width, h = picture.Height;
        Chunk("IHDR", [(byte)(w >> 24), (byte)(w >> 16), (byte)(w >> 8), (byte)w, (byte)(h >> 24), (byte)(h >> 16), (byte)(h >> 8), (byte)h, 8, 6, 0, 0, 0]);
        using var packed = new MemoryStream();
        using (var z = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            for (int y = 0; y < h; y++) { z.WriteByte(0); z.Write(picture.Rgba, y * w * 4, w * 4); }
        Chunk("IDAT", packed.ToArray());
        Chunk("IEND", []);
        return output.ToArray();
    }
}

/// <summary>An element of a page, as Compare reads it: its short selector, its words, its box and its colours.</summary>
public sealed record DesignElement(string Selector, string Text, double X, double Y, double W, double H, string Color, string Background);

/// <summary>One region where the built page differs from the frame.</summary>
public sealed record DesignDiff(int Number, string Selector, string Text, string Kind, string Detail, int X, int Y, int W, int H)
{
    public string Element => Selector + (Text.Length > 0 ? " “" + Text + "”" : "");
}

/// <summary>§2: Compare's result: both pictures at the frame's size, the difference picture and the differing regions.</summary>
public sealed record DesignCompareResult(string Frame, string Page, string PageLabel, int Width, int Height, byte[] FramePng, byte[] BuiltPng, byte[] DifferencePng, IReadOnlyList<DesignDiff> Diffs)
{
    public string Header => CodeDesign.Words.CompareHeader(Path.GetFileName(Frame), Page);

    /// <summary>The run's last step (once a request): the list as Mason's check.</summary>
    public string Check() =>
        $"Mason compared {Frame} with the built page {Page}, region by region. These differ:\n" + string.Join("\n", Diffs.Select(d => $"{d.Number}. {d.Element} ({d.Kind}): {d.Detail}")) +
        "\nFix them so the built page matches the frame.";

    /// <summary>Fix the differences: the list, with both pictures, as a new request.</summary>
    public string FixRequest(string framePicture, string builtPicture) =>
        $"Fix the differences between {Frame} and the built page {Page}:\n" + string.Join("\n", Diffs.Select(d => $"{d.Number}. {d.Element} ({d.Kind}): {d.Detail}")) +
        $"\nThe frame: @{framePicture}\nThe built page: @{builtPicture}";
}

public static class DesignCompare
{
    public readonly record struct Region(int X, int Y, int W, int H);

    /// <summary>Compares two pictures in square cells and joins neighbouring differing cells into regions, largest first.</summary>
    public static IReadOnlyList<Region> Regions(DesignPng.Picture a, DesignPng.Picture b, int cell = 16)
    {
        int w = Math.Min(a.Width, b.Width), h = Math.Min(a.Height, b.Height);
        int cols = (w + cell - 1) / cell, rows = (h + cell - 1) / cell;
        var hot = new bool[cols, rows];
        for (int cy = 0; cy < rows; cy++)
            for (int cx = 0; cx < cols; cx++)
            {
                int changed = 0, total = 0;
                for (int y = cy * cell; y < Math.Min(h, (cy + 1) * cell); y++)
                    for (int x = cx * cell; x < Math.Min(w, (cx + 1) * cell); x++)
                    {
                        int i = (y * a.Width + x) * 4, j = (y * b.Width + x) * 4; total++;
                        int d = Math.Max(Math.Abs(a.Rgba[i] - b.Rgba[j]), Math.Max(Math.Abs(a.Rgba[i + 1] - b.Rgba[j + 1]), Math.Abs(a.Rgba[i + 2] - b.Rgba[j + 2])));
                        if (d > 40) changed++;
                    }
                hot[cx, rows > 0 ? cy : 0] = total > 0 && changed >= Math.Max(3, total / 40);
            }
        var seen = new bool[cols, rows];
        var regions = new List<Region>();
        for (int cy = 0; cy < rows; cy++)
            for (int cx = 0; cx < cols; cx++)
            {
                if (!hot[cx, cy] || seen[cx, cy]) continue;
                int x0 = cx, y0 = cy, x1 = cx, y1 = cy;
                var queue = new Queue<(int, int)>(); queue.Enqueue((cx, cy)); seen[cx, cy] = true;
                while (queue.Count > 0)
                {
                    var (x, y) = queue.Dequeue();
                    x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y);
                    // Neighbours one cell apart join too, so a word is one region, not one per letter.
                    for (int dy = -2; dy <= 2; dy++)
                        for (int dx = -2; dx <= 2; dx++)
                        {
                            int nx = x + dx, ny = y + dy;
                            if (nx < 0 || ny < 0 || nx >= cols || ny >= rows || seen[nx, ny] || !hot[nx, ny]) continue;
                            seen[nx, ny] = true; queue.Enqueue((nx, ny));
                        }
                }
                int rx = x0 * cell, ry = y0 * cell;
                regions.Add(new(rx, ry, Math.Min(w, (x1 + 1) * cell) - rx, Math.Min(h, (y1 + 1) * cell) - ry));
            }
        return regions.OrderByDescending(r => r.W * r.H).ThenBy(r => r.Y).ThenBy(r => r.X).ToArray();
    }

    static double Overlap(Region r, DesignElement e)
    {
        double ix = Math.Max(0, Math.Min(r.X + r.W, e.X + e.W) - Math.Max(r.X, e.X)), iy = Math.Max(0, Math.Min(r.Y + r.H, e.Y + e.H) - Math.Max(r.Y, e.Y));
        double inter = ix * iy, union = r.W * (double)r.H + e.W * e.H - inter;
        return union <= 0 ? 0 : inter / union;
    }

    /// <summary>Names each region by the frame's element there and says how the built page differs: position, size, colour
    /// or missing. Up to <paramref name="max"/>, numbered in reading order.</summary>
    public static IReadOnlyList<DesignDiff> Differences(IReadOnlyList<Region> regions, IReadOnlyList<DesignElement> frame, IReadOnlyList<DesignElement> built, int max = 8)
    {
        // Each element is matched with the same one on the other page: same selector and words, the nth with the nth.
        static Dictionary<DesignElement, DesignElement?> Pair(IReadOnlyList<DesignElement> from, IReadOnlyList<DesignElement> to)
        {
            var pairs = new Dictionary<DesignElement, DesignElement?>(ReferenceEqualityComparer.Instance);
            foreach (var group in from.GroupBy(e => (e.Selector, e.Text)))
            {
                var others = to.Where(e => e.Selector == group.Key.Selector && e.Text == group.Key.Text).ToList();
                // Words moved to another element (a renamed class) still pair by the words.
                if (others.Count == 0 && group.Key.Text.Length > 0) others = to.Where(e => e.Text == group.Key.Text).ToList();
                int i = 0; foreach (var e in group) pairs[e] = i < others.Count ? others[i++] : null;
            }
            return pairs;
        }
        static bool Inside(DesignElement outer, DesignElement inner) => !ReferenceEquals(outer, inner) && inner.X >= outer.X - 1 && inner.Y >= outer.Y - 1
            && inner.X + inner.W <= outer.X + outer.W + 1 && inner.Y + inner.H <= outer.Y + outer.H + 1 && outer.W * outer.H > inner.W * inner.H;
        static (string Kind, string Detail, double Dx, double Dy)? Compare(DesignElement f, DesignElement b)
        {
            string fBg = DesignOffSystem.Hex(f.Background) ?? "", bBg = DesignOffSystem.Hex(b.Background) ?? "", fC = DesignOffSystem.Hex(f.Color) ?? "", bC = DesignOffSystem.Hex(b.Color) ?? "";
            if (fBg != bBg && (fBg.Length > 0 || bBg.Length > 0)) return ("colour", $"{(fBg.Length > 0 ? fBg : "no background")} in the frame, {(bBg.Length > 0 ? bBg : "no background")} built", 0, 0);
            if (fC != bC && fC.Length > 0 && bC.Length > 0 && f.Text.Length > 0) return ("colour", $"{fC} in the frame, {bC} built", 0, 0);
            double dx = b.X - f.X, dy = b.Y - f.Y;
            // A box (a card, a panel) that changed size is named by its size, even when that moved it too.
            bool boxed = fBg.Length > 0 || bBg.Length > 0;
            if (boxed && (Math.Abs(f.W - b.W) > 8 || Math.Abs(f.H - b.H) > 8))
                return ("size", Math.Abs(f.W - b.W) >= Math.Abs(f.H - b.H) ? $"{Math.Round(f.W)} wide in the frame, {Math.Round(b.W)} built" : $"{Math.Round(f.H)} tall in the frame, {Math.Round(b.H)} built", 0, 0);
            if (Math.Abs(dx) > 2 || Math.Abs(dy) > 2)
                return ("position", Math.Abs(dy) >= Math.Abs(dx) ? $"{Math.Round(Math.Abs(dy))}px {(dy > 0 ? "lower" : "higher")} than the frame" : $"{Math.Round(Math.Abs(dx))}px further {(dx > 0 ? "right" : "left")} than the frame", dx, dy);
            if (Math.Abs(f.W - b.W) > 2 || Math.Abs(f.H - b.H) > 2)
                return ("size", Math.Abs(f.W - b.W) >= Math.Abs(f.H - b.H) ? $"{Math.Round(f.W)} wide in the frame, {Math.Round(b.W)} built" : $"{Math.Round(f.H)} tall in the frame, {Math.Round(b.H)} built", 0, 0);
            return null;
        }
        var frameShown = frame.Where(e => e.W > 0 && e.H > 0).ToList(); var builtShown = built.Where(e => e.W > 0 && e.H > 0).ToList();
        var toBuilt = Pair(frameShown, builtShown); var toFrame = Pair(builtShown, frameShown);
        static bool In(Region r, DesignElement e)
        {
            double ix = Math.Max(0, Math.Min(r.X + r.W, e.X + e.W) - Math.Max(r.X, e.X)), iy = Math.Max(0, Math.Min(r.Y + r.H, e.Y + e.H) - Math.Max(r.Y, e.Y));
            return ix * iy >= 0.5 * e.W * e.H || Overlap(r, e) > 0.05;
        }
        // Every element in a differing region that differs from its pair; an element explained by a bigger one around it
        // (missing with it, moved the same way, or inside one that changed size) is not listed again.
        var all = new List<(Region Region, DesignElement Element, string Kind, string Detail, double Dx, double Dy, bool Built)>();
        foreach (var region in regions)
        {
            foreach (var f in frameShown.Where(e => In(region, e)))
            {
                if (all.Any(a => ReferenceEquals(a.Element, f))) continue;
                if (toBuilt[f] is not { } b) { all.Add((region, f, "missing", "Not on the built page", 0, 0, false)); continue; }
                if (Compare(f, b) is { } d) all.Add((region, f, d.Kind, d.Detail, d.Dx, d.Dy, false));
            }
            foreach (var b in builtShown.Where(e => In(region, e)))
                if (toFrame[b] == null && !all.Any(a => ReferenceEquals(a.Element, b))) all.Add((region, b, "missing", "Not in the frame", 0, 0, true));
        }
        bool Explained((Region Region, DesignElement Element, string Kind, string Detail, double Dx, double Dy, bool Built) x) => all.Any(o =>
            o.Built == x.Built && Inside(o.Element, x.Element) && (o.Kind == "missing" && x.Kind == "missing"
                || o.Kind == "position" && x.Kind is "position" or "size" && Math.Abs(o.Dx - x.Dx) <= 2 && Math.Abs(o.Dy - x.Dy) <= 2
                || o.Kind == "size" && x.Kind is "position" or "size"));
        var kept = all.Where(x => !Explained(x)).ToList();
        // Elements moved by the change of a sibling block (one size change in the region) follow from it.
        kept = kept.Where(x => !(x.Kind == "position" && kept.Any(o => o.Kind == "size" && !ReferenceEquals(o.Element, x.Element) && ReferenceEquals(o.Region, x.Region) && o.Element.W * o.Element.H > x.Element.W * x.Element.H))).ToList();
        // Elements below one that moved, moved the same way with it: only the first is named.
        kept = kept.Where(x => !(x.Kind == "position" && kept.Any(o => o.Kind == "position" && !ReferenceEquals(o.Element, x.Element) && Math.Abs(o.Dx - x.Dx) <= 2 && Math.Abs(o.Dy - x.Dy) <= 2
            && (o.Element.Y < x.Element.Y || o.Element.Y == x.Element.Y && o.Element.X < x.Element.X)))).ToList();
        var found = kept.Take(max).Select(x => (x.Region, x.Element, x.Kind, x.Detail)).ToList();
        if (found.Count > 0 || regions.Count == 0)
            return found.OrderBy(f => f.Element.Y).ThenBy(f => f.Element.X).Select((f, i) => new DesignDiff(i + 1, f.Element.Selector, f.Element.Text, f.Kind, f.Detail, (int)Math.Round(f.Element.X), (int)Math.Round(f.Element.Y), (int)Math.Round(f.Element.W), (int)Math.Round(f.Element.H))).ToArray();
        // Nothing named a difference: fall back to the region's own element.
        foreach (var region in regions)
        {
            var element = frame.Where(e => e.W > 0 && e.H > 0).Select(e => (e, score: Overlap(region, e))).Where(x => x.score > 0.05).OrderByDescending(x => x.score).Select(x => x.e).FirstOrDefault();
            // A region only on the built page: the built element there, compared back with the frame.
            bool fromBuilt = element == null;
            element ??= built.Where(e => e.W > 0 && e.H > 0).Select(e => (e, score: Overlap(region, e))).Where(x => x.score > 0.05).OrderByDescending(x => x.score).Select(x => x.e).FirstOrDefault();
            if (element == null || found.Any(f => f.Element.Selector == element.Selector && f.Element.Text == element.Text)) continue;
            var others = fromBuilt ? frame : built;
            var match = others.FirstOrDefault(e => e.Selector == element.Selector && e.Text == element.Text)
                ?? (element.Text.Length > 0 ? others.FirstOrDefault(e => e.Text == element.Text) : null)
                ?? others.Where(e => e.Selector == element.Selector).OrderBy(e => Math.Abs(e.X - element.X) + Math.Abs(e.Y - element.Y)).FirstOrDefault();
            if (match == null) { found.Add((region, element, "missing", fromBuilt ? "Not in the frame" : "Not on the built page")); continue; }
            var (f, b) = fromBuilt ? (match, element) : (element, match);
            string fBg = DesignOffSystem.Hex(f.Background) ?? "", bBg = DesignOffSystem.Hex(b.Background) ?? "", fC = DesignOffSystem.Hex(f.Color) ?? "", bC = DesignOffSystem.Hex(b.Color) ?? "";
            if (fBg != bBg && (fBg.Length > 0 || bBg.Length > 0)) found.Add((region, element, "colour", $"{(fBg.Length > 0 ? fBg : "no background")} in the frame, {(bBg.Length > 0 ? bBg : "no background")} built"));
            else if (fC != bC && fC.Length > 0 && bC.Length > 0) found.Add((region, element, "colour", $"{fC} in the frame, {bC} built"));
            else if (Math.Abs(f.W - b.W) > 2 || Math.Abs(f.H - b.H) > 2)
                found.Add((region, element, "size", Math.Abs(f.W - b.W) >= Math.Abs(f.H - b.H) ? $"{Math.Round(f.W)} wide in the frame, {Math.Round(b.W)} built" : $"{Math.Round(f.H)} tall in the frame, {Math.Round(b.H)} built"));
            else if (Math.Abs(f.X - b.X) > 2 || Math.Abs(f.Y - b.Y) > 2)
            {
                double dx = b.X - f.X, dy = b.Y - f.Y;
                found.Add((region, element, "position", Math.Abs(dy) >= Math.Abs(dx)
                    ? $"{Math.Round(Math.Abs(dy))}px {(dy > 0 ? "lower" : "higher")} than the frame" : $"{Math.Round(Math.Abs(dx))}px further {(dx > 0 ? "right" : "left")} than the frame"));
            }
            else found.Add((region, element, "colour", "Looks different here"));
            if (found.Count >= max) break;
        }
        return found.OrderBy(f => f.Region.Y).ThenBy(f => f.Region.X).Select((f, i) => new DesignDiff(i + 1, f.Element.Selector, f.Element.Text, f.Kind, f.Detail, f.Region.X, f.Region.Y, f.Region.W, f.Region.H)).ToArray();
    }

    /// <summary>The Difference picture: the frame faded, with the differing regions tinted.</summary>
    public static byte[] DifferencePicture(DesignPng.Picture frame, DesignPng.Picture built, IReadOnlyList<Region> regions)
    {
        int w = Math.Min(frame.Width, built.Width), h = Math.Min(frame.Height, built.Height);
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * frame.Width + x) * 4, j = (y * built.Width + x) * 4, o = (y * w + x) * 4;
                int d = Math.Max(Math.Abs(frame.Rgba[i] - built.Rgba[j]), Math.Max(Math.Abs(frame.Rgba[i + 1] - built.Rgba[j + 1]), Math.Abs(frame.Rgba[i + 2] - built.Rgba[j + 2])));
                byte grey = (byte)(215 + (frame.Rgba[i] + frame.Rgba[i + 1] + frame.Rgba[i + 2]) / 3 * 40 / 255);
                bool inside = regions.Any(r => x >= r.X && x < r.X + r.W && y >= r.Y && y < r.Y + r.H);
                if (d > 40) { rgba[o] = 209; rgba[o + 1] = 52; rgba[o + 2] = 56; }
                else if (inside) { rgba[o] = (byte)(grey * 0.8 + 209 * 0.2); rgba[o + 1] = (byte)(grey * 0.8 + 52 * 0.2); rgba[o + 2] = (byte)(grey * 0.8 + 56 * 0.2); }
                else { rgba[o] = rgba[o + 1] = rgba[o + 2] = grey; }
                rgba[o + 3] = 255;
            }
        return DesignPng.Encode(new(w, h, rgba));
    }

    /// <summary>The launch file Mason reads for a project's preview: .mason/launch.json, formerly .claude/launch.json.</summary>
    public static (string Url, string? Command, string[] Arguments, int Port)? Launch(string workspace)
    {
        foreach (var file in new[] { Path.Combine(workspace, ".mason", "launch.json"), Path.Combine(workspace, ".claude", "launch.json") })
        {
            try
            {
                if (!File.Exists(file)) continue;
                using var json = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (!json.RootElement.TryGetProperty("configurations", out var list) || list.ValueKind != JsonValueKind.Array) continue;
                foreach (var c in list.EnumerateArray())
                {
                    int port = c.TryGetProperty("port", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;
                    string? url = c.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                    if (port <= 0 && url == null) continue;
                    var command = c.TryGetProperty("runtimeExecutable", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                    var args = c.TryGetProperty("runtimeArgs", out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray() : [];
                    url ??= "http://localhost:" + port;
                    if (port <= 0 && Uri.TryCreate(url, UriKind.Absolute, out var parsed)) port = parsed.Port;
                    return (url.TrimEnd('/'), command, args, port);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        }
        return null;
    }

    static readonly string[] WebRoots = ["public/", "src/pages/", "pages/", "src/app/", "app/", "src/", "www/", "dist/", "build/", "site/"];

    /// <summary>The path a project file is served at by a dev server: its web root dropped ("src/pages/index.html" → "/index.html").</summary>
    public static string ServedPath(string file)
    {
        file = CodeDesign.Normalize(file);
        foreach (var root in WebRoots) if (file.StartsWith(root, StringComparison.OrdinalIgnoreCase)) { file = file[root.Length..]; break; }
        return "/" + file;
    }

    /// <summary>The built page for a frame: the page the run named, else the project page whose path matches the frame's
    /// name (home → index too). Returns the project file, or null.</summary>
    public static string? MatchingPage(string workspace, string frame, string? named)
    {
        if (named is { Length: > 0 } && !CodeDesign.InDesign(named) && File.Exists(Path.Combine(workspace, CodeDesign.Normalize(named)))) return CodeDesign.Normalize(named);
        var stem = Path.GetFileNameWithoutExtension(frame).ToLowerInvariant();
        string[] files;
        try { files = new CodeWorkspace(workspace).Files(".", 2000).Files; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { return null; }
        var pages = files.Select(CodeDesign.Normalize).Where(f => !CodeDesign.InDesign(f) && CodeWebsite.IsPage(f)).ToArray();
        return pages.FirstOrDefault(p => Path.GetFileNameWithoutExtension(p).Equals(stem, StringComparison.OrdinalIgnoreCase))
            ?? pages.FirstOrDefault(p => p.EndsWith("/" + stem + "/index.html", StringComparison.OrdinalIgnoreCase))
            ?? (stem is "home" or "index" or "landing" ? pages.OrderBy(p => p.Count(c => c == '/')).FirstOrDefault(p => Path.GetFileName(p).Equals("index.html", StringComparison.OrdinalIgnoreCase)) : null);
    }
}
