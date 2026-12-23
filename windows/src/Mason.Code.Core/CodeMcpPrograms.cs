using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Mason.Code;

/// <summary>The programs MCP servers run as (docs/design/review-fixes.md §20). Many are command scripts on Windows, such as
/// npx.cmd: they are found as a terminal finds them, started through cmd with every argument kept as it is, and ended
/// together with everything they started.</summary>
public static class CodeMcpPrograms
{
    static readonly string[] Startable = [".com", ".exe", ".bat", ".cmd"];
    static bool IsScript(string path) => path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
    static bool HasEnding(string path) => Startable.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    internal static bool CanStart(string path) => Path.IsPathFullyQualified(path) && HasEnding(path) && File.Exists(path);

    /// <summary>The full path of a program: as given, or for a bare name such as npx the first one PATH and PATHEXT lead to.
    /// Programs inside <paramref name="project"/> are passed over. Null when there is none Mason can start.</summary>
    public static string? Find(string name, string? project = null)
    {
        name = name.Trim();
        if (name.Length is 0 or > 1000 || name.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
        var endings = (Environment.GetEnvironmentVariable("PATHEXT") ?? "").ToLowerInvariant().Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(Startable.Contains).ToArray();
        if (endings.Length == 0) endings = Startable;
        string[] names = HasEnding(name) ? [name] : endings.Select(e => name + e).ToArray();
        if (Path.IsPathFullyQualified(name)) return names.FirstOrDefault(CanStart);
        if (name.IndexOfAny(['/', '\\', ':', '"']) >= 0) return null;
        var inside = project == null ? null : Path.GetFullPath(project).TrimEnd('\\') + "\\";
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(f => f.Trim().Trim('"')).Where(Path.IsPathFullyQualified))
            foreach (var candidate in names.Select(n => Path.GetFullPath(Path.Combine(folder, n))))
                if ((inside == null || !candidate.StartsWith(inside, StringComparison.OrdinalIgnoreCase)) && File.Exists(candidate)) return candidate;
        return null;
    }

    /// <summary>The program a person typed, by its full path. One that names a variable is left as typed and looked at when it starts.</summary>
    public static string Require(string name) => Find(name) ?? (File.Exists(name) || CodeMcpEnvironment.References(name).Length > 0 ? name : throw new ArgumentException(name + " was not found on this computer."));

    /// <summary>Splits "C:\Program Files\x.exe" --flag "two words" into words, keeping quoted spaces.</summary>
    public static string[] Words(string text)
    {
        var words = new List<string>(); var current = new StringBuilder(); bool quoted = false, any = false;
        foreach (var c in text.Trim())
        {
            if (c == '"') { quoted = !quoted; any = true; continue; }
            if (char.IsWhiteSpace(c) && !quoted) { if (current.Length > 0 || any) words.Add(current.ToString()); current.Clear(); any = false; continue; }
            current.Append(c);
        }
        if (current.Length > 0 || any) words.Add(current.ToString());
        return words.ToArray();
    }

    internal static ProcessStartInfo Start(string path, IReadOnlyList<string> arguments, string server)
    {
        if (IsScript(path)) return new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), ScriptLine(path, arguments, server));
        var start = new ProcessStartInfo(path);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    /// <summary>
    /// What cmd is given to run a command script. cmd reads its line before the script sees it, so ArgumentList's quoting is
    /// not enough: anything but plain characters goes in quotes, a quote is doubled (the script and the program behind it
    /// read that as one), and % is written so that cmd finds no variable to fill in (an empty piece of %cd% takes its place).
    /// /v:off keeps ! as it is. A line break would end the line, so it is refused.
    /// </summary>
    internal static string ScriptLine(string script, IReadOnlyList<string> arguments, string server)
    {
        var line = new StringBuilder("/d /e:on /v:off /s /c \"\"").Append(script.Replace("%", "%%cd:~,%")).Append('"');
        foreach (var argument in arguments)
        {
            if (argument.IndexOfAny(['\r', '\n', '\0']) >= 0) throw new InvalidDataException("An argument of " + server + " has a line break, which " + Path.GetFileName(script) + " can't be given.");
            bool quoted = argument.Length == 0 || argument[^1] == '\\' || argument.Any(c => c < 0x80 ? !char.IsAsciiLetterOrDigit(c) && !@"#$*+-./:?@\_".Contains(c) : c < 0xa0);
            line.Append(quoted ? " \"" : " ");
            int slashes = 0;
            foreach (var c in argument)
            {
                if (c == '"') line.Append('\\', slashes).Append('"');
                else if (c == '%') line.Append("%%cd:~,");
                slashes = c == '\\' ? slashes + 1 : 0;
                line.Append(c);
            }
            if (quoted) line.Append('\\', slashes).Append('"');
        }
        // cmd reads at most 8191 characters, its own path included.
        return line.Append('"').Length < 8000 ? line.ToString() : throw new InvalidDataException("The arguments of " + server + " are too long for " + Path.GetFileName(script) + ".");
    }

    /// <summary>A program and everything it starts, which ends when this is disposed or when Mason itself ends.</summary>
    internal sealed class Tree : IDisposable
    {
        readonly SafeFileHandle job;
        internal Tree(Process program)
        {
            job = CreateJobObject(IntPtr.Zero, null);
            var limits = new ExtendedLimit { LimitFlags = 0x2000 }; // end every process in the job when its last handle closes
            if (job.IsInvalid || !SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimit>()) || !AssignProcessToJobObject(job, program.SafeHandle) && !program.HasExited)
            {
                var error = new Win32Exception(); job.Dispose(); throw error;
            }
        }
        public void Dispose() => job.Dispose();

        [StructLayout(LayoutKind.Sequential)]
        struct ExtendedLimit
        {
            public long PerProcess, PerJob; public uint LimitFlags; public UIntPtr MinWorking, MaxWorking; public uint Active; public UIntPtr Affinity; public uint Priority, Scheduling;
            public ulong A, B, C, D, E, F; public UIntPtr ProcessMemory, JobMemory, PeakProcess, PeakJob;
        }
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern SafeFileHandle CreateJobObject(IntPtr security, string? name);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimit info, uint length);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
    }
}
