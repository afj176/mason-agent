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

    /// <summary>The final physical path of a path's nearest existing folder, with the rest of the path after it.</summary>
    static string Physical(string path)
    {
        path = Path.GetFullPath(path); var suffix = new Stack<string>(); var existing = path;
        while (!Directory.Exists(existing))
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
