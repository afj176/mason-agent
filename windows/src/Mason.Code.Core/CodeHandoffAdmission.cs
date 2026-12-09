using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Mason.Code;

/// <summary>
/// Admission of the Windows host for the Git Bash handoff. The handoff relies on the x64 native-call layout of ntdll,
/// kernel32 and KernelBase that every Windows 11 build from 24H2 (26100) on shares, so admission is: x64 Windows of at
/// least that build, and each of those modules the operating system's own copy (System32, owned by TrustedInstaller,
/// writable by nobody else). Their hashes are taken here, and every load of them in a command is checked against these
/// hashes (CodeRuntimeHandoff), so what runs is exactly what was admitted. Windows updates no longer need a new record.
/// </summary>
public static class CodeHandoffAdmission
{
    public const int Schema=2,MinimumWindowsBuild=26100;
    public const string MsysSha256="2a89b7c31b323c42e2fb37900af087aeb27417694e630a210bc75b0369410bc7";
    public static readonly string[] Modules=["ntdll.dll","kernel32.dll","KernelBase.dll"];
    const string TrustedInstaller="S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    const FileSystemRights WriteRights=FileSystemRights.WriteData|FileSystemRights.AppendData|FileSystemRights.WriteAttributes|FileSystemRights.WriteExtendedAttributes|
        FileSystemRights.Delete|FileSystemRights.ChangePermissions|FileSystemRights.TakeOwnership;
    // Generic write and generic all, as stored in an inheritable entry.
    const int GenericWrite=0x40000000,GenericAll=0x10000000;

    public static bool Matches(int schema,int build,Architecture host,Architecture os)
        =>schema==Schema&&build>=MinimumWindowsBuild&&host==Architecture.X64&&os==Architecture.X64;

    /// <summary>Why a module file is not the operating system's own protected copy, or null when it is.</summary>
    public static string? Untrusted(string path)
    {
        string system=Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.System));
        if(!string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)),system,StringComparison.OrdinalIgnoreCase))return Path.GetFileName(path)+" is not loaded from System32.";
        if(!File.Exists(path))return Path.GetFileName(path)+" is missing.";
        var security=new FileInfo(path).GetAccessControl(AccessControlSections.Owner|AccessControlSections.Access);
        if(security.GetOwner(typeof(SecurityIdentifier))?.Value!=TrustedInstaller)return Path.GetFileName(path)+" is not owned by Windows (TrustedInstaller).";
        foreach(FileSystemAccessRule rule in security.GetAccessRules(true,true,typeof(SecurityIdentifier)))
            if(rule.AccessControlType==AccessControlType.Allow&&rule.IdentityReference.Value!=TrustedInstaller&&((rule.FileSystemRights&WriteRights)!=0||((int)rule.FileSystemRights&(GenericWrite|GenericAll))!=0))
                return Path.GetFileName(path)+" can be changed by "+rule.IdentityReference.Value+", not only by Windows.";
        return null;
    }

    internal static IReadOnlyDictionary<string,CodeHandoffPlan.Image> VerifyHost()
    {
        if(!Matches(Schema,Environment.OSVersion.Version.Build,RuntimeInformation.ProcessArchitecture,RuntimeInformation.OSArchitecture))
            throw new PlatformNotSupportedException($"Git Bash in Auto needs x64 Windows 11 build {MinimumWindowsBuild} or later.");
        string system=Environment.GetFolderPath(Environment.SpecialFolder.System);
        var images=new Dictionary<string,CodeHandoffPlan.Image>(StringComparer.OrdinalIgnoreCase);
        foreach(var name in Modules)
        {
            string path=Path.Combine(system,name);
            if(Untrusted(path) is {} why)throw new PlatformNotSupportedException(why);
            using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            images.Add(path,new(path,Convert.ToHexStringLower(SHA256.HashData(stream))));
        }
        return images;
    }
}
