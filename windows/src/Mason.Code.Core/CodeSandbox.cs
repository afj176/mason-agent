using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;

// The Windows engine: only the Windows app and CLI build it, and both run on Windows alone.
[assembly: SupportedOSPlatform("windows")]

namespace Mason.Code;

/// <summary>A per-project AppContainer identity under a fully restricted token: workspace-only writes, no deletes outside,
/// reads limited to what Windows grants its broad groups and what Mason grants its reader, an isolated environment and no
/// network capabilities.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class CodeSandbox : IDisposable
{
    public IntPtr Sid { get; private set; }
    public IntPtr WriteSid { get; private set; }
    public IntPtr RestrictedToken { get; private set; }
    public IntPtr Capabilities { get; private set; }
    public string DesktopName { get; private set; } = "";
    internal IntPtr ObjectDirectory { get; private set; }
    internal string ObjectDirectoryName { get; private set; }="";
    internal string DefaultAclDiagnostic { get; private set; }="";
    IntPtr privateDesktop, windowStation;
    static readonly object desktopAclLock = new();
    static readonly object fileAclLock = new();
    public uint CapabilityCount => (uint)capabilitySids.Count;
    readonly List<IntPtr> capabilitySids=[];readonly List<IntPtr> extraCapabilities=[];
    /// <summary>Adds a capability (§7 network, Local servers) before the command starts.</summary>
    internal void AddCapability(string sid)
    {
        var identity=new SecurityIdentifier(sid);var bytes=new byte[identity.BinaryLength];identity.GetBinaryForm(bytes,0);
        var memory=Marshal.AllocHGlobal(bytes.Length);Marshal.Copy(bytes,0,memory,bytes.Length);extraCapabilities.Add(memory);capabilitySids.Add(memory);WriteCapabilities();
    }
    void WriteCapabilities()
    {
        if(Capabilities!=IntPtr.Zero)Marshal.FreeHGlobal(Capabilities);
        Capabilities=Marshal.AllocHGlobal(Marshal.SizeOf<SidAttributes>()*Math.Max(1,capabilitySids.Count));
        for(int i=0;i<capabilitySids.Count;i++)Marshal.StructureToPtr(new SidAttributes { Sid=capabilitySids[i], Attributes=4 },Capabilities+i*Marshal.SizeOf<SidAttributes>(),false);
    }
    IntPtr registryReadSid,loggingSid,loggingGroupSid;
    /// <summary>Everyone, Users, Authenticated Users, Interactive and RESTRICTED: the groups Windows grants read on its own
    /// folders, Program Files and HKCU. A folder that grants one of these delete as well as app containers full control
    /// still passes both checks; the broker's refusal (CodeRuntimeRefusals) stays as the second layer for that.</summary>
    /// <summary>The broad groups a fully restricted token keeps for reading Windows (System32, .NET, Program Files grant
    /// Users read). Not Authenticated Users or Interactive: a second drive grants Authenticated Users Modify by default, and a
    /// restricting SID matches write grants as well, so with it a folder that also grants app containers became writable.</summary>
    internal static readonly string[] BroadReaders=["S-1-1-0","S-1-5-32-545","S-1-5-12"];
    readonly List<IntPtr> restrictingSids=[],ownedRestrictingSids=[];
    /// <summary>Whether this command's token is fully restricted (Windows PowerShell 5.1) rather than write-restricted.</summary>
    internal bool FullyRestricted { get; private set; }
    public string Root { get; }
    public string Scratch { get; }
    public string Executable { get; }
    internal CodeHandoffPlan? Handoff {get;}
    readonly string[] runtimeRoots,runtimePath;
    readonly SecurityIdentifier identity;
    readonly SecurityIdentifier writeIdentity;
    readonly string profileName;
    readonly CodeSandboxProject project;
    readonly HashSet<string> protectedBefore;
    static readonly HashSet<string> validatedRuntimes = new(StringComparer.OrdinalIgnoreCase);
    [System.Diagnostics.Conditional("MASON_HANDOFF_QA")]
    void TraceSetup(string stage){if(Environment.GetEnvironmentVariable("MASON_SETUP_TRACE")=="1")Console.Error.WriteLine("QA_SETUP "+Environment.TickCount64+" "+profileName+" "+stage);}
    public CodeSandbox(string workspace, string executable, CancellationToken cancellation)
    {
        TraceSetup("constructor begin");
        Root = new CodeWorkspace(workspace).Root;
        if (Root.StartsWith(@"\\",StringComparison.Ordinal) || Root.Equals(Path.GetPathRoot(Root), StringComparison.OrdinalIgnoreCase) || Root.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase) || Root.Equals(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Auto requires a project folder, not a drive, user-profile or Windows root.");
        if(ContainsHost(Root,AppContext.BaseDirectory))throw new UnauthorizedAccessException("Auto workspace cannot contain the running harness binaries. Choose a project outside the application folder.");
        if(ContainsHost(Root,CodeHostCoordination.Root))throw new UnauthorizedAccessException("Auto workspace cannot contain trusted host coordination files. Choose a project outside that directory.");
        // Links in the project are allowed (§6): inherited grants do not follow junctions or symbolic links, and the
        // access check happens where a link leads. Hard links are handled once, when the project is first granted.
        project=CodeSandboxProject.For(Root);profileName=project.ProfileName;
        var tools=CodeSandboxTools.Prepare(executable,Root,cancellation);Executable=tools.Executable;runtimeRoots=tools.Roots;runtimePath=tools.SearchPath;Handoff=tools.Handoff;
        TraceSetup("runtime prepared");
        // Per-command files (output log, runtime adapters) live in the project's sandbox home, not in the project.
        Scratch = Path.Combine(project.Runs, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Scratch);
        cancellation.ThrowIfCancellationRequested();
        // One AppContainer profile per project, created the first time and reused (§6).
        int hr = CreateAppContainerProfile(profileName, "Mason Agent project sandbox", "Coding command sandbox for one project", IntPtr.Zero, 0, out var sid);
        if(hr==unchecked((int)0x800700B7))hr=DeriveAppContainerSidFromAppContainerName(profileName,out sid);
        if(hr<0)throw new InvalidOperationException("Windows could not establish the Auto sandbox. No unrestricted fallback was run.",Marshal.GetExceptionForHR(hr)); Sid = sid; identity = new SecurityIdentifier(sid);
        writeIdentity=project.WriteIdentity;
        protectedBefore=project.ProtectedPresent();
        WriteSid=Marshal.AllocHGlobal(writeIdentity.BinaryLength);var sidBytes=new byte[writeIdentity.BinaryLength];writeIdentity.GetBinaryForm(sidBytes,0);Marshal.Copy(sidBytes,0,WriteSid,sidBytes.Length);
        try
        {
            bool powerShell=Path.GetFileName(executable).Equals("pwsh.exe",StringComparison.OrdinalIgnoreCase)||Path.GetFullPath(executable).Equals(CodeSandboxTools.WindowsPowerShell,StringComparison.OrdinalIgnoreCase);
            if(powerShell&&!CodePowerShellLogging.AutoAllowed)throw new UnauthorizedAccessException(CodePowerShellLogging.SetupNeeded);
            // With the logging setup, PowerShell gets the capability that lets it write its own logs.
            if(powerShell&&CodePowerShellLogging.Provisioned)
            {
                var loggingIdentity=new SecurityIdentifier(CodePowerShellLogging.CapabilitySid());var loggingBytes=new byte[loggingIdentity.BinaryLength];loggingIdentity.GetBinaryForm(loggingBytes,0);
                loggingSid=Marshal.AllocHGlobal(loggingBytes.Length);Marshal.Copy(loggingBytes,0,loggingSid,loggingBytes.Length);
                var loggingGroup=new SecurityIdentifier(CodePowerShellLogging.CapabilityGroupSid());var groupBytes=new byte[loggingGroup.BinaryLength];loggingGroup.GetBinaryForm(groupBytes,0);
                loggingGroupSid=Marshal.AllocHGlobal(groupBytes.Length);Marshal.Copy(groupBytes,0,loggingGroupSid,groupBytes.Length);
            }
            if(!DeriveCapabilitySidsFromName("registryRead",out var groups,out uint groupCount,out var capabilities,out uint capabilityCount))throw new Win32Exception();
            try
            {
                for(int i=0;i<groupCount;i++)LocalFree(Marshal.ReadIntPtr(groups,i*IntPtr.Size));
                if(capabilityCount!=1)throw new InvalidOperationException("Windows returned an unexpected registry-read capability.");
                registryReadSid=Marshal.ReadIntPtr(capabilities);
                capabilitySids.Add(registryReadSid);if(loggingSid!=IntPtr.Zero)capabilitySids.Add(loggingSid);
                WriteCapabilities();
            }
            finally { LocalFree(groups);LocalFree(capabilities); }
            if(!OpenProcessToken(GetCurrentProcess(),0x008b,out var currentToken))throw new Win32Exception();

            // Every command: a write-restricted token, so a write also needs the project's write SID (docs/design/sandbox.md
            // §6); deletes outside the writable areas are refused by the runtime broker. Windows PowerShell 5.1: a fully
            // restricted token, which its .NET runtime needs to start; the kernel then refuses its outside deletes as well.
            // A fully restricted token is not used for every command: its broad SIDs match write grants too, so it is only as
            // tight as those groups' write grants (BroadReaders). The write SID stays first in either token: the runtime
            // compatibility layer takes the first restricting SID as it (CodeCompat.c).
            FullyRestricted=Path.GetFullPath(executable).Equals(CodeSandboxTools.WindowsPowerShell,StringComparison.OrdinalIgnoreCase);
            restrictingSids.Add(WriteSid);
            if(FullyRestricted)foreach(var value in BroadReaders.Append(CodeSandboxPrograms.ReaderSid)){var id=new SecurityIdentifier(value);var b=new byte[id.BinaryLength];id.GetBinaryForm(b,0);var m=Marshal.AllocHGlobal(b.Length);Marshal.Copy(b,0,m,b.Length);ownedRestrictingSids.Add(m);restrictingSids.Add(m);}
            if(loggingGroupSid!=IntPtr.Zero)restrictingSids.Add(loggingGroupSid);
            // sandbox.md §7: the filtering engine's check of the firewall rules' user condition is a write-class check (its
            // match right is in FWPM_GENERIC_WRITE), so a write-restricted token passes it only when a restricting SID is
            // granted too. Capability SIDs cannot be restricting SIDs, so each Mason network capability's group SID is, and the
            // rules grant it next to the capability. Nothing grants these group SIDs any file or object rights, so writes stay
            // exactly as tight; without the capability in the app container's own list the socket is still refused.
            if(CodeSandboxNetwork.Ready)foreach(var name in new[]{CodeSandboxNetwork.NetworkCapability,CodeSandboxNetwork.LocalServersCapability})
            {var id=new SecurityIdentifier(CodeSandboxNetwork.CapabilityGroupSid(name));var bytes=new byte[id.BinaryLength];id.GetBinaryForm(bytes,0);var m=Marshal.AllocHGlobal(bytes.Length);Marshal.Copy(bytes,0,m,bytes.Length);ownedRestrictingSids.Add(m);restrictingSids.Add(m);}
            uint restrictionCount=(uint)restrictingSids.Count;
            var restriction=Marshal.AllocHGlobal(Marshal.SizeOf<SidAttributes>()*(int)restrictionCount);
            try
            {
                for(int i=0;i<restrictingSids.Count;i++)Marshal.StructureToPtr(new SidAttributes { Sid=restrictingSids[i],Attributes=0 },restriction+i*Marshal.SizeOf<SidAttributes>(),false);
                if(!CreateRestrictedToken(currentToken,FullyRestricted?1u:9u,0,IntPtr.Zero,0,IntPtr.Zero,restrictionCount,restriction,out var restricted))throw new Win32Exception();
                RestrictedToken=restricted;
                GetTokenInformationBuffer(restricted,6,IntPtr.Zero,0,out int daclSize);var defaultDacl=Marshal.AllocHGlobal(daclSize);
                try
                {
                    if(!GetTokenInformationBuffer(restricted,6,defaultDacl,daclSize,out _))throw new Win32Exception();
                    var oldAcl=Marshal.ReadIntPtr(defaultDacl);var oldBytes=new byte[(ushort)Marshal.ReadInt16(oldAcl,2)];Marshal.Copy(oldAcl,oldBytes,0,oldBytes.Length);
                    var newAcl=new RawAcl(oldBytes,0);newAcl.InsertAce(newAcl.Count,new CommonAce(AceFlags.None,AceQualifier.AccessAllowed,0x10000000,identity,false,null));newAcl.InsertAce(newAcl.Count,new CommonAce(AceFlags.None,AceQualifier.AccessAllowed,0x10000000,writeIdentity,false,null));
                    var aclBytes=new byte[newAcl.BinaryLength];newAcl.GetBinaryForm(aclBytes,0);var aclMemory=Marshal.AllocHGlobal(aclBytes.Length);var daclPointer=Marshal.AllocHGlobal(IntPtr.Size);
                    try { Marshal.Copy(aclBytes,0,aclMemory,aclBytes.Length);Marshal.WriteIntPtr(daclPointer,aclMemory);if(!SetTokenInformation(restricted,6,daclPointer,IntPtr.Size))throw new Win32Exception(); }
                    finally { Marshal.FreeHGlobal(daclPointer);Marshal.FreeHGlobal(aclMemory); }
                }
                finally { Marshal.FreeHGlobal(defaultDacl); }
            }
            finally { Marshal.FreeHGlobal(restriction);CloseHandle(currentToken); }
            Marshal.ThrowExceptionForHR(GetAppContainerFolderPath(identity.Value, out var profilePath));
            try
            {
                var folder = new DirectoryInfo(Marshal.PtrToStringUni(profilePath)!);
                var acl = folder.GetAccessControl(AccessControlSections.Access);
                // Windows needs a registered profile, but agent file writes there are prohibited.
                var denied=FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
                if(!acl.GetAccessRules(true,false,typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(r=>r.AccessControlType==AccessControlType.Deny&&r.IdentityReference==identity&&(r.FileSystemRights&denied)==denied))
                {
                    CodeAcl.Add(acl,new FileSystemAccessRule(identity, denied, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny));
                    folder.SetAccessControl(acl);
                }
            }
            finally { Marshal.FreeCoTaskMem(profilePath); }
            // Resolve only our private desktop; do not grant station clipboard/screen/desktop-creation rights.
            windowStation=GetProcessWindowStation();
            lock(desktopAclLock)UpdateObjectGrant(windowStation,remove:false);
            var descriptor=new RawSecurityDescriptor($"D:(A;;GA;;;{WindowsIdentity.GetCurrent().User!.Value})(A;;GA;;;{identity.Value})(A;;GA;;;{writeIdentity.Value})S:(ML;;NW;;;LW)");
            var descriptorBytes=new byte[descriptor.BinaryLength];descriptor.GetBinaryForm(descriptorBytes,0);
            var descriptorMemory=Marshal.AllocHGlobal(descriptorBytes.Length);
            try
            {
                Marshal.Copy(descriptorBytes,0,descriptorMemory,descriptorBytes.Length);
                var security=new ObjectSecurity { Length=Marshal.SizeOf<ObjectSecurity>(),Descriptor=descriptorMemory };
                var name="Mason_"+Guid.NewGuid().ToString("N");
                privateDesktop=CreateDesktop(name,IntPtr.Zero,IntPtr.Zero,0,0x000f01ff,ref security);
                if(privateDesktop==IntPtr.Zero)throw new Win32Exception();
                var stationName=new System.Text.StringBuilder(256);
                if(!GetUserObjectInformation(windowStation,2,stationName,512,out _))throw new Win32Exception();
                DesktopName=stationName+"\\"+name;
            }
            finally { Marshal.FreeHGlobal(descriptorMemory); }
            TraceSetup("identity desktop ready");
            // The project, its sandbox home and its allowed folders: granted once, then only checked (§1, §6, §9).
            project.Ensure(identity,(area,_)=>GrantAncestorMetadata(area),cancellation);
            CodeSandboxCleanup.RunOnce(Root,CodeSandboxProject.DataRoot);
            TraceSetup("project granted");
            foreach(var runtime in runtimeRoots)
            {
                // Runtime snapshots are Mason's own copies; one validation per snapshot per process is enough.
                bool validated;lock(validatedRuntimes)validated=validatedRuntimes.Contains(runtime);
                if(!validated){ValidateTree(runtime,cancellation);lock(validatedRuntimes)validatedRuntimes.Add(runtime);}
                GrantRuntimeRead(runtime);TraceSetup("granted runtime "+Path.GetFileName(runtime));
            }
            // §1a: the user's own programs from their PATH, Python's user site and their git settings, read-only.
            CodeSandboxPrograms.Ensure(CodeSandboxPrograms.Folders(Executable,CodeSandboxPrograms.SearchPath(),CodeSandboxPrograms.PythonUserBase()));
            if(CodeSandboxPrograms.GitConfig() is string gitConfig)CodeSandboxPrograms.EnsureFile(gitConfig);
            AddCapability(CodeSandboxPrograms.CapabilitySid);
            TraceSetup("programs readable");
            TraceSetup("constructor complete");

        }
        catch { Dispose(); throw; }
    }
    void UpdateObjectGrant(IntPtr handle,bool remove)
    {
        using var coordination=CodeHostCoordination.Acquire();
        uint information=4;GetUserObjectSecurity(handle,ref information,IntPtr.Zero,0,out uint required);
        var buffer=Marshal.AllocHGlobal((int)required);
        try
        {
            if(!GetUserObjectSecurity(handle,ref information,buffer,required,out _))throw new Win32Exception();
            var bytes=new byte[required];Marshal.Copy(buffer,bytes,0,bytes.Length);
            var descriptor=new RawSecurityDescriptor(bytes,0);var acl=descriptor.DiscretionaryAcl!;
            bool present=acl.Cast<GenericAce>().Any(a=>a is CommonAce ace&&ace.SecurityIdentifier==writeIdentity&&ace.AccessMask==0x00020003);
            if(!remove&&present)return;
            for(int i=acl.Count-1;i>=0;i--)if(acl[i] is CommonAce ace&&ace.SecurityIdentifier==writeIdentity)acl.RemoveAce(i);
            if(!remove)acl.InsertAce(acl.Count,new CommonAce(AceFlags.None,AceQualifier.AccessAllowed,0x00020003,writeIdentity,false,null));
            bytes=new byte[descriptor.BinaryLength];descriptor.GetBinaryForm(bytes,0);
            Marshal.FreeHGlobal(buffer);buffer=Marshal.AllocHGlobal(bytes.Length);Marshal.Copy(bytes,0,buffer,bytes.Length);
            if(!SetUserObjectSecurity(handle,ref information,buffer))throw new Win32Exception();
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    public static bool ContainsHost(string workspace,string protectedPath)
    {
        var declaredWorkspace=Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));var declaredProtected=Path.TrimEndingDirectorySeparator(Path.GetFullPath(protectedPath));
        if(declaredProtected.Equals(declaredWorkspace,StringComparison.OrdinalIgnoreCase)||declaredProtected.StartsWith(declaredWorkspace+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))return true;
        string Normalize(string path)
        {
            path=Path.GetFullPath(path);var suffix=new Stack<string>();var existing=path;
            while(!Directory.Exists(existing))
            {
                suffix.Push(Path.GetFileName(existing));existing=Path.GetDirectoryName(existing)??throw new DirectoryNotFoundException("Cannot resolve protected host path.");
            }
            {
                using var directory=OpenDirectory(existing,0x80,7,IntPtr.Zero,3,0x02000000,IntPtr.Zero);
                if(directory.IsInvalid)throw new Win32Exception();
                var physical=new System.Text.StringBuilder(32768);uint length=GetFinalPathNameByHandle(directory,physical,(uint)physical.Capacity,1);
                if(length==0||length>=physical.Capacity)throw new Win32Exception();path=physical.ToString();
            }
            while(suffix.Count>0)path=Path.Combine(path,suffix.Pop());
            return Path.TrimEndingDirectorySeparator(path);
        }
        workspace=Normalize(workspace);protectedPath=Normalize(protectedPath);
        return protectedPath.Equals(workspace,StringComparison.OrdinalIgnoreCase)||protectedPath.StartsWith(workspace+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
    }
    public static string RuntimeWorkspaceIdentity(string workspace)
    {
        using var directory=OpenDirectory(Path.GetFullPath(workspace),0x80,7,IntPtr.Zero,3,0x02000000,IntPtr.Zero);
        if(directory.IsInvalid||!GetFileInformationByHandle(directory.DangerousGetHandle(),out var info))throw new Win32Exception();
        var physical=new System.Text.StringBuilder(32768);uint length=GetFinalPathNameByHandle(directory,physical,(uint)physical.Capacity,1);
        if(length==0||length>=physical.Capacity)throw new Win32Exception();
        return Path.TrimEndingDirectorySeparator(physical.ToString()).ToUpperInvariant()+$"|{info.Volume:x8}:{info.IndexHigh:x8}{info.IndexLow:x8}:{info.Created.dwHighDateTime:x8}{info.Created.dwLowDateTime:x8}";
    }
    static void ValidateTree(string root, CancellationToken cancellation)
    {
        int count = 0; var pending = new Stack<string>(); pending.Push(root);
        while (pending.Count > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                if (++count > 200000) throw new InvalidDataException("Auto sandbox inspection exceeded 200,000 entries. Choose a smaller project workspace.");
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException("Auto refuses workspace links/junctions: " + Path.GetRelativePath(root,path));
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
                else
                {
                    using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (!GetFileInformationByHandle(file.DangerousGetHandle(), out var information)) throw new Win32Exception();
                    if (information.Links > 1) throw new UnauthorizedAccessException("Auto refuses files with multiple hard links: " + Path.GetRelativePath(root,path));
                }
            }
        }
    }
    void GrantAncestorMetadata(string folder)
    {
        using var handle=OpenDirectory(folder,0x80,7,IntPtr.Zero,3,0x02000000,IntPtr.Zero);
        if(handle.IsInvalid)throw new Win32Exception();
        var path=new System.Text.StringBuilder(32768);uint length=GetFinalPathNameByHandle(handle,path,(uint)path.Capacity,0);
        if(length==0||length>=path.Capacity)throw new Win32Exception();
        string physical=path.ToString(),volume=Path.GetPathRoot(physical)??throw new IOException("Cannot resolve the workspace volume.");
        if(physical.StartsWith(@"\\?\UNC\",StringComparison.OrdinalIgnoreCase))throw new UnauthorizedAccessException("Auto ancestor metadata requires a local physical workspace.");
        int depth=0;
        // Native leading-directory checks skip the volume prefix. Never modify
        // a volume-root ACL or add inherited/content/write permissions. Listing
        // names (this folder only) is granted: Windows resolves a short-style
        // name such as Users or AppData by listing its parent (GetLongPathName,
        // where.exe), so without it a lookup of anything below fails.
        for(string? parent=Path.GetDirectoryName(physical);parent!=null&&!Path.TrimEndingDirectorySeparator(parent).Equals(Path.TrimEndingDirectorySeparator(volume),StringComparison.OrdinalIgnoreCase);parent=Path.GetDirectoryName(parent))
        {
            if(++depth>256)throw new IOException("Workspace ancestor metadata exceeded the supported depth.");
            if((File.GetAttributes(parent)&FileAttributes.ReparsePoint)!=0)throw new UnauthorizedAccessException("Auto physical ancestor directories cannot be links.");
            // Mason's own data folder is walked, never listed: its names are other projects and sessions.
            var rights=CodeSandboxProject.Within(CodeSandboxProject.DataRoot,parent.StartsWith(@"\\?\",StringComparison.Ordinal)?parent[4..]:parent)?CodeSandboxFolders.WalkRights:CodeSandboxFolders.Rights;
            var acl=new DirectoryInfo(parent).GetAccessControl(AccessControlSections.Access);
            var rules=acl.GetAccessRules(true,true,typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            bool publicMetadata=!rules.Any(r=>r.AccessControlType==AccessControlType.Deny)&&rules.Any(r=>r.AccessControlType==AccessControlType.Allow&&(r.PropagationFlags&PropagationFlags.InheritOnly)==0&&r.IdentityReference.Value=="S-1-1-0"&&(r.FileSystemRights&rights)==rights);
            bool Has(SecurityIdentifier sid)=>rules.Any(r=>r.AccessControlType==AccessControlType.Allow&&r.IdentityReference==sid&&(r.FileSystemRights&rights)==rights);
            if(!publicMetadata&&!(Has(identity)&&Has(writeIdentity)))Grant(parent,rights,inherit:false);
        }
    }
    void Grant(string directory, FileSystemRights rights,bool inherit=true)
    {
        lock(fileAclLock)
        {
        using var coordination=CodeHostCoordination.Acquire();
        var folder = new DirectoryInfo(directory); var acl = folder.GetAccessControl(AccessControlSections.Access);
        var inheritance=inherit?InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit:InheritanceFlags.None;
        var existing=acl.GetAccessRules(true,false,typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        bool Has(SecurityIdentifier sid)=>existing.Any(r=>r.AccessControlType==AccessControlType.Allow&&r.IdentityReference==sid&&(r.FileSystemRights&rights)==rights&&r.InheritanceFlags==inheritance);
        if(Has(identity)&&Has(writeIdentity))return;
        CodeAcl.Add(acl,new FileSystemAccessRule(identity, rights, inheritance, PropagationFlags.None, AccessControlType.Allow));
        CodeAcl.Add(acl,new FileSystemAccessRule(writeIdentity, rights, inheritance, PropagationFlags.None, AccessControlType.Allow));
        if(inherit)folder.SetAccessControl(acl);
        else SetDirectoryAclOnly(directory,acl);
        }
    }
    internal static void SetDirectoryAclOnly(string directory,DirectorySecurity security)
    {
        // The low-level descriptor setter updates this directory alone; the
        // high-level SetSecurityInfo family propagates existing inheritable ACEs.
        // Request only READ_CONTROL/WRITE_DAC: MAXIMUM_ALLOWED can also request
        // DELETE and conflict with another process's current-directory handle.
        using var handle=OpenDirectory(directory,0x00060000,7,IntPtr.Zero,3,0x02000000,IntPtr.Zero);
        if(handle.IsInvalid)throw new Win32Exception(Marshal.GetLastWin32Error(),"Cannot open ancestor metadata ACL: "+directory);
        var descriptor=new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(),0);
        if(descriptor.DiscretionaryAcl==null)throw new InvalidDataException("Ancestor metadata cannot use a null DACL.");
        // Without AUTO_INHERIT_REQ the native setter drops AUTO_INHERITED,
        // causing later child creation to use the legacy, noncanonical model.
        // Preserve an existing modern model on this object only;
        // unlike the high-level setter, no existing child ACL is traversed.
        if((descriptor.ControlFlags&ControlFlags.DiscretionaryAclAutoInherited)!=0)
            descriptor.SetFlags(descriptor.ControlFlags|ControlFlags.DiscretionaryAclAutoInheritRequired);
        var bytes=new byte[descriptor.BinaryLength];descriptor.GetBinaryForm(bytes,0);var memory=Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes,0,memory,bytes.Length);int status=NtSetSecurityObject(handle.DangerousGetHandle(),4,memory);
            if(status<0)throw new Win32Exception((int)RtlNtStatusToDosError(status),"Cannot update ancestor metadata ACL: "+directory);
        }
        finally {Marshal.FreeHGlobal(memory);}
    }
    void GrantRuntimeRead(string directory)
    {
        if(Path.GetFileName(directory).StartsWith("git-",StringComparison.OrdinalIgnoreCase))
        {
            // Shared writable PE state must not be reachable by another command identity/workspace.
            Grant(directory,FileSystemRights.ReadAndExecute|FileSystemRights.Synchronize);return;
        }
        // Reuse the existing read capability for public runtime snapshots only. A stable read-only ACE
        // avoids propagating/removing thousands of per-command ACL entries. No restricting SID is broadened.
        lock(fileAclLock)
        {
        using var coordination=CodeHostCoordination.Acquire();
        var reader=new SecurityIdentifier(registryReadSid);var folder=new DirectoryInfo(directory);var acl=folder.GetAccessControl(AccessControlSections.Access);
        var rights=FileSystemRights.ReadAndExecute|FileSystemRights.Synchronize;
        if(acl.GetAccessRules(true,false,typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(r=>r.IdentityReference==reader&&r.AccessControlType==AccessControlType.Allow&&(r.FileSystemRights&rights)==rights)&&acl.GetAccessRules(true,false,typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(r=>r.IdentityReference.Value==CodeSandboxPrograms.ReaderSid&&r.AccessControlType==AccessControlType.Allow&&(r.FileSystemRights&rights)==rights))return;
        CodeAcl.Add(acl,new FileSystemAccessRule(reader,rights,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        CodeAcl.Add(acl,new FileSystemAccessRule(new SecurityIdentifier(CodeSandboxPrograms.ReaderSid),rights,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));folder.SetAccessControl(acl);
        }
    }
    string? networkPipe,networkPreload;
    IReadOnlyList<(string Name,string Value)> proxyVariables=[];
    /// <summary>§7: every program reaches the internet through Mason's proxy (the administrator setup lets this identity
    /// reach it), so the per-runtime adapters are not needed.</summary>
    internal void ConfigureProxy(string proxyUrl,bool localServers)
    {
        AddCapability(CodeSandboxNetwork.CapabilitySid(CodeSandboxNetwork.NetworkCapability));
        proxyVariables=CodeSandboxNetwork.ProxyVariables(proxyUrl,localServers);
    }
    /// <summary>Local servers (§7): commands may bind loopback and reach servers on this computer.</summary>
    internal void AllowLocalServers()=>AddCapability(CodeSandboxNetwork.CapabilitySid(CodeSandboxNetwork.LocalServersCapability));
    internal void ConfigureNetwork(string pipe)
    {
        networkPipe=pipe;networkPreload=Path.Combine(Scratch,"network.cjs");
        using var source=typeof(CodeSandbox).Assembly.GetManifestResourceStream("Mason.Code.CodeNetworkNode.cjs")??throw new IOException("Network adapter is missing.");
        using var output=File.Create(networkPreload);source.CopyTo(output);
          File.Copy(Path.Combine(AppContext.BaseDirectory,"Mason.NetworkHook.dll"),Path.Combine(Scratch,"Mason.NetworkHook.dll"));
    }
    public IntPtr EnvironmentBlock()
    {
        using(var python=typeof(CodeSandbox).Assembly.GetManifestResourceStream("Mason.Code.CodeNetworkPython.py")??throw new IOException("Python runtime adapter is missing."))
        using(var pythonOutput=File.Create(Path.Combine(Scratch,"sitecustomize.py")))python.CopyTo(pythonOutput);
        // The project's persistent sandbox home (§1): caches and temp files survive between commands, outside the project.
        string home = project.Profile, temp = project.Temp; Directory.CreateDirectory(home); Directory.CreateDirectory(temp);
        Directory.CreateDirectory(Path.Combine(home,"Packages",profileName.ToLowerInvariant(),"AC","Temp"));
        // Windows constructs an AppContainer temp path beneath LOCALAPPDATA when a
        // child process starts. Its legacy MAX_PATH handling can leave the child
        // suspended indefinitely when the workspace has a deep path. An 8.3 alias
        // names the same per-command directory without changing the security boundary.
        string localAppData=home;
        if(Path.Combine(home,"Packages",profileName,"AC","Temp").Length>=248)
        {
            var shortPath=new System.Text.StringBuilder(32768);
            uint length=GetShortPathName(home,shortPath,(uint)shortPath.Capacity);
            if(length==0||length>=shortPath.Capacity)throw new IOException("Auto cannot start child processes because the sandbox home path is too long and this volume has no usable short path. Choose a shorter workspace path.");
            string candidate=shortPath.ToString();
            if(Path.Combine(candidate,"Packages",profileName,"AC","Temp").Length>=248||!RuntimeWorkspaceIdentity(candidate).Equals(RuntimeWorkspaceIdentity(home),StringComparison.Ordinal))
                throw new IOException("Auto cannot safely resolve a sufficiently short sandbox home. Choose a shorter workspace path.");
            localAppData=candidate;
        }
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var toolDirectory = Path.GetDirectoryName(Executable)!;
        // §5: the user's environment minus secret-looking names and agent sockets (unless the project passes one through),
        // without variables that would load startup code into a runtime, then the sandbox's own values on top.
        var values = new SortedDictionary<string,string>(CodeSandboxSecrets.Environment(CodeSandboxRoots.PassedVariables(CodeSandboxProject.SettingsRoot,Root)),StringComparer.OrdinalIgnoreCase);
        foreach(var name in values.Keys.Where(StartupInjection).ToArray())values.Remove(name);
        foreach(var (name,value) in new SortedDictionary<string,string>(StringComparer.OrdinalIgnoreCase)
        {
            ["HOMEDRIVE"] = Path.GetPathRoot(home)!.TrimEnd('\\'), ["HOMEPATH"] = home[Path.GetPathRoot(home)!.TrimEnd('\\').Length..],
            ["SystemRoot"] = windows, ["WINDIR"] = windows, ["SystemDrive"] = Path.GetPathRoot(windows)!.TrimEnd('\\'),
            ["COMSPEC"] = Path.Combine(windows,"System32","cmd.exe"), ["PATH"] = string.Join(';',runtimePath.Prepend(toolDirectory).Concat(CodeSandboxPrograms.SearchPath()).Append(Path.Combine(windows,"System32")).Distinct(StringComparer.OrdinalIgnoreCase)),
            // PowerShell uses PATHEXT even for a fully qualified executable. Never inherit host associations.
            ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
            // Node otherwise realpaths every ancestor up to the drive root before loading a workspace script.
            // These loader flags do not change Windows file access checks or authorize links.
            ["NODE_OPTIONS"] = "--preserve-symlinks --preserve-symlinks-main",
            ["HOME"] = home, ["USERPROFILE"] = home, ["LOCALAPPDATA"] = localAppData, ["APPDATA"] = home,
            ["ALLUSERSPROFILE"] = home, ["ProgramData"] = home,
            ["ProgramFiles"] = Path.Combine(home,"programs"), ["ProgramFiles(x86)"] = Path.Combine(home,"programs"),
            ["TEMP"] = temp, ["TMP"] = temp, ["PYTHONDONTWRITEBYTECODE"] = "1", ["PYTHONUTF8"] = "1",["PYTHONPATH"]=Scratch,
            ["TMPDIR"]=temp,["BASH_ENV"]="",["ENV"]="",["MSYS2_PATH_TYPE"]="strict",
            ["_NO_DEBUG_HEAP"]="1",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"]="1",["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"]="1",["DOTNET_NOLOGO"]="1",["DOTNET_MULTILEVEL_LOOKUP"]="0",["DOTNET_EnableDiagnostics"]="0",["MSBUILDDISABLENODEREUSE"]="1",["MSBuildEnableWorkloadResolver"]="false",["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"]="true",
            ["DOTNET_CLI_HOME"] = home, ["NUGET_PACKAGES"] = Path.Combine(home,"nuget"), ["PIP_CACHE_DIR"] = Path.Combine(home,"pip"),
            ["XDG_CACHE_HOME"] = Path.Combine(home,"cache"), ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = CodeSandboxPrograms.GitConfig() ?? Path.Combine(home,"gitconfig")
        })values[name]=value;
        // Python's user site (pip install --user) is where the user put it, read-only (§1a).
        if(CodeSandboxPrograms.PythonUserBase() is string userBase)values["PYTHONUSERBASE"]=userBase;
        var dotnetRoot=runtimePath.Concat(CodeSandboxPrograms.SearchPath()).FirstOrDefault(p=>File.Exists(Path.Combine(p,"dotnet.exe")));
        if(dotnetRoot!=null){values["DOTNET_ROOT"]=dotnetRoot;values["DOTNET_ROOT_X64"]=dotnetRoot;}
        values["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"]="false";
        if(networkPipe!=null){values["MASON_NETWORK_PIPE"]=networkPipe;values["NODE_OPTIONS"]+=" --require \""+networkPreload!.Replace('\\','/')+"\"";values["PYTHONPATH"]=Scratch;values["DOTNET_STARTUP_HOOKS"]=Path.Combine(Scratch,"Mason.NetworkHook.dll");values["PIP_DISABLE_PIP_VERSION_CHECK"]="1";values["PIP_CONFIG_FILE"]="NUL";}
        // Proxy variables last, in both spellings (see CodeSandboxNetwork.ProxyVariables); they replace the user's own.
        foreach(var (name,_) in proxyVariables)values.Remove(name);
        var entries=values.Select(p=>p.Key+"="+p.Value).Concat(proxyVariables.Select(p=>p.Name+"="+p.Value));
        return Marshal.StringToHGlobalUni(string.Join('\0', entries)+"\0\0");
    }
    /// <summary>Variables that make a runtime or shell load code or another configuration at startup, or point git at
    /// another repository. The sandbox sets its own where it needs one.</summary>
    static bool StartupInjection(string name)=>name.ToUpperInvariant() is "PYTHONHOME" or "PYTHONSTARTUP" or "PYTHONPATH" or "PYTHONUSERBASE" or "NODE_OPTIONS" or "NODE_PATH" or
        "BASH_ENV" or "ENV" or "PROMPT_COMMAND" or "DOTNET_STARTUP_HOOKS" or "DOTNET_ADDITIONAL_DEPS" or "DOTNET_SHARED_STORE" or "CORECLR_ENABLE_PROFILING" or "COR_ENABLE_PROFILING" or
        "GIT_DIR" or "GIT_WORK_TREE" or "GIT_EXEC_PATH" or "GIT_CONFIG" or "GIT_CONFIG_PARAMETERS" or "GIT_CONFIG_COUNT" or "GIT_SSH" or "GIT_SSH_COMMAND" or "GIT_ASKPASS" or "SSH_ASKPASS"
        || name.StartsWith("GIT_CONFIG_KEY_",StringComparison.OrdinalIgnoreCase)||name.StartsWith("GIT_CONFIG_VALUE_",StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("MSYS",StringComparison.OrdinalIgnoreCase)||name.StartsWith("PSModule",StringComparison.OrdinalIgnoreCase);
    public void VerifyToken(IntPtr process)=>VerifyToken(process,true);
    internal void VerifyIdentity(IntPtr process)=>VerifyToken(process,false);
    void VerifyToken(IntPtr process,bool prepareObjects)
    {
        if (!OpenProcessToken(process, 8, out var token)) throw new Win32Exception();
        try
        {

            if (!GetTokenInformation(token, 29, out int container, 4, out _) || container != 1) throw new UnauthorizedAccessException("Windows did not create an AppContainer token; Auto was stopped before execution.");
            GetTokenInformationBuffer(token,31,IntPtr.Zero,0,out int required);
            var data=Marshal.AllocHGlobal(required);
            try
            {
                if (!GetTokenInformationBuffer(token,31,data,required,out _)) throw new Win32Exception();
                if (!EqualSid(Sid,Marshal.ReadIntPtr(data))) throw new UnauthorizedAccessException("Sandbox token identity mismatch; Auto was stopped before execution.");
            }
            finally { Marshal.FreeHGlobal(data); }
            GetTokenInformationBuffer(token,11,IntPtr.Zero,0,out required);data=Marshal.AllocHGlobal(required);
            try
            {
                if(!GetTokenInformationBuffer(token,11,data,required,out _))throw new Win32Exception();
                VerifyExactSids(data,restrictingSids,"Sandbox restriction was not preserved; Auto was stopped before execution.");
                // The runtime compatibility layer takes the first restricting SID as the write SID (CodeCompat.c current_context).
                if(!EqualSid(Marshal.ReadIntPtr(data,8),WriteSid))throw new UnauthorizedAccessException("Sandbox restriction order was not preserved; Auto was stopped before execution.");
            }
            finally { Marshal.FreeHGlobal(data); }
            VerifyPermanentPolicy(token);
            if(!prepareObjects)return;
            GrantObjectNamespace(token);
            GetTokenInformationBuffer(token,6,IntPtr.Zero,0,out required);data=Marshal.AllocHGlobal(required);
            try
            {
                if(!GetTokenInformationBuffer(token,6,data,required,out _))throw new Win32Exception();var dacl=Marshal.ReadIntPtr(data);
                var bytes=new byte[(ushort)Marshal.ReadInt16(dacl,2)];Marshal.Copy(dacl,bytes,0,bytes.Length);
                DefaultAclDiagnostic=string.Join(";",new RawAcl(bytes,0).OfType<CommonAce>().Select(a=>a.SecurityIdentifier.Value+"="+a.AccessMask.ToString("x")));
            }
            finally{Marshal.FreeHGlobal(data);}
        }
        finally { CloseHandle(token); }
    }
    void GrantObjectNamespace(IntPtr token)
    {
        if(ObjectDirectory!=IntPtr.Zero)return;
        var path=new System.Text.StringBuilder(1024);
        if(!GetAppContainerNamedObjectPath(token,IntPtr.Zero,1024,path,out _))throw new Win32Exception();
        var name=path.ToString();if(!name.StartsWith('\\'))name=$"\\Sessions\\{System.Diagnostics.Process.GetCurrentProcess().SessionId}\\"+name;
        // Windows keeps the container's local RPC endpoints in the "RPC Control" folder below it. That folder exists before
        // Mason adds the write SID above it, so it never inherits the entry and a write-restricted command could create no
        // endpoint there: COM on a single-threaded apartment then fails, which is how PowerShell 7 starts.
        var rpc=GrantObjectDirectory(name+@"\RPC Control",optional:true);if(rpc!=IntPtr.Zero)CloseHandle(rpc);
        ObjectDirectory=GrantObjectDirectory(name,optional:false);ObjectDirectoryName=name;
    }
    IntPtr GrantObjectDirectory(string name,bool optional)
    {
        var nameMemory=Marshal.StringToHGlobalUni(name);var unicode=new UnicodeString { Length=(ushort)(name.Length*2),MaximumLength=(ushort)((name.Length+1)*2),Buffer=nameMemory };
        var unicodeMemory=Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());IntPtr handle=IntPtr.Zero;
        try
        {
            Marshal.StructureToPtr(unicode,unicodeMemory,false);var attributes=new ObjectAttributes { Length=Marshal.SizeOf<ObjectAttributes>(),Name=unicodeMemory,Attributes=64 };
            int status=NtOpenDirectoryObject(out handle,0x0006000f,ref attributes);if(status<0&&optional)return IntPtr.Zero;if(status<0)throw new Win32Exception((int)RtlNtStatusToDosError(status),"Cannot secure private sandbox object namespace: "+name);
            uint error=GetSecurityInfo(handle,6,4,out _,out _,out var dacl,out _,out var descriptor);if(error!=0)throw new Win32Exception((int)error);
            try
            {
                var bytes=new byte[(ushort)Marshal.ReadInt16(dacl,2)];Marshal.Copy(dacl,bytes,0,bytes.Length);var acl=new RawAcl(bytes,0);
                // The namespace belongs to the project's stable identity: add the write SID once.
                // The generic entry reaches what is created inside; the fully restricted token also checks the directory
                // itself (query, traverse, create) against its restricting SIDs, which needs the specific rights.
                bool generic=acl.Cast<GenericAce>().Any(a=>a is CommonAce ace&&ace.SecurityIdentifier==writeIdentity&&ace.AccessMask==0x10000000);
                bool own=acl.Cast<GenericAce>().Any(a=>a is CommonAce ace&&ace.SecurityIdentifier==writeIdentity&&(ace.AceFlags&AceFlags.InheritOnly)==0&&(ace.AccessMask&0xF000F)==0xF000F);
                if(!generic||!own)
                {
                    if(!generic)acl.InsertAce(acl.Count,new CommonAce(AceFlags.ContainerInherit|AceFlags.ObjectInherit|AceFlags.InheritOnly,AceQualifier.AccessAllowed,0x10000000,writeIdentity,false,null));
                    if(!own)acl.InsertAce(acl.Count,new CommonAce(AceFlags.None,AceQualifier.AccessAllowed,0xF000F,writeIdentity,false,null));
                    bytes=new byte[acl.BinaryLength];acl.GetBinaryForm(bytes,0);var memory=Marshal.AllocHGlobal(bytes.Length);
                    try { Marshal.Copy(bytes,0,memory,bytes.Length);error=SetSecurityInfo(handle,6,4,IntPtr.Zero,IntPtr.Zero,memory,IntPtr.Zero);if(error!=0)throw new Win32Exception((int)error); }
                    finally { Marshal.FreeHGlobal(memory); }
                }
            }
            finally { LocalFree(descriptor); }
        }
        catch { if(handle!=IntPtr.Zero)CloseHandle(handle);throw; }
        finally { Marshal.FreeHGlobal(unicodeMemory);Marshal.FreeHGlobal(nameMemory); }
        return handle;
    }
    /// <summary>After the command: undoes protected paths it created (§3) and gives back grants to project files it was
    /// refused (moved in with their own ACL). Returns a note for the command's output, or null.</summary>
    public string? AfterCommand(IEnumerable<string> refusedInside)
    {
        var notes=new List<string>();
        try { if(project.UndoCreatedProtected(protectedBefore,identity,undoneProtected) is {} undone)notes.Add(undone); }
        catch(Exception error) when (error is IOException or UnauthorizedAccessException) { notes.Add("[Sandbox: a protected path the command created could not be removed: "+error.Message+"]"); }
        try { int repaired=project.Repair(refusedInside,identity);if(repaired>0)notes.Add("[Sandbox: "+repaired+" project path"+(repaired==1?"":"s")+" had no write access for commands and now do. Run the command again.]"); }
        catch(Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return notes.Count==0?null:string.Join("\n",notes);
    }
    internal CodeSandboxProject Project=>project;
    readonly List<string> undoneProtected=[];
    /// <summary>§3: protected paths Mason removed after the command, and those a failed command tried to write.</summary>
    public IReadOnlyList<string> ProtectedTouched(IEnumerable<string> writesInside)=>
        undoneProtected.Concat(writesInside.Where(project.IsProtected)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    public void Dispose()
    {
        TraceSetup("dispose begin");
        var errors = new List<Exception>();
        // Grants stay on the project for its own identity (§6); nothing else is undone per command.
        try { if(Directory.Exists(Scratch))Directory.Delete(Scratch,true); } catch(IOException) { } catch(UnauthorizedAccessException) { }
        if(ObjectDirectory!=IntPtr.Zero){CloseHandle(ObjectDirectory);ObjectDirectory=IntPtr.Zero;}
        if(privateDesktop!=IntPtr.Zero){if(!CloseDesktop(privateDesktop))errors.Add(new Win32Exception());privateDesktop=IntPtr.Zero;}
        windowStation=IntPtr.Zero;
        if(WriteSid!=IntPtr.Zero){Marshal.FreeHGlobal(WriteSid);WriteSid=IntPtr.Zero;}
        if(loggingSid!=IntPtr.Zero){Marshal.FreeHGlobal(loggingSid);loggingSid=IntPtr.Zero;}
        if(loggingGroupSid!=IntPtr.Zero){Marshal.FreeHGlobal(loggingGroupSid);loggingGroupSid=IntPtr.Zero;}
        foreach(var sid in ownedRestrictingSids)Marshal.FreeHGlobal(sid);ownedRestrictingSids.Clear();restrictingSids.Clear();
        if(RestrictedToken!=IntPtr.Zero){CloseHandle(RestrictedToken);RestrictedToken=IntPtr.Zero;}
        if(Capabilities!=IntPtr.Zero){Marshal.FreeHGlobal(Capabilities);Capabilities=IntPtr.Zero;}
        foreach(var extra in extraCapabilities)Marshal.FreeHGlobal(extra);extraCapabilities.Clear();capabilitySids.Clear();
        if(registryReadSid!=IntPtr.Zero){LocalFree(registryReadSid);registryReadSid=IntPtr.Zero;}
        if (Sid != IntPtr.Zero) { FreeSid(Sid); Sid = IntPtr.Zero; }
        if(errors.Count>0)throw new IOException("Sandbox cleanup failed. No unsandboxed fallback was used.",new AggregateException(errors));
        TraceSetup("dispose complete");
    }
    [StructLayout(LayoutKind.Sequential)] struct UnicodeString { public ushort Length,MaximumLength;public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)] struct ObjectAttributes { public int Length;public IntPtr Root,Name;public uint Attributes;public IntPtr Security,Quality; }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool GetAppContainerNamedObjectPath(IntPtr token,IntPtr sid,uint length,System.Text.StringBuilder path,out uint required);
    [DllImport("ntdll.dll")] static extern int NtOpenDirectoryObject(out IntPtr handle,uint access,ref ObjectAttributes attributes);
    [DllImport("ntdll.dll")] static extern uint RtlNtStatusToDosError(int status);
    [DllImport("advapi32.dll")] static extern uint GetSecurityInfo(IntPtr handle,int type,uint information,out IntPtr owner,out IntPtr group,out IntPtr dacl,out IntPtr sacl,out IntPtr descriptor);
    [DllImport("advapi32.dll")] static extern uint SetSecurityInfo(IntPtr handle,int type,uint information,IntPtr owner,IntPtr group,IntPtr dacl,IntPtr sacl);
    [DllImport("ntdll.dll")] static extern int NtSetSecurityObject(IntPtr handle,uint information,IntPtr descriptor);
    [StructLayout(LayoutKind.Sequential)] struct ObjectSecurity { public int Length; public IntPtr Descriptor; [MarshalAs(UnmanagedType.Bool)] public bool Inherit; }
    static Microsoft.Win32.SafeHandles.SafeFileHandle OpenDirectory(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template)=>CreateFileNative(NativePath(path),access,share,security,disposition,flags,template);
    // Raw CreateFileW is limited to MAX_PATH unless the path carries the \\?\ prefix,
    // while .NET file APIs accept long paths. Prefix full paths so both agree.
    internal static string NativePath(string path)
    {
        if(path.StartsWith(@"\\?\",StringComparison.Ordinal)||path.StartsWith(@"\\.\",StringComparison.Ordinal))return path;
        path=Path.GetFullPath(path);
        return path.StartsWith(@"\\",StringComparison.Ordinal)?@"\\?\UNC\"+path[2..]:@"\\?\"+path;
    }
    [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode,SetLastError=true)] static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileNative(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern uint GetFinalPathNameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle,System.Text.StringBuilder path,uint length,uint flags);
    [DllImport("kernel32.dll",EntryPoint="GetShortPathNameW",CharSet=CharSet.Unicode,SetLastError=true)] static extern uint GetShortPathName(string path,System.Text.StringBuilder shortPath,uint length);
    [DllImport("user32.dll")] static extern IntPtr GetProcessWindowStation();
    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool GetUserObjectInformation(IntPtr obj,int index,System.Text.StringBuilder data,uint length,out uint required);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern IntPtr CreateDesktop(string name,IntPtr device,IntPtr mode,uint flags,uint access,ref ObjectSecurity security);
    [DllImport("user32.dll",SetLastError=true)] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll",SetLastError=true)] static extern bool GetUserObjectSecurity(IntPtr obj,ref uint information,IntPtr descriptor,uint size,out uint required);
    [DllImport("user32.dll",SetLastError=true)] static extern bool SetUserObjectSecurity(IntPtr obj,ref uint information,IntPtr descriptor);
    [StructLayout(LayoutKind.Sequential)] struct SidAttributes { public IntPtr Sid; public uint Attributes; }
    [DllImport("kernelbase.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool DeriveCapabilitySidsFromName(string name,out IntPtr groups,out uint groupCount,out IntPtr capabilities,out uint capabilityCount);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr value);
    [StructLayout(LayoutKind.Sequential)] struct FileInformation { public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME Created,Accessed,Written; public uint Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow; }
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool GetFileInformationByHandle(IntPtr file,out FileInformation information);
    [DllImport("userenv.dll", CharSet=CharSet.Unicode)] static extern int CreateAppContainerProfile(string name, string display, string description, IntPtr capabilities, uint count, out IntPtr sid);
    [DllImport("userenv.dll", CharSet=CharSet.Unicode)] static extern int GetAppContainerFolderPath(string sid, out IntPtr path);
    [DllImport("userenv.dll", CharSet=CharSet.Unicode)] static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);
    [DllImport("advapi32.dll")] static extern IntPtr FreeSid(IntPtr sid);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool CreateRestrictedToken(IntPtr original,uint flags,uint disabledCount,IntPtr disabled,uint removedCount,IntPtr removed,uint restrictedCount,IntPtr restricted,out IntPtr token);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool OpenProcessToken(IntPtr process,uint access,out IntPtr token);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool SetTokenInformation(IntPtr token,int kind,IntPtr value,int length);
    [DllImport("advapi32.dll",SetLastError=true)] static extern bool GetTokenInformation(IntPtr token,int kind,out int value,int length,out int required);
    [DllImport("advapi32.dll",EntryPoint="GetTokenInformation",SetLastError=true)] static extern bool GetTokenInformationBuffer(IntPtr token,int kind,IntPtr value,int length,out int required);
    [DllImport("advapi32.dll")] static extern bool EqualSid(IntPtr first,IntPtr second);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
}

