using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Mason.Code;

/// <summary>
/// Adds one access rule to a file or folder ACL, also when the ACL is not in canonical order. Folders made directly
/// under a drive root (D:\project) often carry the root's explicit entries mixed with inherited ones, and .NET refuses
/// to edit such an ACL; the entry is then placed where Windows itself would put it: denies first, allows after the
/// explicit denies.
/// </summary>
[SupportedOSPlatform("windows")]
static class CodeAcl
{
    public static void Add(FileSystemSecurity acl, FileSystemAccessRule rule)
    {
        if (acl.AreAccessRulesCanonical) { acl.AddAccessRule(rule); return; }
        var sid = rule.IdentityReference as SecurityIdentifier ?? (SecurityIdentifier)rule.IdentityReference.Translate(typeof(SecurityIdentifier));
        var raw = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0);
        var dacl = raw.DiscretionaryAcl ?? new RawAcl(GenericAcl.AclRevision, 1);
        var flags = AceFlags.None;
        if (rule.InheritanceFlags.HasFlag(InheritanceFlags.ContainerInherit)) flags |= AceFlags.ContainerInherit;
        if (rule.InheritanceFlags.HasFlag(InheritanceFlags.ObjectInherit)) flags |= AceFlags.ObjectInherit;
        if (rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)) flags |= AceFlags.InheritOnly;
        if (rule.PropagationFlags.HasFlag(PropagationFlags.NoPropagateInherit)) flags |= AceFlags.NoPropagateInherit;
        bool deny = rule.AccessControlType == AccessControlType.Deny;
        int index = 0;
        if (!deny) while (index < dacl.Count && dacl[index] is CommonAce { AceQualifier: AceQualifier.AccessDenied, IsInherited: false }) index++;
        dacl.InsertAce(index, new CommonAce(flags, deny ? AceQualifier.AccessDenied : AceQualifier.AccessAllowed, (int)rule.FileSystemRights, sid, false, null));
        raw.DiscretionaryAcl = dacl;
        var bytes = new byte[raw.BinaryLength]; raw.GetBinaryForm(bytes, 0);
        acl.SetSecurityDescriptorBinaryForm(bytes, AccessControlSections.Access);
    }

    /// <summary>Removes explicit entries that repeat an inherited one exactly: the copies a protected ACL kept.</summary>
    public static void DropExplicitCopies(FileSystemSecurity acl)
    {
        var raw = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0);
        if (raw.DiscretionaryAcl is not { } dacl) return;
        const AceFlags Shape = AceFlags.ContainerInherit | AceFlags.ObjectInherit | AceFlags.InheritOnly | AceFlags.NoPropagateInherit;
        var inherited = dacl.OfType<CommonAce>().Where(a => a.IsInherited).ToArray();
        for (int i = dacl.Count - 1; i >= 0; i--)
            if (dacl[i] is CommonAce { IsInherited: false } ace && inherited.Any(h => h.SecurityIdentifier == ace.SecurityIdentifier && h.AccessMask == ace.AccessMask && h.AceQualifier == ace.AceQualifier && (h.AceFlags & Shape) == (ace.AceFlags & Shape)))
                dacl.RemoveAce(i);
        var bytes = new byte[raw.BinaryLength]; raw.GetBinaryForm(bytes, 0);
        acl.SetSecurityDescriptorBinaryForm(bytes, AccessControlSections.Access);
    }

    /// <summary>Removes every explicit entry for an identity, canonical ACL or not.</summary>
    public static void Purge(FileSystemSecurity acl, SecurityIdentifier sid)
    {
        if (acl.AreAccessRulesCanonical) { acl.PurgeAccessRules(sid); return; }
        var raw = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0);
        if (raw.DiscretionaryAcl is not { } dacl) return;
        for (int i = dacl.Count - 1; i >= 0; i--) if (dacl[i] is CommonAce { IsInherited: false } ace && ace.SecurityIdentifier == sid) dacl.RemoveAce(i);
        var bytes = new byte[raw.BinaryLength]; raw.GetBinaryForm(bytes, 0);
        acl.SetSecurityDescriptorBinaryForm(bytes, AccessControlSections.Access);
    }
}
