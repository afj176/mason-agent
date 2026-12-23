using System.Globalization;
using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>One colour family of the design system: a base colour and the colours named after it.</summary>
public sealed record DesignColours(string Base, string Label, IReadOnlyList<string> Names);

/// <summary>What the Look bar has changed so far. Corners is a size in px; null leaves them.</summary>
public sealed record DesignLookState(IReadOnlyDictionary<string, string> Colours, double Spacing = 1, double Titles = 1, double? Corners = null)
{
    public static readonly DesignLookState None = new(new Dictionary<string, string>());
    public bool Changed => Colours.Count > 0 || Spacing != 1 || Titles != 1 || Corners != null;
}

/// <summary>docs/design/design-canvas.md §6: the design system's tokens by what the pages use them for, and the values a
/// change of look gives them. shared/tests/design-look.json holds the cases every platform runs.</summary>
public sealed class DesignLook
{
    public const string Name = "Look", ColoursWord = "Colours", Shuffle = "Shuffle", Spacing = "Spacing", CornersWord = "Corners", Titles = "Titles",
        Before = "Hold for before", Reset = "Reset", Keep = "Keep", OwnCornersWord = "Set in the pages";
    public static string Kept(int tokens, string file) => $"Kept the look: {tokens} {(tokens == 1 ? "value" : "values")} in {file}.";
    public static string Note(IReadOnlyList<(string Name, string Value)> values, string file) =>
        $"The user changed the look in {file}: " + string.Join("; ", values.Select(v => v.Name + ": " + v.Value)) + ".";

    public IReadOnlyList<DesignColours> Colours { get; private init; } = [];
    /// <summary>Token names in file order. Empty: no page uses such a token, and the slider is not offered.</summary>
    public IReadOnlyList<string> Spaces { get; private init; } = [];
    public IReadOnlyList<string> Corners { get; private init; } = [];
    public IReadOnlyList<string> Sizes { get; private init; } = [];
    /// <summary>No page takes its corners from a token, and at least one sets its own: Corners says so.</summary>
    public bool OwnCorners { get; private init; }
    /// <summary>The largest corner in px that is not a pill: where the Corners slider starts.</summary>
    public double Corner { get; private init; }
    IReadOnlyDictionary<string, string> values = new Dictionary<string, string>();
    /// <summary>Tokens used as a font size, with their size in px: what Match may name.</summary>
    public IReadOnlyList<(string Name, double Px)> FontSizes { get; private init; } = [];

    static readonly Regex Dimension = new(@"(?<![\w.#-])(\d*\.?\d+)(px|rem|em|vw|vh|vmin|vmax|ch|pt)\b", RegexOptions.IgnoreCase);
    static readonly Regex Uses = new(@"([a-zA-Z-]+)\s*:\s*([^;{}""]*var\([^;{}""]*)");
    static readonly Regex Used = new(@"var\(\s*(--[A-Za-z0-9_-]+)");

    /// <summary><paramref name="css"/> is tokens.css; <paramref name="pages"/> the text of every frame.</summary>
    public static DesignLook Read(string css, IEnumerable<string> pages)
    {
        var tokens = CodeDesign.ParseTokens(css);
        bool own = false;
        var padding = new HashSet<string>(); var radius = new HashSet<string>(); var font = new HashSet<string>();
        foreach (var text in pages.Prepend(css))
        {
            own |= text.Contains("border-radius", StringComparison.OrdinalIgnoreCase);
            foreach (Match use in Uses.Matches(text))
            {
                var property = use.Groups[1].Value.ToLowerInvariant();
                var into = property.StartsWith("padding") || property.StartsWith("margin") || property is "gap" or "row-gap" or "column-gap" ? padding
                    : property.EndsWith("radius") ? radius : property is "font-size" or "font" ? font : null;
                if (into != null) foreach (Match name in Used.Matches(use.Groups[2].Value)) into.Add(name.Groups[1].Value);
            }
        }
        // A token made from another one (--gap: var(--space-4)) is used where that one is.
        foreach (var into in new[] { padding, radius, font })
            for (int before = -1; before != into.Count;)
            {
                before = into.Count;
                foreach (var t in tokens.Where(t => into.Contains(t.Name)).ToArray()) foreach (Match name in Used.Matches(t.Value)) into.Add(name.Groups[1].Value);
            }
        bool Length(DesignToken t) => !t.Value.Contains("var(") && (t.Value == "0" || Dimension.IsMatch(t.Value));
        var spaces = tokens.Where(t => padding.Contains(t.Name) && Length(t)).Select(t => t.Name).ToArray();
        var corners = tokens.Where(t => radius.Contains(t.Name) && !spaces.Contains(t.Name) && Length(t) && Px(t.Value) < 100).ToArray();
        var fonts = tokens.Where(t => font.Contains(t.Name) && !spaces.Contains(t.Name) && Length(t)).ToArray();
        return new DesignLook
        {
            Colours = Families(tokens), Spaces = spaces, Corners = corners.Select(t => t.Name).ToArray(), OwnCorners = own && corners.Length == 0, Corner = corners.Select(t => Px(t.Value)).DefaultIfEmpty(0).Max(),
            // A title is a size a quarter larger than the browser's text or more.
            Sizes = fonts.Where(t => Px(t.Value) >= 20).Select(t => t.Name).ToArray(),
            FontSizes = fonts.Where(t => Regex.IsMatch(t.Value, @"^\d*\.?\d+(px|rem)$")).Select(t => (t.Name, Px(t.Value))).ToArray(),
            values = tokens.ToDictionary(t => t.Name, t => t.Value)
        };
    }

    public bool Any => Colours.Count + Spaces.Count + Corners.Count + Sizes.Count > 0;

    /// <summary>The look of the design system in use, or null without a tokens file.</summary>
    public static DesignLook? Of(DesignState state)
    {
        if (state.System?.TokensCss is not { } file) return null;
        try { return Read(File.ReadAllText(Path.Combine(state.Workspace, file)), state.Frames.Where(f => !state.Drawing.ContainsKey(f.Path)).Select(f => Text(state, f.Path))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
    internal static string Text(DesignState state, string path) { try { return File.ReadAllText(Path.Combine(state.Workspace, path)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; } }

    /// <summary>A length in px: the largest px or rem in it (a clamp's upper end).</summary>
    static double Px(string value) => Dimension.Matches(value).Where(m => m.Groups[2].Value.ToLowerInvariant() is "px" or "rem" or "em")
        .Select(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * (m.Groups[2].Value.Equals("px", StringComparison.OrdinalIgnoreCase) ? 1 : 16)).DefaultIfEmpty(0).Max();

    // ── colours ─────────────────────────────────────────────────────────────────────────────────────
    const double Strong = .075;
    const int Most = 6;

    static DesignColours[] Families(IReadOnlyList<DesignToken> tokens)
    {
        var colours = tokens.Where(t => DesignOffSystem.Hex(t.Value) != null).ToArray();
        static string? Numbered(string name) => Regex.Match(name, @"^(.*[A-Za-z].*)-\d+$") is { Success: true } m ? m.Groups[1].Value : null;
        var stems = colours.Select(t => t.Name).Concat(colours.Select(t => Numbered(t.Name)).OfType<string>()).Distinct().ToArray();
        string Stem(string name) => stems.Where(s => name == s || name.StartsWith(s + "-", StringComparison.Ordinal)).MinBy(s => s.Length)!;
        var all = colours.GroupBy(t => Stem(t.Name)).Select(g =>
        {
            var start = g.FirstOrDefault(t => t.Name == g.Key)
                ?? g.Where(t => Numbered(t.Name) == g.Key).OrderBy(t => Math.Abs(double.Parse(t.Name[(g.Key.Length + 1)..], CultureInfo.InvariantCulture) - 500)).First();
            return new DesignColours(start.Name, Words(g.Key), g.Select(t => t.Name).ToArray());
        }).Where(f => Lch(DesignOffSystem.Hex(colours.First(t => t.Name == f.Base).Value)!).C >= Strong).ToArray();
        // With three families or more, colours that stand alone keep their meaning (success, danger).
        var wide = all.Where(f => f.Names.Count > 1).ToArray();
        return (wide.Length >= 3 ? wide : all).Take(Most).ToArray();
    }

    static string Words(string stem)
    {
        var words = stem.Trim('-').Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        var kept = words.Where(w => w.Length > 1 && !w.Equals("color", StringComparison.OrdinalIgnoreCase) && !w.Equals("colour", StringComparison.OrdinalIgnoreCase)).ToArray();
        var text = string.Join(' ', kept.Length > 0 ? kept : words);
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    /// <summary>The colour a well shows: the one chosen, or the token's own.</summary>
    public string Shown(DesignColours family, DesignLookState state) => state.Colours.GetValueOrDefault(family.Base) ?? DesignOffSystem.Hex(values[family.Base])!;

    static readonly double[][] Sets = [[0, 180, 60, 120, 270, 220], [0, 30, 200, 60, 230, 150], [0, 120, 240, 160, 300, 60], [0, 210, 45, 165, 280, 100]];
    /// <summary>A new hue for each family, which keeps its lightness and strength. The caller picks angle (0–360) and set (0–3).</summary>
    public DesignLookState Shuffled(DesignLookState state, double angle, int set) => state with
    {
        Colours = Colours.Select((f, i) => (f.Base, Hex: Hex(Lch(DesignOffSystem.Hex(values[f.Base])!) with { H = angle + Sets[set % Sets.Length][i] }))).ToDictionary(p => p.Base, p => p.Hex)
    };

    // ── what a look gives the tokens ────────────────────────────────────────────────────────────────
    /// <summary>Each token whose value the look changes, in file order.</summary>
    public IReadOnlyList<(string Name, string Value)> Changes(DesignLookState state)
    {
        var made = new Dictionary<string, string>();
        foreach (var family in Colours)
        {
            if (!state.Colours.TryGetValue(family.Base, out var chosen)) continue;
            var from = Lch(DesignOffSystem.Hex(values[family.Base])!); var to = Lch(chosen);
            foreach (var name in family.Names)
            {
                var c = Lch(DesignOffSystem.Hex(values[name])!);
                // A tint near white hardly moves in lightness, so it stays a tint.
                made[name] = name == family.Base ? chosen : Hex(new(Math.Clamp(c.L + (to.L - from.L) * (c.L > .9 ? .1 : 1), .1, .985), c.C * (from.C > 0 ? to.C / from.C : 1), c.H + to.H - from.H));
            }
        }
        if (state.Spacing != 1) foreach (var name in Spaces) made[name] = Scaled(values[name], state.Spacing);
        if (state.Titles != 1) foreach (var name in Sizes) made[name] = Scaled(values[name], state.Titles);
        if (state.Corners is { } corner) foreach (var name in Corners) made[name] = Corner > 0 ? Scaled(values[name], corner / Corner) : Number(corner, "px") + "px";
        return values.Keys.Where(n => made.TryGetValue(n, out var v) && v != values[n] && !v.Equals(DesignOffSystem.Hex(values[n]), StringComparison.OrdinalIgnoreCase)).Select(n => (n, made[n])).ToArray();
    }

    static string Scaled(string value, double by) => Dimension.Replace(value, m =>
        Number(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * by, m.Groups[2].Value.ToLowerInvariant()) + m.Groups[2].Value);
    static string Number(double n, string unit) => (unit == "px" ? Math.Floor(n + .5) : Math.Floor(n * 1000 + .5) / 1000).ToString("0.###", CultureInfo.InvariantCulture);

    // ── OKLCH ───────────────────────────────────────────────────────────────────────────────────────
    record struct LchColour(double L, double C, double H);
    static LchColour Lch(string hex)
    {
        double Part(int at) { double v = Convert.ToInt32(hex.Substring(at, 2), 16) / 255d; return v <= .04045 ? v / 12.92 : Math.Pow((v + .055) / 1.055, 2.4); }
        double r = Part(1), g = Part(3), b = Part(5);
        double l = Math.Cbrt(.4122214708 * r + .5363325363 * g + .0514459929 * b), m = Math.Cbrt(.2119034982 * r + .6806995451 * g + .1073969566 * b), s = Math.Cbrt(.0883024619 * r + .2817188376 * g + .6299787005 * b);
        double x = 1.9779984951 * l - 2.428592205 * m + .4505937099 * s, y = .0259040371 * l + .7827717662 * m - .808675766 * s;
        return new(.2104542553 * l + .793617785 * m - .0040720468 * s, Math.Sqrt(x * x + y * y), Math.Atan2(y, x) * 180 / Math.PI);
    }
    /// <summary>#rrggbb, with less strength where the screen cannot show the colour.</summary>
    static string Hex(LchColour c)
    {
        for (; ; c.C *= .96)
        {
            double x = c.C * Math.Cos(c.H * Math.PI / 180), y = c.C * Math.Sin(c.H * Math.PI / 180);
            double l = Math.Pow(c.L + .3963377774 * x + .2158037573 * y, 3), m = Math.Pow(c.L - .1055613458 * x - .0638541728 * y, 3), s = Math.Pow(c.L - .0894841775 * x - 1.291485548 * y, 3);
            double[] rgb = [4.0767416621 * l - 3.3077115913 * m + .2309699292 * s, -1.2684380046 * l + 2.6097574011 * m - .3413193965 * s, -.0041960863 * l - .7034186147 * m + 1.707614701 * s];
            if (c.C >= .002 && !rgb.All(v => v is > -.001 and < 1.001)) continue;
            return "#" + string.Concat(rgb.Select(v => { v = Math.Clamp(v, 0, 1); return ((int)Math.Floor(255 * (v <= .0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - .055) + .5)).ToString("x2"); }));
        }
    }
}

/// <summary>What a page's shared parts measure at its own size: the title in px, the bar at its top, its footer and the main button
/// on its first screen. Null: the page has no such part.</summary>
public sealed record DesignParts(double? Title, double? Header, int HeaderLinks, double? Footer, int FooterLinks, double? Button);

/// <summary>One way to settle a finding: a token the other pages can use.</summary>
public sealed record DesignMatchUse(string Label, string Token, double Px, IReadOnlyList<string> Paths);

/// <summary>A part that most pages of a size agree on, and the pages that differ.</summary>
public sealed record DesignMatchFinding(string Key, string Title, string Detail, IReadOnlyList<string> Odd, IReadOnlyList<DesignMatchUse> Uses, string Request);

/// <summary>docs/design/design-canvas.md §7. A finding is a suggestion, never an issue.</summary>
public static class DesignMatch
{
    public const string AllMatch = "✓ All match", Ask = "Ask Mason to match", Leave = "Leave it";
    public static string Count(int n) => n + " to match";
    public static string Matched(double px, int pages) => $"Titles use {px:0.#} px on {pages} more {(pages == 1 ? "page" : "pages")}.";

    /// <summary>The findings, in group order: titles, header, footer, buttons. <paramref name="tokens"/> are DesignLook.FontSizes,
    /// <paramref name="linked"/> the pages that use the system's tokens.</summary>
    public static IReadOnlyList<DesignMatchFinding> Find(IReadOnlyList<DesignCard> cards, IReadOnlyDictionary<string, DesignParts> parts, IReadOnlyList<(string Name, double Px)> tokens, ISet<string> linked)
    {
        var found = new List<DesignMatchFinding>();
        foreach (var group in cards.Where(c => c.Size != null && !c.Waiting && parts.ContainsKey(c.Path)).GroupBy(c => c.Group))
        {
            var pages = group.ToArray();
            if (pages.Length < 2) continue;
            void Add(string part, string noun, Func<DesignParts, double?> of, double slack, double clear, bool links, bool usable = false)
            {
                var all = pages.Select(p => (Card: p, Value: of(parts[p.Path]))).Where(p => p.Value != null).Select(p => (p.Card, Value: p.Value!.Value)).ToArray();
                if (Disagree(all, slack, clear, links) is not { } sets || found.Any(f => f.Key.StartsWith(group.Key + "|" + part + "|", StringComparison.Ordinal))) return;
                string Say(double v) => links ? v == 0 ? "none" : v == 1 ? "1 link" : v + " links" : v.ToString("0.#", CultureInfo.InvariantCulture) + " px";
                var like = sets[0];
                var odd = sets.Skip(1).SelectMany(s => s.Cards).ToArray();
                var uses = new List<DesignMatchUse>();
                if (usable)
                    foreach (var set in sets.Length == 2 ? sets : sets[..1])
                    {
                        var others = sets.Where(s => s != set).SelectMany(s => s.Cards).Select(c => c.Path).ToArray();
                        if (tokens.FirstOrDefault(t => Math.Abs(t.Px - set.Value) < .5) is { Name: not null } token && others.All(linked.Contains))
                            uses.Add(new("Use " + Say(set.Value), token.Name, set.Value, others));
                    }
                var detail = string.Join(", ", sets.Select((s, i) => Say(s.Value) + " on " + (s.Cards.Length > (i == 0 ? 3 : 4) ? s.Cards.Length + " pages" : List(s.Cards.Select(c => c.Title).ToArray())))) + ".";
                found.Add(new(group.Key + "|" + part + "|" + Say(like.Value) + "|" + string.Join(",", odd.Select(c => c.Path)), group.Key + " " + part, char.ToUpperInvariant(detail[0]) + detail[1..],
                    odd.Select(c => c.Path).ToArray(), uses, $"Give {List(odd.Select(c => c.Path).ToArray())} the same {noun} as {like.Cards[0].Path} ({Say(like.Value)})."));
            }
            Add("titles", "title size", p => p.Title, 1, .5, false, usable: true);
            Add("header", "header", p => p.Header == null ? 0 : p.HeaderLinks, 0, .5, true);
            Add("header", "header height", p => p.Header, 4, .75, false);
            Add("footer", "footer", p => p.Footer == null ? 0 : p.FooterLinks, 0, .5, true);
            Add("footer", "footer height", p => p.Footer, 24, .75, false);
            Add("buttons", "main button height", p => p.Button, 4, .75, false);
        }
        return found;
    }

    /// <summary>The findings for the project now, without those the user left.</summary>
    public static IReadOnlyList<DesignMatchFinding> Of(DesignState state, IReadOnlyList<DesignCard> cards, IReadOnlyDictionary<string, DesignParts> parts, DesignLook? look)
    {
        var file = state.System?.TokensCss is { } css ? Path.GetFileName(css) : null;
        var linked = file == null ? [] : cards.Select(c => c.Path).Where(p => DesignLook.Text(state, p).Contains(file, StringComparison.OrdinalIgnoreCase)).ToHashSet();
        var left = Left(state.Workspace);
        return Find(cards, parts, look?.FontSizes ?? [], linked).Where(f => !left.Contains(f.Key)).ToArray();
    }

    sealed record Same(double Value, DesignCard[] Cards);
    /// <summary>The pages by value, the clear majority first, or null when all agree or no value is clearly ahead.</summary>
    static Same[]? Disagree((DesignCard Card, double Value)[] all, double slack, double clear, bool links)
    {
        if (all.Length < 2) return null;
        var sets = new List<List<(DesignCard Card, double Value)>>();
        foreach (var page in all.OrderBy(p => p.Value))
            if (sets.Count > 0 && page.Value - sets[^1][0].Value <= slack) sets[^1].Add(page); else sets.Add([page]);
        if (sets.Count < 2) return null;
        var made = sets.Select(s => new Same(s.GroupBy(p => p.Value).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key,
            all.Where(p => s.Any(q => q.Card == p.Card)).Select(p => p.Card).ToArray())).OrderByDescending(s => s.Cards.Length).ThenByDescending(s => s.Value).ToArray();
        // A page that has the part leads one that has none.
        bool ahead = made[0].Cards.Length >= 2 && (double)made[0].Cards.Length / all.Length > (clear == .5 ? .5 : clear - .001)
            || links && made.Length == 2 && made[0].Cards.Length == made[1].Cards.Length && made[1].Value == 0;
        return ahead ? made : null;
    }

    static string List(IReadOnlyList<string> names) => names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];

    static readonly Regex Style = new(@"(<style\b[^>]*>)(.*?)(</style\s*>)", RegexOptions.Singleline | RegexOptions.IgnoreCase);
    static readonly Regex Rule = new(@"([^{}]+)\{([^{}]*)\}");
    static readonly Regex Size = new(@"(?<![\w-])(font-size\s*:\s*)([^;{}]+?)(\s*(?:;|$))", RegexOptions.IgnoreCase);
    /// <summary>The page with its title at a token: in the page's one own rule for its h1 when there is exactly one, else on the h1.</summary>
    public static string UseTitle(string html, string token)
    {
        var at = new List<(int Start, int Length)>();
        foreach (Match style in Style.Matches(html))
            foreach (Match rule in Rule.Matches(style.Groups[2].Value))
                // A rule for one screen size only is not the page's title size.
                if (style.Groups[2].Value.AsSpan(0, rule.Index).Count('{') == style.Groups[2].Value.AsSpan(0, rule.Index).Count('}') && !rule.Groups[1].Value.Contains('@') && rule.Groups[1].Value.Split(',').Any(s => Regex.IsMatch(s.Trim(), @"(^|[\s>+~])h1([.#:\[][^\s>+~]*)?$", RegexOptions.IgnoreCase)) && Size.Match(rule.Groups[2].Value) is { Success: true } size)
                    at.Add((style.Groups[2].Index + rule.Groups[2].Index + size.Groups[2].Index, size.Groups[2].Length));
        if (at.Count == 1) return html[..at[0].Start] + "var(" + token + ")" + html[(at[0].Start + at[0].Length)..];
        return DesignAdjust.ApplyMyself(html, [new("", "h1", "", "h1", 0, "font-size", "", "var(" + token + ")")]);
    }

    /// <summary>§8: the name of the handle that changes how wide the open page is shown.</summary>
    public const string Stretch = "Page width";

    // ── Leave it ────────────────────────────────────────────────────────────────────────────────────
    static string LeftFile(string workspace) => Path.Combine(workspace, ".mason", "design-match.json");
    /// <summary>The findings the user left. One comes back when the pages or the value in it change.</summary>
    public static IReadOnlyList<string> Left(string workspace)
    {
        try { return System.Text.Json.JsonSerializer.Deserialize<string[]>(File.ReadAllText(LeftFile(workspace))) ?? []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return []; }
    }
    public static void LeaveIt(string workspace, string key)
    {
        var left = CodeSavedFile.ToChange<string[]>(LeftFile(workspace), "The list of what you left as it is") ?? [];
        Directory.CreateDirectory(Path.GetDirectoryName(LeftFile(workspace))!);
        File.WriteAllText(LeftFile(workspace), System.Text.Json.JsonSerializer.Serialize(left.Append(key).Distinct().ToArray()));
        CodeDesign.Raise(workspace, [CodeDesign.LivePath]);
    }
}
