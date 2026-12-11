using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Mason.Code;

/// <summary>
/// Computer use on Windows (computer-use.md §3–§5): GDI capture of a monitor at physical pixels (per-monitor DPI aware),
/// SendInput, levels by what Windows records about an app (the registered browsers, windows that host a console), the
/// never list (Mason's own windows, apps with higher rights), hiding other apps, the Esc watch and the clipboard. UI
/// Automation runs in the Mason.WindowHost helper process, so a hang in another app's accessibility cannot freeze Mason.
/// </summary>
public sealed class CodeComputerWindows : ICodeComputerHost
{
    public static readonly CodeComputerWindows Shared = new();

    /// <summary>Windows Mason owns besides its own process (the CLI's console window); the app adds its strip.</summary>
    public static Func<IEnumerable<long>> OwnWindows { get; set; } = () => [];

    // ---- DPI: every call that reads or sets coordinates runs per-monitor aware, so pixels are physical --------------

    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    static readonly IntPtr PerMonitorV2 = new(-4);
    static T Physical<T>(Func<T> work)
    {
        var before = SetThreadDpiAwarenessContext(PerMonitorV2);
        try { return work(); }
        finally { if (before != IntPtr.Zero) SetThreadDpiAwarenessContext(before); }
    }

    // ---- displays and capture ------------------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device; }
    delegate bool MonitorProc(IntPtr monitor, IntPtr dc, ref Rect rect, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dest, int x, int y, int w, int h, IntPtr source, int sx, int sy, uint op);
    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfoHeader { public int Size, Width, Height; public short Planes, BitCount; public int Compression, SizeImage, XPels, YPels, Used, Important; }
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader info, uint usage, out IntPtr bits, IntPtr section, uint offset);

    public IReadOnlyList<CodeComputerDisplay> Displays() => Physical(() =>
    {
        var found = new List<CodeComputerDisplay>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr _, ref Rect _, IntPtr _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfoW(monitor, ref info))
            {
                var digits = new string(info.Device.Where(char.IsDigit).ToArray());
                int number = int.TryParse(digits, out var n) ? n : found.Count + 1;
                found.Add(new(number, info.Monitor.Left, info.Monitor.Top, info.Monitor.Right - info.Monitor.Left, info.Monitor.Bottom - info.Monitor.Top, (info.Flags & 1) != 0));
            }
            return true;
        }, IntPtr.Zero);
        // Numbered as Windows numbers them (\\.\DISPLAY1, 2…), then 1..n in that order for the model.
        return (IReadOnlyList<CodeComputerDisplay>)found.OrderBy(d => d.Number).Select((d, i) => d with { Number = i + 1 }).ToArray();
    });

    public int DefaultDisplay()
    {
        var displays = Displays();
        using var me = Process.GetCurrentProcess();
        var window = me.MainWindowHandle != IntPtr.Zero ? me.MainWindowHandle : GetConsoleWindow();
        if (window != IntPtr.Zero)
        {
            var here = Physical(() => { GetWindowRect(GetAncestor(window, 3), out var r); return r; });
            int cx = (here.Left + here.Right) / 2, cy = (here.Top + here.Bottom) / 2;
            if (displays.FirstOrDefault(d => cx >= d.Left && cx < d.Left + d.Width && cy >= d.Top && cy < d.Top + d.Height) is { } on) return on.Number;
        }
        return displays.FirstOrDefault(d => d.Primary)?.Number ?? 1;
    }

    public CodeComputerCapture Capture(CodeComputerDisplay display, Func<CodeComputerTarget, bool> shown) => Physical(() =>
    {
        int w = display.Width, h = display.Height;
        var screen = GetDC(IntPtr.Zero);
        var memory = CreateCompatibleDC(screen);
        var header = new BitmapInfoHeader { Size = Marshal.SizeOf<BitmapInfoHeader>(), Width = w, Height = -h, Planes = 1, BitCount = 32 };
        var bitmap = CreateDIBSection(screen, ref header, 0, out var bits, IntPtr.Zero, 0);
        try
        {
            if (bitmap == IntPtr.Zero) throw new InvalidOperationException("The screen could not be captured.");
            var old = SelectObject(memory, bitmap);
            bool copied = BitBlt(memory, 0, 0, w, h, screen, display.Left, display.Top, 0x00CC0020);
            SelectObject(memory, old);
            if (!copied) throw new InvalidOperationException("The screen could not be captured (the desktop may be locked).");
            var pixels = new byte[w * h * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            // §3: windows of apps that are not allowed are covered, bottom to top as they stack on screen.
            var windows = new List<(int, int, int, int, bool)>();
            foreach (var window in TopWindows().AsEnumerable().Reverse())
            {
                if (Shell(window) || IsOwn(window)) continue;
                var r = Bounds(window);
                if (r.Right <= display.Left || r.Left >= display.Left + w || r.Bottom <= display.Top || r.Top >= display.Top + h) continue;
                var target = Target(window);
                windows.Add((r.Left - display.Left, r.Top - display.Top, r.Right - r.Left, r.Bottom - r.Top, target != null && shown(target)));
            }
            CodeComputerImage.Cover(pixels, w, h, windows);
            return new CodeComputerCapture(display, pixels);
        }
        finally
        {
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            DeleteDC(memory); ReleaseDC(IntPtr.Zero, screen);
        }
    });

    // ---- windows and apps ----------------------------------------------------------------------------------------

    delegate bool WindowProc(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowProc proc, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, WindowProc proc, IntPtr data);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr window, StringBuilder name, int size);
    [DllImport("user32.dll")] static extern int GetWindowLongW(IntPtr window, int index);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("kernel32.dll")] static extern IntPtr GetConsoleWindow();
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Rect value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

    static string ClassOf(IntPtr window) { var name = new StringBuilder(256); GetClassNameW(window, name, name.Capacity); return name.ToString(); }

    /// <summary>The desktop and the taskbar: always shown, never counted as an app window.</summary>
    static bool Shell(IntPtr window) => ClassOf(window) is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";

    static bool Cloaked(IntPtr window) => DwmGetWindowAttribute(window, 14, out int cloaked, 4) == 0 && cloaked != 0;

    static Rect Bounds(IntPtr window)
    {
        if (DwmGetWindowAttribute(window, 9, out Rect frame, Marshal.SizeOf<Rect>()) == 0) return frame;
        GetWindowRect(window, out var r); return r;
    }

    /// <summary>Visible, uncloaked, unminimised top-level windows, top of the stack first.</summary>
    static List<IntPtr> TopWindows()
    {
        var list = new List<IntPtr>();
        EnumWindows((w, _) => { if (IsWindowVisible(w) && !IsIconic(w) && !Cloaked(w)) list.Add(w); return true; }, IntPtr.Zero);
        return list;
    }

    /// <summary>Windows a person would call an app's windows: no tool windows, no owned popups.</summary>
    static bool AppWindow(IntPtr window)
    {
        int ex = GetWindowLongW(window, -20);
        if ((ex & 0x80) != 0 && (ex & 0x40000) == 0) return false; // WS_EX_TOOLWINDOW without WS_EX_APPWINDOW
        return GetWindow(window, 4) == IntPtr.Zero || (ex & 0x40000) != 0;
    }

    bool IsOwn(IntPtr window)
    {
        GetWindowThreadProcessId(window, out var pid);
        if (pid == Environment.ProcessId) return true;
        var root = GetAncestor(window, 3);
        var console = GetConsoleWindow();
        if (console != IntPtr.Zero && (root == GetAncestor(console, 3) || root == GetWindow(console, 4) || window == console)) return true;
        return OwnWindows().Contains(window.ToInt64()) || OwnWindows().Contains(root.ToInt64());
    }

    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder name, ref int size);
    [DllImport("advapi32.dll")] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll")] static extern bool GetTokenInformation(IntPtr token, int kind, IntPtr info, int length, out int needed);
    [DllImport("advapi32.dll")] static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
    [DllImport("advapi32.dll")] static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

    static string? ImagePath(int pid)
    {
        var handle = OpenProcess(0x1000, false, pid);
        if (handle == IntPtr.Zero) return null;
        try { var name = new StringBuilder(1024); int size = name.Capacity; return QueryFullProcessImageNameW(handle, 0, name, ref size) ? name.ToString() : null; }
        finally { CloseHandle(handle); }
    }

    /// <summary>The process's integrity level (the RID of its label), or null when Windows won't say (a protected or higher one).</summary>
    static int? Integrity(int pid)
    {
        var process = OpenProcess(0x1000, false, pid);
        if (process == IntPtr.Zero) return null;
        try
        {
            if (!OpenProcessToken(process, 0x0008, out var token)) return null;
            try
            {
                GetTokenInformation(token, 25, IntPtr.Zero, 0, out int needed);
                var buffer = Marshal.AllocHGlobal(needed);
                try
                {
                    if (!GetTokenInformation(token, 25, buffer, needed, out _)) return null;
                    var sid = Marshal.ReadIntPtr(buffer);
                    int count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                    return Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }
    static readonly Lazy<int> MyIntegrity = new(() => Integrity(Environment.ProcessId) ?? 0x2000);

    /// <summary>§4.3: a window with higher rights than Mason (an elevated app, or one Windows won't let Mason read).</summary>
    public static bool Higher(int pid) => Integrity(pid) is not { } level || level > MyIntegrity.Value;

    /// <summary>The app a top-level window belongs to. A store app's frame (ApplicationFrameHost) stands for the app inside it.</summary>
    CodeComputerTarget? Target(IntPtr window)
    {
        window = GetAncestor(window, 2) is var root && root != IntPtr.Zero ? root : window;
        GetWindowThreadProcessId(window, out var pid);
        if (pid == 0) return null;
        bool own = IsOwn(window);
        var path = ImagePath(pid);
        if (path != null && Path.GetFileName(path).Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            int inner = 0;
            EnumChildWindows(window, (child, _) => { GetWindowThreadProcessId(child, out var p); if (p != pid && p != 0) { inner = p; return false; } return true; }, IntPtr.Zero);
            if (inner != 0 && ImagePath(inner) is { } innerPath) { pid = inner; path = innerPath; }
        }
        if (path == null) return new("pid:" + pid, "an app with higher rights", pid, window.ToInt64(), CodeComputerTier.Full, null, true, own);
        var tier = Tier(path, window, pid);
        return new(path.ToLowerInvariant(), Name(path), pid, window.ToInt64(), tier, Warning(path, tier), !own && Higher(pid), own);
    }

    static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The name Windows shows for a program: its file description, else its product name, else the file name.</summary>
    public static string Name(string path)
    {
        lock (Names) if (Names.TryGetValue(path, out var known)) return known;
        string name;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            name = info.FileDescription is { Length: > 0 } d && !d.Contains(".exe", StringComparison.OrdinalIgnoreCase) ? d.Trim() : info.ProductName is { Length: > 0 } p ? p.Trim() : Path.GetFileNameWithoutExtension(path);
        }
        catch (Exception e) when (e is FileNotFoundException or IOException or UnauthorizedAccessException) { name = Path.GetFileNameWithoutExtension(path); }
        lock (Names) Names[path] = name;
        return name;
    }

    // ---- levels by what Windows records (§4.2) -------------------------------------------------------------------

    static (DateTime At, HashSet<string> Paths)? browsers;
    /// <summary>The registered browsers: StartMenuInternet clients and the http/https handlers, as executable paths.</summary>
    public static HashSet<string> Browsers()
    {
        if (browsers is { } cached && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(1)) return cached.Paths;
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? command) { if (Executable(command) is { } exe) found.Add(exe); }
        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            foreach (var key in new[] { @"SOFTWARE\Clients\StartMenuInternet", @"SOFTWARE\WOW6432Node\Clients\StartMenuInternet" })
            {
                using var clients = hive.OpenSubKey(key);
                foreach (var client in clients?.GetSubKeyNames() ?? [])
                {
                    using var open = clients!.OpenSubKey(client + @"\shell\open\command");
                    Add(open?.GetValue("") as string);
                }
            }
        foreach (var scheme in new[] { "http", "https" })
        {
            using var choice = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\" + scheme + @"\UserChoice");
            if (choice?.GetValue("ProgId") is string progId)
            {
                using var command = Registry.ClassesRoot.OpenSubKey(progId + @"\shell\open\command");
                Add(command?.GetValue("") as string);
            }
        }
        browsers = (DateTime.UtcNow, found);
        return found;
    }

    /// <summary>The program a registered command line runs, as a full lower-case path.</summary>
    public static string? Executable(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        command = Environment.ExpandEnvironmentVariables(command.Trim());
        string path = command.StartsWith('"') ? command[1..Math.Max(1, command.IndexOf('"', 1))] : command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) is var end and > 0 ? command[..(end + 4)] : command.Split(' ')[0];
        try { return Path.GetFullPath(path).ToLowerInvariant(); } catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    static readonly Dictionary<int, (DateTime At, bool Hosts)> consoleHosts = [];
    /// <summary>Click only: a console window, or a program that hosts pseudo consoles (the console host is its child) —
    /// how Windows Terminal and the registered default terminal show a console. Code editors have no category on Windows.</summary>
    static bool HostsConsole(IntPtr window, int pid, string path)
    {
        if (ClassOf(window) is "ConsoleWindowClass" or "PseudoConsoleWindow") return true;
        lock (consoleHosts) if (consoleHosts.TryGetValue(pid, out var known) && DateTime.UtcNow - known.At < TimeSpan.FromSeconds(20)) return known.Hosts;
        bool hosts = false;
        var folder = Path.GetDirectoryName(path) ?? "";
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        foreach (var (child, parent) in Processes())
        {
            if (parent != pid) continue;
            var image = ImagePath(child);
            if (image == null) continue;
            var name = Path.GetFileName(image);
            if (name.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(image)!.Equals(system, StringComparison.OrdinalIgnoreCase)) { hosts = true; break; }
            // A terminal that ships its own console host beside itself.
            if (name.Equals("OpenConsole.exe", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(image)!.Equals(folder, StringComparison.OrdinalIgnoreCase)) { hosts = true; break; }
        }
        lock (consoleHosts) consoleHosts[pid] = (DateTime.UtcNow, hosts);
        return hosts;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ProcessEntry { public int Size, Usage, ProcessId; public IntPtr HeapId; public int ModuleId, Threads, ParentId, Priority, Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Exe; }
    [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint flags, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);
    static List<(int Pid, int Parent)> Processes()
    {
        var list = new List<(int, int)>();
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return list;
        try
        {
            var entry = new ProcessEntry { Size = Marshal.SizeOf<ProcessEntry>() };
            for (bool more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry)) list.Add((entry.ProcessId, entry.ParentId));
        }
        finally { CloseHandle(snapshot); }
        return list;
    }

    static CodeComputerTier Tier(string path, IntPtr window, int pid) =>
        Browsers().Contains(path) ? CodeComputerTier.ViewOnly : window != IntPtr.Zero && HostsConsole(window, pid, path) ? CodeComputerTier.ClickOnly : CodeComputerTier.Full;

    /// <summary>Claude's warnings: a terminal can run commands; the registered folder handler can change any file; the system
    /// settings app (Windows' ImmersiveControlPanel and Control Panel) can change settings.</summary>
    static string? Warning(string path, CodeComputerTier tier)
    {
        if (tier == CodeComputerTier.ClickOnly) return CodeComputerText.WarnCommands;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (path.StartsWith(Path.Combine(windows, "ImmersiveControlPanel") + "\\", StringComparison.OrdinalIgnoreCase) ||
            path.Equals(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "control.exe"), StringComparison.OrdinalIgnoreCase)) return CodeComputerText.WarnSettings;
        if (FolderHandler() is { } handler && path.Equals(handler, StringComparison.OrdinalIgnoreCase)) return CodeComputerText.WarnFiles;
        return null;
    }

    static string? folderHandler;
    static string? FolderHandler()
    {
        if (folderHandler != null) return folderHandler;
        foreach (var key in new[] { @"Folder\shell\open\command", @"Directory\shell\open\command", @"Folder\shell\explore\command" })
        {
            using var command = Registry.ClassesRoot.OpenSubKey(key);
            if (Executable(command?.GetValue("") as string) is { } exe && File.Exists(exe)) return folderHandler = exe;
        }
        return folderHandler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe").ToLowerInvariant();
    }

    public CodeComputerTarget? AppAt(int x, int y) => Physical(() => { var w = WindowFromPoint(new Point { X = x, Y = y }); return w == IntPtr.Zero ? null : Target(w); });
    public CodeComputerTarget? FocusedApp() => Physical(() => { var w = GetForegroundWindow(); return w == IntPtr.Zero ? null : Target(w); });

    public IReadOnlyList<CodeComputerTarget> RunningApps() => Physical(() =>
    {
        var seen = new Dictionary<string, CodeComputerTarget>(StringComparer.OrdinalIgnoreCase);
        var all = new List<IntPtr>();
        EnumWindows((w, _) => { if (IsWindowVisible(w) && !Cloaked(w) && AppWindow(w) && !Shell(w)) all.Add(w); return true; }, IntPtr.Zero);
        foreach (var w in all)
            if (Target(w) is { } t && !seen.ContainsKey(t.Id)) seen[t.Id] = t;
        return (IReadOnlyList<CodeComputerTarget>)seen.Values.ToArray();
    });

    public CodeComputerTarget Describe(CodeComputerApp app)
    {
        if (RunningApps().FirstOrDefault(a => a.Id.Equals(app.Id, StringComparison.OrdinalIgnoreCase)) is { } running) return running;
        var tier = Browsers().Contains(app.Id) ? CodeComputerTier.ViewOnly : CodeComputerTier.Full;
        return new(app.Id, app.Name, 0, 0, tier, Warning(app.Id, tier));
    }

    /// <summary>An installed app found by name: an App Paths registration (by file or file description) or a Start menu shortcut.</summary>
    public CodeComputerTarget? Installed(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return null;
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var paths = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
            foreach (var key in paths?.GetSubKeyNames() ?? [])
            {
                using var entry = paths!.OpenSubKey(key);
                if (Executable(entry?.GetValue("") as string) is not { } exe || !File.Exists(exe)) continue;
                if (Path.GetFileNameWithoutExtension(key).Equals(name, StringComparison.OrdinalIgnoreCase) || Name(exe).Equals(name, StringComparison.OrdinalIgnoreCase))
                    return InstalledAt(exe);
            }
        }
        foreach (var folder in new[] { Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), Environment.GetFolderPath(Environment.SpecialFolder.Programs) })
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var link in Directory.EnumerateFiles(folder, "*.lnk", SearchOption.AllDirectories))
                if (Path.GetFileNameWithoutExtension(link).Equals(name, StringComparison.OrdinalIgnoreCase) && ShortcutTarget(link) is { } exe && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(exe))
                    return InstalledAt(exe);
        }
        return null;
    }

    CodeComputerTarget InstalledAt(string exe)
    {
        var tier = Browsers().Contains(exe) ? CodeComputerTier.ViewOnly : CodeComputerTier.Full;
        return new(exe.ToLowerInvariant(), Name(exe), 0, 0, tier, Warning(exe, tier));
    }

    static string? ShortcutTarget(string link)
    {
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) return null;
            dynamic shell = Activator.CreateInstance(type)!;
            try { dynamic shortcut = shell.CreateShortcut(link); string target = shortcut.TargetPath; return target.Length > 0 ? Path.GetFullPath(target) : null; }
            finally { Marshal.FinalReleaseComObject(shell); }
        }
        catch (Exception e) when (e is COMException or ArgumentException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return null; }
    }

    /// <summary>Opens an installed app the user allowed and waits up to ten seconds for its window.</summary>
    public async Task<CodeComputerTarget?> Launch(CodeComputerTarget installed, CancellationToken ct)
    {
        var before = RunningApps().Select(a => a.ProcessId).ToHashSet();
        using (Process.Start(new ProcessStartInfo(installed.Id) { UseShellExecute = true })) { }
        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(250, ct);
            var now = RunningApps();
            if (now.FirstOrDefault(a => a.Id.Equals(installed.Id, StringComparison.OrdinalIgnoreCase)) is { } same) return same;
            if (now.FirstOrDefault(a => !before.Contains(a.ProcessId) && !a.Mason) is { } fresh) return fresh;
        }
        return null;
    }

    // ---- UI Automation, in the helper process --------------------------------------------------------------------

    static string HelperPath => Path.Combine(AppContext.BaseDirectory, "computer-use", "Mason.WindowHost.exe");

    static async Task<JsonElement> Helper(object request, CancellationToken ct)
    {
        if (!File.Exists(HelperPath)) throw new InvalidOperationException("Mason's accessibility helper is missing from this install.");
        var output = await CodeOwnedHelper.Run(HelperPath, [], JsonSerializer.Serialize(request), AppContext.BaseDirectory, ct, 15, 4_000_000);
        return JsonSerializer.Deserialize<JsonElement>(output);
    }

    static CodeComputerElement? Element(JsonElement e) => e.ValueKind != JsonValueKind.Object ? null :
        new(e.GetProperty("Name").GetString() ?? "", e.GetProperty("Role").GetString() ?? "", e.GetProperty("Password").GetBoolean());

    public async Task<CodeComputerElement?> ElementAt(int x, int y, CancellationToken ct)
    {
        try { return Element(await Helper(new { operation = "point", x, y }, ct)); }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException or JsonException) { return null; }
    }

    public async Task<CodeComputerElement?> FocusedElement(CancellationToken ct)
    {
        try { return Element(await Helper(new { operation = "focus" }, ct)); }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException or JsonException) { return null; }
    }

    long[] WindowsOf(CodeComputerTarget app) => Physical(() =>
    {
        var list = new List<long>();
        EnumWindows((w, _) => { GetWindowThreadProcessId(w, out var p); if (p == app.ProcessId && IsWindowVisible(w) && !Cloaked(w)) list.Add(w.ToInt64()); return true; }, IntPtr.Zero);
        if (app.Window != 0 && !list.Contains(app.Window)) list.Insert(0, app.Window);
        return list.ToArray();
    });

    public async Task<IReadOnlyList<CodeComputerControl>> Find(CodeComputerTarget app, string? query, CancellationToken ct)
    {
        var found = await Helper(new { operation = "find", windows = WindowsOf(app), query = query ?? "" }, ct);
        return found.EnumerateArray().Select(c => new CodeComputerControl(c.GetProperty("Id").GetString()!, c.GetProperty("Role").GetString() ?? "", c.GetProperty("Name").GetString() ?? "",
            c.GetProperty("Value").ValueKind == JsonValueKind.String ? c.GetProperty("Value").GetString() : null, c.GetProperty("Press").GetBoolean(), c.GetProperty("Set").GetBoolean(),
            c.GetProperty("X").ValueKind == JsonValueKind.Number ? c.GetProperty("X").GetInt32() : null, c.GetProperty("Y").ValueKind == JsonValueKind.Number ? c.GetProperty("Y").GetInt32() : null,
            c.GetProperty("Password").GetBoolean())).ToArray();
    }

    public async Task<string> Act(CodeComputerTarget app, CodeComputerControl control, string operation, string? value, CancellationToken ct)
    {
        var done = await Helper(new { operation = "act", windows = WindowsOf(app), id = control.Id, act = operation, value = value ?? "" }, ct);
        return done.TryGetProperty("Name", out var name) ? name.GetString() ?? control.Name : control.Name;
    }

    // ---- input, pointer, clipboard -------------------------------------------------------------------------------

    public CodeComputerInput.VirtualScreen Screen() => Physical(() => new CodeComputerInput.VirtualScreen(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79)));
    public bool Send(IReadOnlyList<CodeComputerInput.Segment> segments, CancellationToken ct) => Physical(() => CodeComputerInput.Send(segments, ct));
    public (int X, int Y) Cursor() => Physical(() => { GetCursorPos(out var p); return (p.X, p.Y); });

    [DllImport("user32.dll")] static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern bool EmptyClipboard();
    [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] static extern IntPtr SetClipboardData(uint format, IntPtr data);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr memory);

    static void Open()
    {
        for (int i = 0; i < 20; i++) { if (OpenClipboard(IntPtr.Zero)) return; Thread.Sleep(25); }
        throw new InvalidOperationException("The clipboard is busy. Try again.");
    }

    public string? ReadClipboard()
    {
        Open();
        try
        {
            var data = GetClipboardData(13);
            if (data == IntPtr.Zero) return null;
            var text = GlobalLock(data);
            try { return text == IntPtr.Zero ? null : Marshal.PtrToStringUni(text); }
            finally { GlobalUnlock(data); }
        }
        finally { CloseClipboard(); }
    }

    public void WriteClipboard(string text)
    {
        Open();
        try
        {
            EmptyClipboard();
            var bytes = (text.Length + 1) * 2;
            var memory = GlobalAlloc(0x0002, (UIntPtr)bytes);
            var target = GlobalLock(memory);
            Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
            Marshal.WriteInt16(target, text.Length * 2, 0);
            GlobalUnlock(memory);
            if (SetClipboardData(13, memory) == IntPtr.Zero) { GlobalFree(memory); throw new InvalidOperationException("The clipboard did not take the text."); }
        }
        finally { CloseClipboard(); }
    }

    // ---- hiding other apps (§3) ----------------------------------------------------------------------------------

    sealed class Hidden(List<(IntPtr Window, CodeComputerTarget App)> windows) : ICodeComputerHidden
    {
        public void Show(Func<CodeComputerTarget, bool> which)
        {
            lock (windows)
                foreach (var (window, app) in windows.Where(w => which(w.App)).ToArray())
                {
                    if (IsIconic(window)) ShowWindowAsync(window, 4);
                    windows.RemoveAll(w => w.Window == window);
                }
        }
        // Only windows Mason minimised and that are still minimised come back, without taking the focus.
        public void Dispose() => Show(_ => true);
    }

    public ICodeComputerHidden HideOthers(Func<CodeComputerTarget, bool> keep) => Physical(() =>
    {
        var hidden = new List<(IntPtr, CodeComputerTarget)>();
        foreach (var window in TopWindows())
        {
            if (Shell(window) || IsOwn(window) || !AppWindow(window)) continue;
            if (Target(window) is not { } app || app.Mason || keep(app)) continue;
            if (ShowWindowAsync(window, 7)) hidden.Add((window, app)); // SW_SHOWMINNOACTIVE
        }
        return (ICodeComputerHidden)new Hidden(hidden);
    });

    // ---- Esc to stop (§4.5): a low-level keyboard hook on its own thread; Mason's own injected Esc is ignored --------

    delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookExW(int kind, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] struct Msg { public IntPtr Window; public uint Message; public IntPtr WParam, LParam; public uint Time; public Point At; }
    [DllImport("user32.dll")] static extern int GetMessageW(out Msg msg, IntPtr window, uint min, uint max);
    [DllImport("user32.dll")] static extern bool PostThreadMessageW(uint thread, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string? name);

    /// <summary>Whether a low-level keyboard event is a real Esc press (not one Mason or another program injected).</summary>
    public static bool RealEscape(uint vk, uint flags, bool down) => down && vk == CodeComputerInput.VkEscape && (flags & 0x10) == 0;

    sealed class EscapeWatch : IDisposable
    {
        uint thread; readonly ManualResetEventSlim ready = new();
        public EscapeWatch(Action pressed)
        {
            var worker = new Thread(() =>
            {
                thread = GetCurrentThreadId();
                HookProc proc = (code, wParam, lParam) =>
                {
                    if (code >= 0)
                    {
                        uint vk = (uint)Marshal.ReadInt32(lParam), flags = (uint)Marshal.ReadInt32(lParam, 8);
                        if (RealEscape(vk, flags, wParam == 0x100 || wParam == 0x104)) ThreadPool.QueueUserWorkItem(_ => pressed());
                    }
                    return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
                };
                var hook = SetWindowsHookExW(13, proc, GetModuleHandleW(null), 0);
                ready.Set();
                try { while (GetMessageW(out _, IntPtr.Zero, 0, 0) > 0) { } }
                finally { if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook); GC.KeepAlive(proc); }
            }) { IsBackground = true, Name = "Mason Esc watch" };
            worker.Start();
            ready.Wait(2000);
        }
        public void Dispose() { if (thread != 0) PostThreadMessageW(thread, 0x0012, IntPtr.Zero, IntPtr.Zero); }
    }

    public IDisposable WatchEscape(Action pressed) => new EscapeWatch(pressed);
}
