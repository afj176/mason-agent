using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Mason.Code;

/// <summary>
/// Programs that walk a path from the drive root (git creating .git/HEAD, Node's realpath, Python's resolve) read the
/// attributes of every folder above the project. Mason grants that on the folders it can change (CodeSandboxProject),
/// but the folders above the user profile (C:\Users and C:\) belong to the system: an app container cannot read them,
/// and only an administrator can let it. The one-time setup adds one entry to each of those folders for Mason's folder
/// capability: read attributes, traverse, synchronize and list names, this folder only. It opens nothing below.
/// (Listing is needed because Windows resolves short-style names by listing the parent; an older setup without it still
/// lets commands walk paths and is offered again.)
/// The roots of the other fixed drives get the same entry: a project on D: is walked from D:\ just the same, and an app
/// container cannot read a second drive's root (Windows PowerShell 5.1's Remove-Item reads it before every delete).
/// Every sandboxed command carries the capability once the entries are there. The same setup lets Mason's programs
/// capability read the PATH program folders an app container cannot read and the user cannot change (Program Files
/// installs such as Node, C:\Python314, Chocolatey), so the user's own programs run in place (§1a). The folders' own ACLs are the record:
/// reading them needs no administrator rights.
/// </summary>
[SupportedOSPlatform("windows")]
public static class CodeSandboxFolders
{
    public const string Capability = "Mason.Sandbox.Folders.v1";
    /// <summary>What the first setup granted. Enough to walk a path; commands keep the capability on it.</summary>
    public const FileSystemRights WalkRights = FileSystemRights.ReadAttributes | FileSystemRights.Traverse | FileSystemRights.Synchronize;
    /// <summary>Walking plus listing names in that folder only. Windows resolves a short-style name (Users, Windows,
    /// AppData) by listing its parent, so GetLongPathName and where.exe fail below a folder that cannot be listed.</summary>
    public const FileSystemRights Rights = WalkRights | FileSystemRights.ListDirectory;
    static string? capabilitySid;
    static (DateTime At, bool Applied) cached;

    public static string CapabilitySid => capabilitySid ??= CodeSandboxNetwork.CapabilitySid(Capability);

    /// <summary>The folders above the user profile, nearest first (C:\Users, then C:\).</summary>
    public static IReadOnlyList<string> Folders(string? profile = null)
    {
        profile ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folders = new List<string>();
        if (string.IsNullOrEmpty(profile)) return folders;
        for (var parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile))); parent != null; parent = parent.Parent) folders.Add(parent.FullName);
        return folders;
    }

    /// <summary>The roots of the fixed drives other than the profile's (C:\ is already among Folders). A drive added later
    /// makes the setup outdated, so it is offered again.</summary>
    public static IReadOnlyList<string> DriveRoots()
    {
        var above = Folders();
        try
        {
            return DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.Fixed && drive.IsReady).Select(drive => drive.RootDirectory.FullName)
                .Where(root => !above.Contains(root, StringComparer.OrdinalIgnoreCase)).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }
    static IEnumerable<string> Targets() => Folders().Concat(DriveRoots());

    /// <summary>Whether a folder already lets the capability read its attributes (an explicit, this-folder entry).</summary>
    public static bool Granted(string folder, string? sid = null) => Granted(folder, Rights, sid);
    static bool Granted(string folder, FileSystemRights wanted, string? sid = null)
    {
        var capability = new SecurityIdentifier(sid ?? CapabilitySid);
        try
        {
            var rules = new DirectoryInfo(folder).GetAccessControl(AccessControlSections.Access).GetAccessRules(true, false, typeof(SecurityIdentifier));
            return rules.OfType<FileSystemAccessRule>().Any(rule => rule.AccessControlType == AccessControlType.Allow && rule.IdentityReference.Equals(capability) && (rule.FileSystemRights & wanted) == wanted);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { return false; }
    }

    /// <summary>The folders still missing an entry: those above the profile and the other drives' roots, then PATH program
    /// folders app containers cannot read (CodeSandboxPrograms). Empty when the setup is current; a newly installed
    /// toolchain or drive makes it outdated.</summary>
    public static IReadOnlyList<string> Missing() => Targets().Where(folder => !Granted(folder)).Concat(CodeSandboxPrograms.Unreadable()).ToArray();

    /// <summary>Checks only: carry the capability whether or not the entries are there (proves the token takes it).</summary>
    internal static bool ForceCapability;
    /// <summary>Whether the folders above the profile carry the entry, so commands may hold the capability (checked at
    /// most once a minute). The drive roots are not required for it: without theirs, only that drive's root stays unreadable.</summary>
    public static bool Applied
    {
        get
        {
            if (ForceCapability) return true;
            if (DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(1)) return cached.Applied;
            bool applied = Folders().Count > 0 && Folders().All(folder => Granted(folder, WalkRights));
            cached = (DateTime.UtcNow, applied);
            return applied;
        }
    }
    /// <summary>Whether the whole setup is current (the app and `mason sandbox-setup` offer it again when not).</summary>
    public static bool Current => Missing().Count == 0;
    public static void Forget() => cached = default;

    /// <summary>Administrator only: adds the entry where it is missing. Returns the folders changed.</summary>
    public static IReadOnlyList<string> Install()
    {
        var changed = new List<string>(); var capability = new SecurityIdentifier(CapabilitySid);
        foreach (var folder in CodeSandboxPrograms.Unreadable()) if (CodeSandboxPrograms.Grant(folder)) changed.Add(folder);
        foreach (var folder in Targets().Where(folder => !Granted(folder)))
        {
            var info = new DirectoryInfo(folder); var acl = info.GetAccessControl(AccessControlSections.Access);
            acl.AddAccessRule(new FileSystemAccessRule(capability, Rights, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
            // This folder only: nothing inherits, so nothing below is re-propagated.
            info.SetAccessControl(acl);
            changed.Add(folder);
        }
        Forget();
        return changed;
    }

    /// <summary>Administrator only: removes the entries the setup added.</summary>
    public static IReadOnlyList<string> Remove()
    {
        var changed = new List<string>(); var capability = new SecurityIdentifier(CapabilitySid);
        changed.AddRange(CodeSandboxPrograms.Revoke());
        foreach (var folder in Targets())
        {
            var info = new DirectoryInfo(folder); var acl = info.GetAccessControl(AccessControlSections.Access);
            if (acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().Any(rule => rule.IdentityReference.Equals(capability)))
            {
                acl.PurgeAccessRules(capability); info.SetAccessControl(acl); changed.Add(folder);
            }
        }
        Forget();
        return changed;
    }
}
