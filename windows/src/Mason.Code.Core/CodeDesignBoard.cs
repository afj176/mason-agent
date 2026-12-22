using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>One card on the canvas (docs/design/design-canvas.md §1): its group, the page it is when the group is a
/// size, its title, and whether it is only a reserved place (§4).</summary>
public sealed record DesignCard(string Path, int Width, int Height, string Group, int Rank, string? Page, string? Size, string Title, bool Waiting = false)
{
    /// <summary>What a count of this group's cards is counted in: page, slide or piece.</summary>
    public string Unit => Size != null ? "page" : Rank == 3 ? "slide" : "piece";
}

/// <summary>design-canvas.md §1, §4 and §5: which frames belong together, the places a run has promised, and the request that
/// draws what is missing. Groups come from what a frame declares, then its shape; never from a list of names.</summary>
public static class CodeDesignBoard
{
    public const string Desktop = "Desktop", Tablet = "Tablet", Phone = "Phone", Graphics = "Graphics";
    public static readonly string[] Sizes = [Desktop, Tablet, Phone];

    static readonly Regex Kind = new(@"<meta\s+[^>]*name\s*=\s*[""']mason:kind[""'][^>]*content\s*=\s*(?:""([^""]*)""|'([^']*)')|<meta\s+[^>]*content\s*=\s*(?:""([^""]*)""|'([^']*)')[^>]*name\s*=\s*[""']mason:kind[""']", RegexOptions.IgnoreCase);
    static readonly Regex SizeWord = new(@"^(mobile|phone|tablet|desktop)[-_.]+(?=.)|(?<=.)[-_.]+(mobile|phone|tablet|desktop)$", RegexOptions.IgnoreCase);
    static readonly Regex SizeFolder = new(@"^(mobile|phone|tablet|desktop)$", RegexOptions.IgnoreCase);

    /// <summary>The kind a frame declares with mason:kind, or null.</summary>
    public static string? Declared(string text)
    {
        var m = Kind.Match(text);
        if (!m.Success) return null;
        var value = Regex.Replace(System.Net.WebUtility.HtmlDecode(string.Concat(m.Groups.Cast<Group>().Skip(1).Select(g => g.Value))), @"\s+", " ").Trim();
        if (value.Length == 0) return null;
        if (value.Length > 24) value = value[..24].Trim();
        return Sizes.FirstOrDefault(s => s.Equals(value, StringComparison.OrdinalIgnoreCase)) ?? value;
    }

    static string Words(string name, string original)
    {
        name = Regex.Replace(name, @"[-_.\s]+", " ").Trim();
        if (name.Length == 0) name = original;
        return char.ToUpperInvariant(name[0]) + name[1..];
    }

    /// <summary>The page a path is, without its folder under design/, extension and one size word.</summary>
    static string PageKey(string inside)
    {
        var parts = inside.Split('/').ToList();
        var file = System.IO.Path.GetFileNameWithoutExtension(parts[^1]);
        int folder = parts.Take(parts.Count - 1).ToList().FindIndex(p => SizeFolder.IsMatch(p));
        if (folder >= 0) parts.RemoveAt(folder); else file = SizeWord.Replace(file, "", 1);
        parts[^1] = file;
        return string.Join("/", parts).ToLowerInvariant();
    }

    static string Inside(string path, string folder) => path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase) ? path[(folder.Length + 1)..] : path;

    /// <summary>§1: a frame's group. The first rule that fits decides.</summary>
    public static DesignCard Card(DesignFrame f, string folder)
    {
        var inside = Inside(f.Path, folder);
        var stem = System.IO.Path.GetFileNameWithoutExtension(inside.Split('/')[^1]);
        int w = f.Width, h = f.Height;
        DesignCard Sized(string size)
        {
            var key = PageKey(inside);
            // The title keeps the file's own capitals; only the size word goes.
            var name = inside.Split('/')[..^1].Any(p => SizeFolder.IsMatch(p)) ? stem : SizeWord.Replace(stem, "", 1);
            return new(f.Path, w, h, size, Array.IndexOf(Sizes, size), key, size, Words(name, stem));
        }
        if (f.Declared is { } declared)
            return Sizes.Contains(declared) ? Sized(declared) : new(f.Path, w, h, declared, 4, null, null, Words(stem, stem));
        if (f.Deck != null && f.Kind == "slide" && h <= w)
            return new(f.Path, w, h, "Slides · " + Words(f.Deck.Split('/')[^1], f.Deck), 3, null, null, Words(Regex.Replace(stem, @"^\d+[-_.\s]*", ""), stem));
        if (f.Svg) return new(f.Path, w, h, Graphics, 5, null, null, Words(stem, stem));
        if (w is >= 300 and <= 480 && h > w) return Sized(Phone);
        if (w is >= 481 and <= 1024 && h * 5 >= w * 6 || w is >= 1000 and <= 1199 && h >= 700 && w * 5 >= h * 6) return Sized(Tablet);
        if (w is >= 1200 and <= 1920 && h >= 700) return Sized(Desktop);
        return new(f.Path, w, h, w + " × " + h, 4, null, null, Words(stem, stem));
    }

    /// <summary>Every card in canvas order: groups by rank, then the start page first and the rest by page, or by path.
    /// <paramref name="places"/> are §4's promised frames.</summary>
    public static IReadOnlyList<DesignCard> Cards(IEnumerable<DesignFrame> frames, string folder, string? start, IEnumerable<DesignCard>? places = null)
    {
        var cards = frames.Where(f => f.VariantOf == null).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Select(f => Card(f, folder)).ToList();
        cards.AddRange((places ?? []).Where(p => !cards.Any(c => c.Path.Equals(p.Path, StringComparison.OrdinalIgnoreCase))));
        // A second frame with the same page and size stays a page of its own.
        var taken = new HashSet<string>();
        for (int i = 0; i < cards.Count; i++)
            if (cards[i].Size is { } size && !taken.Add(size + "|" + cards[i].Page))
            {
                var inside = Inside(cards[i].Path, folder);
                var stem = System.IO.Path.GetFileNameWithoutExtension(inside.Split('/')[^1]);
                cards[i] = cards[i] with { Page = inside.ToLowerInvariant(), Title = Words(stem, stem) };
            }
        var first = cards.FirstOrDefault(c => start != null && c.Path.Equals(start, StringComparison.OrdinalIgnoreCase))?.Page;
        // Decks sort by their folder; other groups of a rank by their name.
        string Name(DesignCard c) => (c.Rank == 3 ? c.Path[..c.Path.LastIndexOf('/')] : c.Group).ToLowerInvariant();
        return cards.OrderBy(c => c.Rank).ThenBy(Name, StringComparer.Ordinal).ThenBy(c => c.Page != null && c.Page == first ? 0 : 1)
            .ThenBy(c => (c.Page ?? c.Path).ToLowerInvariant(), StringComparer.Ordinal).ToArray();
    }

    /// <summary>§4: while a run draws, a place for each frame that finished frames link to and that does not exist yet, at the
    /// size of the page that links to it.</summary>
    public static IReadOnlyList<DesignCard> Places(DesignState state) => state.DeferMissingLinks ? Promised(state, false) : [];

    /// <summary>The frames on disk and those being written for the first time. One that has not said its size yet keeps the
    /// size of the place it takes, so nothing jumps.</summary>
    public static IReadOnlyList<DesignFrame> Frames(DesignState state)
    {
        var folder = state.Folder ?? CodeDesign.Folder;
        var all = state.Frames.ToList();
        IReadOnlyList<DesignCard>? promised = null;
        foreach (var (path, partial) in state.Drawing)
        {
            if (state.Frame(path) != null || !CodeDesign.IsFrame(path, folder)) continue;
            var frame = CodeDesign.Describe(path, folder, partial);
            if (!frame.Svg && !CodeDesign.StatesSize(partial)
                && (promised ??= Promised(state, true)).FirstOrDefault(p => p.Path.Equals(frame.Path, StringComparison.OrdinalIgnoreCase)) is { } place)
                frame = frame with { Width = place.Width, Height = place.Height };
            all.Add(frame);
        }
        return all;
    }

    static IReadOnlyList<DesignCard> Promised(DesignState state, bool drawing)
    {
        if (state.Folder is not { } folder) return [];
        var places = new List<DesignCard>();
        foreach (var f in state.Frames.Where(f => f.VariantOf == null && !f.Svg && f.Deck == null && !state.Drawing.ContainsKey(f.Path)))
        {
            string html;
            try { html = File.ReadAllText(System.IO.Path.Combine(state.Workspace, f.Path)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var link in DesignLinks.Of(f.Path, html, to => state.Frame(to) != null || !drawing && state.Drawing.ContainsKey(to)).Where(l => l.Missing))
                if (CodeDesign.IsFrame(link.To, folder) && !places.Any(p => p.Path.Equals(link.To, StringComparison.OrdinalIgnoreCase)))
                    places.Add(Card(f with { Path = link.To }, folder) with { Waiting = true });
        }
        return places;
    }

    /// <summary>§5: the pages not drawn at a size other pages have, in canvas order. Empty with fewer than two sizes.</summary>
    public static IReadOnlyList<DesignCard> Missing(IReadOnlyList<DesignCard> cards, string size)
    {
        var pages = cards.Where(c => c.Size != null).ToArray();
        if (pages.Select(c => c.Size).Distinct().Count() < 2 || !pages.Any(c => c.Size == size)) return [];
        return pages.GroupBy(c => c.Page).Where(g => !g.Any(c => c.Size == size)).Select(g => g.OrderBy(c => c.Rank).First()).ToArray();
    }

    /// <summary>§5: the request that draws pages at a size they do not have, named the way the project names that size.</summary>
    public static string DrawRequest(IReadOnlyList<DesignCard> cards, string size, IReadOnlyList<DesignCard> pages)
    {
        var like = cards.First(c => c.Size == size && !c.Waiting);
        string word = size == Phone ? "mobile" : size.ToLowerInvariant();
        // "mobile-*.html", "*.phone.html" or "phone/*.html": the first frame of this size that carries a size word shows how.
        Func<string, string> name = p => Join(Folder(p), word + "-" + System.IO.Path.GetFileName(p));
        foreach (var c in cards.Where(c => c.Size == size && !c.Waiting))
        {
            var stem = System.IO.Path.GetFileNameWithoutExtension(c.Path);
            var m = SizeWord.Match(stem);
            if (c.Path.Split('/')[..^1].FirstOrDefault(p => SizeFolder.IsMatch(p)) is { } sizeFolder)
            { name = p => Join(Folder(p), sizeFolder + "/" + System.IO.Path.GetFileName(p)); break; }
            if (!m.Success) continue;
            name = m.Index == 0
                ? p => Join(Folder(p), m.Value + System.IO.Path.GetFileName(p))
                : p => Join(Folder(p), System.IO.Path.GetFileNameWithoutExtension(p) + m.Value + System.IO.Path.GetExtension(p));
            break;
        }
        // The new name comes from the page's own name without the size word it has.
        string Bare(string p)
        {
            var parts = p.Split('/').ToList();
            int at = parts.Take(parts.Count - 1).ToList().FindIndex(x => SizeFolder.IsMatch(x));
            if (at >= 0) parts.RemoveAt(at);
            else parts[^1] = SizeWord.Replace(System.IO.Path.GetFileNameWithoutExtension(parts[^1]), "", 1) + System.IO.Path.GetExtension(parts[^1]);
            return string.Join("/", parts);
        }
        var from = pages.Select(p => p.Path).ToArray();
        var to = from.Select(p => name(Bare(p))).ToArray();
        var at = $"at {like.Width}x{like.Height}. Match {like.Path}.";
        return pages.Count == 1
            ? $"Draw the {size.ToLowerInvariant()} version of {from[0]}. Save it as {to[0]} {at}"
            : $"Draw the {size.ToLowerInvariant()} version of these pages: {string.Join(", ", from)}. Save them as {string.Join(", ", to)} {at}";
    }
    static string Folder(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
    static string Join(string folder, string name) => folder.Length > 0 ? folder + "/" + name : name;

    public const string BySize = "By size", ByPage = "By page", Flow = "Flow", CardSize = "Card size", Hint = "Point at a page to scroll it · Click to open it · F to fit";

    /// <summary>"9 pages", "1 slide", "2 of 9 pages".</summary>
    public static string Count(int count, string unit, int of = 0) =>
        of > count ? $"{count} of {of} {unit}s" : count + " " + unit + (count == 1 ? "" : "s");
}
