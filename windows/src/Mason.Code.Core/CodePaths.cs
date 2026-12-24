using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mason.Code;

/// <summary>Path helpers that keep Mason's own data out of a project folder.</summary>
public static class CodePaths
{
    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or inside it, also through junctions and
    /// symbolic links (each path's existing part is resolved to its final physical path).</summary>
    public static bool Contains(string folder, string path)
    {
        static bool Within(string outer, string inner) =>
            inner.Equals(outer, StringComparison.OrdinalIgnoreCase) || inner.StartsWith(outer + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        var declaredFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)); var declaredPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Within(declaredFolder, declaredPath)) return true;
        return Within(Physical(folder), Physical(path));
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or inside it, as written. A drive's root counts too.</summary>
    internal static bool Within(string folder, string path) => path.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>A place in the project's .mason folder, for what Mason writes there on its own. A link that came with the project
    /// must not lead it to another place (docs/design/review-fixes.md §4). Throws IOException then.</summary>
    public static string InMason(string project, params string[] parts)
    {
        var place = Path.Combine([project, ".mason", .. parts]);
        return Within(Follow(project), Follow(place)) ? place : throw new IOException(Path.GetRelativePath(project, place).Replace('\\', '/') + " is a link that leads out of the project, so Mason doesn't use it.");
    }

    /// <summary>A path on another computer: \\server\share, or a drive letter that stands for one. Nothing is asked of it.</summary>
    internal static bool OnNetwork(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return !path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase);
        try { return Path.GetPathRoot(path) is { Length: > 0 } drive && new DriveInfo(drive).DriveType == DriveType.Network; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>Where a path leads once every link in it is followed. The links themselves are read, never what they lead to,
    /// so a link to another computer comes back as that computer's path without it hearing from Mason.</summary>
    internal static string Follow(string path)
    {
        path = Path.GetFullPath(path);
        for (int hops = 0; hops < 40; hops++)
        {
            string at = Path.GetPathRoot(path) ?? ""; string? led = null;
            var parts = path[at.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length && led == null; i++)
                if (Link(at = Path.Combine(at, parts[i])) is { } target) led = Path.GetFullPath(Path.Combine([target, .. parts[(i + 1)..]]));
            if (led == null) break;
            path = led;
            if (OnNetwork(path)) break;
        }
        return Path.TrimEndingDirectorySeparator(path);

        static string? Link(string at)
        {
            try
            {
                // Every bit is set for a path where nothing is.
                var kind = new FileInfo(at).Attributes;
                if ((int)kind == -1 || !kind.HasFlag(FileAttributes.ReparsePoint)) return null;
                return (kind.HasFlag(FileAttributes.Directory) ? new DirectoryInfo(at) : (FileSystemInfo)new FileInfo(at)).ResolveLinkTarget(returnFinalTarget: false)?.FullName;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>The final physical path of a path's nearest existing file or folder, with the rest of the path after it.</summary>
    internal static string Physical(string path)
    {
        path = Path.GetFullPath(path); var suffix = new Stack<string>(); var existing = path;
        while (!Path.Exists(existing))
        {
            suffix.Push(Path.GetFileName(existing)); existing = Path.GetDirectoryName(existing) ?? throw new DirectoryNotFoundException("Cannot resolve the path " + path + ".");
        }
        using (var directory = CreateFile(NativePath(existing), 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
        {
            if (directory.IsInvalid) throw new Win32Exception();
            var physical = new System.Text.StringBuilder(32768); uint length = GetFinalPathNameByHandle(directory, physical, (uint)physical.Capacity, 0);
            if (length == 0 || length >= physical.Capacity) throw new Win32Exception();
            path = physical.ToString();
            if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) path = @"\\" + path[8..];
            else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        }
        while (suffix.Count > 0) path = Path.Combine(path, suffix.Pop());
        return Path.TrimEndingDirectorySeparator(path);
    }

    /// <summary>Raw CreateFileW is limited to MAX_PATH unless the path carries the \\?\ prefix, while .NET file APIs accept
    /// long paths. Prefix full paths so both agree.</summary>
    internal static string NativePath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)) return path;
        path = Path.GetFullPath(path);
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, System.Text.StringBuilder path, uint length, uint flags);
}
