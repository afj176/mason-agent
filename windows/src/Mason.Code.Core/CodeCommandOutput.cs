using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using Microsoft.Win32.SafeHandles;

namespace Mason.Code;

/// <summary>What a command prints (docs/design/review-fixes.md §25): all of it is taken, however much it is, and only the
/// ends are kept. The letters are the program's own.</summary>
static class CodeCommandOutput
{
    /// <summary>Output that starts or ends in the middle of a line's letters, because only a part was read.</summary>
    [Flags] internal enum Cut { None = 0, Start = 1, End = 2 }

    /// <summary>Command Prompt and older programs write in the console's code page, newer ones in UTF-8, and one command
    /// can run both. So each line is read as UTF-8 when it is UTF-8, and in the console's code page when it is not.</summary>
    internal static string Text(ReadOnlySpan<byte> bytes, Cut cut = Cut.None)
    {
        if (Utf8.IsValid(bytes)) return Encoding.UTF8.GetString(bytes);
        var text = new StringBuilder(bytes.Length);
        for (int at = 0; at < bytes.Length;)
        {
            int end = bytes[at..].IndexOf((byte)'\n');
            bool last = end < 0;
            var line = last ? bytes[at..] : bytes.Slice(at, end + 1);
            // A letter cut in half at an end of the part is left out; the line is UTF-8 all the same.
            if (at == 0 && (cut & Cut.Start) != 0) for (int skip = 1; skip <= 3 && skip <= line.Length && !Utf8.IsValid(line) && (line[skip - 1] & 0xC0) == 0x80; skip++) if (Utf8.IsValid(line[skip..])) line = line[skip..];
            if (last && (cut & Cut.End) != 0) for (int drop = 1; drop <= 3 && drop <= line.Length && !Utf8.IsValid(line); drop++) if (Utf8.IsValid(line[..^drop])) line = line[..^drop];
            text.Append((Utf8.IsValid(line) ? Encoding.UTF8 : Console).GetString(line));
            if (last) break;
            at += end + 1;
        }
        return text.ToString();
    }

    /// <summary>The code page of a console Windows opens for a program that is started without a window.</summary>
    static readonly Encoding Console = CodePagesEncodingProvider.Instance.GetEncoding((int)GetOEMCP()) ?? Encoding.UTF8;

    // ---- the log on disk ------------------------------------------------------------------------------------------

    const long Step = 16L << 20, Newest = 1L << 20;
    /// <summary>Gives the middle of a long log back to the disk while the command goes on writing, so a program that never
    /// stops printing cannot fill it. <paramref name="freed"/> is how far that has come. False when this disk cannot do
    /// it and the log has passed 1 GiB.</summary>
    internal static bool Free(SafeFileHandle log, ref long freed)
    {
        long length = RandomAccess.GetLength(log);
        if (length - freed < Step) return true;
        long from = Math.Max(freed, 2L * CodeCommand.OutputEnd), to = length - Newest;
        var range = new Range { From = from, To = to };
        if (freed == 0 && !DeviceIoControl(log, 0x000900C4, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero) ||
            !DeviceIoControl(log, 0x000980C8, ref range, (uint)Marshal.SizeOf<Range>(), IntPtr.Zero, 0, out _, IntPtr.Zero))
            return length < 1L << 30;
        freed = to;
        return true;
    }
    [StructLayout(LayoutKind.Sequential)] struct Range { public long From, To; }
    [DllImport("kernel32.dll")] static extern uint GetOEMCP();
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, uint inputSize, IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool DeviceIoControl(SafeFileHandle file, uint code, ref Range input, uint inputSize, IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);
}
