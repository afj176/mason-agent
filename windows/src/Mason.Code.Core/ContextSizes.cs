using System.Globalization;

namespace Mason.Code;

/// <summary>What a best fit is: a size that is enough for coding and sits wholly in graphics memory, the largest that sits
/// there, or the coding floor with the overflow in system memory.</summary>
public enum BestFitKind { Coding, JustFits, Fits, Overflows }

/// <summary>
/// The rules for context sizes (docs/design/models-page.md, "Sizes, best fit and the coding floor"), one function each.
/// Nothing here is a fixed list of sizes: every screen and the terminal call these.
/// </summary>
public static class ContextSizes
{
    /// <summary>Where the doubling starts ("2K").</summary>
    const int First = 2048;
    /// <summary>How far the sizes go for a model that declares no context ("32K"). Custom size still takes more.</summary>
    const int Undeclared = 32768;
    /// <summary>A bare number below this is not a context size (it is a model's number in a listing).</summary>
    const int SmallestTyped = 512;
    /// <summary>The estimate the harness uses for text it has not sent yet (CodeHelpers): four characters a token.</summary>
    const int CharactersPerToken = 4;
    /// <summary>The coding floor is this many times Mason's own instructions.</summary>
    const int FloorTimes = 4;

    // ---- sizes -----------------------------------------------------------------------------------------------------

    /// <summary>The sizes a model offers: doubling from 2K up to the context it declares, with the declared size always
    /// last, whatever it is. No upper limit. A model that declares nothing gets sizes up to 32K.</summary>
    public static int[] Ladder(long? declared)
    {
        long max = declared is > 0 and var d ? Math.Min(d, int.MaxValue) : Undeclared;
        var sizes = new List<int>();
        for (long size = First; size < max; size *= 2) sizes.Add((int)size);
        sizes.Add((int)max);
        return sizes.ToArray();
    }

    // ---- labels ----------------------------------------------------------------------------------------------------

    /// <summary>"16K", "128K", "200K" below a million; "1M", "2M", "1.5M" from a million. A size in whole decimal
    /// thousands or millions is shown as one (128,000 is "128K", 1,000,000 is "1M"); any other size counts in 1,024s
    /// (131,072 is "128K", 262,144 is "256K", 1,048,576 is "1M"), to one decimal from a million.</summary>
    public static string Label(long tokens)
    {
        if (tokens < 1000) return tokens.ToString(CultureInfo.InvariantCulture);
        if (tokens >= 1_000_000)
            return (tokens % 1000 == 0 ? tokens / 1_000_000d : tokens / 1_048_576d).ToString("0.#", CultureInfo.InvariantCulture) + "M";
        return (tokens % 1000 == 0 ? tokens / 1000 : (long)Math.Round(tokens / 1024d)).ToString(CultureInfo.InvariantCulture) + "K";
    }

    /// <summary>Reads "48k", "200000", "1m" or "1.5M". Null for anything else.</summary>
    public static int? Parse(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return null;
        long unit = char.ToLowerInvariant(text[^1]) switch { 'k' => 1024, 'm' => 1_048_576, _ => 1 };
        if (unit == 1) return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= SmallestTyped ? n : null;
        if (!double.TryParse(text[..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) || amount <= 0) return null;
        double tokens = Math.Round(amount * unit);
        return tokens <= int.MaxValue ? (int)tokens : null;
    }

    /// <summary>A typed size for a model: the size, or why not. A size above what the model declares is refused with
    /// "NAME holds up to 1M."; a model that declares nothing takes any size.</summary>
    public static (int? Tokens, string? Refusal) Custom(string text, long? declared, string name)
    {
        if (Parse(text) is not { } tokens) return (null, "Type a size like 48k, 200000 or 1m.");
        tokens = Typed(tokens, declared);
        if (declared is > 0 and var max && tokens > max) return (null, Refused(name, max));
        return (tokens, null);
    }
    /// <summary>A typed size whose label is the declared size's label means the declared size: "1m" on a model that
    /// declares 1,000,000 is 1,000,000.</summary>
    public static int Typed(int tokens, long? declared) => declared is > 0 and <= int.MaxValue and var same && Label(tokens) == Label(same) ? (int)same : tokens;
    public static string Refused(string name, long declared) => $"{name} holds up to {Label(declared)}.";

    // ---- the coding floor ------------------------------------------------------------------------------------------

    static readonly Lazy<int> instructions = new(() =>
    {
        // What every code session sends before the first word of the request: Mason's rules and the tools it offers a
        // session that can edit, as they go on the wire.
        var tools = CodeSchema.Available(new CodeSession { Mode = "build", Permission = CodePermission.Auto });
        long characters = CodeProtocol.NativeHeader.Length + CodeProtocol.Rules.Length + CodeSchema.NativeTools(tools).GetRawText().Length;
        return (int)Math.Min(int.MaxValue, characters / CharactersPerToken);
    });
    /// <summary>The size of Mason's own instructions and tool descriptions for a code session, in tokens.</summary>
    public static int InstructionTokens() => instructions.Value;

    /// <summary>The coding floor is measured, not written down: Mason's instructions and tool descriptions, times four,
    /// rounded up to the next size.</summary>
    public static int CodingFloor() => CodingFloor(InstructionTokens());
    public static int CodingFloor(int instructionTokens)
    {
        long need = (long)Math.Max(0, instructionTokens) * FloorTimes, size = First;
        while (size < need && size < int.MaxValue / 2) size *= 2;
        return (int)size;
    }

    /// <summary>Whether a size is enough for coding sessions: at least the coding floor, or Mason's record shows coding
    /// runs finishing there without running out of room. Too small when they mostly ran out, whatever the floor says.</summary>
    public static bool Enough(int tokens, ModelRecord? record) => Enough(tokens, record, CodingFloor());
    public static bool Enough(int tokens, ModelRecord? record, int floor)
    {
        if (record?.At(tokens) is { Runs: > 0 } ran) return ran.RanOutOfRoom * 2 <= ran.Runs;
        return tokens >= floor;
    }

    // ---- best fit --------------------------------------------------------------------------------------------------

    /// <summary>The best fit: the largest size that is enough for coding and is known or estimated to sit wholly in
    /// graphics memory. With none, the smallest size that is enough for coding, when <paramref name="tight"/> says that it
    /// just fits: less room to spare is better than too little context to work with. With none, the largest size that sits
    /// wholly in graphics memory. With none of those either, the coding floor (or the most the model holds, when that is
    /// less), with the overflow in system memory. No ceiling.</summary>
    public static (int Tokens, BestFitKind Kind) BestFit(IReadOnlyList<int> sizes, Func<int, bool> fits, Func<int, bool> enough, int floor, Func<int, bool>? tight = null)
    {
        if (sizes.Count == 0) return (floor, BestFitKind.Overflows);
        var fitting = sizes.Where(fits).OrderByDescending(t => t).ToArray();
        if (fitting.Where(enough).Select(t => (int?)t).FirstOrDefault() is { } coding) return (coding, BestFitKind.Coding);
        if (tight != null && sizes.Where(enough).Order().Select(t => (int?)t).FirstOrDefault() is { } least && tight(least)) return (least, BestFitKind.JustFits);
        if (fitting.Length > 0) return (fitting[0], BestFitKind.Fits);
        return (sizes.Where(t => t >= floor).DefaultIfEmpty(sizes.Max()).Min(), BestFitKind.Overflows);
    }

    // ---- the four chips --------------------------------------------------------------------------------------------

    /// <summary>The sizes the card shows: the best fit, the size below it, the size above it and the most the model
    /// holds. Duplicates drop out and the nearest remaining sizes fill in. A size chosen from All sizes or Custom size
    /// takes the place of the neighbour nearest to it. In ascending order.</summary>
    public static int[] Chips(IReadOnlyList<int> sizes, int best, int? chosen = null, int count = 4)
    {
        var all = sizes.Distinct().Order().ToList();
        if (all.Count == 0) return chosen is { } only ? [only] : [];
        if (!all.Contains(best)) best = all.OrderBy(t => Distance(t, best)).First();
        int at = all.IndexOf(best), most = all[^1];
        var chips = new List<int> { best };
        void Add(int size) { if (!chips.Contains(size) && chips.Count < count) chips.Add(size); }
        if (at > 0) Add(all[at - 1]);
        if (at < all.Count - 1) Add(all[at + 1]);
        Add(most);
        foreach (var size in all.OrderBy(t => Math.Abs(all.IndexOf(t) - at)).ThenBy(t => t)) Add(size);
        if (chosen is { } pick && !chips.Contains(pick))
        {
            // The best fit and the most the model holds stay; a neighbour makes room.
            var neighbours = chips.Where(t => t != best && t != most).ToArray();
            if (neighbours.Length > 0 && chips.Count >= count) chips.Remove(neighbours.OrderBy(t => Distance(t, pick)).First());
            chips.Add(pick);
        }
        return chips.Order().ToArray();
    }
    static double Distance(int a, int b) => Math.Abs(Math.Log2(Math.Max(1, a)) - Math.Log2(Math.Max(1, b)));
}
