using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Mason.Code;

public sealed record CodeCommandResult(int ExitCode, string Output, bool Truncated)
{
    /// <summary>docs/design/review-fixes.md §7: Mason stopped the command at its time limit. Output is what it printed until then.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool TimedOut { get; init; }
}

/// <summary>Noninteractive Windows commands, assigned to a kill-on-close job before the first instruction runs.</summary>
public static class CodeCommand
{
    public static string ResolveExecutable(string value, string workspace)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1000 || value.Contains('\0')) throw new ArgumentException("Choose an executable.");
        string? executable = null;
        if (Path.IsPathFullyQualified(value)) executable = Path.GetFullPath(value);
        else if (value.IndexOfAny(['/', '\\', ':']) < 0)
        {
            var name = value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? value : value + ".exe";
            foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                if (!Path.IsPathFullyQualified(directory)) continue;
                var candidate = Path.GetFullPath(Path.Combine(directory.Trim('"'), name));
                if (candidate.StartsWith(workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                if (File.Exists(candidate)) { executable = candidate; break; }
            }
        }
        if (executable == null || !File.Exists(executable) || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Select an existing .exe. Shell scripts require an explicit interpreter and reviewed arguments.");
        return executable;
    }
    /// <summary>
    /// run_command and start_job: an .exe as <see cref="ResolveExecutable"/> finds it, or else a command script on PATH by
    /// PATHEXT (npm.cmd, yarn.cmd, a project's .bat), which Windows can only start through cmd. It then runs as
    /// cmd /d /s /c with the script and each argument quoted for cmd. An argument cmd would still read (", %, !, line breaks)
    /// is refused rather than passed on.
    /// </summary>
    public static (string Executable, string[] Arguments) ResolveCommand(string value, IReadOnlyList<string> arguments, string workspace)
    {
        try { return (ResolveExecutable(value, workspace), arguments.ToArray()); }
        catch (ArgumentException) when (Script(value, workspace) is { } script)
        {
            foreach (var argument in arguments)
                if (argument.IndexOfAny(['"', '%', '!', '\r', '\n']) >= 0)
                    throw new ArgumentException($"{Path.GetFileName(script)} is a command script, which runs through cmd; cmd would read the argument {argument}. Use run_shell for it.");
            // Backslashes before the closing quote are doubled, so the program the script starts reads the quote as the end
            // of the argument and not as part of it ("C:\my folder\" would otherwise swallow what follows).
            static string ForCmd(string text) => text.Length > 0 && text.IndexOfAny([' ', '\t', '&', '|', '<', '>', '^', '(', ')', ',', ';', '=']) < 0 ? text
                : "\"" + text + new string('\\', text.Length - text.TrimEnd('\\').Length) + "\"";
            var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            return (cmd, ["/d", "/s", "/c", string.Join(" ", new[] { ForCmd(script) }.Concat(arguments.Select(ForCmd)))]);
        }
    }
    /// <summary>A .cmd or .bat command script on PATH (outside the project), by PATHEXT order, or null.</summary>
    static string? Script(string value, string workspace)
    {
        if (value.IndexOfAny(['/', '\\', ':', '"']) >= 0 || value.Length > 255) return null;
        var extensions = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(e => e.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || e.Equals(".bat", StringComparison.OrdinalIgnoreCase)).ToArray();
        var given = Path.GetExtension(value);
        string[] names = given.Length > 0 ? extensions.Any(e => e.Equals(given, StringComparison.OrdinalIgnoreCase)) ? [value] : [] : extensions.Select(e => value + e).ToArray();
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(directory.Trim('"'))) continue;
            foreach (var name in names)
            {
                var candidate = Path.GetFullPath(Path.Combine(directory.Trim('"'), name));
                if (candidate.StartsWith(workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }
    /// <summary>Runs a command with the user's account and environment (Windows has no command sandbox since 2026-12-10):
    /// stdin is NUL or the terminal, stdout and stderr go to a log of which the ends are kept, the whole tree ends with the
    /// job on timeout, cancellation or exit. A command stopped at its time limit gives back what it printed.</summary>
    public static async Task<CodeCommandResult> Run(string executable, IReadOnlyList<string> arguments, string directory, CancellationToken cancellation,
        TimeSpan? timeout=null,Action<Func<string>>? observeLog=null,Action<Func<int,bool>>? observeOwner=null,CodeTerminalInput? terminal=null)
    {
        cancellation.ThrowIfCancellationRequested();
        var log = Path.Combine(Path.GetTempPath(), "mason-command-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            using var job = CreateJobObject(IntPtr.Zero, null); if (job.IsInvalid) throw new Win32Exception();
            // Kill the whole tree when the job closes.
            var limits = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = 0x2000u } };
            if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimit>())) throw new Win32Exception();
            var security = new Security { Length = Marshal.SizeOf<Security>(), Inherit = true };
            var nativeLog=log.StartsWith(@"\\",StringComparison.Ordinal) ? @"\\?\UNC\"+log[2..] : @"\\?\"+log;
            using var output = CreateFile(nativeLog, 0x40000000, 3, ref security, 2, 0x80, IntPtr.Zero);
            if (output.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(),"Cannot create the owned command output log.");
            using var live=observeLog==null?null:File.OpenHandle(log,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
            if(live!=null)observeLog!(()=>{
                if(live.IsClosed)return "";
                try{
                    long size=RandomAccess.GetLength(live);
                    var bytes=new byte[(int)Math.Min(size,8000)];
                    int read=RandomAccess.Read(live,bytes,size-bytes.Length);
                    return CodeCommandOutput.Text(bytes.AsSpan(0,read),CodeCommandOutput.Cut.End|(size>bytes.Length?CodeCommandOutput.Cut.Start:0));
                }catch(ObjectDisposedException){return "";}
            });
            using var input = CreateFile("NUL", 0x80000000, 3, ref security, 3, 0x80, IntPtr.Zero);
            IntPtr stdin=terminal?.Child.DangerousGetHandle()??input.DangerousGetHandle();
            if (input.IsInvalid) throw new Win32Exception();
            IntPtr size = IntPtr.Zero; InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            var attributes = Marshal.AllocHGlobal(size); var handles = Marshal.AllocHGlobal(IntPtr.Size * 2);
            var environment = Marshal.StringToHGlobalUni(Variables());
            Info info = default; bool initialized = false;
            try
            {
                if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size)) throw new Win32Exception();
                initialized = true;
                Marshal.WriteIntPtr(handles, 0, stdin); Marshal.WriteIntPtr(handles, IntPtr.Size, output.DangerousGetHandle());
                if (!UpdateProcThreadAttribute(attributes, 0, (IntPtr)0x20002, handles, (IntPtr)(IntPtr.Size * 2), IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception();
                var startup = new StartupEx { Startup = new Startup { Size = Marshal.SizeOf<StartupEx>(), Flags = 0x100, Input = stdin, Output = output.DangerousGetHandle(), Error = output.DangerousGetHandle() }, Attributes = attributes };
                var command = new StringBuilder(CommandLine(executable, arguments));
                if (!CreateProcess(executable, command, IntPtr.Zero, IntPtr.Zero, true, 0x08080404u, environment, directory, ref startup, out info)) throw new Win32Exception();
            }
            finally { Marshal.FreeHGlobal(environment); if (initialized) DeleteProcThreadAttributeList(attributes); Marshal.FreeHGlobal(attributes); Marshal.FreeHGlobal(handles); }
            terminal?.Started();
            using var nativeProcess = new SafeFileHandle(info.Process, true);
            try
            {
                if (!AssignProcessToJobObject(job, info.Process)) throw new Win32Exception();
                observeOwner?.Invoke(pid=>{
                    try{using var child=System.Diagnostics.Process.GetProcessById(pid);return IsProcessInJob(child.SafeHandle,job,out var inside)&&inside;}
                    catch(ArgumentException){return false;}catch(InvalidOperationException){return false;}catch(Win32Exception){return false;}
                });
                if (ResumeThread(info.Thread) == uint.MaxValue) throw new Win32Exception();
            }
            catch { TerminateProcess(info.Process, 1); throw; }
            finally { CloseHandle(info.Thread); }
            var duration=timeout??TimeSpan.FromSeconds(120);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation); deadline.CancelAfter(duration);
            string stopped = ""; bool timedOut = false; uint nativeExit = 0; long freed = 0;
            try
            {
                while (true)
                {
                    var wait = WaitForSingleObject(nativeProcess, 0);
                    if (wait == uint.MaxValue) throw new Win32Exception();
                    if (wait == 0) { if (!GetExitCodeProcess(nativeProcess, out nativeExit)) throw new Win32Exception(); break; }
                    if (!CodeCommandOutput.Free(output, ref freed)) { stopped = "\n[Stopped: the command printed more than 1 GiB.]"; break; }
                    await Task.Delay(100, deadline.Token);
                }
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { timedOut = true; stopped = $"\n[Stopped: the command exceeded {duration.TotalSeconds:0} seconds.]"; }
            // Close the job before reading so still-running descendants cannot continue writing to the log.
            var exit = stopped.Length > 0 ? -1 : unchecked((int)nativeExit);job.Dispose();
            for (int wait = 0; stopped.Length > 0 && wait < 40 && WaitForSingleObject(nativeProcess, 0) != 0; wait++) await Task.Delay(50, cancellation);
            using var read = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var (text, clipped) = await ReadHeadAndTail(read, cancellation);
            return new(exit, text + stopped, clipped) { TimedOut = timedOut };
        }
        finally { try { File.Delete(log); } catch (IOException) { } }
    }
    /// <summary>The user's own environment. Python writes UTF-8 to a window but a code page with few letters to anything
    /// else, so it is told to write UTF-8 here too (§25), unless the user has set something of their own.</summary>
    static string Variables()
    {
        var all = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables()) all[(string)entry.Key] = (string?)entry.Value ?? "";
        all.TryAdd("PYTHONIOENCODING", "utf-8");
        return string.Concat(all.Select(v => v.Key + "=" + v.Value + "\0")) + "\0";
    }
    public const int DefaultTimeoutSeconds = 120, MaxTimeoutSeconds = 600;
    /// <summary>The model's timeout_seconds (or timeout_ms) for run_shell/run_command: 1 to 600 seconds, 120 when absent.</summary>
    /// <summary>A command line for a session with no shell (Executables only): the program and its arguments, split the way
    /// Windows splits them (spaces, double quotes). Pipes, redirection and chains need a shell, so they are refused.</summary>
    public static string[] SplitCommandLine(string line)
    {
        var parts = new List<string>(); var current = new System.Text.StringBuilder(); bool quoted = false, any = false;
        foreach (var c in line.Trim())
        {
            if (c == '"') { quoted = !quoted; any = true; continue; }
            if (!quoted && c is '|' or '&' or '>' or '<' or ';' or '`') throw new InvalidOperationException("This session runs programs without a shell (Executables only), so pipes, redirection and chains are not available. Run one program with its arguments, or ask the user to choose a shell in Environment.");
            if (!quoted && char.IsWhiteSpace(c)) { if (current.Length > 0 || any) { parts.Add(current.ToString()); current.Clear(); any = false; } continue; }
            current.Append(c);
        }
        if (current.Length > 0 || any) parts.Add(current.ToString());
        if (parts.Count == 0) throw new ArgumentException("command is empty: give the command line to run.");
        return parts.ToArray();
    }
    public static TimeSpan Timeout(System.Text.Json.JsonElement arguments)
    {
        double seconds = DefaultTimeoutSeconds;
        if (arguments.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            if (arguments.TryGetProperty("timeout_seconds", out var s) && s.ValueKind != System.Text.Json.JsonValueKind.Null) seconds = s.GetDouble();
            else if (arguments.TryGetProperty("timeout", out var t) && t.ValueKind != System.Text.Json.JsonValueKind.Null) seconds = t.GetDouble();
            else if (arguments.TryGetProperty("timeout_ms", out var ms) && ms.ValueKind != System.Text.Json.JsonValueKind.Null) seconds = ms.GetDouble() / 1000;
        }
        if (double.IsNaN(seconds) || seconds < 1 || seconds > MaxTimeoutSeconds) throw new ArgumentException($"timeout_seconds must be from 1 to {MaxTimeoutSeconds}.");
        return TimeSpan.FromSeconds(seconds);
    }
    /// <summary>How much of a command's output the model sees from each end: the first and the last 32 KiB.</summary>
    internal const int OutputEnd = 32 * 1024;
    /// <summary>All of a short output; for a longer one the first and last 32 KiB with "[… N KiB omitted …]" between, so a
    /// test summary or final error at the end is never cut off. Returns the text and whether anything was omitted.</summary>
    internal static async Task<(string Text, bool Clipped)> ReadHeadAndTail(Stream read, CancellationToken cancellation)
    {
        long length = read.Length;
        async Task<byte[]> Bytes(long from, int size)
        {
            read.Position = from;
            var buffer = new byte[size]; int at = 0, count;
            while (at < size && (count = await read.ReadAsync(buffer.AsMemory(at), cancellation)) > 0) at += count;
            return at == size ? buffer : buffer[..at];
        }
        var head = await Bytes(0, (int)Math.Min(length, 2L * OutputEnd));
        bool bom = head.Length >= 2 && head[0] == 255 && head[1] == 254;
        bool utf16 = bom || head.Length >= 8 && Enumerable.Range(0, Math.Min(head.Length / 2, 30)).Count(i => head[i * 2 + 1] == 0) * 2 > Math.Min(head.Length / 2, 30);
        string Decode(byte[] bytes, int skip = 0, CodeCommandOutput.Cut cut = 0) => utf16 ? Encoding.Unicode.GetString(bytes, skip, (bytes.Length - skip) & ~1) : CodeCommandOutput.Text(bytes.AsSpan(skip), cut);
        if (length <= 2L * OutputEnd) return (Decode(head, bom ? 2 : 0), false);
        head = head[..OutputEnd];
        long tailStart = length - OutputEnd;
        if (utf16 && (tailStart & 1) != 0) tailStart++;
        var tail = await Bytes(tailStart, (int)(length - tailStart));
        long omitted = tailStart - OutputEnd;
        var text = Decode(head, bom ? 2 : 0, CodeCommandOutput.Cut.End);
        var end = Decode(tail, 0, CodeCommandOutput.Cut.Start);
        return (text + $"\n[… {Math.Max(1, (omitted + 512) / 1024):N0} KiB omitted …]\n" + end, true);
    }
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool IsProcessInJob(SafeProcessHandle process,SafeFileHandle job,out bool inside);
    internal static Process StartDetachedWorker(string executable, IReadOnlyList<string> arguments)
    {
        // Redirecting the three standard handles with Process.Start can still inherit the CLI
        // caller's other open pipe handles. A worker has its own journal and needs none of them.
        var startup=new StartupEx{Startup=new Startup{Size=Marshal.SizeOf<Startup>(),Flags=0x100}};
        var line=new StringBuilder(CommandLine(executable,arguments));
        if(!CreateProcess(executable,line,IntPtr.Zero,IntPtr.Zero,false,0x08000000,IntPtr.Zero,AppContext.BaseDirectory,ref startup,out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try{return Process.GetProcessById(checked((int)info.Id));}
        finally{CloseHandle(info.Thread);CloseHandle(info.Process);}
    }

    /// <summary>CMD consumes one literal script after /c; it does not decode CRT backslash escapes.</summary>
    public static string CommandLine(string executable,IReadOnlyList<string> arguments)
    {
        if(arguments.Any(a=>a.Contains('\0')))throw new ArgumentException("Command arguments cannot contain NUL characters.");
        var systemCmd=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"cmd.exe");
        if(Path.GetFullPath(executable).Equals(systemCmd,StringComparison.OrdinalIgnoreCase))
        {
            if(arguments.Count==1&&arguments[0]=="/?")return Quote(executable)+" /?";
            int command=-1;
            for(int i=0;i<arguments.Count;i++)if(arguments[i].Equals("/c",StringComparison.OrdinalIgnoreCase)){command=i;break;}
            if(command<0||arguments.Count!=command+2)throw new ArgumentException("Noninteractive cmd.exe requires /c followed by one complete command string. Use run_shell for the selected shell.");
            var switches=arguments.Take(command).ToList();
            if(switches.Any(a=>!a.StartsWith('/')||a.Any(char.IsWhiteSpace)||a.Contains('"')||a.Equals("/k",StringComparison.OrdinalIgnoreCase)))throw new ArgumentException("Use individual CMD switches before /c and one literal script after it.");
            if(!switches.Contains("/d",StringComparer.OrdinalIgnoreCase))switches.Add("/d");
            if(!switches.Contains("/s",StringComparer.OrdinalIgnoreCase))switches.Add("/s");
            return Quote(executable)+" "+string.Join(" ",switches)+" /c \""+OneLine(arguments[command+1])+"\"";
        }
        return string.Join(" ",new[]{executable}.Concat(arguments).Select(Quote));
    }
    /// <summary>cmd /c runs the first line it is given and leaves the others out without a word, so a command of several lines
    /// isn't run at all. From a file the same text means something else: % is read differently there, and a program that is a
    /// script itself, as npm is, never comes back to the next line.</summary>
    internal static string OneLine(string script)
    {
        script=script.Trim('\r','\n');
        return script.AsSpan().IndexOfAny('\r','\n')<0?script:throw new ArgumentException("Command Prompt runs one line. Put the commands on one line, with && or & between them.");
    }
    /// <summary>A command as the user is asked about it: the program and its arguments, as they were written.</summary>
    internal static string Shown(string executable,IReadOnlyList<string> arguments)
    {
        try{return CommandLine(executable,arguments);}
        catch(ArgumentException){return string.Join(" ",new[]{executable}.Concat(arguments).Select(Quote));}
    }
    public static string Quote(string argument)
    {
        if (argument.Length > 0 && !argument.Any(char.IsWhiteSpace) && !argument.Contains('"')) return argument;
        var text = new StringBuilder("\""); int slashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\') { slashes++; continue; }
            text.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c); slashes = 0;
        }
        return text.Append('\\', slashes * 2).Append('"').ToString();
    }
    [StructLayout(LayoutKind.Sequential)] struct BasicLimit { public long PerProcess, PerJob; public uint LimitFlags; public UIntPtr MinWorking, MaxWorking; public uint Active; public UIntPtr Affinity; public uint Priority, Scheduling; }
    [StructLayout(LayoutKind.Sequential)] struct Io { public ulong A, B, C, D, E, F; }
    [StructLayout(LayoutKind.Sequential)] struct ExtendedLimit { public BasicLimit Basic; public Io Io; public UIntPtr ProcessMemory, JobMemory, PeakProcess, PeakJob; }
    [StructLayout(LayoutKind.Sequential)] struct Security { public int Length; public IntPtr Descriptor; [MarshalAs(UnmanagedType.Bool)] public bool Inherit; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct Startup { public int Size; public string? Reserved, Desktop, Title; public uint X, Y, Width, Height, CharsX, CharsY, Fill, Flags; public ushort Show, ReservedSize; public IntPtr ReservedBytes, Input, Output, Error; }
    [StructLayout(LayoutKind.Sequential)] struct StartupEx { public Startup Startup; public IntPtr Attributes; }
    [StructLayout(LayoutKind.Sequential)] struct Info { public IntPtr Process, Thread; public uint Id, ThreadId; }
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern SafeFileHandle CreateJobObject(IntPtr security, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimit info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern SafeFileHandle CreateFile(string path, uint access, uint share, ref Security security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool CreateProcess(string application, StringBuilder command, IntPtr processSecurity, IntPtr threadSecurity, bool inherit, uint flags, IntPtr environment, string directory, ref StartupEx startup, out Info info);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeProcess(SafeFileHandle process, out uint exit);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(SafeFileHandle process, uint milliseconds);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr process, uint exit);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] static extern void DeleteProcThreadAttributeList(IntPtr list);
}


