using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Mason.Code;

/// <summary>
/// docs/design/sandbox.md §1a: commands run the programs installed on the computer, from the user's PATH (git, dotnet,
/// python with its user-site packages, node, cargo, go). Folders under Program Files and Windows already let app
/// containers read and run them; programs the user installed into their own folders (Python under AppData, ~/.cargo/bin,
/// Scoop) do not. Each such folder gets one read-and-execute entry for Mason's programs capability, which every sandboxed
/// command carries: one entry per folder, not one per project, added the first time and then only checked. Nothing here
/// grants writing, and the folders that hold credentials or Mason's own data are never granted.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class CodeSandboxPrograms
{
    /// <summary>Mason's own data and the credential folders: never granted (CodeSandboxPrograms.Core.cs; the setup helper
    /// keeps only the PATH folders it finds).</summary>
    private static partial bool Excluded(string folder);
    static bool Within(string folder, string path)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)); path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public const string Capability = "Mason.Sandbox.Programs.v1";
    /// <summary>The synthetic SID every sandbox token restricts to for reading (CodeSandbox: a fully restricted token).
    /// Folders Mason lets commands read (these program folders, runtime snapshots, the user's .gitconfig) name it beside
    /// the programs capability: the capability passes the app-container check, this SID the restricted one.</summary>
    public static readonly string ReaderSid = Synthetic("Mason.Sandbox.Reader.v1");
    static string Synthetic(string name)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name));
        return $"S-1-5-21-{BitConverter.ToUInt32(hash, 0)}-{BitConverter.ToUInt32(hash, 4)}-{BitConverter.ToUInt32(hash, 8)}-{BitConverter.ToUInt32(hash, 12)}";
    }
    /// <summary>Everyone, Users, RESTRICTED: what the restricted check already accepts (the same groups as
    /// CodeSandbox.BroadReaders; this file is also compiled into the setup program, without it).</summary>
    static readonly string[] BroadReaders = ["S-1-1-0", "S-1-5-32-545", "S-1-5-12"];
    static void AddRead(DirectorySecurity acl)
    {
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(CapabilitySid), Read, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(ReaderSid), Read, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
    }
    const FileSystemRights Read = FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize;
    static string? capabilitySid;
    static readonly HashSet<string> checkedFolders = new(StringComparer.OrdinalIgnoreCase);
    static readonly object gate = new();

    public static string CapabilitySid => capabilitySid ??= CodeSandboxNetwork.CapabilitySid(Capability);

    /// <summary>The user's PATH folders that exist, in order, without Mason's own data folder.</summary>
    public static IReadOnlyList<string> SearchPath(string? path = null)
    {
        var folders = new List<string>();
        foreach (var entry in (path ?? Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string full;
            try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.ExpandEnvironmentVariables(entry.Trim('"')))); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (!Directory.Exists(full) || Excluded(full)) continue;
            if (!folders.Contains(full, StringComparer.OrdinalIgnoreCase)) folders.Add(full);
        }
        return folders;
    }

    /// <summary>
    /// The folders to make readable for a command: each PATH folder, the folder of the program itself, and for a
    /// bin, Scripts or cmd folder the install folder above it (Python's Lib, Git's mingw64). Drive roots, the user profile
    /// itself and anything holding credentials are left out.
    /// </summary>
    public static IReadOnlyList<string> Folders(string? executable, IEnumerable<string> searchPath, string? userBase = null)
    {
        var profile = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var result = new List<string>();
        void Add(string? folder)
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (Path.GetPathRoot(folder)!.TrimEnd('\\').Equals(folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
            if (folder.Equals(profile, StringComparison.OrdinalIgnoreCase) || Within(folder, profile) || Excluded(folder)) return;
            if (!result.Contains(folder, StringComparer.OrdinalIgnoreCase)) result.Add(folder);
        }
        foreach (var folder in executable == null ? searchPath : searchPath.Prepend(Path.GetDirectoryName(Path.GetFullPath(executable))!))
        {
            Add(folder);
            if (Path.GetFileName(folder) is var leaf && (leaf.Equals("bin", StringComparison.OrdinalIgnoreCase) || leaf.Equals("Scripts", StringComparison.OrdinalIgnoreCase) || leaf.Equals("cmd", StringComparison.OrdinalIgnoreCase)))
                Add(Path.GetDirectoryName(folder));
        }
        Add(userBase);
        return result;
    }

    /// <summary>Whether app containers can already read and run this folder (ALL RESTRICTED APPLICATION PACKAGES or the
    /// programs capability), so it needs nothing.</summary>
    public static bool Readable(string folder)
    {
        try
        {
            var rules = new DirectoryInfo(folder).GetAccessControl(AccessControlSections.Access).GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().ToArray();
            var capability = new SecurityIdentifier(CapabilitySid);
            // Windows' own folders (System32, Program Files) grant read in two entries: read-and-execute on the folder itself
            // and an inherit-only GENERIC_READ|GENERIC_EXECUTE for what is inside. Either form counts.
            const int GenericReadExecute = unchecked((int)0xA0000000);
            bool Allows(SecurityIdentifier sid) => rules.Any(r => r.AccessControlType == AccessControlType.Allow && r.IdentityReference.Equals(sid)
                    && ((r.FileSystemRights & Read) == Read || ((int)r.FileSystemRights & GenericReadExecute) == GenericReadExecute))
                && !rules.Any(r => r.AccessControlType == AccessControlType.Deny && r.IdentityReference.Equals(sid));
            // Both checks of the sandbox token: the app-container one and the restricted one.
            return (Allows(new SecurityIdentifier("S-1-15-2-2")) || Allows(capability))
                && (Allows(new SecurityIdentifier(ReaderSid)) || BroadReaders.Any(sid => Allows(new SecurityIdentifier(sid))));
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return true; }
    }

    /// <summary>Adds the read entry where a folder needs it and the user may change it. Returns the folders changed.</summary>
    public static IReadOnlyList<string> Ensure(IEnumerable<string> folders)
    {
        var changed = new List<string>(); var capability = new SecurityIdentifier(CapabilitySid);
        foreach (var folder in folders)
        {
            lock (gate) if (!checkedFolders.Add(folder)) continue;
            if (Readable(folder)) continue;
            try
            {
                var info = new DirectoryInfo(folder); var acl = info.GetAccessControl(AccessControlSections.Access);
                AddRead(acl);
                // Once per folder: Windows passes the inherited entry down the install once.
                info.SetAccessControl(acl);
                changed.Add(folder);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException or InvalidOperationException) { /* not the user's to change: left as it is */ }
        }
        return changed;
    }

    /// <summary>The PATH Windows gives new programs: the machine's, then the user's (the setup runs elevated, where its
    /// own environment may differ).</summary>
    public static string RegistryPath() => (Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) ?? "") + ";" + (Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? "");

    /// <summary>PATH program folders app containers cannot read yet.</summary>
    public static IReadOnlyList<string> Unreadable(string? path = null) => Folders(null, SearchPath(path ?? RegistryPath()), PythonUserBase()).Where(folder => !Readable(folder)).ToArray();

    /// <summary>Administrator (or owner) only: adds the read entry to one folder; false when it could not.</summary>
    public static bool Grant(string folder)
    {
        try
        {
            var info = new DirectoryInfo(folder); var acl = info.GetAccessControl(AccessControlSections.Access);
            AddRead(acl);
            info.SetAccessControl(acl); return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or InvalidOperationException) { return false; }
    }

    /// <summary>Administrator only: removes the setup's read entries from the PATH program folders.</summary>
    public static IReadOnlyList<string> Revoke(string? path = null)
    {
        var changed = new List<string>(); var capability = new SecurityIdentifier(CapabilitySid);
        foreach (var folder in Folders(null, SearchPath(path ?? RegistryPath()), PythonUserBase()))
        {
            try
            {
                var info = new DirectoryInfo(folder); var acl = info.GetAccessControl(AccessControlSections.Access);
                var reader = new SecurityIdentifier(ReaderSid);
                if (!acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().Any(r => r.IdentityReference.Equals(capability) || r.IdentityReference.Equals(reader))) continue;
                acl.PurgeAccessRules(capability); acl.PurgeAccessRules(reader); info.SetAccessControl(acl); changed.Add(folder);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException or InvalidOperationException) { }
        }
        return changed;
    }

    /// <summary>Python's real user base (%APPDATA%\Python), where `pip install --user` puts packages, if it exists.</summary>
    public static string? PythonUserBase()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Python");
        return Directory.Exists(folder) ? folder : null;
    }

    /// <summary>The user's own git settings (name, email, aliases), read-only, so commits carry their identity.</summary>
    public static string? GitConfig()
    {
        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gitconfig");
        return File.Exists(file) ? file : null;
    }

    /// <summary>Lets the capability read one file (the user's .gitconfig), this file only.</summary>
    public static void EnsureFile(string file)
    {
        lock (gate) if (!checkedFolders.Add(file)) return;
        try
        {
            var info = new FileInfo(file); var acl = info.GetAccessControl(AccessControlSections.Access); var capability = new SecurityIdentifier(CapabilitySid);
            var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().ToArray(); var reader = new SecurityIdentifier(ReaderSid);
            bool Has(SecurityIdentifier sid) => rules.Any(r => r.AccessControlType == AccessControlType.Allow && r.IdentityReference.Equals(sid) && (r.FileSystemRights & Read) == Read);
            if (Has(capability) && Has(reader)) return;
            acl.AddAccessRule(new FileSystemAccessRule(capability, Read, AccessControlType.Allow)); acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(ReaderSid), Read, AccessControlType.Allow)); info.SetAccessControl(acl);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { }
    }
}
