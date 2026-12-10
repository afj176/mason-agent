using System.Security.AccessControl;
using System.Security.Principal;
using Mason.Code;

/// <summary>Leftover grants of retired sandbox identities are taken off; nothing else is.</summary>
static class SandboxCleanupChecks
{
    public static void Run(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "cleanup-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(folder);
        var domain = CodeSandboxCleanup.MachineDomain();
        var me = WindowsIdentity.GetCurrent().User!;
        var meta = FileSystemRights.ReadAttributes | FileSystemRights.ExecuteFile | FileSystemRights.Synchronize;
        var retiredWrite = new SecurityIdentifier("S-1-5-21-1111111111-2222222222-3333333333-444444444");
        var liveWrite = CodeSandboxCleanup.WriteIdentity("0123456789abcdef");
        var goneContainer = new SecurityIdentifier("S-1-15-2-1-2-3-4-5-6-7");
        var otherRights = new SecurityIdentifier("S-1-5-21-1111111111-2222222222-3333333333-555555555");
        var known = new CodeSandboxCleanup.Identities([], [liveWrite.Value], []);
        var info = new DirectoryInfo(folder); var acl = info.GetAccessControl(AccessControlSections.Access);
        acl.AddAccessRule(new(retiredWrite, meta, AccessControlType.Allow));
        acl.AddAccessRule(new(liveWrite, meta, AccessControlType.Allow));
        acl.AddAccessRule(new(goneContainer, FileSystemRights.Modify | FileSystemRights.Synchronize, AccessControlType.Allow));
        acl.AddAccessRule(new(otherRights, FileSystemRights.FullControl, AccessControlType.Allow));
        info.SetAccessControl(acl);
        int removed = CodeSandboxCleanup.Clean(folder, known, domain);
        var left = info.GetAccessControl(AccessControlSections.Access).GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Select(r => r.IdentityReference.Value).ToHashSet();
        check(removed == 2 && !left.Contains(retiredWrite.Value) && !left.Contains(goneContainer.Value), "Grants of a retired write identity and an unregistered app container are taken off");
        check(left.Contains(liveWrite.Value), "A current project's write identity keeps its grant");
        check(left.Contains(otherRights.Value), "An entry with rights Mason never grants is left alone");
        check(!CodeSandboxCleanup.Retired(me, known, domain) && !CodeSandboxCleanup.Retired(new SecurityIdentifier(domain + "-99999"), known, domain), "This computer's accounts, even unknown ones, are never treated as retired");
        check(!CodeSandboxCleanup.Retired(new SecurityIdentifier("S-1-5-32-545"), known, domain), "Built-in groups are never treated as retired");
        check(Directory.Exists(folder) && CodeSandboxCleanup.Clean(folder, known, domain) == 0, "The folder stays, and a second pass changes nothing");
        Directory.Delete(folder);

        // On this computer, read only: how many entries on %TEMP% belong to retired identities.
        var survey = CodeSandboxCleanup.Survey();
        var temp = new DirectoryInfo(Path.GetTempPath()).GetAccessControl(AccessControlSections.Access).GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        int stale = temp.Count(r => r.AccessControlType == AccessControlType.Allow && CodeSandboxCleanup.Retired((SecurityIdentifier)r.IdentityReference, survey, domain));
        check(true, $"Survey: {survey.Live.Count} live and {survey.Retired.Count} retired identities ({survey.RetiredProfiles.Length} old per-command profiles); {stale} of {temp.Length} explicit entries on %TEMP% are retired");
    }
}
