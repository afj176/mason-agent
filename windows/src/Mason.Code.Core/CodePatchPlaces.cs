using System.Globalization;
using System.Text;

namespace Mason.Code;

/// <summary>A diff's changes, put into a file (docs/design/review-fixes.md §24). Both are bytes, split at line feeds only, so a file
/// may have any encoding.</summary>
internal static class CodePatchPlaces
{
    /// <summary>A line of a file or of a hunk: what is on it, and how it ends.</summary>
    readonly record struct Line(ReadOnlyMemory<byte> Text, bool Cr, bool Ends)
    {
        internal static Line Of(ReadOnlyMemory<byte> line, bool ends) => line.Span is [.., (byte)'\r'] ? new(line[..^1], true, ends) : new(line, false, ends);
        /// <summary>Git may keep line endings another way than the folder does, so a CR makes no other line.</summary>
        internal bool Same(Line other) => Ends == other.Ends && Text.Span.SequenceEqual(other.Text.Span);
        internal void AddTo(MemoryStream file, bool crlf)
        {
            file.Write(Text.Span);
            if (Ends ? crlf : Cr) file.WriteByte((byte)'\r');
            if (Ends) file.WriteByte((byte)'\n');
        }
        internal void AddTo(MemoryStream file) => AddTo(file, Cr);
    }

    /// <summary>The changes around one place: <paramref name="At"/> is the first line they cover, counted from 0, and
    /// <paramref name="Old"/> the lines that have to be there.</summary>
    sealed record Hunk(int At, List<(byte Sign, Line Line)> Rows, Line[] Old);

    /// <summary>Where each hunk of a diff starts. A line inside a hunk starts with a space, +, - or \, so "@@ " always starts one.</summary>
    internal static List<int> Starts(ReadOnlySpan<byte> diff)
    {
        var found = new List<int>();
        for (int at = 0; at < diff.Length;)
        {
            if (diff[at..].StartsWith("@@ "u8)) found.Add(at);
            int end = diff[at..].IndexOf((byte)'\n');
            at = end < 0 ? diff.Length : at + end + 1;
        }
        return found;
    }

    /// <summary>Whether a diff is one piece: of a file that was added, deleted or changed mode, or that is no text.</summary>
    internal static bool OnePiece(ReadOnlySpan<byte> diff)
    {
        if (Starts(diff) is not [var first, ..]) return true;
        var about = diff[..first];
        return about.IndexOf("\nnew file mode "u8) >= 0 || about.IndexOf("\ndeleted file mode "u8) >= 0 || about.IndexOf("\nold mode "u8) >= 0;
    }

    /// <summary>How many lines a diff adds and takes away.</summary>
    internal static (int Added, int Removed) Counts(byte[] diff)
    {
        var rows = Hunks(diff).SelectMany(h => h.Rows).ToArray();
        return (rows.Count(r => r.Sign == '+'), rows.Count(r => r.Sign == '-'));
    }

    /// <summary>A hunk without its file's header, for a patch that leaves some of the file's hunks out: <paramref name="moved"/> counts
    /// the lines that the ones before it add. Git looks for a hunk first where it would be in the new file, and among equal lines it
    /// would change others.</summary>
    internal static byte[] Placed(byte[] hunk, ref int moved)
    {
        // "@@ -12,7 +14,9 @@"
        int start = Starts(hunk)[0], end = start + 1 + hunk.AsSpan(start + 1).IndexOf(" @@"u8);
        var sides = Encoding.ASCII.GetString(hunk, start, end - start).Split(' ');
        static (int At, int Lines) Side(string side)
        {
            var numbers = side[1..].Split(',').Select(n => int.Parse(n, CultureInfo.InvariantCulture)).ToArray();
            return (numbers[0], numbers.Length > 1 ? numbers[1] : 1);
        }
        var before = Side(sides[1]); var after = Side(sides[2]);
        // A file that is empty before or after has one hunk only, and its place is said another way.
        int at = before.Lines == 0 || after.Lines == 0 ? after.At : before.At + moved;
        moved += after.Lines - before.Lines;
        return [.. Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"@@ {sides[1]} +{at},{after.Lines}")), .. hunk.AsSpan(end)];
    }

    /// <summary>The file with every change of a diff in it, or null when one of them has no place there. The other lines stay as they
    /// are. A new line comes as the diff has it, or with the file's usual ending where the lines around it end another way than in the
    /// diff. <paramref name="asFound"/> says that the file is still the one the diff was made from.</summary>
    internal static byte[]? Applied(byte[] diff, byte[] file, bool asFound)
    {
        var lines = Lines(file); var hunks = Hunks(diff);
        if (hunks.Length == 0 || Places(hunks, lines, asFound) is not { } places) return null;
        bool crlf = lines.Count(l => l.Ends && l.Cr) * 2 > lines.Count(l => l.Ends);
        var made = new MemoryStream(file.Length + diff.Length); int next = 0;
        for (int i = 0; i < hunks.Length; i++)
        {
            while (next < places[i]) lines[next++].AddTo(made);
            bool alike = true;
            for (int k = 0; k < hunks[i].Old.Length; k++) alike &= hunks[i].Old[k].Cr == lines[next + k].Cr;
            foreach (var (sign, line) in hunks[i].Rows)
            {
                if (sign == '+') { line.AddTo(made, alike ? line.Cr : crlf); continue; }
                if (sign != '-') lines[next].AddTo(made);
                next++;
            }
        }
        while (next < lines.Length) lines[next++].AddTo(made);
        return made.ToArray();
    }

    /// <summary>The line each hunk starts at: where the diff says in a file that is still as it was found. In one that changed since, a
    /// hunk's lines have to be there once only, below the hunk before it: of several equal places the nearest need not be the one
    /// that was changed.</summary>
    static int[]? Places(Hunk[] hunks, Line[] lines, bool asFound)
    {
        var found = new int[hunks.Length]; int from = 0;
        for (int i = 0; i < hunks.Length; i++)
        {
            var old = hunks[i].Old;
            bool At(int place)
            {
                if (place + old.Length > lines.Length) return false;
                for (int k = 0; k < old.Length; k++) if (!old[k].Same(lines[place + k])) return false;
                return true;
            }
            int[] places = asFound ? At(hunks[i].At) ? [hunks[i].At] : [] : old.Length == 0 ? [] : Enumerable.Range(0, Math.Max(0, lines.Length - old.Length + 1)).Where(At).Take(2).ToArray();
            if (places.Length != 1 || places[0] < from) return null;
            found[i] = places[0]; from = places[0] + old.Length;
        }
        return found;
    }

    /// <summary>The rows of a text without their line feeds, and whether the last one had none.</summary>
    static (List<ReadOnlyMemory<byte>> Rows, bool Open) Rows(ReadOnlyMemory<byte> text)
    {
        var rows = new List<ReadOnlyMemory<byte>>(); bool open = false;
        while (text.Length > 0)
        {
            int end = text.Span.IndexOf((byte)'\n'); open = end < 0;
            rows.Add(open ? text : text[..end]);
            text = open ? default : text[(end + 1)..];
        }
        return (rows, open);
    }

    static Line[] Lines(byte[] file)
    {
        var (rows, open) = Rows(file);
        return rows.Select((row, i) => Line.Of(row, !open || i < rows.Count - 1)).ToArray();
    }

    static Hunk[] Hunks(byte[] diff)
    {
        var starts = Starts(diff);
        return starts.Select((start, i) =>
        {
            var rows = Rows(diff.AsMemory(start, (i + 1 < starts.Count ? starts[i + 1] : diff.Length) - start)).Rows;
            // "@@ -12,7 +14,9 @@"
            var title = rows[0].Span[4..];
            int at = int.Parse(title[..title.IndexOfAnyExceptInRange((byte)'0', (byte)'9')], CultureInfo.InvariantCulture);
            var hunk = new List<(byte Sign, Line Line)>();
            foreach (var row in rows.Skip(1))
            {
                // Git can be set to leave out the space in front of a blank line.
                byte sign = row.Length == 0 ? (byte)' ' : row.Span[0];
                // Where a file became a link, the diff of the link follows.
                if (sign == 'd') break;
                // "\ No newline at end of file" is about the line before it.
                if (sign == '\\') { if (hunk.Count > 0) hunk[^1] = (hunk[^1].Sign, hunk[^1].Line with { Ends = false }); }
                else hunk.Add((sign, Line.Of(row.Length == 0 ? row : row[1..], true)));
            }
            return new Hunk(Math.Max(0, at - 1), hunk, hunk.Where(r => r.Sign != '+').Select(r => r.Line).ToArray());
        }).ToArray();
    }
}
