using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Mason.Code;

/// <summary>
/// Removes grants that sandbox identities no longer in use left on folders Mason touches (%TEMP%, the folders above a
/// project, Mason's data folder). Before one stable identity per project, every command had its own app container
/// ("Mason.Code.&lt;32 hex&gt;") and its own write identity; those were never all removed. Only explicit allow entries
/// with the rights Mason grants are taken off, only for identities that are retired (an old per-command profile, an
/// unregistered app container, or a write identity no current project derives and no account resolves to). Folders are
/// never deleted; retired per-command profiles are unregistered.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class CodeSandboxCleanup
{
    const string Mappings = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Mappings";
    static int ran;
    [GeneratedRegex("^Mason\\.Code\\.[0-9a-f]{32}$", RegexOptions.IgnoreCase)] private static partial Regex PerCommand();
    [GeneratedRegex("^Mason\\.Code\\.P\\.([0-9a-f]{16})$", RegexOptions.IgnoreCase)] private static partial Regex Stable();

    /// <summary>The rights Mason grants a sandbox identity on folders outside the project.</summary>
    static readonly FileSystemRights[] MasonRights =
    [
        FileSystemRights.ReadAttributes | FileSystemRights.ExecuteFile | FileSystemRights.Synchronize,
        FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize,
        FileSystemRights.Modify | FileSystemRights.Synchronize,
    ];

    public sealed record Identities(HashSet<string> Retired, HashSet<string> Live, string[] RetiredProfiles);

    /// <summary>Which sandbox identities are live and which are retired, from the registered app containers.</summary>
    public static Identities Survey(RegistryKey? user = null)
    {
        var retired = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var profiles = new List<string>();
        using var mappings = (user ?? Registry.CurrentUser).OpenSubKey(Mappings);
        foreach (var sid in mappings?.GetSubKeyNames() ?? [])
        {
            using var entry = mappings!.OpenSubKey(sid); var moniker = entry?.GetValue("Moniker") as string ?? "";
            if (PerCommand().IsMatch(moniker)) { retired.Add(sid); profiles.Add(moniker); }
            else if (Stable().Match(moniker) is { Success: true } stable)
            {
                var key = stable.Groups[1].Value.ToLowerInvariant();
                var set = ProjectLive(key, moniker) ? live : retired;
                set.Add(sid); set.Add(WriteIdentity(key).Value);
            }
            else live.Add(sid);
        }
        return new(retired, live, profiles.ToArray());
    }
    public const string ProjectsKey = @"Software\Mason\SandboxProjects";
    /// <summary>Records which folder a project identity belongs to (CodeSandboxProject.Ensure).</summary>
    public static void Record(string key, string root)
    {
        try { using var projects = Registry.CurrentUser.CreateSubKey(ProjectsKey); if (projects.GetValue(key) as string != root) projects.SetValue(key, root); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    /// <summary>A project identity is in use while its recorded folder exists and is still that project; with no
    /// record (made before records), while its app container storage was used in the last 14 days.</summary>
    static bool ProjectLive(string key, string moniker)
    {
        using var projects = Registry.CurrentUser.OpenSubKey(ProjectsKey);
        if (projects?.GetValue(key) is string root)
        {
            if (!Directory.Exists(root)) return false;
            try { return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(CodeSandbox.RuntimeWorkspaceIdentity(root))))[..16] == key; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
        }
        var storage = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", moniker);
        return !Directory.Exists(storage) || DateTime.UtcNow - Directory.GetLastWriteTimeUtc(storage) < TimeSpan.FromDays(14);
    }
    /// <summary>The write identity of a stable project key (as CodeSandboxProject derives it).</summary>
    public static SecurityIdentifier WriteIdentity(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("mason-sandbox-write-v1:" + key));
        return new SecurityIdentifier($"S-1-5-21-{BitConverter.ToUInt32(hash, 0)}-{BitConverter.ToUInt32(hash, 4)}-{BitConverter.ToUInt32(hash, 8)}-{BitConverter.ToUInt32(hash, 12)}");
    }

    /// <summary>Whether an entry's identity is a retired sandbox identity.</summary>
    public static bool Retired(SecurityIdentifier sid, Identities known, string machineDomain)
    {
        var value = sid.Value;
        if (known.Live.Contains(value)) return false;
        if (known.Retired.Contains(value)) return true;
        if (value.StartsWith("S-1-15-2-", StringComparison.Ordinal)) return true; // an app container no longer registered
        // Write identities have the shape of an account SID; one that is not this computer's or domain's, that no
        // current project derives, and that names no account is a retired per-command write identity.
        if (!value.StartsWith("S-1-5-21-", StringComparison.Ordinal) || value.StartsWith(machineDomain + "-", StringComparison.Ordinal) || value.Split('-').Length != 8) return false;
        return lookups.GetOrAdd(value, _ => { try { sid.Translate(typeof(NTAccount)); return false; } catch (IdentityNotMappedException) { return true; } catch (SystemException) { return false; } });
    }
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> lookups = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Takes retired identities' entries off one folder; returns how many.</summary>
    public static int Clean(string folder, Identities known, string machineDomain, bool coordinate = false)
    {
        if (!Directory.Exists(folder)) return 0;
        // Account lookups can be slow; classify first, then rewrite the ACL under the host lock (other commands wait
        // on that lock to start).
        var info = new DirectoryInfo(folder);
        foreach (var rule in info.GetAccessControl(AccessControlSections.Access).GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>())
            if (rule.AccessControlType == AccessControlType.Allow && MasonRights.Contains(rule.FileSystemRights)) Retired((SecurityIdentifier)rule.IdentityReference, known, machineDomain);
        using var coordination = coordinate ? CodeHostCoordination.Acquire() : null;
        var acl = info.GetAccessControl(AccessControlSections.Access);
        var stale = acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(r => r.AccessControlType == AccessControlType.Allow && r.InheritanceFlags == InheritanceFlags.None && MasonRights.Contains(r.FileSystemRights) && Retired((SecurityIdentifier)r.IdentityReference, known, machineDomain)).ToArray();
        if (stale.Length == 0) return 0;
        foreach (var rule in stale) acl.RemoveAccessRuleSpecific(rule);
        // This folder's own list only: SetAccessControl would re-propagate inheritance through everything below it
        // (all of %TEMP%), under the host lock. Inheritable entries are left alone for the same reason.
        CodeSandbox.SetDirectoryAclOnly(folder, acl);
        return stale.Length;
    }

    /// <summary>Once per process, in the background: cleans %TEMP%, Mason's data folder and the folders above the
    /// project, then unregisters retired per-command profiles not touched for a day (an older Mason may still be in
    /// the middle of one).</summary>
    public static void RunOnce(string project, string dataRoot)
    {
        if (Interlocked.Exchange(ref ran, 1) != 0 || Environment.GetEnvironmentVariable("MASON_SANDBOX_CLEANUP") == "0") return;
        _ = Task.Run(() =>
        {
            try
            {
                var known = Survey(); var domain = MachineDomain();
                var folders = new List<string> { Path.GetTempPath(), dataRoot };
                for (var parent = Path.GetDirectoryName(Path.GetFullPath(project)); parent != null && Path.GetDirectoryName(parent) != null; parent = Path.GetDirectoryName(parent)) folders.Add(parent);
                foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
                    try { Clean(folder, known, domain, coordinate: true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }
                var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
                foreach (var moniker in known.RetiredProfiles)
                {
                    var storage = Path.Combine(packages, moniker);
                    if (Directory.Exists(storage) && DateTime.UtcNow - Directory.GetLastWriteTimeUtc(storage) < TimeSpan.FromDays(1)) continue;
                    DeleteAppContainerProfile(moniker);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or SystemException) { }
        });
    }
    public static string MachineDomain() { var user = WindowsIdentity.GetCurrent().User!.Value; return user[..user.LastIndexOf('-')]; }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)] static extern int DeleteAppContainerProfile(string name);
}
