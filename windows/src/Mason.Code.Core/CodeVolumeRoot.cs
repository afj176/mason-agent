namespace Mason.Code;

/// <summary>
/// The exact root of the workspace's own drive, opened for volume metadata only.
/// Volume roots carry no ACE for app containers, so an LPAC child cannot open one at all,
/// and cmd's built-ins (del, dir, copy, move) stop with "Access is denied." when
/// GetVolumeInformation opens the drive root first. The host opens that one root with
/// SYNCHRONIZE | FILE_READ_ATTRIBUTES and hands over a handle with no more than that:
/// no listing, reading, writing or security rights, and no other drive.
/// </summary>
public static class CodeVolumeRoot
{
    public const uint Rights=0x100080; // SYNCHRONIZE | FILE_READ_ATTRIBUTES
    /// <summary>The native name of the workspace's drive root, such as \??\D:\, or null when it has no drive letter.</summary>
    public static string? NativeName(string workspace)
    {
        var root=Path.GetPathRoot(Path.GetFullPath(workspace));
        return root is {Length:3}&&char.IsAsciiLetter(root[0])&&root[1]==':'&&root[2]=='\\'?@"\??\"+root.ToUpperInvariant():null;
    }
    /// <summary>The rights to delegate, or null when the request is not exactly that root with metadata-only rights.</summary>
    public static uint? Access(string name,uint access,string? volumeRoot)
    {
        if(volumeRoot==null||!name.Equals(volumeRoot,StringComparison.OrdinalIgnoreCase))return null;
        return (access&~Rights)==0?access:null;
    }
}
