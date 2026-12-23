using System.Runtime.InteropServices;

namespace Mason;

/// <summary>What the disk of a folder has left. The folder itself is asked, so a network folder (\\server\share) and a disk
/// without a letter answer too.</summary>
public static class DiskSpace
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetDiskFreeSpaceExW(string folder, out ulong mine, out ulong total, out ulong free);

    /// <summary>The bytes this person can still write in the folder, or in the nearest one above it that is there. Null when
    /// Windows can't say, and then nothing is held back.</summary>
    public static long? Free(string folder)
    {
        try
        {
            for (var at = Path.GetFullPath(folder); at != null; at = Path.GetDirectoryName(at))
                if (Directory.Exists(at)) return GetDiskFreeSpaceExW(Path.TrimEndingDirectorySeparator(at) + "\\", out var mine, out _, out _) ? (long)Math.Min(mine, long.MaxValue) : null;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { }
        return null;
    }
    /// <summary>The disk as people name it: "C:" or "\\server\share".</summary>
    public static string Name(string folder) => (Path.GetPathRoot(Path.GetFullPath(folder)) ?? "").TrimEnd('\\');
    /// <summary>True for a folder on another computer. One that is away takes its time to say so.</summary>
    public static bool Remote(string folder)
    {
        try { return Path.GetPathRoot(Path.GetFullPath(folder)) is { } root && (root.StartsWith(@"\\", StringComparison.Ordinal) ? !root.StartsWith(@"\\?\", StringComparison.Ordinal) && !root.StartsWith(@"\\.\", StringComparison.Ordinal) : new DriveInfo(root).DriveType == DriveType.Network); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { return false; }
    }
}
