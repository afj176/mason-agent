using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Mason.Code;

/// <summary>The letters of a printed line that isn't UTF-8 (docs/design/review-fixes.md §25). Command Prompt and its programs
/// write in the console's code page, many others in the one of Windows' own programs, and nothing says which. So the line is
/// read in both, and the reading in which every character stands where such a character stands is the one.</summary>
static class CodeOutputLetters
{
    /// <summary>The code page of a console Windows opens for a program that is started without a window, and the one of
    /// Windows' own programs.</summary>
    static readonly Encoding Console = Page(GetOEMCP()), Windows = Page(GetACP());
    static Encoding Page(uint number) => CodePagesEncodingProvider.Instance.GetEncoding((int)number) ?? Encoding.UTF8;

    internal static string[] Read(IReadOnlyList<byte[]> lines) => Read(lines, Console, Windows);
    /// <summary>A line that reads as well both ways goes with the other lines, and when they don't say either, with the console.</summary>
    internal static string[] Read(IReadOnlyList<byte[]> lines, Encoding console, Encoding windows)
    {
        if (console.CodePage == windows.CodePage) return lines.Select(console.GetString).ToArray();
        var read = lines.Select(line => (Console: console.GetString(line), Windows: windows.GetString(line))).ToArray();
        var better = read.Select(line => Odd(line.Windows) - Odd(line.Console)).ToArray();
        int whole = better.Sum();
        return read.Select((line, at) => (better[at] != 0 ? better[at] : whole) >= 0 ? line.Console : line.Windows).ToArray();
    }

    /// <summary>How much in a line stands where it wouldn't in a text: a sign or a line of a frame inside a word, a capital
    /// after a small letter, letters of two alphabets in one word.</summary>
    static int Odd(string line)
    {
        int odd = 0;
        // The upright lines of a table may touch what is in its cells.
        bool table = line.AsSpan().TrimStart() is ['│' or '║', ..];
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i]; if (c < 0x80) continue;
            char before = At(i - 1), after = At(i + 1);
            int touching = (Letter(before) ? 1 : 0) + (Letter(after) ? 1 : 0);
            var kind = char.GetUnicodeCategory(c);
            if (c == '\ufffd' || kind is UnicodeCategory.Control or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned) odd += 3;
            else if (kind is UnicodeCategory.SpaceSeparator or UnicodeCategory.NonSpacingMark) continue;
            else if (Letter(c))
            {
                if (Breaks(before, c) || after < 0x80 && Breaks(c, after) || char.IsAsciiDigit(before) && char.IsAsciiDigit(after)) odd += 2;
                // A capital of its own in the middle of a sentence.
                else if (char.IsUpper(c) && before == ' ' && after == ' ' && char.IsLower(At(i - 2)) && char.IsLower(At(i + 2))) odd++;
            }
            else if (Frame(c)) { if (!Frame(before) && !Frame(after) && !(table && c is '│' or '║')) odd += touching == 2 ? 3 : touching; }
            else if (touching == 2) { if (c is not ('’' or '·' or '–' or '—')) odd += 3; }
            else if (touching == 1 && !AtTheEdge(c, kind) && !(c is '²' or '³' && Letter(before) && !Letter(At(i - 3)))) odd++;
        }
        return odd;
        char At(int i) => i >= 0 && i < line.Length ? line[i] : ' ';
    }

    static bool Letter(char c) => char.IsLetter(c) && c is not ('ª' or 'º');
    static bool Frame(char c) => c is >= '─' and <= '▟';
    /// <summary>Two letters that don't follow each other in a word.</summary>
    static bool Breaks(char first, char second) => Letter(first) && Letter(second) && (Alphabet(first) != Alphabet(second) || char.IsLower(first) && char.IsUpper(second));
    static int Alphabet(char c) => c < 0x370 ? 0 : c < 0x400 ? 1 : c < 0x530 ? 2 : 3;
    /// <summary>Signs that stand right before or after a word.</summary>
    static bool AtTheEdge(char c, UnicodeCategory kind) => c is '…' or '¿' or '¡' or '·' || kind is UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation
        or UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation or UnicodeCategory.DashPunctuation;

    [DllImport("kernel32.dll")] static extern uint GetOEMCP();
    [DllImport("kernel32.dll")] static extern uint GetACP();
}
