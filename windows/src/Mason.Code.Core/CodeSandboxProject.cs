using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Mason.Code;

/// <summary>
/// One stable sandbox identity per project (docs/design/sandbox.md §6, §9): an AppContainer profile named after the
/// project's file identity and a write-restricting SID derived from it. The project, its sandbox home and its allowed
/// folders are granted to that identity once; later commands only re-read a few ACLs. Grants stay on the project for
/// that identity alone, so a crash leaves nothing behind that another identity could use.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class CodeSandboxProject
{
    /// <summary>The settings root the session store uses (approval rules, allowed folders). Set by the store.</summary>
    public static string? SettingsRoot { get; set; }
    /// <summary>Mason's data folder. Commands may not read it (§4); sandbox homes live under it, each granted alone.</summary>
    public static string DataRoot => Path.GetDirectoryName(CodeSandboxTools.CacheRoot)!;
    /// <summary>Folders and files inside a project that run code or give instructions outside the sandbox later (§3).</summary>
    public static readonly string[] Protected = [".git\\hooks", ".git\\config", ".mason", ".claude", ".agents", ".vscode", ".idea", ".envrc"];
    public const FileSystemRights WriteRights = FileSystemRights.Modify | FileSystemRights.Synchronize;
    const FileSystemRights DenyWrite = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes |
        FileSystemRights.WriteAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
    const FileSystemRights DenyRead = FileSystemRights.ReadData | FileSystemRights.ReadExtendedAttributes | FileSystemRights.ExecuteFile;

    public string Root { get; }
    public string Key { get; }
    public string ProfileName { get; }
    public SecurityIdentifier WriteIdentity { get; }
    /// <summary>The project's persistent sandbox home, outside the project: HOME, LOCALAPPDATA, APPDATA and caches.</summary>
    public string Home { get; }
    public string Temp => Path.Combine(Home, "tmp");
    public string Profile => Path.Combine(Home, "home");
    public string Runs => Path.Combine(Home, "runs");

    static readonly ConcurrentDictionary<string, CodeSandboxProject> projects = new(StringComparer.Ordinal);
    static readonly object gate = new();
    readonly HashSet<string> checkedAncestors = new(StringComparer.OrdinalIgnoreCase);

    CodeSandboxProject(string root, string key)
    {
        Root = root; Key = key; ProfileName = "Mason.Code.P." + key;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("mason-sandbox-write-v1:" + key));
        WriteIdentity = new SecurityIdentifier($"S-1-5-21-{BitConverter.ToUInt32(hash, 0)}-{BitConverter.ToUInt32(hash, 4)}-{BitConverter.ToUInt32(hash, 8)}-{BitConverter.ToUInt32(hash, 12)}");
        Home = Path.Combine(DataRoot, "sandbox", key);
    }

    /// <summary>The project for a workspace, keyed by the folder's volume and file identity (a rename keeps it).</summary>
    public static CodeSandboxProject For(string root)
    {
        var identity = CodeSandbox.RuntimeWorkspaceIdentity(root);
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
        return projects.GetOrAdd(key + "|" + root.ToUpperInvariant(), _ => new CodeSandboxProject(root, key));
    }

    /// <summary>Folders this project's commands may write besides the project and its sandbox home (§1), that exist.</summary>
    public IReadOnlyList<string> WritableRoots() => CodeSandboxRoots.Folders(SettingsRoot, Root).Where(Directory.Exists).ToArray();
    /// <summary>Paths inside the project the project hides from commands (§4).</summary>
    public IReadOnlyList<string> HiddenPaths() => CodeSandboxRoots.Hidden(SettingsRoot, Root)
        .Select(p => Path.GetFullPath(Path.Combine(Root, p))).Where(p => Within(Root, p) && Path.Exists(p)).ToArray();

    /// <summary>Everything a command of this project may write: the project, its sandbox home and its allowed folders.</summary>
    public IReadOnlyList<string> WritableAreas() => [Root, Home, .. WritableRoots()];

    public static bool Within(string folder, string path)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)); path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Makes sure the project's grants are in place, granting only what is missing. The first time this walks the
    /// project once (hard links) and propagates one inheritable grant; afterwards it reads a few ACLs.
    /// </summary>
    internal void Ensure(SecurityIdentifier package, Action<string, FileSystemRights> metadata, CancellationToken cancellation)
    {
        Directory.CreateDirectory(Profile); Directory.CreateDirectory(Temp); Directory.CreateDirectory(Runs);
        CodeSandboxCleanup.Record(Key, Root);
        var areas = WritableAreas();
        // Ancestor metadata (read attributes and traverse, this folder only) takes the host lock itself.
        foreach (var area in areas)
        {
            bool known; lock (gate) known = checkedAncestors.Contains(area);
            if (known) continue;
            metadata(area, FileSystemRights.ReadAttributes | FileSystemRights.Traverse | FileSystemRights.Synchronize);
            lock (gate) checkedAncestors.Add(area);
        }
        lock (gate)
        {
            using var coordination = CodeHostCoordination.Acquire();
            foreach (var area in areas)
            {
                if (Granted(area, package)) continue;
                cancellation.ThrowIfCancellationRequested();
                // Hard links share one security descriptor: an inherited grant on a link here would reach the same file
                // under its other names. A file with a name outside every writable area is denied to this identity first.
                DenyOutsideHardLinks(area, areas, package, cancellation);
                Grant(area, package, WriteRights);
            }
            foreach (var relative in Protected)
            {
                var path = Path.Combine(Root, relative);
                if (Path.Exists(path) && !HasDeny(path, package, DenyWrite)) Deny(path, package, DenyWrite);
            }
            var git = Path.Combine(Root, ".git");
            // The repository folder itself may not be renamed or deleted, so its hooks and config cannot be swapped out.
            if (Directory.Exists(git) && !HasDeny(git, package, FileSystemRights.Delete)) Deny(git, package, FileSystemRights.Delete, inherit: false);
            foreach (var hidden in HiddenPaths()) if (!IsHidden(hidden, package)) Hide(hidden, package);
        }
    }

    /// <summary>The protected paths that exist now, to compare after the command (§3: creating them is denied too).</summary>
    public HashSet<string> ProtectedPresent() =>
        new(Protected.Append(".git").Where(r => Path.Exists(Path.Combine(Root, r))), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Removes protected paths a sandboxed command created. A new repository keeps its config, locked, and loses any hook
    /// that is not one of git's samples. Returns what was done, for the command's output, or null.
    /// </summary>
    public bool IsProtected(string path) => Protected.Any(p => Within(Path.Combine(Root, p), path));

    public string? UndoCreatedProtected(HashSet<string> before, SecurityIdentifier package, List<string>? removed = null)
    {
        var said = new List<string>();
        lock (gate)
        {
            using var coordination = CodeHostCoordination.Acquire();
            bool newRepository = !before.Contains(".git") && Directory.Exists(Path.Combine(Root, ".git"));
            foreach (var relative in Protected)
            {
                if (before.Contains(relative)) continue;
                var path = Path.Combine(Root, relative);
                if (!Path.Exists(path)) continue;
                var attributes = File.GetAttributes(path);
                if (newRepository && relative.StartsWith(".git\\", StringComparison.OrdinalIgnoreCase))
                {
                    if (relative == ".git\\hooks" && (attributes & FileAttributes.ReparsePoint) == 0)
                        foreach (var hook in Directory.EnumerateFileSystemEntries(path).Where(h => !h.EndsWith(".sample", StringComparison.OrdinalIgnoreCase)))
                        {
                            if ((File.GetAttributes(hook) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory) Directory.Delete(hook, true);
                            else File.Delete(hook);
                            said.Add("removed the hook " + Path.GetRelativePath(Root, hook)); removed?.Add(hook);
                        }
                    Deny(path, package, DenyWrite);
                    continue;
                }
                // Directory.Delete removes a link without following it.
                if ((attributes & FileAttributes.Directory) != 0) Directory.Delete(path, (attributes & FileAttributes.ReparsePoint) == 0);
                else File.Delete(path);
                said.Add("removed " + relative + ", which it created"); removed?.Add(path);
            }
            if (newRepository)
            {
                var git = Path.Combine(Root, ".git");
                if (!HasDeny(git, package, FileSystemRights.Delete)) Deny(git, package, FileSystemRights.Delete, inherit: false);
            }
        }
        return said.Count == 0 ? null : "[Sandbox: commands may not change " + string.Join(", ", Protected) + ". Mason " + string.Join("; ", said) + ".]";
    }

    /// <summary>Gives back the write grant to paths inside the writable areas that do not carry it (moved in with their
    /// own ACL). Hard links that reach outside stay denied. Returns how many were repaired.</summary>
    public int Repair(IEnumerable<string> paths, SecurityIdentifier package)
    {
        int repaired = 0; var areas = WritableAreas();
        // A hidden path has no grant on purpose: a refused write there is what the sandbox is for, never a moved-in file to
        // give the grant back to (that re-opened it to every later command).
        var hidden = CodeSandboxRoots.Hidden(SettingsRoot, Root).Select(p => Path.GetFullPath(Path.Combine(Root, p))).ToArray();
        lock (gate)
        {
            using var coordination = CodeHostCoordination.Acquire();
            foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!areas.Any(a => Within(a, path)) || Protected.Any(p => Within(Path.Combine(Root, p), path)) || hidden.Any(h => Within(h, path))) continue;
                var target = Path.Exists(path) ? path : Path.GetDirectoryName(path);
                // The parent of a path that is gone may be the folder above the project: only paths inside an area qualify.
                if (target == null || !areas.Any(a => Within(a, target)) || !Path.Exists(target) || Granted(target, package, explicitOnly: false)) continue;
                if (File.Exists(target) && Links(target) is { Length: > 1 } names && names.Any(n => !areas.Any(a => Within(a, n)))) continue;
                Grant(target, package, WriteRights); repaired++;
            }
        }
        return repaired;
    }

    /// <summary>Takes this identity's grants off a folder the user no longer allows.</summary>
    public static void Revoke(string folder, string root)
    {
        if (!Directory.Exists(folder)) return;
        var project = For(root);
        lock (gate)
        {
            using var coordination = CodeHostCoordination.Acquire();
            var info = new DirectoryInfo(folder); var acl = info.GetAccessControl(AccessControlSections.Access);
            CodeAcl.Purge(acl, project.WriteIdentity);
            var package = PackageSid(project.ProfileName);
            if (package != null) CodeAcl.Purge(acl, package);
            info.SetAccessControl(acl);
        }
    }

    internal static SecurityIdentifier? PackageSid(string profileName)
    {
        if (DeriveAppContainerSidFromAppContainerName(profileName, out var sid) < 0) return null;
        try { return new SecurityIdentifier(sid); } finally { FreeSid(sid); }
    }

    bool Granted(string path, SecurityIdentifier package, bool explicitOnly = true)
    {
        var rules = Rules(path, includeInherited: !explicitOnly);
        bool Has(SecurityIdentifier sid) => rules.Any(r => r.AccessControlType == AccessControlType.Allow && r.IdentityReference == sid &&
            (r.FileSystemRights & WriteRights) == WriteRights && (Directory.Exists(path) ? (r.InheritanceFlags & (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit)) == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) : true));
        return Has(package) && Has(WriteIdentity);
    }
    bool HasDeny(string path, SecurityIdentifier package, FileSystemRights rights)
    {
        var rules = Rules(path, includeInherited: false);
        bool Has(SecurityIdentifier sid) => rules.Any(r => r.AccessControlType == AccessControlType.Deny && r.IdentityReference == sid && (r.FileSystemRights & rights) == rights);
        return Has(package) && Has(WriteIdentity);
    }
    // §4 hidden paths. An app container reads by its own allow entries, and a deny entry for the container does not
    // stop a read (only writes, through the write identity, honour denies). So a hidden path stops inheriting and keeps
    // every entry but this project's: with no allow entry left, the sandbox cannot read or write it.
    static FileSystemSecurity Security(string path) => Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access) : new FileInfo(path).GetAccessControl(AccessControlSections.Access);
    static void Store(string path, FileSystemSecurity security)
    {
        if (security is DirectorySecurity folder) new DirectoryInfo(path).SetAccessControl(folder);
        else new FileInfo(path).SetAccessControl((FileSecurity)security);
    }
    /// <summary>ALL APPLICATION PACKAGES and ALL RESTRICTED APPLICATION PACKAGES: a plain AppContainer matches both, so a
    /// hidden path keeps neither, or an entry the project folder passed down (common on other drives) would re-open it.</summary>
    static readonly SecurityIdentifier[] AllPackages = [new("S-1-15-2-1"), new("S-1-15-2-2")];
    bool IsHidden(string path, SecurityIdentifier package) =>
        Security(path).AreAccessRulesProtected && !Rules(path, includeInherited: true).Any(r => r.AccessControlType == AccessControlType.Allow && (r.IdentityReference == package || r.IdentityReference == WriteIdentity || AllPackages.Contains(r.IdentityReference)));
    void Hide(string path, SecurityIdentifier package)
    {
        var security = Security(path); security.SetAccessRuleProtection(true, true); Store(path, security);
        security = Security(path); CodeAcl.Purge(security, package); CodeAcl.Purge(security, WriteIdentity);
        foreach (var everyPackage in AllPackages) CodeAcl.Purge(security, everyPackage);
        Store(path, security);
    }
    /// <summary>Gives a path the project no longer hides its inherited access back.</summary>
    public static void Unhide(string path, string root)
    {
        if (!Path.Exists(path)) return;
        lock (gate)
        {
            using var coordination = CodeHostCoordination.Acquire();
            var security = Security(path); if (!security.AreAccessRulesProtected) return;
            security.SetAccessRuleProtection(false, false); Store(path, security);
            security = Security(path); CodeAcl.DropExplicitCopies(security); Store(path, security);
        }
    }
    static FileSystemAccessRule[] Rules(string path, bool includeInherited)
    {
        FileSystemSecurity security = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access) : new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        return security.GetAccessRules(true, includeInherited, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
    }
    void Grant(string path, SecurityIdentifier package, FileSystemRights rights) => Change(path, package, rights, AccessControlType.Allow, inherit: true);
    void Deny(string path, SecurityIdentifier package, FileSystemRights rights, bool inherit = true) => Change(path, package, rights, AccessControlType.Deny, inherit);
    void Change(string path, SecurityIdentifier package, FileSystemRights rights, AccessControlType type, bool inherit)
    {
        if (Directory.Exists(path))
        {
            var info = new DirectoryInfo(path); var acl = info.GetAccessControl(AccessControlSections.Access);
            var flags = inherit ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
            CodeAcl.Add(acl,new FileSystemAccessRule(package, rights, flags, PropagationFlags.None, type));
            CodeAcl.Add(acl,new FileSystemAccessRule(WriteIdentity, rights, flags, PropagationFlags.None, type));
            info.SetAccessControl(acl);
        }
        else
        {
            var info = new FileInfo(path); var acl = info.GetAccessControl(AccessControlSections.Access);
            CodeAcl.Add(acl,new FileSystemAccessRule(package, rights, type));
            CodeAcl.Add(acl,new FileSystemAccessRule(WriteIdentity, rights, type));
            info.SetAccessControl(acl);
        }
    }

    void DenyOutsideHardLinks(string area, IReadOnlyList<string> areas, SecurityIdentifier package, CancellationToken cancellation)
    {
        if (!Directory.Exists(area)) return;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true, ReturnSpecialDirectories = false };
        foreach (var file in Directory.EnumerateFiles(area, "*", options))
        {
            cancellation.ThrowIfCancellationRequested();
            if (Links(file) is { Length: > 1 } names && names.Any(n => !areas.Any(a => Within(a, n))) && !HasDeny(file, package, DenyWrite))
                Deny(file, package, DenyWrite, inherit: false);
        }
    }

    /// <summary>Every name of a file with more than one hard link, or an empty array for an ordinary file.</summary>
    internal static string[] Links(string file)
    {
        using (var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.None))
        {
            if (!GetFileInformationByHandle(handle.DangerousGetHandle(), out var info) || info.Links <= 1) return [];
        }
        var volume = Path.GetPathRoot(Path.GetFullPath(file))!.TrimEnd('\\');
        var names = new List<string>(); uint length = 32768; var buffer = new StringBuilder((int)length);
        var find = FindFirstFileNameW(file, 0, ref length, buffer);
        if (find == new IntPtr(-1)) return ["?"]; // Unknown names count as outside.
        try
        {
            do { names.Add(volume + buffer.ToString()); length = 32768; buffer.Clear(); buffer.EnsureCapacity((int)length); }
            while (FindNextFileNameW(find, ref length, buffer));
        }
        finally { FindClose(find); }
        return names.ToArray();
    }

    [StructLayout(LayoutKind.Sequential)] struct FileInformation { public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written; public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandle(IntPtr file, out FileInformation information);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr FindFirstFileNameW(string file, uint flags, ref uint length, StringBuilder name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool FindNextFileNameW(IntPtr find, ref uint length, StringBuilder name);
    [DllImport("kernel32.dll")] static extern bool FindClose(IntPtr find);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)] static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);
    [DllImport("advapi32.dll")] static extern IntPtr FreeSid(IntPtr sid);
}

/// <summary>
/// A project's own sandbox choices, kept with its other approval rules (§1, §4, §5): folders commands may write
/// ("sandbox_write"), paths in the project they may not read ("sandbox_hide") and secret-looking environment variables
/// passed through anyway ("sandbox_env"). Listed and removed in Settings and with mason's /sandbox.
/// </summary>
public static class CodeSandboxRoots
{
    public const string WriteTool = "sandbox_write", HideTool = "sandbox_hide", EnvTool = "sandbox_env";

    static IEnumerable<string> Subjects(string? settingsRoot, string workspace, string tool) =>
        settingsRoot == null ? [] : CodeApprovalRules.Load(settingsRoot, workspace).Where(r => r.Tool == tool && r.Allow).Select(r => r.Subject).Distinct(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> Folders(string? settingsRoot, string workspace) => Subjects(settingsRoot, workspace, WriteTool).ToArray();
    public static IReadOnlyList<string> Hidden(string? settingsRoot, string workspace) => Subjects(settingsRoot, workspace, HideTool).ToArray();
    public static IReadOnlyList<string> PassedVariables(string? settingsRoot, string workspace) => Subjects(settingsRoot, workspace, EnvTool).ToArray();

    /// <summary>The folder to offer for a refused path: the nearest existing folder, never a drive root, the user's home,
    /// the Windows folder, Mason's data or anything that contains the project. Null when there is no sensible one.</summary>
    public static string? Suggest(string path, string workspace)
    {
        string? folder;
        try { folder = Path.GetFullPath(path); } catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        if (!Directory.Exists(folder)) folder = Path.GetDirectoryName(folder);
        while (folder != null && !Directory.Exists(folder)) folder = Path.GetDirectoryName(folder);
        return folder != null && Allowed(folder, workspace) == null ? Path.TrimEndingDirectorySeparator(folder) : null;
    }

    /// <summary>Why a folder may not be allowed, or null when it may.</summary>
    public static string? Allowed(string folder, string workspace)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        string[] never = [Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)];
        if (folder.StartsWith(@"\\", StringComparison.Ordinal)) return "Network folders cannot be allowed.";
        if (Path.GetPathRoot(folder) is { } root && folder.Equals(Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase)) return "A drive root cannot be allowed.";
        if (never.Any(n => n.Length > 0 && folder.Equals(Path.TrimEndingDirectorySeparator(n), StringComparison.OrdinalIgnoreCase))) return "That folder holds too much to allow as a whole.";
        if (CodeSandboxProject.Within(Environment.GetFolderPath(Environment.SpecialFolder.Windows), folder)) return "Windows folders cannot be allowed.";
        if (CodeSandboxProject.Within(folder, workspace)) return "A folder that contains the project cannot be allowed.";
        if (CodeSandboxProject.Within(CodeSandboxProject.DataRoot, folder) || CodeSandboxProject.Within(folder, CodeSandboxProject.DataRoot)) return "Mason's own data cannot be allowed.";
        if (CodeSandboxProject.Within(workspace, folder)) return "The project is already writable.";
        foreach (var secret in CodeSandboxSecrets.Folders()) if (CodeSandboxProject.Within(secret, folder) || CodeSandboxProject.Within(folder, secret)) return "Credential folders cannot be allowed.";
        return null;
    }

    public static void AllowFolder(string settingsRoot, string workspace, string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Allowed(folder, workspace) is { } why) throw new UnauthorizedAccessException(why);
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("That folder does not exist: " + folder);
        CodeApprovalRules.Add(settingsRoot, workspace, new(WriteTool, folder, true, DateTimeOffset.UtcNow));
    }
    public static void RemoveFolder(string settingsRoot, string workspace, string folder)
    {
        var rules = CodeApprovalRules.Load(settingsRoot, workspace);
        var removed = rules.Where(r => r.Tool == WriteTool && Path.TrimEndingDirectorySeparator(r.Subject).Equals(Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase)).ToArray();
        CodeApprovalRules.Save(settingsRoot, workspace, rules.Except(removed));
        if (OperatingSystem.IsWindows()) foreach (var rule in removed) CodeSandboxProject.Revoke(rule.Subject, workspace);
    }
    public static void Hide(string settingsRoot, string workspace, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(workspace, relative));
        if (!CodeSandboxProject.Within(workspace, full) || full.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Choose a path inside the project.");
        CodeApprovalRules.Add(settingsRoot, workspace, new(HideTool, Path.GetRelativePath(workspace, full), true, DateTimeOffset.UtcNow));
    }
    public static void PassVariable(string settingsRoot, string workspace, string name)
    {
        if (name.Length is 0 or > 200 || name.Contains('=') || name.Any(char.IsWhiteSpace)) throw new ArgumentException("Give one environment variable name.");
        CodeApprovalRules.Add(settingsRoot, workspace, new(EnvTool, name, true, DateTimeOffset.UtcNow));
    }
    public static void Forget(string settingsRoot, string workspace, string tool, string subject)
    {
        if (tool == WriteTool) { RemoveFolder(settingsRoot, workspace, subject); return; }
        if (tool == HideTool) CodeSandboxProject.Unhide(Path.GetFullPath(Path.Combine(workspace, subject)), workspace);
        CodeApprovalRules.Save(settingsRoot, workspace, CodeApprovalRules.Load(settingsRoot, workspace).Where(r => !(r.Tool == tool && r.Subject.Equals(subject, StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>/sandbox in mason: lists the project's sandbox choices and removes one.</summary>
    public static string Command(string rest, string settingsRoot, string workspace)
    {
        var words = rest.Trim();
        var verb = words.Split(' ', 2)[0].ToLowerInvariant(); var argument = words.Length > verb.Length ? words[verb.Length..].Trim().Trim('"') : "";
        try
        {
            switch (verb)
            {
                case "": break;
                case "allow": AllowFolder(settingsRoot, workspace, argument); break;
                case "remove": case "forget":
                    var match = CodeApprovalRules.Load(settingsRoot, workspace).FirstOrDefault(r => r.Tool is WriteTool or HideTool or EnvTool && r.Subject.Equals(argument, StringComparison.OrdinalIgnoreCase));
                    if (match == null) return "Nothing named " + argument + " is in this project's sandbox list.";
                    Forget(settingsRoot, workspace, match.Tool, match.Subject); break;
                case "hide": Hide(settingsRoot, workspace, argument); break;
                case "env": PassVariable(settingsRoot, workspace, argument); break;
                default:
                    return "/sandbox                 List what this project's commands may write, may not read, and which secret variables they get\n" +
                           "/sandbox allow <folder>  Let commands write a folder outside the project\n" +
                           "/sandbox hide <path>     Hide a path in the project from commands\n" +
                           "/sandbox env <NAME>      Pass a secret-looking environment variable to commands\n" +
                           "/sandbox remove <item>   Take a folder, path or variable off the list";
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or DirectoryNotFoundException or ArgumentException or IOException) { return e.Message; }
        return Describe(settingsRoot, workspace);
    }

    public static string Describe(string settingsRoot, string workspace)
    {
        var said = new StringBuilder("Commands in Auto may write the project, its sandbox home and the OS temp folder they are given.");
        var folders = Folders(settingsRoot, workspace); var hidden = Hidden(settingsRoot, workspace); var variables = PassedVariables(settingsRoot, workspace);
        said.Append(folders.Count == 0 ? "\nNo other folders are allowed." : "\nAlso allowed to write:\n  " + string.Join("\n  ", folders));
        if (hidden.Count > 0) said.Append("\nHidden from commands:\n  " + string.Join("\n  ", hidden));
        if (variables.Count > 0) said.Append("\nSecret variables passed through: " + string.Join(", ", variables));
        said.Append("\nCommands may never change " + string.Join(", ", CodeSandboxProject.Protected) + ".");
        return said.ToString();
    }
}

/// <summary>What commands may not read and which variables they never get (§4, §5).</summary>
public static class CodeSandboxSecrets
{
    static readonly HashSet<string> SecretWords = new(["KEY", "APIKEY", "SECRET", "TOKEN", "PASSWORD", "PASSWD", "PASS", "CREDENTIAL", "CREDENTIALS", "AUTH", "SESSION"], StringComparer.OrdinalIgnoreCase);
    static readonly string[] Sockets = ["SSH_AUTH_SOCK", "GPG_AGENT_INFO", "DBUS_SESSION_BUS_ADDRESS"];

    /// <summary>Whether a variable is kept from commands unless the project passes it through.</summary>
    public static bool Secret(string name) =>
        name.Split('_').Any(SecretWords.Contains) || Sockets.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>The user's environment minus secrets, plus the variables the project passes through.</summary>
    public static Dictionary<string, string> Environment(IEnumerable<string> passed)
    {
        var through = new HashSet<string>(passed, StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
            if (entry.Key is string name && entry.Value is string value && name.Length > 0 && !name.StartsWith('=') && (!Secret(name) || through.Contains(name))) values[name] = value;
        return values;
    }

    /// <summary>Whether a folder is, is inside or holds a credential folder.</summary>
    public static bool CredentialFolder(string folder) => Folders().Any(credential => CodeSandboxProject.Within(credential, folder) || CodeSandboxProject.Within(folder, credential));

    /// <summary>Credential folders in the home folder. On Windows the sandbox cannot read the home folder at all;
    /// these are also refused as writable roots.</summary>
    public static IEnumerable<string> Folders()
    {
        var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        var local = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
        var roaming = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData);
        foreach (var name in new[] { ".ssh", ".aws", ".azure", ".gnupg", ".docker", ".kube", ".config\\gh", ".git-credentials", ".netrc", "_netrc", ".npmrc", ".pypirc", ".nuget\\NuGet\\NuGet.Config", ".config\\gcloud" })
            yield return Path.Combine(home, name);
        foreach (var name in new[] { "Google\\Chrome\\User Data", "Microsoft\\Edge\\User Data", "BraveSoftware", "Microsoft\\Credentials", "Microsoft\\Vault" }) yield return Path.Combine(local, name);
        foreach (var name in new[] { "Mozilla\\Firefox\\Profiles", "Microsoft\\Credentials", "Microsoft\\Protect", "GitHub CLI", "NuGet\\NuGet.Config", "gcloud" }) yield return Path.Combine(roaming, name);
    }
}
