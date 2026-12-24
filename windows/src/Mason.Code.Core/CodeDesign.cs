using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>One frame under design/ (docs/design/design-tools.md §9.1): its path from the project, size, kind
/// (page, slide or svg), the deck folder for slides and the frame it is a variant of (name.vN.html).</summary>
public sealed record DesignFrame(string Path, int Width, int Height, string Kind, string? Deck, string? VariantOf)
{
    /// <summary>The file name, as cards and the canvas show it ("home.html").</summary>
    public string Name => System.IO.Path.GetFileName(Path);
    /// <summary>The path inside design/, folders joined with "-" and no extension: the export and CLI picture name.</summary>
    public string Stem => CodeDesign.StemOf(Path);
    public string Size => Width + "×" + Height;
    public bool Svg => Kind == "svg";
    /// <summary>What the frame says it is (mason:kind, design-canvas.md §1), or null.</summary>
    public string? Declared { get; init; }
}

/// <summary>A CSS custom property from tokens.css.</summary>
public sealed record DesignToken(string Name, string Value, string Kind);

/// <summary>A slider or colour well: the frame's own declared knob or a colour/length token.</summary>
public sealed record DesignKnob(string Label, string Variable, string Value, string Kind, double? Min, double? Max, string Source, string File);

/// <summary>The design system in use: DESIGN.md and tokens.css in design/ or design/NAME/.</summary>
public sealed record DesignSystem(string Name, string Folder, string? DesignMd, string? TokensCss);

/// <summary>A comment pinned on an element of a frame. Saved in the session, like review comments.</summary>
public sealed record CodeDesignComment(Guid Id, string Frame, string Selector, string Text, string Description, double X, double Y, string Note)
{
    /// <summary>The line that names the element by selector, text and position in the request.</summary>
    public string Line => $"{Frame} · {Description} ({Selector}" + (Text.Length > 0 ? $", \"{Text}\"" : "") + $", at {Math.Round(X)},{Math.Round(Y)}) — {Note}";

    public static string Request(string draft, IReadOnlyList<CodeDesignComment> comments)
    {
        if (comments.Count == 0) return draft;
        var head = comments.Select(c => c.Frame).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
            ? "Comments on " + comments[0].Frame + ":" : "Comments on the design frames:";
        return string.Join("\n", new[] { draft.Trim(), head }.Where(s => s.Length > 0).Concat(comments.Select(c => "- " + c.Line)));
    }
}

/// <summary>A variant being drawn by a helper.</summary>
public sealed record DesignVariant(string Frame, string File, Guid HelperId, string State);

/// <summary>The one design state of a project and session (§4.7, §9.1). It is rebuilt from the files; nothing in it is a
/// second source of truth. The tab, the thread's cards, the message box chips and the CLI all read it.</summary>
public sealed class DesignState
{
    public required string Workspace { get; init; }
    /// <summary>"design" (or "designs" for a doop export); null when the project has no design folder.</summary>
    public string? Folder { get; init; }
    public IReadOnlyList<DesignFrame> Frames { get; init; } = [];
    public DesignSystem? System { get; init; }
    public IReadOnlyList<DesignSystem> Systems { get; init; } = [];
    public IReadOnlyList<DesignToken> Tokens { get; init; } = [];
    public IReadOnlyList<CodeDesignComment> Comments { get; init; } = [];
    public string? Focus { get; init; }
    public bool DeferMissingLinks { get; init; }
    public IReadOnlyDictionary<string, string> Drawing { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<DesignVariant> Variants { get; init; } = [];
    /// <summary>design-live.md §1: what Mason saw when it last looked at each frame written or viewed in this session.</summary>
    public IReadOnlyDictionary<string, DesignCheck> Checks { get; init; } = new Dictionary<string, DesignCheck>();
    /// <summary>§3: adjustments shown live and not written yet.</summary>
    public IReadOnlyList<DesignAdjustment> Adjustments { get; init; } = [];
    /// <summary>§7: marks drawn over frames, by frame.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<DesignMark>> Marks { get; init; } = new Dictionary<string, IReadOnlyList<DesignMark>>();
    /// <summary>§2: the latest Compare.</summary>
    public DesignCompareResult? Compare { get; init; }
    /// <summary>§4: a design system read from the project, waiting for Keep or Drop.</summary>
    public DesignProposal? Proposal { get; init; }
    public bool Exists => Folder != null;
    /// <summary>The caption state of a frame ("checked", "issues", "unchecked"), or null when Mason has not written or
    /// looked at it in this session.</summary>
    public DesignCheck? CheckOf(string path) => Checks.GetValueOrDefault(CodeDesign.Normalize(path));

    public DesignFrame? Frame(string? path) => path == null ? null : Frames.FirstOrDefault(f => f.Path.Equals(CodeDesign.Normalize(path), StringComparison.OrdinalIgnoreCase));

    /// <summary>Knobs for a frame: its own declared ones, then the colour and length tokens of the system in use.</summary>
    public IReadOnlyList<DesignKnob> Knobs(string frame)
    {
        var knobs = new List<DesignKnob>();
        try { knobs.AddRange(CodeDesign.FrameKnobs(File.ReadAllText(Full(frame)), CodeDesign.Normalize(frame))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (System?.TokensCss is { } tokens)
            foreach (var token in Tokens.Where(t => t.Kind is "color" or "length"))
            {
                var (min, max) = token.Kind == "length" ? CodeDesign.LengthRange(token.Value) : (null, null);
                knobs.Add(new(CodeDesign.Label(token.Name), token.Name, token.Value, token.Kind, min, max, "tokens", tokens));
            }
        return knobs;
    }

    string Full(string relative) => Path.GetFullPath(Path.Combine(Workspace, CodeDesign.Normalize(relative).Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>Reads design/ now. <paramref name="session"/> brings its comments, focus, drawing frames and variants.</summary>
    public static DesignState Load(string workspace, CodeSession? session = null, string? chosenSystem = null)
    {
        var folder = CodeDesign.FolderOf(workspace);
        var live = session == null ? null : CodeDesign.Live(session.Id);
        var comments = session == null ? [] : session.DesignComments.Concat(CodeDesign.Pending(session)).ToArray();
        var checks = live?.Checks() ?? new Dictionary<string, DesignCheck>();
        var drawing = live?.Drawing() ?? new Dictionary<string, string>();
        bool deferLinks = session?.State is "Running" or "Awaiting review" || drawing.Count > 0;
        var editing = deferLinks ? session?.Live?.EditingFrame : null;
        var adjustments = live?.Adjustments() ?? [];
        var marks = live?.Marks() ?? new Dictionary<string, IReadOnlyList<DesignMark>>();
        var proposal = DesignProposal.Load(workspace);
        if (folder == null)
            return new() { Workspace = workspace, Comments = comments, Focus = live?.Focus, Drawing = drawing, DeferMissingLinks = deferLinks, Variants = live?.VariantList() ?? [],
                Checks = checks, Adjustments = adjustments, Marks = marks, Compare = live?.Compare, Proposal = proposal };
        var root = Path.Combine(workspace, folder);
        var frames = new List<DesignFrame>();
        foreach (var file in SafeFiles(root))
        {
            var relative = folder + "/" + Path.GetRelativePath(root, file).Replace('\\', '/');
            if (!CodeDesign.IsFrame(relative, folder)) continue;
            string text;
            try { var info = new FileInfo(file); text = info.Length > 4 * 1024 * 1024 ? "" : File.ReadAllText(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { text = ""; }
            // A later write to another page can resolve a link without changing the source.
            if (checks.TryGetValue(relative, out var check))
            {
                if (check.Links.Count > 0)
                    check = check with { Links = deferLinks ? [] : DesignLinks.Missing(workspace, relative, text) };
                if (check.Activity == null && (drawing.ContainsKey(relative) || relative.Equals(editing, StringComparison.OrdinalIgnoreCase)))
                    check = check with { Activity = check.Issues.Count > 0 ? "Fixing…" : "Updating…" };
                checks[relative] = check;
            }
            frames.Add(CodeDesign.Describe(relative, folder, text));
        }
        frames.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));
        var systems = CodeDesign.Systems(workspace, folder);
        var picked = chosenSystem ?? CodeDesign.ChosenSystem(workspace);
        var system = systems.FirstOrDefault(s => s.Folder.Equals(picked, StringComparison.OrdinalIgnoreCase)) ?? systems.FirstOrDefault();
        IReadOnlyList<DesignToken> tokens = [];
        if (system?.TokensCss is { } css)
            try { tokens = CodeDesign.ParseTokens(File.ReadAllText(Path.Combine(workspace, css))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return new()
        {
            Workspace = workspace, Folder = folder, Frames = frames, System = system, Systems = systems, Tokens = tokens, Comments = comments,
            Focus = live?.Focus, Drawing = drawing, DeferMissingLinks = deferLinks, Variants = live?.VariantList() ?? [],
            Checks = checks, Adjustments = adjustments, Marks = marks, Compare = live?.Compare, Proposal = proposal
        };
    }

    static IEnumerable<string> SafeFiles(string root)
    {
        try { return Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden }).Take(2000).ToArray(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }
}

/// <summary>Per-session state that is not in files: the focused frame, frames being written right now (with their
/// partial text while a write streams) and running variant helpers.</summary>
public sealed partial class DesignLive
{
    readonly object gate = new();
    readonly Dictionary<string, string> drawing = new(StringComparer.OrdinalIgnoreCase);
    readonly List<DesignVariant> variants = [];
    public string? Focus { get; set; }
    public IReadOnlyDictionary<string, string> Drawing() { lock (gate) return new Dictionary<string, string>(drawing, StringComparer.OrdinalIgnoreCase); }
    public IReadOnlyList<DesignVariant> VariantList() { lock (gate) return variants.ToArray(); }
    public void Draw(string path, string partial) { lock (gate) drawing[path] = partial; }
    public bool Done(string path) { lock (gate) return drawing.Remove(path); }
    public string[] DoneAll() { lock (gate) { var all = drawing.Keys.ToArray(); drawing.Clear(); return all; } }
    public void Variant(DesignVariant variant)
    {
        lock (gate)
        {
            int at = variants.FindIndex(v => v.File.Equals(variant.File, StringComparison.OrdinalIgnoreCase));
            if (at < 0) variants.Add(variant); else variants[at] = variant;
        }
    }
    public void ClearVariants(string frame) { lock (gate) variants.RemoveAll(v => v.Frame.Equals(frame, StringComparison.OrdinalIgnoreCase)); }
}

/// <summary>Design in Mason (docs/design/design-tools.md): frames are files under design/. Parsing, the one change event,
/// the watcher, write-backs (text edits, knobs, variants) and the words every surface uses.</summary>
public static partial class CodeDesign
{
    public const string Folder = "design";
    public const int DesktopWidth = 1440, DesktopHeight = 900, SlideWidth = 1920, SlideHeight = 1080;
    public static readonly (string Name, int Width, int Height)[] Presets = [("Desktop", 1440, 900), ("Tablet", 834, 1194), ("Phone", 390, 844), ("Slide", 1920, 1080)];

    // ── the one event ────────────────────────────────────────────────────────────────────────────────
    /// <summary>designChanged(paths) for a project (§9.1): raised by the watcher, debounced to 80 ms, and directly by
    /// model writes. Every view listens to this one event. Raised off the UI thread.</summary>
    public static event Action<string, IReadOnlyList<string>>? Changed;
    public static void Raise(string workspace, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        var full = Path.GetFullPath(workspace);        // Each view on its own: one that fails (a closed window's thumbnail) must not keep the others from the event.
        foreach (var view in Changed?.GetInvocationList() ?? [])
            try { ((Action<string, IReadOnlyList<string>>)view)(full, paths); } catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException or System.Runtime.InteropServices.COMException) { }
    }

    static readonly ConcurrentDictionary<Guid, DesignLive> lives = new();
    public static DesignLive Live(Guid session) => lives.GetOrAdd(session, _ => new DesignLive());

    /// <summary>Comments sent with the running request: shown as pins until that run ends.</summary>
    internal static IEnumerable<CodeDesignComment> Pending(CodeSession session) =>
        session.State is "Running" or "Awaiting review" && session.Turns.LastOrDefault(t => t.Role == "user") is { SubmittedDesign: { Length: > 0 } sent } ? sent : [];

    // ── frames ──────────────────────────────────────────────────────────────────────────────────────
    public static string Normalize(string path) => CodeScenes.Inside(path).Trim();

    /// <summary>design/, else designs/ (doop's exports), else null.</summary>
    public static string? FolderOf(string workspace)
    {
        if (string.IsNullOrEmpty(workspace)) return null;
        if (Directory.Exists(Path.Combine(workspace, Folder))) return Folder;
        if (Directory.Exists(Path.Combine(workspace, "designs")) && Directory.EnumerateFiles(Path.Combine(workspace, "designs"), "*.html").Any()) return "designs";
        return null;
    }

    public static bool InDesign(string path) => Normalize(path).StartsWith(Folder + "/", StringComparison.OrdinalIgnoreCase) || Normalize(path).StartsWith("designs/", StringComparison.OrdinalIgnoreCase);

    /// <summary>An .html or .svg under design/, except design/old/, design/assets/ and design/ds*/.</summary>
    public static bool IsFrame(string path, string folder = Folder)
    {
        path = Normalize(path);
        if (!path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)) return false;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".html" or ".htm" or ".svg")) return false;
        var parts = path[(folder.Length + 1)..].Split('/');
        if (parts.Length > 1)
        {
            var first = parts[0].ToLowerInvariant();
            if (first is "old" or "assets" || first.StartsWith("ds", StringComparison.Ordinal)) return false;
        }
        return true;
    }

    public static string StemOf(string path)
    {
        path = Normalize(path);
        foreach (var root in new[] { Folder + "/", "designs/" })
            if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) { path = path[root.Length..]; break; }
        var dot = path.LastIndexOf('.');
        return (dot > 0 ? path[..dot] : path).Replace('/', '-');
    }

    static readonly Regex Meta = new(@"<meta\s+[^>]*name\s*=\s*[""']mason:frame[""'][^>]*content\s*=\s*[""'](\d+)\s*[x×]\s*(\d+)[""']|<meta\s+[^>]*content\s*=\s*[""'](\d+)\s*[x×]\s*(\d+)[""'][^>]*name\s*=\s*[""']mason:frame[""']", RegexOptions.IgnoreCase);
    static readonly Regex ViewBox = new(@"<svg\b[^>]*\bviewBox\s*=\s*[""']\s*[-\d.]+[\s,]+[-\d.]+[\s,]+([\d.]+)[\s,]+([\d.]+)\s*[""']", RegexOptions.IgnoreCase);
    static readonly Regex SvgWidth = new(@"<svg\b[^>]*\bwidth\s*=\s*[""']([\d.]+)(?:px)?[""']", RegexOptions.IgnoreCase);
    static readonly Regex SvgHeight = new(@"<svg\b[^>]*\bheight\s*=\s*[""']([\d.]+)(?:px)?[""']", RegexOptions.IgnoreCase);
    static readonly Regex Variant = new(@"^(?<base>.+)\.v(?<n>\d+)\.(?<ext>html?|svg)$", RegexOptions.IgnoreCase);

    /// <summary>Whether the text already says its size (mason:frame).</summary>
    public static bool StatesSize(string text) => Meta.IsMatch(text);

    /// <summary>A side as a frame's text states it; one that isn't a number counts as not stated.</summary>
    static double Side(string text) => double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var side) ? Math.Min(side, 1_000_000) : 0;

    /// <summary>A frame's size, kind, deck and variant from its path and text (§9.1).</summary>
    public static DesignFrame Describe(string path, string folder, string text)
    {
        path = Normalize(path);
        var inside = path[(folder.Length + 1)..];
        var dir = inside.Contains('/') ? folder + "/" + inside[..inside.LastIndexOf('/')] : null;
        bool svg = path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
        string kind = svg ? "svg" : dir != null ? "slide" : "page";
        int w = 0, h = 0;
        if (Meta.Match(text) is { Success: true } m)
        {
            w = (int)Side(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[3].Value);
            h = (int)Side(m.Groups[2].Success ? m.Groups[2].Value : m.Groups[4].Value);
        }
        else if (svg)
        {
            if (ViewBox.Match(text) is { Success: true } v) { w = (int)Math.Round(Side(v.Groups[1].Value)); h = (int)Math.Round(Side(v.Groups[2].Value)); }
            else if (SvgWidth.Match(text) is { Success: true } sw && SvgHeight.Match(text) is { Success: true } sh) { w = (int)Side(sw.Groups[1].Value); h = (int)Side(sh.Groups[1].Value); }
        }
        if (w <= 0 || h <= 0) (w, h) = kind == "slide" ? (SlideWidth, SlideHeight) : (DesktopWidth, DesktopHeight);
        w = Math.Clamp(w, 16, 8192); h = Math.Clamp(h, 16, 8192);
        string? variantOf = Variant.Match(path) is { Success: true } vm ? vm.Groups["base"].Value + "." + vm.Groups["ext"].Value : null;
        return new(path, w, h, kind, kind == "slide" ? dir : null, variantOf) { Declared = svg ? null : CodeDesignBoard.Declared(text) };
    }

    // ── design systems and tokens ───────────────────────────────────────────────────────────────────
    /// <summary>Design systems: design/ itself and each design/NAME/ that has DESIGN.md or tokens.css (Open Design and
    /// doop files read as they are).</summary>
    public static IReadOnlyList<DesignSystem> Systems(string workspace, string folder)
    {
        var found = new List<DesignSystem>();
        void Try(string relativeFolder)
        {
            var full = Path.Combine(workspace, relativeFolder.Replace('/', Path.DirectorySeparatorChar));
            string? md = File.Exists(Path.Combine(full, "DESIGN.md")) ? relativeFolder + "/DESIGN.md" : null;
            string? css = File.Exists(Path.Combine(full, "tokens.css")) ? relativeFolder + "/tokens.css"
                : Directory.Exists(full) ? Directory.EnumerateFiles(full, "*.css").Select(f => relativeFolder + "/" + Path.GetFileName(f)).FirstOrDefault(f => Path.GetFileName(f).Contains("token", StringComparison.OrdinalIgnoreCase)) : null;
            if (md == null && css == null) return;
            found.Add(new(SystemName(workspace, md, relativeFolder), relativeFolder, md, css));
        }
        Try(folder);
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(Path.Combine(workspace, folder)).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(dir);
                if (name.ToLowerInvariant() is "old" or "assets") continue;
                Try(folder + "/" + name);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return found;
    }

    /// <summary>DESIGN.md's first "# " heading without "design system" repeated, else the folder name.</summary>
    public static string SystemName(string workspace, string? designMd, string folder)
    {
        if (designMd != null)
        {
            try
            {
                foreach (var line in File.ReadLines(Path.Combine(workspace, designMd)).Take(60))
                    if (line.StartsWith("# ", StringComparison.Ordinal))
                    {
                        var name = Regex.Replace(line[2..].Trim(), @"\s*[-–—:·]?\s*design\s+system\s*$", "", RegexOptions.IgnoreCase).Trim();
                        name = Regex.Replace(name, @"^design\s+system\s*[-–—:·]?\s*", "", RegexOptions.IgnoreCase).Trim();
                        if (name.Length > 0) return name;
                    }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        var last = folder.Split('/')[^1];
        return last.Length == 0 ? folder : char.ToUpperInvariant(last[0]) + last[1..];
    }

    static string ChoiceFile(string workspace) => CodePaths.InMason(workspace, "design.json");
    /// <summary>The design system picked in the tab for this project (saved in .mason/design.json), or null.</summary>
    public static string? ChosenSystem(string workspace)
    {
        try
        {
            if (!File.Exists(ChoiceFile(workspace))) return null;
            using var json = JsonDocument.Parse(File.ReadAllText(ChoiceFile(workspace)));
            return json.RootElement.TryGetProperty("system", out var s) ? s.GetString() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
    public static void ChooseSystem(string workspace, string folder)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ChoiceFile(workspace))!);
        File.WriteAllText(ChoiceFile(workspace), JsonSerializer.Serialize(new { system = folder }));
        Raise(workspace, [folder]);
    }

    static readonly Regex Declaration = new(@"(--[A-Za-z0-9_-]+)\s*:\s*([^;{}]+?)\s*(?:;|(?=\}))", RegexOptions.Compiled);
    public static IReadOnlyList<DesignToken> ParseTokens(string css)
    {
        css = Regex.Replace(css, @"/\*(?!\s*knob:).*?\*/", "", RegexOptions.Singleline);
        var seen = new Dictionary<string, DesignToken>(StringComparer.Ordinal);
        foreach (Match m in Declaration.Matches(css))
            if (!seen.ContainsKey(m.Groups[1].Value)) seen[m.Groups[1].Value] = new(m.Groups[1].Value, m.Groups[2].Value.Trim(), KindOf(m.Groups[2].Value.Trim()));
        return seen.Values.ToArray();
    }

    public static string KindOf(string value)
    {
        value = value.Trim().ToLowerInvariant();
        if (Regex.IsMatch(value, @"^#([0-9a-f]{3,4}|[0-9a-f]{6}|[0-9a-f]{8})$") || Regex.IsMatch(value, @"^(rgb|rgba|hsl|hsla|oklch|oklab|lab|lch|color)\(")) return "color";
        if (Regex.IsMatch(value, @"^-?\d*\.?\d+(px|rem|em|%|vh|vw|vmin|vmax|ch|pt)$")) return "length";
        if (Regex.IsMatch(value, @"^-?\d*\.?\d+$")) return "number";
        return "other";
    }

    static readonly Regex KnobLine = new(@"(--[A-Za-z0-9_-]+)\s*:\s*([^;{}]+?)\s*;\s*/\*\s*knob\s*:\s*([^,*]+?)\s*(?:,\s*(-?\d*\.?\d+)\s*[–—-]\s*(-?\d*\.?\d+)[a-z%]*\s*)?\*/", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    /// <summary>A frame's own "--name: value; /* knob: Label, min–max */" declarations.</summary>
    public static IReadOnlyList<DesignKnob> FrameKnobs(string text, string frame)
    {
        var knobs = new List<DesignKnob>();
        foreach (Match m in KnobLine.Matches(text))
        {
            double? min = m.Groups[4].Success ? double.Parse(m.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
            double? max = m.Groups[5].Success ? double.Parse(m.Groups[5].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
            var value = m.Groups[2].Value.Trim();
            var kind = KindOf(value);
            if (kind != "color" && min == null) (min, max) = LengthRange(value);
            if (min > max) (min, max) = (max, min); // written the other way round
            if (min is { } low && max is { } high && !(double.IsFinite(low) && double.IsFinite(high))) (min, max) = (null, null);
            knobs.Add(new(m.Groups[3].Value.Trim(), m.Groups[1].Value, value, kind, min, max, "frame", frame));
        }
        return knobs;
    }

    /// <summary>0 to twice the value (at least 64) for a length token without a declared range.</summary>
    public static (double? Min, double? Max) LengthRange(string value)
    {
        var number = Regex.Match(value, @"-?\d*\.?\d+");
        if (!number.Success) return (null, null);
        var n = double.Parse(number.Value, System.Globalization.CultureInfo.InvariantCulture);
        if (!double.IsFinite(n)) return (null, null);
        return (0, Math.Max(value.EndsWith("rem") || value.EndsWith("em") ? 8 : 64, Math.Ceiling(n * 2)));
    }

    public static string Label(string variable)
    {
        var words = variable.TrimStart('-').Replace('_', '-').Split('-', StringSplitOptions.RemoveEmptyEntries);
        // --color-accent reads "Accent color"; --space-4 stays "Space 4".
        if (words.Length > 1 && words[0] is "color" or "space" or "radius" or "font" or "text" && !words[1..].All(w => w.All(char.IsDigit))) words = words[1..].Append(words[0]).ToArray();
        var label = string.Join(' ', words);
        return label.Length == 0 ? variable : char.ToUpperInvariant(label[0]) + label[1..];
    }

    /// <summary>A knob value with its unit: a slider gives a number, the declaration's unit stays.</summary>
    public static string WithUnit(string old, double number)
    {
        var unit = Regex.Match(old.Trim(), @"(px|rem|em|%|vh|vw|vmin|vmax|ch|pt)$").Value;
        return number.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + unit;
    }

    // ── write-backs: every one is a change to a file under design/ ──────────────────────────────────
    /// <summary>Keep on a knob: writes the value into the frame or tokens.css. Returns the file written.</summary>
    public static string KeepKnob(string workspace, DesignKnob knob, string value)
    {
        if (value.IndexOfAny([';', '{', '}']) >= 0 || value.Contains("*/")) throw new ArgumentException("A knob value cannot contain ; { } or */.");
        var text = Needed(workspace, knob.File);
        var pattern = new Regex("(" + Regex.Escape(knob.Variable) + @"\s*:\s*)([^;{}]+?)(\s*(?:;|(?=\})))");
        var match = pattern.Match(text);
        if (!match.Success) throw new InvalidOperationException(knob.Variable + " is no longer in " + knob.File + ".");
        var next = text[..match.Groups[2].Index] + value.Trim() + text[(match.Groups[2].Index + match.Groups[2].Length)..];
        Write(workspace, knob.File, next);
        Raise(workspace, [knob.File]);
        return knob.File;
    }

    /// <summary>Keep on Look (design-canvas.md §6): writes every value into the tokens file at once. Returns how many it wrote.</summary>
    public static int KeepLook(string workspace, string file, IReadOnlyList<(string Name, string Value)> values)
    {
        var text = Needed(workspace, file);
        int kept = 0;
        foreach (var (name, value) in values)
        {
            if (value.IndexOfAny([';', '{', '}']) >= 0 || value.Contains("*/")) throw new ArgumentException("A token value cannot contain ; { } or */.");
            var seen = Regex.Replace(text, @"/\*.*?\*/", m => new string(' ', m.Length), RegexOptions.Singleline);
            var at = Regex.Match(seen, "(?<![\\w-])" + Regex.Escape(name) + @"\s*:\s*([^;{}]+?)\s*(?:;|(?=\}))");
            if (!at.Success) continue;
            text = text[..at.Groups[1].Index] + value + text[(at.Groups[1].Index + at.Groups[1].Length)..];
            kept++;
        }
        if (kept == 0) return 0;
        Write(workspace, file, text);
        Raise(workspace, [Normalize(file)]);
        return kept;
    }

    /// <summary>Edit text: replaces that exact text in the source when it appears once. Returns false when it appears
    /// more than once (or not at all), and the change becomes a comment instead (§4.2).</summary>
    public static bool EditText(string workspace, string frame, string oldText, string newText)
    {
        oldText = oldText.Trim(); newText = newText.Trim();
        if (oldText.Length == 0 || oldText == newText) return false;
        var text = Needed(workspace, frame);
        int first = text.IndexOf(oldText, StringComparison.Ordinal);
        if (first < 0 || text.IndexOf(oldText, first + oldText.Length, StringComparison.Ordinal) >= 0) return false;
        Write(workspace, frame, text[..first] + newText + text[(first + oldText.Length)..]);
        Raise(workspace, [Normalize(frame)]);
        return true;
    }

    /// <summary>Keep this one: the chosen variant replaces the original; the original and the other variants move to
    /// design/old/. Returns every path that changed.</summary>
    public static string[] KeepVariant(string workspace, string chosen) => KeepVariant(workspace, chosen, out _, out _);

    /// <summary>Also gives the page it replaces, and what each file held before.</summary>
    static string[] KeepVariant(string workspace, string chosen, out string original, out Dictionary<string, (string Text, bool Marked)?> before)
    {
        chosen = Normalize(chosen);
        var folder = FolderOf(workspace) ?? Folder;
        var frame = Describe(chosen, folder, "");
        var page = original = frame.VariantOf ?? throw new ArgumentException(chosen + " is not a variant (name.vN.html).");
        var state = DesignState.Load(workspace);
        var rest = state.Frames.Where(f => f.VariantOf != null && f.VariantOf.Equals(page, StringComparison.OrdinalIgnoreCase) && !f.Path.Equals(chosen, StringComparison.OrdinalIgnoreCase)).Select(f => f.Path).ToList();
        // Unless each of them can be read, none is moved.
        before = rest.Append(chosen).Append(page).ToDictionary(path => path, path => Found(workspace, path, write: false), StringComparer.OrdinalIgnoreCase);
        if (before[chosen] == null) throw new IOException(chosen + " is not there any more.");
        var old = Path.Combine(workspace, folder, "old");
        Directory.CreateDirectory(old);
        var changed = new List<string>(); var moved = new List<(string From, string To)>();
        string OldPath(string path)
        {
            var target = Path.Combine(old, Path.GetFileName(path));
            for (int i = 2; File.Exists(target); i++) target = Path.Combine(old, Path.GetFileNameWithoutExtension(path) + "-" + i + Path.GetExtension(path));
            return target;
        }
        void Move(string path, string to)
        {
            var from = Full(workspace, path);
            try { File.Move(from, to); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The ones before it go back to their places.
                foreach (var (place, now) in moved.AsEnumerable().Reverse()) try { File.Move(now, place); } catch (Exception again) when (again is IOException or UnauthorizedAccessException) { }
                throw new IOException(CodeToolFailure.CouldNot(path, from, "moved", e), e);
            }
            moved.Add((from, to)); changed.Add(path); changed.Add(Normalize(Path.GetRelativePath(workspace, to)));
        }
        if (before[original] != null) Move(original, OldPath(original));
        Move(chosen, Full(workspace, original));
        foreach (var other in rest) Move(other, OldPath(other));
        // design-live.md §5: the versions Keep this one replaces are saved in the frame's history, so nothing is lost.
        if (before[original] is var (replaced, _)) DesignVersions.Save(workspace, original, replaced, "mason", "Before Keep this one");
        foreach (var other in rest) if (before[other] is var (variant, _)) DesignVersions.Save(workspace, original, variant, "mason", "Variant " + Path.GetFileName(other));
        Raise(workspace, changed.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        return changed.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>The next free variant names for a frame: home.v2.html, home.v3.html…</summary>
    public static string[] VariantNames(string workspace, string frame, int count)
    {
        frame = Normalize(frame);
        var ext = Path.GetExtension(frame); var stem = frame[..^ext.Length];
        var names = new List<string>();
        for (int n = 2; names.Count < count && n < 100; n++)
        {
            var name = stem + ".v" + n + ext;
            if (!File.Exists(Full(workspace, name))) names.Add(name);
        }
        return names.ToArray();
    }

    /// <summary>The helper task for one variant.</summary>
    public static string VariantTask(string frame, string file, int index, int count, string direction) =>
        $"Make variant {index} of {count} of the design frame {frame} as a new file {file}. Read {frame} and design/DESIGN.md and design/tokens.css when they exist. " +
        "Keep the same content and frame size, link the same tokens, and change the layout, type and emphasis so this variant is clearly different from the others" +
        (direction.Trim().Length > 0 ? ". Direction: " + direction.Trim() : "") + ". Look at it with view_design before you finish.";

    static string Full(string workspace, string relative)
    {
        var scope = new CodeWorkspace(workspace);
        return scope.Resolve(Normalize(relative));
    }

    /// <summary>Records a change Mason made for the user (a text edit, Keep on a knob, Keep this one) in the session, so
    /// Changes lists it and Undo can put it back. <paramref name="mark"/> says whether the text before had a byte order mark, when another
    /// file has its place now.</summary>
    public static void Record(CodeStore store, CodeSession session, string path, string? before, string? after, string action = "Changed the design", bool? mark = null)
    {
        path = Normalize(path);
        // The change joins the latest request's changes, merged per file like a model write. A session with no request yet
        // gets a turn of its own, named by what was done.
        var turn = session.Turns.LastOrDefault(t => t.Role == "user" && !t.Rewound);
        if (turn == null)
        {
            turn = new CodeTurn { Text = action, FirstActivity = session.Activities.Count, FirstCaught = session.Caught.Count, MessageIndex = session.Messages.Count };
            session.Turns.Add(turn);
        }
        // The text is read without its byte order mark, and an edit here keeps the one the file has.
        var afterHash = ""; bool marked = false;
        try { var full = Path.Combine(session.Workspace, path); if (File.Exists(full)) { var now = File.ReadAllBytes(full); afterHash = CodeProtocol.Hash(now); marked = before != null && now is [0xEF, 0xBB, 0xBF, ..]; } }
        catch (IOException) { }
        marked = mark ?? marked;
        int at = turn.Edits.FindIndex(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (at < 0) turn.Edits.Add(new(path, before, marked, afterHash));
        // What the user typed in the file since is where the request's part of it begins now (docs/design/review-fixes.md §2).
        else turn.Edits[at] = CodeOwnVersions.Same(turn.Edits[at], before) ? turn.Edits[at] with { AfterHash = afterHash } : new(path, before, marked, afterHash);
        var change = session.Changes.LastOrDefault(c => c.Path.Equals(path, StringComparison.OrdinalIgnoreCase) && !c.Restored);
        // A file the user edited outside Mason since begins a change of its own (docs/design/review-fixes.md §2).
        if (change != null && !CodeOwnVersions.Same(change, before)) { CodeFileEdit.Close(change); change = null; }
        if (change == null) { change = new() { Path = path, Before = before, BeforeBom = marked }; session.Changes.Add(change); }
        else change.Decision = null;
        change.After = after ?? ""; change.AfterMissing = after == null;
        change.AfterHash = after == null ? "" : CodeProtocol.Hash(Encoding.UTF8.GetBytes(after));
        // This edit is the user's: what Mason changes after it is a change of its own too.
        change.Own = "";
        try
        {
            var bytes = File.Exists(Path.Combine(session.Workspace, path)) ? File.ReadAllBytes(Path.Combine(session.Workspace, path)) : null;
            if (bytes != null) change.AfterHash = CodeProtocol.Hash(bytes);
        }
        catch (IOException) { }
        // design-live.md §5: every user change to a frame saves a version (who: you, the action as its title).
        if (after != null && IsFrame(path, FolderOf(session.Workspace) ?? Folder)) DesignVersions.Save(session.Workspace, path, after, "you", action);
        store.Save(session);
    }

    /// <summary>Changes from the Design tab wait while a run works on the session (design-tools.md §4.7).</summary>
    public static void EnsureIdle(CodeSession session)
    {
        if (session.State is "Running" or "Awaiting review") throw new InvalidOperationException(Words.WaitForRun);
    }

    /// <summary>A free file name in a folder: name.ext, then name-2.ext, name-3.ext…</summary>
    public static string FreeName(string folder, string stem, string extension)
    {
        var name = stem + extension;
        for (int n = 2; File.Exists(Path.Combine(folder, name)) && n < 10000; n++) name = stem + "-" + n + extension;
        return name;
    }

    // ── inline blocks in a reply (§4.1) ─────────────────────────────────────────────────────────────
    public sealed record ReplyBlock(string Language, string Text, bool Finished);

    /// <summary>The ```svg and ```html blocks of a reply, in order; the last may still be streaming.</summary>
    public static IReadOnlyList<ReplyBlock> Blocks(string reply)
    {
        var blocks = new List<ReplyBlock>();
        foreach (Match m in Regex.Matches(reply, @"(?m)^[ \t]*```[ \t]*(svg|html|xml)[ \t]*\r?\n(.*?)(?:(?<close>^[ \t]*```[ \t]*$)|\z)", RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            var language = m.Groups[1].Value.ToLowerInvariant();
            var text = m.Groups[2].Value;
            if (language == "xml") { if (!text.TrimStart().StartsWith("<svg", StringComparison.OrdinalIgnoreCase)) continue; language = "svg"; }
            blocks.Add(new(language, text.TrimEnd('\r', '\n'), m.Groups["close"].Success));
        }
        return blocks;
    }

    /// <summary>An SVG as a still picture: scripts, foreignObject and on…= handlers removed, and javascript: links.</summary>
    public static string SafeSvg(string svg)
    {
        svg = Regex.Replace(svg, @"<script\b.*?(</script\s*>|\z)", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        svg = Regex.Replace(svg, @"<foreignObject\b.*?(</foreignObject\s*>|\z)", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        svg = Regex.Replace(svg, @"\s+on[a-z]+\s*=\s*(""[^""]*""|'[^']*'|[^\s>]+)", "", RegexOptions.IgnoreCase);
        svg = Regex.Replace(svg, @"(href\s*=\s*[""'])\s*javascript:[^""']*", "$1#", RegexOptions.IgnoreCase);
        return svg;
    }

    /// <summary>A part-written SVG cut at its last whole tag and closed, so it draws as it grows (§4.1).</summary>
    public static string? PartialSvg(string text)
    {
        int start = text.IndexOf("<svg", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        text = text[start..];
        int end = text.LastIndexOf('>');
        if (end < 0) return null;
        text = SafeSvg(text[..(end + 1)]);
        // Close every element still open, innermost first.
        var open = new Stack<string>();
        foreach (Match tag in Regex.Matches(text, @"<(/?)([A-Za-z][\w:.-]*)[^>]*?(/?)>"))
        {
            if (tag.Groups[3].Value == "/") continue;
            var name = tag.Groups[2].Value;
            if (tag.Groups[1].Value == "/") { while (open.Count > 0 && !open.Pop().Equals(name, StringComparison.OrdinalIgnoreCase)) { } }
            else open.Push(name);
        }
        // Text cut inside an element (a <text> still being written) is kept; a cut comment is dropped.
        if (Regex.IsMatch(text, @"<!--(?!.*-->)", RegexOptions.Singleline)) text = text[..text.LastIndexOf("<!--", StringComparison.Ordinal)];
        while (open.Count > 0) text += "</" + open.Pop() + ">";
        return text;
    }

    /// <summary>A frame name for a reply's HTML block: its &lt;title&gt;, else reply-N.</summary>
    public static string BlockName(string html, int reply)
    {
        var title = Regex.Match(html, @"<title[^>]*>([^<]+)</title>", RegexOptions.IgnoreCase).Groups[1].Value;
        var slug = Regex.Replace(title.Trim().ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        if (slug.Length > 40) slug = slug[..40].Trim('-');
        return slug.Length > 0 ? slug : "reply-" + reply;
    }

    /// <summary>Open in Design on a reply's ```html block: writes it to design/ as a new frame and records the change.</summary>
    public static string SaveBlock(CodeStore store, CodeSession session, string html, int reply)
    {
        EnsureIdle(session);
        var folder = FolderOf(session.Workspace) ?? Folder;
        var full = Path.Combine(session.Workspace, folder);
        Directory.CreateDirectory(full);
        var name = FreeName(full, BlockName(html, reply), ".html");
        File.WriteAllText(Path.Combine(full, name), html.TrimEnd() + "\n");
        var path = folder + "/" + name;
        NoteForModel(session, Words.BlockSaved(path));
        Record(store, session, path, null, html, "Opened a reply's HTML in Design");
        Raise(session.Workspace, [path]);
        return path;
    }

    /// <summary>The CLI's side of an inline ```svg block: each finished block is saved to .mason/out/reply-N.svg.</summary>
    public static IReadOnlyList<string> SaveSvgBlocks(string workspace, string reply, int replyNumber)
    {
        var saved = new List<string>();
        foreach (var block in Blocks(reply).Where(b => b.Language == "svg" && b.Finished))
        {
            var outDir = Directory.CreateDirectory(CodePaths.InMason(workspace, "out")).FullName;
            var name = FreeName(outDir, "reply-" + replyNumber, ".svg");
            File.WriteAllText(Path.Combine(outDir, name), SafeSvg(block.Text));
            saved.Add(".mason/out/" + name);
        }
        return saved;
    }

    /// <summary>Edit text wrote a change: a note in the thread for the user, and the same words waiting for the next
    /// request so the model keeps the edit instead of writing the old text back.</summary>
    public static void NoteEdit(CodeSession session, string note)
    {
        session.Turns.Add(new CodeTurn { Role = "assistant", Text = note, FirstActivity = session.Activities.Count });
        NoteForModel(session, note);
    }

    /// <summary>Any change the user made in the Design tab waits, in these words, for the next request (see NotesHead).</summary>
    public static void NoteForModel(CodeSession session, string note)
    {
        var notes = session.DesignNotes ??= [];
        if (!notes.Contains(note)) notes.Add(note);
    }

    public const string NotesHead = "The user changed the design files themselves since your last reply. Keep these changes:";

    /// <summary>The request with the user's own design edits named at its end.</summary>
    public static string WithNotes(string request, IReadOnlyList<string> notes) =>
        notes.Count == 0 ? request : string.Join("\n", new[] { request.Trim(), NotesHead }.Where(s => s.Length > 0).Concat(notes.Select(n => "- " + n)));

    // ── requests ────────────────────────────────────────────────────────────────────────────────────
    public static string BuildRequest(string frame) => "Build " + Normalize(frame) + " into the app using the project's own components.";
    public const string SystemRequest = "Make a design system for this project: write design/DESIGN.md and design/tokens.css from the styles and components it already uses.";
    public static bool IsBuildRequest(string text) => Regex.IsMatch(text.Trim(), @"^Build design/\S+ into the app using the project's own components\.");
    public static string? BuiltFrame(string text) => Regex.Match(text.Trim(), @"^Build (design/\S+) into the app") is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>Whether a request asks to design something (the design skill's test, §9.2).</summary>
    public static bool AsksToDesign(string request) =>
        // run-fixes.md §6: a request begun with Start a design ("Design …") is design work from the first step.
        request.TrimStart().StartsWith(Words.StartText, StringComparison.Ordinal) ||
        Regex.IsMatch(request, @"\b(design|mock\s?up|mock|prototype|wireframe|draw|sketch)\w*\b[^.?!\n]{0,60}\b(page|screen|slides?|deck|logo|icon|landing|frame|mockup|ui|app|website|site|dashboard|poster)s?\b", RegexOptions.IgnoreCase)
        || Regex.IsMatch(request, @"\bdesign/", RegexOptions.IgnoreCase) || Regex.IsMatch(request, @"\b(frame|knobs?|variants?|tokens\.css|DESIGN\.md)\b", RegexOptions.IgnoreCase) && Regex.IsMatch(request, @"\bdesign", RegexOptions.IgnoreCase);
    public static bool AsksForSystem(string request) =>
        request.Trim().StartsWith(SystemRequest[..30], StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(request, @"\b(make|create|build|write|extract|generate)\b[^.\n]{0,40}\bdesign\s+system\b", RegexOptions.IgnoreCase);

    // ── on-screen words (§9.3), shared by the app and mason ─────────────────────────────────────────
    public static partial class Words
    {
        public const string Tab = "Design", Export = "Export ⌄", BuildIt = "Build it", AllFrames = "All frames", Desktop = "Desktop", Phone = "Phone",
            Comment = "Comment", EditText = "Edit text", Knobs = "Knobs", Variants = "Variants", Back = "‹ All frames",
            CanvasHint = "Frames in design/ · redraws as Mason writes · Ctrl+wheel to zoom · F to fit",
            FocusHint = "Click an element to comment · Edit text: click text and type · Knobs change the frame live",
            ExportHint = "Build it asks Mason to build this frame into the app with the project's own components",
            EmptyTitle = "No designs yet", EmptyBody = "Ask Mason to design a page, a screen or a slide deck, and it appears here.",
            Cancel = "Cancel", Add = "Add", Reset = "Reset", Keep = "Keep", KeepThisOne = "Keep this one", DirectionOptional = "Direction (optional)",
            ChipPlaceholder = "Add anything else, or send the comments", OpenInDesign = "Open in Design", Open = "Open",
            ThisFrame = "This frame", All = "All", Deck = "Deck", ShowInFolder = "Show in folder", Drawing = "Mason is drawing",
            WaitForRun = "Mason is working on this session. Change the design when the run ends.";
        public static string TabTitle(int frames) => frames > 0 ? Tab + " " + frames : Tab;
        public static string Under(DesignFrame f, bool drawing) => drawing ? f.Name + " · drawing" : f.Name + " · " + f.Size;
        public static string VariantsHint(string frame) => $"Keep this one replaces {frame}; the others move to design/old/";
        public static string CommentOn(string description) => "Comment on " + description;
        public static string Chip(IReadOnlyList<CodeDesignComment> comments)
        {
            int n = comments.Count, frames = comments.Select(c => c.Frame).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            if (frames > 1) return $"{n} comments on {frames} frames ×";
            return (n == 1 ? "1 comment · " : n + " comments · ") + Path.GetFileName(comments[0].Frame) + " ×";
        }
        public static string TextChanged(string frame, string old, string now) => $"You changed text in {frame}: \"{old}\" → \"{now}\"";
        public static string KnobKept(string variable, string value, string file) => $"Set {variable} to {value} in {file}";
        public static string VariantKept(string chosen, string original) => $"Kept {chosen} as {original}; the other versions moved to design/old/";
        public static string BlockSaved(string path) => $"Saved the page from your reply as {path}";
        public static string Ambiguous(string text) => $"Couldn't tell which \"{text}\" to change: sent as a comment";
        public static string HowMany(string frame) => $"How many variants of {frame}?";
        public static string VariantsHeader(string frame) => "Variants of " + frame;
        public static string Helpers(int n) => n + (n == 1 ? " helper" : " helpers") + " · same model";
        public static string Saved(string file) => "Saved " + file + " to Downloads";
        public static string Drew(int n) => n == 1 ? "Drew 1 frame" : $"Drew {n} frames";
        public static string SystemLine(DesignSystem? system) => system == null ? "design/" : "design/ · " + system.Name + " design system";
        public static string MadeSystem(string name) => "Made the " + name + " design system";
        public const string SystemFiles = "design/DESIGN.md · design/tokens.css";
        public static readonly (string Name, string Detail)[] ExportRows = [("PNG", "1× · 2×"), ("PDF", "a page per slide"), ("SVG", "SVG frames only"), ("Standalone HTML", "one file")];
        public const string CliHelp = "/design · /design new · /design open NAME · /design system · /design variants NAME N · /design export NAME png|pdf|svg|html";
        /// <summary>run-fixes.md §6: the way into a new design, the same in the new session, the empty Design tab and /design new.</summary>
        public const string StartDesign = "Start a design", MakeSystem = "Make a design system",
            StartText = "Design ", StartPlaceholder = "a page, a screen, an app or a logo";
        public static string CliDrew(DesignFrame f) => $"Drew {f.Path} · {f.Width}×{f.Height} · picture: .mason/out/{f.Stem}.png";
        public static string CliOpened(string name) => $"Opened {name} in Mason Agent · this session, Design tab";
    }

    /// <summary>The frames a run wrote, from the request's edits (design files whose path is a frame), in path order.</summary>
    public static IReadOnlyList<DesignFrame> Drawn(DesignState state, CodeTurn request) =>
        request.Edits.Select(e => Normalize(e.Path)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(state.Frame).OfType<DesignFrame>().OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Whether a run made the design system: it wrote design/DESIGN.md or design/tokens.css.</summary>
    public static bool MadeSystem(CodeTurn request) =>
        request.Edits.Any(e => Normalize(e.Path).Equals("design/DESIGN.md", StringComparison.OrdinalIgnoreCase) || Normalize(e.Path).Equals("design/tokens.css", StringComparison.OrdinalIgnoreCase));

    /// <summary>The CLI's /design listing: "design/ · {system} design system" then frames with sizes, a deck as
    /// "{N} slides · 1920×1080".</summary>
    public static string Listing(DesignState state)
    {
        if (!state.Exists) return Words.EmptyTitle + ". " + Words.EmptyBody;
        var lines = new List<string> { Words.SystemLine(state.System) };
        // design-canvas.md §1: under the canvas's headings, in its order; a deck stays one line; variants last.
        var cards = CodeDesignBoard.Cards(state.Frames, state.Folder ?? Folder, DesignLinks.Start(state)?.Path);
        int pages = cards.Where(c => c.Size != null).Select(c => c.Page).Distinct().Count();
        foreach (var group in cards.GroupBy(c => c.Group))
        {
            var first = group.First();
            if (first.Unit == "slide") { lines.Add($"  {first.Path[..first.Path.LastIndexOf('/')]}/  {group.Count()} slides · {first.Width}×{first.Height}"); continue; }
            lines.Add(group.Key + " · " + CodeDesignBoard.Count(group.Count(), first.Unit, first.Size != null ? pages : 0));
            lines.AddRange(group.Select(c => $"  {c.Path}  {c.Width}×{c.Height}"));
        }
        var variants = state.Frames.Where(f => f.VariantOf != null).ToArray();
        if (variants.Length > 0) { lines.Add(Words.Variants); lines.AddRange(variants.Select(f => $"  {f.Path}  {f.Size}")); }
        if (state.Frames.Count == 0) lines.Add("  " + Words.EmptyBody);
        return string.Join("\n", lines);
    }

    /// <summary>A frame by name: a path, a file name, or a stem ("home").</summary>
    public static DesignFrame? Find(DesignState state, string name)
    {
        name = Normalize(name);
        return state.Frame(name) ?? state.Frames.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? state.Frames.FirstOrDefault(f => f.Stem.Equals(name, StringComparison.OrdinalIgnoreCase) || Path.GetFileNameWithoutExtension(f.Name).Equals(name, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>design-tools.md §9.4: /design open hands the CLI's session to Mason Agent with --open-session FILE --design
/// FRAME; the app imports it (an id it already has is updated, not duplicated) and opens the Design tab on the frame.</summary>
public static class CodeDesignHandoff
{
    public const string SessionArgument = "--open-session", DesignArgument = "--design";

    public static string[] Arguments(string sessionFile, string? frame) =>
        frame is { Length: > 0 } ? [SessionArgument, sessionFile, DesignArgument, frame] : [SessionArgument, sessionFile];

    /// <summary>Reads --open-session FILE and --design FRAME from a command line (either order, other arguments ignored).</summary>
    public static (string? SessionFile, string? Frame) Parse(IReadOnlyList<string> args)
    {
        string? file = null, frame = null;
        for (int i = 0; i < args.Count; i++)
        {
            var a = args[i];
            string? Value(string name) => a.StartsWith(name + "=", StringComparison.Ordinal) ? a[(name.Length + 1)..] : a == name && i + 1 < args.Count ? args[++i] : null;
            if (Value(SessionArgument) is { } f) file = f.Trim('"');
            else if (Value(DesignArgument) is { } d) frame = d.Trim('"');
        }
        return (file, frame);
    }

    /// <summary>Splits a command line the way Windows does for these arguments (quoted values may hold spaces).</summary>
    public static string[] Split(string commandLine) =>
        Regex.Matches(commandLine, "\"([^\"]*)\"|(\\S+)").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToArray();

    /// <summary>Writes the session for the app (CodeSessionTransfer's format) and returns the file.</summary>
    public static string Export(CodeSession session, string folder)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "handoff-" + session.Id.ToString("N") + ".json");
        File.WriteAllText(file, CodeSessionTransfer.Export(session, sanitize: false));
        return file;
    }

    /// <summary>The folder a handed-off session works in, to ask about before it is imported.</summary>
    public static string? Folder(string json) => JsonSerializer.Deserialize<CodeSessionTransfer.Exported>(json)?.Session?.Workspace;

    /// <summary>The app's side: imports the handed-off session keeping its id. An id the store already has takes the
    /// newer run and comments instead of making a copy.</summary>
    public static CodeSession Import(CodeStore store, string json)
    {
        var exported = JsonSerializer.Deserialize<CodeSessionTransfer.Exported>(json) ?? throw new InvalidDataException("Not a Mason session export.");
        if (exported.Format != CodeSessionTransfer.FormatVersion || exported.Session == null) throw new InvalidDataException("Unsupported session export format.");
        var incoming = exported.Session;
        if (!Directory.Exists(incoming.Workspace)) throw new DirectoryNotFoundException("The session's project folder is not on this computer: " + incoming.Workspace);
        foreach (var turn in incoming.Turns) { turn.SnapshotBefore = turn.SnapshotAfter = null; }
        incoming.Checkpoints = []; incoming.Terminals = [];
        if (incoming.State is "Running" or "Awaiting review") incoming.State = "Ready";
        if (store.Find(incoming.Id) is { } known)
        {
            if (known.State is "Running" or "Awaiting review") throw new InvalidOperationException("Finish or stop the active run, then open the design again.");
            if (incoming.Updated >= known.Updated) Take(known, incoming);
            store.Save(known);
            return known;
        }
        store.Save(incoming); store.Adopt(incoming);
        return incoming;
    }

    /// <summary>The CLI's side when it continues: the app's copy of this session, when the app changed it since.</summary>
    public static CodeSession? Newer(string appRoot, CodeSession session)
    {
        var file = Path.Combine(appRoot, "code-sessions", session.Id.ToString("N") + ".json");
        try
        {
            if (!File.Exists(file)) return null;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var other = JsonSerializer.Deserialize<CodeSession>(stream);
            return other != null && other.Updated > session.Updated ? other : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Copies a session's run, comments and draft into another copy of the same session.</summary>
    public static void Take(CodeSession into, CodeSession from)
    {
        into.TakeRun(from);
        into.Changes = from.Changes; into.DesignComments = from.DesignComments; into.DesignNotes = from.DesignNotes; into.ReviewComments = from.ReviewComments; into.Draft = from.Draft;
        if (into.State is "Running" or "Awaiting review") into.State = "Ready";
    }
}

/// <summary>The Design tool group (design-tools.md §3, §9.2).</summary>
public static class CodeDesignTools
{
    public const string ViewTool = "view_design", Group = "design";
    public const string ViewDescription = "Render a design frame from design/ in a sandboxed browser and look at it: returns a picture (if you read images) or a description, plus console errors and anything that overflows the frame. Use it on every frame you write before you finish.";
    /// <summary>view_design is offered when the project has design/ (or the request is about design, which the engine
    /// adds); otherwise enable_tools group design loads it.</summary>
    public static bool Offered(CodeSession session) => CodeDesign.FolderOf(session.Workspace) != null;
}

/// <summary>Watches design/ (FileSystemWatcher), debounced to 80 ms, and raises <see cref="CodeDesign.Changed"/> once
/// with every path that changed. The project root is watched so a design/ folder made later is seen too.</summary>
public sealed class DesignWatcher : IDisposable
{
    readonly FileSystemWatcher watcher;
    readonly Timer timer;
    readonly HashSet<string> pending = new(StringComparer.OrdinalIgnoreCase);
    readonly object gate = new();
    public string Workspace { get; }
    public DesignWatcher(string workspace)
    {
        Workspace = Path.GetFullPath(workspace);
        timer = new Timer(_ => Flush());
        watcher = new FileSystemWatcher(Workspace) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size, InternalBufferSize = 64 * 1024 };
        watcher.Changed += (_, e) => Note(e.FullPath);
        watcher.Created += (_, e) => Note(e.FullPath);
        watcher.Deleted += (_, e) => Note(e.FullPath);
        watcher.Renamed += (_, e) => { Note(e.OldFullPath); Note(e.FullPath); };
        watcher.Error += (_, _) => Note(Path.Combine(Workspace, CodeDesign.Folder));
        watcher.EnableRaisingEvents = true;
    }
    void Note(string full)
    {
        var relative = Path.GetRelativePath(Workspace, full).Replace('\\', '/');
        if (!CodeDesign.InDesign(relative) && !relative.Equals(CodeDesign.Folder, StringComparison.OrdinalIgnoreCase) && !relative.Equals(".mason/design.json", StringComparison.OrdinalIgnoreCase)
            && !DesignProposal.Within(relative)) return;
        // The proposal and the session's own state redraw views without reloading frames.
        if (DesignProposal.Within(relative)) relative = CodeDesign.LivePath;
        lock (gate) pending.Add(relative);
        timer.Change(80, Timeout.Infinite);
    }
    void Flush()
    {
        string[] paths;
        lock (gate) { paths = pending.ToArray(); pending.Clear(); }
        CodeDesign.Raise(Workspace, paths);
    }
    public void Dispose() { watcher.Dispose(); timer.Dispose(); }
}
