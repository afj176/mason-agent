using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Mason.Code;

/// <summary>Read-only, broker-owned installed-runtime snapshots. Auto never inherits the host PATH/startup files.</summary>
[SupportedOSPlatform("windows")]
public static partial class CodeSandboxTools
{
    public static bool PowerShellAutoAvailable=>CodePowerShellLogging.AutoAllowed;
    /// <summary>Windows PowerShell, part of Windows like cmd.exe: it runs from System32 without a runtime snapshot.</summary>
    /// <summary>Measured: .NET Framework's runtime starts by creating a private kernel namespace (its debugger block).
    /// Under a write-restricted token Windows refused every boundary (CLR start 80070005); the fully restricted token
    /// starts it. PowerShell 5.1 then registers its event log provider at startup, which the sandbox may do only once
    /// the administrator setup has granted it (CodePowerShellLogging; `mason sandbox-setup` installs it).</summary>
    public const string WindowsPowerShellRefusal="Windows PowerShell 5.1 needs the one-time sandbox setup to run in Auto: it registers PowerShell's event log at startup, which the sandbox may do only after that setup (mason sandbox-setup, or Settings › Sandbox). Use PowerShell 7 (pwsh) or Command Prompt meanwhile, or run this command outside the sandbox.";
    public static bool WindowsPowerShellAutoAvailable=>CodePowerShellLogging.Provisioned;
    public static string WindowsPowerShell=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"WindowsPowerShell","v1.0","powershell.exe");
    internal static readonly bool ProductionGitBashReady=true; // Exact OS/MSYS/payload admission still applies; RC8 forced-continuation gate passed 1,000 fresh identities.
    public sealed record Prepared(string Executable,string[] Roots,string[] SearchPath){internal CodeHandoffPlan? Handoff {get;init;}}
    internal static bool HandoffCandidate {
        get {
#if MASON_HANDOFF_QA
            return true;
#elif MASON_GIT_BASH_QA
            return false; // Preserve the separately compiled legacy compatibility fixture.
#else
            return GitBashAutoAvailable;
#endif
        }
    }
    static readonly object gate=new();
    static readonly Dictionary<string,(string Marker,string[] Files,string Stamp,DateTime Taken)> inventories=new(StringComparer.OrdinalIgnoreCase);
    /// <summary>A cheap sign that an installed runtime changed: its program, its folder and the folders one level down
    /// (a new SDK, Python package or Node module folder changes them).</summary>
    static string Marker(string source,string program)
    {
        var text=new StringBuilder();
        void Add(string path){try{var info=new FileInfo(path);text.Append(path).Append(':').Append(info.Exists?info.Length:-1).Append(':').Append((info.Exists?info.LastWriteTimeUtc:Directory.GetLastWriteTimeUtc(path)).Ticks).Append('\n');}catch(Exception e) when (e is IOException or UnauthorizedAccessException){text.Append(path).Append(":?\n");}}
        Add(program);Add(source);
        try{foreach(var folder in Directory.EnumerateDirectories(source))Add(folder);}catch(Exception e) when (e is IOException or UnauthorizedAccessException){text.Append("?\n");}
        return text.ToString();
    }
#if MASON_GIT_BASH_QA
    public static bool GitBashAutoAvailable=>true; // Isolated probe build only; never set by the agent's environment.
#else
    public static bool GitBashAutoAvailable=>ProductionGitBashReady&&CodeHandoffAvailability.Current.Available;
#endif
    public static string GitBashAutoUnavailableReason=>ProductionGitBashReady?CodeHandoffAvailability.Current.Detail:"Git Bash Auto startup reliability is under validation.";
    public static string CacheRoot=>Path.Combine(Environment.GetEnvironmentVariable("MASON_DATA_HOME")??(File.Exists(Path.Combine(AppContext.BaseDirectory,"portable.flag"))?Path.Combine(AppContext.BaseDirectory,"data"):Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MasonAgent")),"sandbox-tools-v2");
    public static Prepared Prepare(string executable,string workspace,CancellationToken cancellation=default)
    {
        executable=Path.GetFullPath(executable);
        if(CodeSandbox.ContainsHost(workspace,CacheRoot))throw new UnauthorizedAccessException("Auto workspace cannot contain the trusted runtime cache.");
        var cmd=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"cmd.exe");
        bool native=executable.StartsWith(Path.TrimEndingDirectorySeparator(workspace)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
        string? python=Find("python.exe"),node=Find("node.exe"),bash=CodeShells.Find(CodeShellKind.GitBash);
        string? dotnet=Find("dotnet.exe"),pwsh=PowerShellAutoAvailable?Find("pwsh.exe"):null;
        bool Is(string? path)=>path!=null&&Path.GetFullPath(path).Equals(executable,StringComparison.OrdinalIgnoreCase);
        if(Is(bash)&&!GitBashAutoAvailable)throw new UnauthorizedAccessException(GitBashAutoUnavailableReason+" Use direct Python/Node or Command Prompt in Auto. No unrestricted fallback was run.");
        bool windowsPowerShell=executable.Equals(WindowsPowerShell,StringComparison.OrdinalIgnoreCase);
        if(windowsPowerShell&&!WindowsPowerShellAutoAvailable)throw new UnauthorizedAccessException(WindowsPowerShellRefusal+" No unrestricted fallback was run.");
        // §1a: there is no list of admitted programs; the token restricts what any program can write and reach.
        // PowerShell 7 still needs the logging setup where policy turns PowerShell logging on.
        if(Path.GetFileName(executable).Equals("pwsh.exe",StringComparison.OrdinalIgnoreCase)&&!PowerShellAutoAvailable)throw new UnauthorizedAccessException(CodePowerShellLogging.SetupNeeded+" No unrestricted fallback was run.");
        var roots=new List<string>();var paths=new List<string>();var selected=executable;CodeHandoffPlan? handoff=null;
        lock(gate)
        {
            // Git Bash is always prepared: MSYS keeps writable state in shared PE sections, so each workspace needs its own
            // physical copy of those images. Every other program runs from where it is installed (§1a). The exception is a
            // runtime whose install folder app containers cannot read and only an administrator could open (Node under
            // Program Files, C:\Python314): until the one-time setup grants it, that runtime is copied as before.
            foreach(var (kind,entry) in new[]{("python",python),("node",node),("git",bash),("dotnet",dotnet),("pwsh",pwsh)})
            {
                if(entry==null||kind=="git"&&!GitBashAutoAvailable)continue;
                var source=Path.GetDirectoryName(entry)!;if(kind=="git")source=Path.GetDirectoryName(source)!;
                if(kind!="git"&&(CodeSandboxPrograms.Ensure([source]).Count>0||CodeSandboxPrograms.Readable(source)))continue;
                if(CodeSandbox.ContainsHost(workspace,source))throw new UnauthorizedAccessException("Installed Auto runtimes must be outside the workspace.");
                string relative=kind=="git"?"usr/bin/bash.exe":Path.GetFileName(entry);
                // The full inventory walks thousands of runtime files. It is redone when the runtime's folders or its
                // program change, and at least every ten minutes; otherwise the last one is used (docs/design/sandbox.md §9).
                var marker=Marker(source,entry);
                string[] files;string stamp;
                if(inventories.TryGetValue(kind+"|"+source,out var known)&&known.Marker==marker&&DateTime.UtcNow-known.Taken<TimeSpan.FromMinutes(10)){files=known.Files;stamp=known.Stamp;}
                else
                {
                    files=Inventory(source,kind,cancellation).OrderBy(p=>p,StringComparer.OrdinalIgnoreCase).ToArray();
                    stamp=string.Join('\n',files.Select(p=>{var file=new FileInfo(p);return Path.GetRelativePath(source,p)+":"+file.Length+":"+file.LastWriteTimeUtc.Ticks;}));
                    inventories[kind+"|"+source]=(marker,files,stamp,DateTime.UtcNow);
                }
                using var currentIdentity=System.Security.Principal.WindowsIdentity.GetCurrent();
                var userSid=currentIdentity.User!.Value;
                // MSYS has writable shared PE sections. Different workspaces must use physically different DLL images.
                string? workspaceBinding=kind=="git"?Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(CodeSandbox.RuntimeWorkspaceIdentity(workspace)))):null;
                byte[]? compatibility=kind=="git"?File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,HandoffCandidate?"native-handoff":"","dbcw.dll")):null;
                string? compatibilityHash=compatibility==null?null:Convert.ToHexStringLower(SHA256.HashData(compatibility));
                byte[]? facade=kind=="git"&&HandoffCandidate?File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"native-handoff","dbck.dll")):null;
                byte[]? bootstrap=kind=="git"&&HandoffCandidate?File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"native-handoff","Mason.BashBootstrap.exe")):null;
                string handoffKey=facade==null?"":"handoff-abi"+CodeHandoffRequest.AbiVersion+"-schema2:"+CodeHandoffPlan.Hash(facade)+":"+CodeHandoffPlan.Hash(bootstrap!)+":";
                var key=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("runtime-v2:"+handoffKey+(kind=="git"?"git-config-8-dependent-high-aslr-1:"+userSid+":"+workspaceBinding+":"+compatibilityHash:"")+source+"\n"+stamp)));
                // The folder carries a 64-bit prefix of the key (the whole key is in snapshot.json). Every runtime path sits
                // under this folder, and Python inside the sandbox fails to start once its folder nears the 260-character
                // limit, so a long data folder plus the whole 64-character key was enough to break it.
                var target=Path.Combine(CacheRoot,kind+"-"+key[..16]);
                // Another Mason build (the app beside the CLI, or one mid-upgrade) may take a snapshot over or prune it, but
                // only while no process holds its lease (Lease): one that went away before this process leased it is made again.
                for(int attempt=0;;attempt++)
                {
                if(!Directory.Exists(target))
                {
                    Directory.CreateDirectory(CacheRoot);var stage=target+".staging-"+Guid.NewGuid().ToString("N");
                    // A Git snapshot is per project and per Mason build (its key holds the hashes of Mason's handoff files).
                    // After a rebuild only msys-2.0.dll and those files differ, so the project's previous snapshot of the
                    // same install is taken over and just they are rewritten, instead of copying ~300 MB again (12-100 s
                    // with the malware scanner reading every new file). In use or unknown: a full copy, as before.
                    var inventory=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)));
                    JsonElement[]? reusedDependents=kind=="git"?TakeOverGitSnapshot(source,workspaceBinding!,inventory,target,stage):null;
                    if(reusedDependents==null)Directory.CreateDirectory(stage);
                    try
                    {
                    if(reusedDependents==null)foreach(var file in files)
                    {
                        cancellation.ThrowIfCancellationRequested();var output=Path.Combine(stage,Path.GetRelativePath(source,file));Directory.CreateDirectory(Path.GetDirectoryName(output)!);File.Copy(file,output);
                    }
                    else File.Copy(Path.Combine(source,MsysImage),Path.Combine(stage,MsysImage),true);
                    CodeRuntimeImage.Prepared? transformation=null;
                    CodeRuntimeImports.Prepared? imports=null;
                    var dependentImages=new List<object>();
                    if(kind=="git")
                    {
                        var imagePath=Path.Combine(stage,"usr","bin","msys-2.0.dll");
                        transformation=CodeRuntimeImage.EnableMsysAslr(File.ReadAllBytes(imagePath));
                        imports=facade==null?CodeRuntimeImports.Redirect(transformation.Image,compatibility!):CodeRuntimeImports.RedirectHandoff(transformation.Image,compatibility!,facade);
                        File.WriteAllBytes(imagePath,imports.Image);
                        File.WriteAllBytes(Path.Combine(stage,"usr","bin","dbcw.dll"),compatibility!);
                        if(facade!=null)
                        {
                            File.WriteAllBytes(Path.Combine(stage,"usr","bin","dbck.dll"),facade);
                            File.WriteAllBytes(Path.Combine(stage,"usr","bin","Mason.BashBootstrap.exe"),bootstrap!);
                        }
                        if(reusedDependents!=null)dependentImages.AddRange(reusedDependents.Cast<object>());
                        else foreach(var file in files.Where(p=>new[]{".exe",".dll"}.Contains(Path.GetExtension(p),StringComparer.OrdinalIgnoreCase)&&!Path.GetFileName(p).Equals("msys-2.0.dll",StringComparison.OrdinalIgnoreCase)))
                        {
                            cancellation.ThrowIfCancellationRequested();var runtimeRelative=Path.GetRelativePath(source,file);var copied=Path.Combine(stage,runtimeRelative);
                            CodeRuntimeImage.Prepared? prepared;
                            try{prepared=CodeRuntimeImage.PrepareMsysDependency(Scanned(()=>File.ReadAllBytes(copied)));}
                            catch(InvalidDataException error){throw new InvalidDataException("Unsupported installed runtime image: "+runtimeRelative,error);}
                            if(prepared==null)continue;
                            if(prepared.AslrOptIn)Scanned(()=>{File.WriteAllBytes(copied,prepared.Image);return 0;});
                            dependentImages.Add(new{path=runtimeRelative,preparation=prepared});
                        }
                        Directory.CreateDirectory(Path.Combine(stage,"etc"));File.WriteAllText(Path.Combine(stage,"etc","fstab"),"none / cygdrive binary,posix=0,noacl,user 0 0\nnone /tmp usertemp binary,posix=0,noacl 0 0\n");
                        File.WriteAllText(Path.Combine(stage,"etc","nsswitch.conf"),"passwd: files\ngroup: files\ndb_enum: cache\ndb_home: env\ndb_shell: /usr/bin/bash\ndb_gecos: none\n");
                        var name=Environment.UserName;var domain=Environment.UserDomainName;var prefix=userSid[..userSid.LastIndexOf('-')];var rid=uint.Parse(userSid[(userSid.LastIndexOf('-')+1)..]);
                        File.WriteAllText(Path.Combine(stage,"etc","passwd"),$"{name}:*: {196608u+rid}:197121:U-{domain}\\{name},{userSid}:/home/{name}:/usr/bin/bash\n".Replace("*: ","*:"));
                        File.WriteAllText(Path.Combine(stage,"etc","group"),$"None:{prefix}-513:197121:\nUsers:S-1-5-32-545:545:\n");
                    }
                    File.WriteAllText(Path.Combine(stage,"snapshot.json"),JsonSerializer.Serialize(new{source,kind,key,workspaceBinding,inventory,files=files.Length,msysAslr=transformation,msysImports=imports,dependentImages}));
                    CodeSnapshotCompression.Compress(stage,cancellation);
                    // Slow inventory/copy/validation touches only this host's private
                    // staging folder. Serialize the atomic publication, not that work:
                    // another profile must still be able to update/clean its ACLs.
                    using(var coordination=CodeHostCoordination.Acquire(cancellation))
                    {
                        // A scanner may still hold a just-copied program open: the rename is retried briefly before it fails.
                        for(int publish=0;!Directory.Exists(target);publish++)
                        {
                            try{Directory.Move(stage,target);}
                            catch(Exception e)when(e is IOException or UnauthorizedAccessException&&publish<20&&!Directory.Exists(target)){Thread.Sleep(250);}
                        }
                    }
                    // A peer may have published the same validated cache first.
                    // Remove only our unpublished stage; preparation errors still
                    // follow the explicit catch/rethrow path below.
                    if(Directory.Exists(stage)&&Path.GetFullPath(stage).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(CacheRoot))+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))Directory.Delete(stage,true);
                    }
                    catch
                    {
                        if(Directory.Exists(stage)&&Path.GetFullPath(stage).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(CacheRoot))+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))Directory.Delete(stage,true);
                        throw;
                    }
                }
                if(Lease(target))break;
                if(attempt>=2)throw new IOException("The Auto runtime snapshot kept being moved away while it was prepared: "+kind);
                }
                if(!File.Exists(Path.Combine(target,relative)))throw new IOException("Incomplete Auto runtime snapshot: "+kind);
                roots.Add(target);
                if(kind=="git"){paths.Add(Path.Combine(target,"usr","bin"));paths.Add(Path.Combine(target,"ucrt64","bin"));paths.Add(Path.Combine(target,"mingw64","bin"));}
                else paths.Add(target);
                if(Is(entry))
                {
                    selected=Path.GetFullPath(Path.Combine(target,relative));
                }
                if(kind=="git"&&HandoffCandidate)handoff=CodeHandoffPlan.Load(target,Path.Combine(target,relative));
            }
        }
        PruneOnce();
        return new(selected,roots.ToArray(),paths.Where(Directory.Exists).ToArray()){Handoff=handoff};
    }
    const string LeaseName=".in-use";
    static readonly Dictionary<string,(FileStream Lease,DateTime Touched)> leases=new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Holds a snapshot for the rest of this process: an open handle to its lease file. Windows refuses to rename
    /// a folder while a file in it is open, so no other Mason process can take the snapshot over (TakeOverGitSnapshot) or
    /// prune it (Prune) while this one may still run commands from it. The lease file's time records the last use (at
    /// most hourly). Only this user can open it, so a sandboxed command cannot hold it to block another project. False when
    /// the snapshot went away before it was leased. Called under the gate.</summary>
    static bool Lease(string target)
    {
        var path=Path.Combine(target,LeaseName);
        if(leases.TryGetValue(target,out var held))
        {
            if(DateTime.UtcNow-held.Touched>TimeSpan.FromHours(1)){try{File.SetLastWriteTimeUtc(held.Lease.SafeFileHandle,DateTime.UtcNow);}catch(IOException){}leases[target]=(held.Lease,DateTime.UtcNow);}
            return true;
        }
        try
        {
            var security=new System.Security.AccessControl.FileSecurity();security.SetAccessRuleProtection(true,false);
            using(var user=System.Security.Principal.WindowsIdentity.GetCurrent())security.AddAccessRule(new(user.User!,System.Security.AccessControl.FileSystemRights.FullControl,System.Security.AccessControl.AccessControlType.Allow));
            var lease=new FileInfo(path).Create(FileMode.OpenOrCreate,System.Security.AccessControl.FileSystemRights.Read|System.Security.AccessControl.FileSystemRights.Write|System.Security.AccessControl.FileSystemRights.Synchronize,FileShare.ReadWrite,1,FileOptions.None,security);
            try{File.SetLastWriteTimeUtc(lease.SafeFileHandle,DateTime.UtcNow);}catch(IOException){}
            leases[target]=(lease,DateTime.UtcNow);
            return true;
        }
        catch(Exception error) when(error is DirectoryNotFoundException or FileNotFoundException){return false;}
    }
    /// <summary>Checks only: lets go of this process's leases, as if it had exited.</summary>
    internal static void ReleaseLeasesForChecks(){lock(gate){foreach(var held in leases.Values)held.Lease.Dispose();leases.Clear();}}
    static int pruned;
    /// <summary>Once per process, in the background, after this process leased what it uses.</summary>
    static void PruneOnce()
    {
        if(Interlocked.Exchange(ref pruned,1)!=0||Environment.GetEnvironmentVariable("MASON_SANDBOX_CLEANUP")=="0")return;
        _=Task.Run(()=>{try{Prune(TimeSpan.FromDays(14),TimeSpan.FromDays(1));}catch(Exception error) when(error is IOException or UnauthorizedAccessException or JsonException){}});
    }
    [System.Text.RegularExpressions.GeneratedRegex("^(python|node|git|dotnet|pwsh)-[0-9a-f]{16,64}$")] private static partial System.Text.RegularExpressions.Regex SnapshotName();
    /// <summary>Removes runtime snapshots nobody uses: one not used for <paramref name="unused"/>, and one replaced by a
    /// newer snapshot of the same runtime (and, for Git, the same project) and not used for <paramref name="replaced"/>.
    /// Also stages a preparation left behind a day ago, and what an earlier prune could not finish. A snapshot is first
    /// renamed out of the way, which Windows refuses while any file in it is open (a lease, a running program), so one in
    /// use is never removed; a process that finds its snapshot gone makes it again. Returns the snapshots removed.</summary>
    internal static IReadOnlyList<string> Prune(TimeSpan unused,TimeSpan replaced)
    {
        var root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(CacheRoot));var removed=new List<string>();
        if(!Directory.Exists(root))return removed;
        var snapshots=new List<(string Path,string Group,DateTime Used)>();
        foreach(var folder in Directory.EnumerateDirectories(root))
        {
            var name=Path.GetFileName(folder);
            if((File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0)continue;
            if(name.StartsWith("retired-",StringComparison.Ordinal)){RemoveTree(folder);continue;}
            if(name.Contains(".staging-",StringComparison.Ordinal)){if(DateTime.UtcNow-Directory.GetLastWriteTimeUtc(folder)>TimeSpan.FromDays(1))Retire(folder);continue;}
            if(!SnapshotName().IsMatch(name))continue;
            lock(gate)if(leases.ContainsKey(folder))continue;
            string group=name[..name.IndexOf('-')];DateTime used=Directory.GetLastWriteTimeUtc(folder);
            try
            {
                var record=Path.Combine(folder,"snapshot.json");
                using var document=JsonDocument.Parse(File.ReadAllText(record));var r=document.RootElement;
                group=r.GetProperty("kind").GetString()+"|"+r.GetProperty("source").GetString()+"|"+(r.TryGetProperty("workspaceBinding",out var binding)?binding.ToString():"");
                used=File.GetLastWriteTimeUtc(record);
            }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException){}
            var lease=Path.Combine(folder,LeaseName);
            if(File.Exists(lease)){var touched=File.GetLastWriteTimeUtc(lease);if(touched>used)used=touched;}
            snapshots.Add((folder,group,used));
        }
        foreach(var group in snapshots.GroupBy(s=>s.Group,StringComparer.OrdinalIgnoreCase))
        {
            var newest=group.Max(s=>s.Used);
            foreach(var snapshot in group)
            {
                var idle=DateTime.UtcNow-snapshot.Used;
                if((idle>unused||snapshot.Used<newest&&idle>replaced)&&Retire(snapshot.Path))removed.Add(snapshot.Path);
            }
        }
        return removed;
    }
    /// <summary>Renames a folder directly under the snapshot cache out of the way, then deletes it. False when it is in use.</summary>
    static bool Retire(string folder)
    {
        var root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(CacheRoot));var full=Path.GetFullPath(folder);
        if(!string.Equals(Path.GetDirectoryName(full),root,StringComparison.OrdinalIgnoreCase))return false;
        var retired=Path.Combine(root,"retired-"+Guid.NewGuid().ToString("N"));
        try{Directory.Move(full,retired);}catch(Exception error) when(error is IOException or UnauthorizedAccessException){return false;}
        RemoveTree(retired);
        return true;
    }
    /// <summary>Deletes a retired folder under the snapshot cache: read-only copies included, links removed, never followed.
    /// What a scanner still holds is left for the next prune.</summary>
    static void RemoveTree(string folder)
    {
        var root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(CacheRoot));
        if(!Path.GetFullPath(folder).StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))return;
        try
        {
            foreach(var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                if((entry.Attributes&FileAttributes.ReadOnly)!=0)entry.Attributes&=~FileAttributes.ReadOnly;
                if(entry is DirectoryInfo directory&&(directory.Attributes&FileAttributes.ReparsePoint)==0)RemoveTree(directory.FullName);
                else entry.Delete();
            }
            Directory.Delete(folder);
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException){}
    }
    /// <summary>A malware scanner reads every file just copied into a snapshot and may hold it for a moment: a sharing
    /// violation is retried for up to 5 seconds before it fails the preparation.</summary>
    static T Scanned<T>(Func<T> action)
    {
        for(int attempt=0;;attempt++)
        {
            try{return action();}
            catch(IOException e)when(attempt<20&&(e.HResult&0xFFFF) is 32 or 33){Thread.Sleep(250);}
        }
    }
    const string MsysImage=@"usr\bin\msys-2.0.dll";
    /// <summary>Moves this project's snapshot of the same Git install, made by another Mason build, to the stage, and
    /// returns its prepared dependent images (they depend only on the install). Null when there is none or it is in use.</summary>
    static JsonElement[]? TakeOverGitSnapshot(string source,string workspaceBinding,string inventory,string target,string stage)
    {
        if(!Directory.Exists(CacheRoot))return null;
        foreach(var candidate in Directory.EnumerateDirectories(CacheRoot,"git-*"))
        {
            if(candidate.Contains(".staging-",StringComparison.Ordinal)||Path.GetFullPath(candidate).Equals(Path.GetFullPath(target),StringComparison.OrdinalIgnoreCase))continue;
            try
            {
                JsonElement[] dependents;
                using(var record=JsonDocument.Parse(File.ReadAllText(Path.Combine(candidate,"snapshot.json"))))
                {
                    var root=record.RootElement;
                    if(root.GetProperty("source").GetString()!=source||root.GetProperty("workspaceBinding").GetString()!=workspaceBinding||!root.TryGetProperty("inventory",out var known)||known.GetString()!=inventory)continue;
                    dependents=root.GetProperty("dependentImages").EnumerateArray().Select(e=>e.Clone()).ToArray();
                }
                Directory.Move(candidate,stage);
                File.Delete(Path.Combine(stage,"snapshot.json"));
                return dependents;
            }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException){}
        }
        return null;
    }
    static string? Find(string name)
    {
        foreach(var path in (Environment.GetEnvironmentVariable("PATH")??"").Split(Path.PathSeparator))
        {
            if(!Path.IsPathFullyQualified(path.Trim('"')))continue;var file=Path.Combine(path.Trim('"'),name);if(File.Exists(file))return Path.GetFullPath(file);
        }
        return null;
    }
    static IEnumerable<string> Inventory(string root,string kind,CancellationToken cancellation)
    {
        var pending=new Stack<string>();pending.Push(root);int count=0;long bytes=0;
        while(pending.Count>0)
        {
            var directory=pending.Pop();if((File.GetAttributes(directory)&FileAttributes.ReparsePoint)!=0)throw new UnauthorizedAccessException("Runtime source directories cannot be links.");
            foreach(var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellation.ThrowIfCancellationRequested();var attributes=File.GetAttributes(entry);if((attributes&FileAttributes.ReparsePoint)!=0)continue;
                var relative=Path.GetRelativePath(root,entry).Replace('\\','/');var parts=relative.Split('/');
                // Installed roots may contain user configuration. Only runtime files belong in snapshots.
                var leaf=Path.GetFileName(entry);
                // A read-only staged SDK is not the machine's MSI installation.
                // Carrying this marker makes even --info initialize the host installer.
                // Omit only the installation-mode marker; never alter installed files.
                if(kind=="dotnet"&&parts.Length==5&&parts[0]=="metadata"&&parts[1]=="workloads"&&parts[3]=="installertype"&&parts[4]=="msi")continue;
                if(leaf.StartsWith(".env",StringComparison.OrdinalIgnoreCase)||leaf.Equals(".npmrc",StringComparison.OrdinalIgnoreCase)||
                    leaf.StartsWith("id_rsa",StringComparison.OrdinalIgnoreCase)||leaf.StartsWith("id_ed25519",StringComparison.OrdinalIgnoreCase)||
                    new[]{".pem",".key",".pfx",".p12"}.Contains(Path.GetExtension(entry),StringComparer.OrdinalIgnoreCase)&&!(kind=="python"&&relative=="Lib/site-packages/pip/_vendor/certifi/cacert.pem"))continue;
                if(parts.Length==1&&(attributes&FileAttributes.Directory)==0&&kind is "python" or "node")
                {
                    var extension=Path.GetExtension(entry);
                    if(!new[]{".exe",".dll",".zip",".txt",".md",".cmd",".ps1"}.Contains(extension,StringComparer.OrdinalIgnoreCase)&&
                        !new[]{"LICENSE","npm","npx","corepack"}.Contains(parts[0],StringComparer.OrdinalIgnoreCase))continue;
                }
                bool allowed=kind switch
                {
                    "python"=>!parts.Any(p=>p is "__pycache__" or "test" or "idlelib" or "turtledemo")&&(parts.Length==1||parts[0] is "Lib" or "DLLs")&&(!parts.Contains("site-packages")||parts.Length==2||parts.Length>=3&&(parts[2]=="pip"||parts[2].StartsWith("pip-",StringComparison.Ordinal)&&parts[2].EndsWith(".dist-info",StringComparison.Ordinal))),
                    "node"=>parts.Length==1||parts[0]=="node_modules"&&(parts.Length<2||parts[1] is "npm" or "corepack"),
                    "git"=>(parts[0] is "usr" or "ucrt64" or "mingw64")&&(parts.Length<2||parts[1] is "bin" or "lib" or "libexec")||parts.Length==1&&parts[0].EndsWith(".txt",StringComparison.OrdinalIgnoreCase),
                    "dotnet"=>parts.Length==1&&(leaf=="dotnet.exe"||leaf.EndsWith(".txt",StringComparison.OrdinalIgnoreCase))||parts[0] is "sdk" or "shared" or "host" or "packs" or "templates" or "sdk-manifests" or "metadata",
                    "pwsh"=>!leaf.EndsWith("profile.ps1",StringComparison.OrdinalIgnoreCase)&&!leaf.Equals("powershell.config.json",StringComparison.OrdinalIgnoreCase)&&(parts.Length==1||parts[0] is "Modules" or "en-US" or "ref" or "Schemas"),
                    _=>false
                };
                if(!allowed)continue;
                if((attributes&FileAttributes.Directory)!=0){pending.Push(entry);continue;}
                if(++count>40000||(bytes+=new FileInfo(entry).Length)>2L*1024*1024*1024)throw new InvalidDataException("Installed runtime snapshot exceeds the bounded file/size limit.");
                yield return entry;
            }
        }
    }
}
