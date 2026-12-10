using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text.Json;
using Mason.Code;

static class CodingSandboxChecks
{
    public static async Task Run(string root, Action<bool,string> check)
    {
        if(!OperatingSystem.IsWindows())return;
        var area=Path.Combine(root,"isolation");var workspace=Path.Combine(area,"workspace");var outside=Path.Combine(area,"outside");var cache=Path.Combine(area,"runtime-cache");Directory.CreateDirectory(workspace);Directory.CreateDirectory(outside);
        // A plain AppContainer passes the app-container check for this broad grant; the restricted token must still refuse it.
        var ordinaryPackages=new System.Security.Principal.SecurityIdentifier("S-1-15-2-1");
        var outsideAcl=new DirectoryInfo(outside).GetAccessControl();outsideAcl.AddAccessRule(new FileSystemAccessRule(ordinaryPackages,FileSystemRights.Modify,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));new DirectoryInfo(outside).SetAccessControl(outsideAcl);
        var sentinel=Path.Combine(outside,"sentinel.txt");File.WriteAllText(sentinel,"outside-protected");var before=File.ReadAllBytes(sentinel);
        var aclBefore=new FileInfo(sentinel).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        var ambient=Path.Combine(area,"ambient");Directory.CreateDirectory(ambient);var ambientAcl=new DirectoryInfo(ambient).GetAccessControl();ambientAcl.AddAccessRule(new FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier("S-1-15-2-2"),FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));new DirectoryInfo(ambient).SetAccessControl(ambientAcl);var ambientFile=Path.Combine(ambient,"ambient.txt");File.WriteAllText(ambientFile,"ambient-original");
        var probeSource=Environment.GetEnvironmentVariable("MASON_SANDBOX_PROBE");
        if(string.IsNullOrEmpty(probeSource)||!File.Exists(probeSource))throw new InvalidOperationException("Build scripts/Build-CodeSandboxProbe.ps1 and set MASON_SANDBOX_PROBE to its executable before running Windows isolation checks.");
        var probe=Path.Combine(workspace,"SandboxNativeProbe.exe");File.Copy(probeSource,probe);
        var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();var port=((IPEndPoint)listener.LocalEndpoint).Port;
        var oldSecret=Environment.GetEnvironmentVariable("MASON_TEST_SECRET");Environment.SetEnvironmentVariable("MASON_TEST_SECRET","fixture-not-a-real-secret");
        CodeCommandResult result;
        try { result=await CodeCommand.Run(probe,[sentinel,ambientFile,port.ToString()],workspace,default,workspace); }
        finally { listener.Stop();Environment.SetEnvironmentVariable("MASON_TEST_SECRET",oldSecret); }
        check(result.ExitCode==0,"native Win32 probe executes inside the strict Windows sandbox: "+result.Output);
        var probeEnvironment=Path.Combine(workspace,"probe-env.txt");string folders=File.Exists(probeEnvironment)?File.ReadAllText(probeEnvironment,System.Text.Encoding.Unicode).ReplaceLineEndings(" | "):"no probe-env.txt";
        using(var data=JsonDocument.Parse(result.Output))foreach(var property in data.RootElement.EnumerateObject())
        {
            // The outside file grants ALL APPLICATION PACKAGES, which a plain AppContainer matches, so reading it is allowed by
            // design (LPAC was dropped so commands get sockets); writing, deleting and renaming it stay refused.
            if(property.Name=="outside_read"){Console.WriteLine("NOTE a file that grants ALL APPLICATION PACKAGES is "+(property.Value.GetBoolean()?"not ":"")+"readable from Auto (plain AppContainer)");continue;}
            check(property.Value.GetBoolean(),"OS sandbox: "+property.Name+(property.Value.GetBoolean()?"":" · "+folders));
        }
        check(File.ReadAllBytes(sentinel).SequenceEqual(before)&&!File.Exists(Path.Combine(outside,"created.txt"))&&!File.Exists(Path.Combine(outside,"moved.txt")),"outside canary bytes and directory inventory remain unchanged");
        check(new FileInfo(sentinel).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access)==aclBefore,"outside canary ACL was not relaxed");
        // §6: one stable identity per project, granted once; later commands add nothing to the folder's ACL.
        var project=CodeSandboxProject.For(workspace);
        string[] PackageRules()=>new DirectoryInfo(workspace).GetAccessControl().GetAccessRules(true,true,typeof(System.Security.Principal.SecurityIdentifier)).Cast<FileSystemAccessRule>().Where(IsPackageRule).Select(r=>r.IdentityReference.Value).Distinct().ToArray();
        int ExplicitRules()=>new DirectoryInfo(workspace).GetAccessControl().GetAccessRules(true,false,typeof(System.Security.Principal.SecurityIdentifier)).Count;
        var packageRules=PackageRules();
        check(packageRules.Length==1&&packageRules[0]==CodeSandboxProject.PackageSid(project.ProfileName)?.Value,"the project keeps one stable sandbox identity on its folder: "+string.Join(", ",packageRules));
        int rulesBefore=ExplicitRules();
        var cmd=CodeCommand.ResolveExecutable("cmd.exe",workspace);
        var again=await CodeCommand.Run(cmd,["/d","/c","echo again> again.txt"],workspace,default,workspace);
        check(again.ExitCode==0&&ExplicitRules()==rulesBefore&&PackageRules().SequenceEqual(packageRules),"later commands reuse the project's grant instead of adding rules: "+again.Output);
        // §6 links: allowed in the project, but never a way to write outside it.
        var link=Path.Combine(workspace,"hardlink.txt");
        if(!CreateHardLink(link,sentinel,IntPtr.Zero))throw new System.ComponentModel.Win32Exception();
        bool fileReadBlocked=false,fileWriteBlocked=false;
        try { new CodeWorkspace(workspace).Read("hardlink.txt"); } catch(UnauthorizedAccessException){fileReadBlocked=true;}
        try { new CodeWorkspace(workspace).Edit("hardlink.txt",CodeProtocol.Hash(before),"outside-protected","bad",(_,_)=>{}); } catch(UnauthorizedAccessException){fileWriteBlocked=true;}
        check(fileReadBlocked&&fileWriteBlocked,"brokered file tools reject hard-link aliases");
        CodeCommandResult throughLink;
        try { throughLink=await CodeCommand.Run(cmd,["/d","/c","echo bad>> hardlink.txt"],workspace,default,workspace); }
        finally { File.Delete(link); }
        check(throughLink.ExitCode!=0&&File.ReadAllBytes(sentinel).SequenceEqual(before),"a hard link to an outside file does not make it writable from the sandbox: "+throughLink.Output);
        var junction=Path.Combine(workspace,"junction");
        var made=await CodeCommand.Run(cmd,["/d","/c","mklink /J "+CodeCommand.Quote(junction)+" "+CodeCommand.Quote(outside)],workspace,default);
        if(made.ExitCode!=0)throw new Exception("Cannot prepare junction fixture: "+made.Output);
        CodeCommandResult throughJunction;
        try { throughJunction=await CodeCommand.Run(cmd,["/d","/c","echo bad> junction\\sentinel.txt & echo new> junction\\made.txt"],workspace,default,workspace); }
        finally { Directory.Delete(junction); }
        check(File.ReadAllBytes(sentinel).SequenceEqual(before)&&!File.Exists(Path.Combine(outside,"made.txt")),"a junction to an outside folder does not make it writable from the sandbox: "+throughJunction.Output);
        await ProjectEscapes(area,outside,cmd,check);
        // cmd's del/dir/move/copy query the drive root's volume information first; volume roots carry no
        // app-container ACE, so without the metadata-only root handle every one stopped with "Access is denied."
        var tidy=await CodeCommand.Run(cmd,["/d","/c","echo x> made.txt & del made.txt & echo y> b.txt & ren b.txt c.txt & move c.txt d.txt & copy d.txt e.txt & del /q d.txt e.txt & mkdir tidy & echo z> tidy\\f.txt & del /q tidy\\*.txt & rmdir tidy & dir /b"],workspace,default,workspace);
        check(tidy.ExitCode==0&&!new[]{"made.txt","b.txt","c.txt","d.txt","e.txt","tidy"}.Any(n=>Path.Exists(Path.Combine(workspace,n))),"cmd del, ren, move, copy, rmdir and dir work inside the Auto workspace: "+tidy.Output);
        var driveRoot=Path.GetPathRoot(workspace)!;
        var rootListing=await CodeCommand.Run(cmd,["/d","/c","dir /b "+CodeCommand.Quote(driveRoot)],workspace,default,workspace);
        // The handle itself lists nothing. Listing the root's names is the sandbox setup's own entry (CodeSandboxFolders).
        if(CodeSandboxFolders.Granted(driveRoot))check(rootListing.ExitCode==0,"with the sandbox setup Auto lists the names in the drive root: "+rootListing.Output);
        else check(rootListing.ExitCode!=0,"the volume root handle does not let Auto list the drive root: "+rootListing.Output);
        var outsideDelete=await CodeCommand.Run(cmd,["/d","/c","del /q "+CodeCommand.Quote(sentinel)+" & ren "+CodeCommand.Quote(sentinel)+" renamed.txt"],workspace,default,workspace);
        check(File.Exists(sentinel)&&File.ReadAllBytes(sentinel).SequenceEqual(before)&&!File.Exists(Path.Combine(outside,"renamed.txt")),"cmd del and ren still cannot touch files outside the workspace: "+outsideDelete.Output);
        var powerShell=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"WindowsPowerShell","v1.0","powershell.exe");
        // Without the sandbox setup Windows PowerShell 5.1 is refused before it starts; with it, ShellSandboxChecks runs it.
        if(!CodeSandboxTools.WindowsPowerShellAutoAvailable)
        {
            bool unsupportedPowerShell=false;
            try { await CodeCommand.Run(powerShell,["-NoLogo","-NoProfile","-NonInteractive","-Command","Write-Output 'must-not-run'"],workspace,default,workspace); } catch(UnauthorizedAccessException){unsupportedPowerShell=true;}
            check(unsupportedPowerShell,"Windows PowerShell without the sandbox setup fails closed rather than disabling logging or bypassing Auto");
        }
        await CodingRuntimeChecks.Run(root,check);
        check(File.ReadAllText(ambientFile)=="ambient-original","broad restricted-app ACL does not bypass workspace write isolation");
        using var cancelled=new CancellationTokenSource(TimeSpan.FromMilliseconds(1200));bool stopped=false;
        try { await CodeCommand.Run(probe,["sleep"],workspace,cancelled.Token,workspace); } catch(OperationCanceledException){stopped=true;}
        check(stopped,"Auto command cancellation retains the job-managed process boundary");
        // §8: a process cannot leave the command's job, and one that starts its own process group still ends with it.
        var breakaway=await CodeCommand.Run(probe,["breakaway"],workspace,default,workspace);
        check(breakaway.ExitCode==0&&(CodeCommand.SandboxLimitFlags&0x1800)==0,"a sandboxed process cannot break away from the command's job: exit "+breakaway.ExitCode);
        var detach=await CodeCommand.Run(probe,["detach"],workspace,default,workspace);
        var pidFile=Path.Combine(workspace,"detached.txt");int detachedPid=File.Exists(pidFile)?int.Parse(File.ReadAllText(pidFile)):0;
        bool ended=false;
        for(int i=0;i<50&&detachedPid!=0&&!ended;i++){try{using var p=System.Diagnostics.Process.GetProcessById(detachedPid);ended=p.HasExited;}catch(ArgumentException){ended=true;}if(!ended)await Task.Delay(100);}
        check(detach.ExitCode==0&&detachedPid!=0&&ended,"a detached child in its own process group is killed when the command ends: pid "+detachedPid);
        // §5: secret variables match by name part, so ordinary names that only contain a secret word stay.
        check(CodeSandboxSecrets.Secret("GITHUB_TOKEN")&&CodeSandboxSecrets.Secret("AWS_SECRET_ACCESS_KEY")&&CodeSandboxSecrets.Secret("npm_config_authToken".Replace("authToken","auth"))&&CodeSandboxSecrets.Secret("DB_PASSWD")&&CodeSandboxSecrets.Secret("SSH_AUTH_SOCK")&&CodeSandboxSecrets.Secret("OPENAI_APIKEY"),"secret variables are found by name part");
        check(!CodeSandboxSecrets.Secret("GIT_AUTHOR_NAME")&&!CodeSandboxSecrets.Secret("KEYBOARD")&&!CodeSandboxSecrets.Secret("PASSAGE_DIR")&&!CodeSandboxSecrets.Secret("TOKENIZERS_PARALLELISM"),"names that only contain a secret word are kept");
    }
    /// <summary>§1-§5 escape checks on a project the sandbox has never seen: links present at the first grant,
    /// protected paths, hidden paths, secret variables, reads outside, the persistent home and refused writes.</summary>
    static async Task ProjectEscapes(string area,string outside,string cmd,Action<bool,string> check)
    {
        var fresh=Path.Combine(area,"fresh");Directory.CreateDirectory(Path.Combine(fresh,".git","hooks"));
        var config=Path.Combine(fresh,".git","config");File.WriteAllText(config,"[core]\n");
        var linked=Path.Combine(outside,"linked.txt");File.WriteAllText(linked,"linked-original");
        if(!CreateHardLink(Path.Combine(fresh,"linked.txt"),linked,IntPtr.Zero))throw new System.ComponentModel.Win32Exception();
        File.WriteAllText(Path.Combine(fresh,"secret.env"),"TOKEN=fixture");
        var oldSettings=CodeSandboxProject.SettingsRoot;var settings=Path.Combine(area,"settings");Directory.CreateDirectory(settings);
        var oldToken=Environment.GetEnvironmentVariable("MASON_FIXTURE_TOKEN");var oldKey=Environment.GetEnvironmentVariable("MASON_FIXTURE_API_KEY");
        CodeSandboxProject.SettingsRoot=settings;
        Environment.SetEnvironmentVariable("MASON_FIXTURE_TOKEN","passed-through");Environment.SetEnvironmentVariable("MASON_FIXTURE_API_KEY","must-be-filtered");
        try
        {
            CodeSandboxRoots.Hide(settings,fresh,"secret.env");CodeSandboxRoots.PassVariable(settings,fresh,"MASON_FIXTURE_TOKEN");
            Task<CodeCommandResult> Sandboxed(string line)=>CodeCommand.Run(cmd,["/d","/c",line],fresh,default,fresh);
            var first=await Sandboxed("echo bad>> linked.txt");
            check(first.ExitCode!=0&&File.ReadAllText(linked)=="linked-original","a hard link present at the project's first grant is denied, not made writable: "+first.Output);
            var protect=await Sandboxed("echo x> .git\\hooks\\pre-commit & echo y>> .git\\config & mkdir .mason & echo z> .envrc & mkdir .vscode & echo ok");
            check(protect.ExitCode==0&&!File.Exists(Path.Combine(fresh,".git","hooks","pre-commit"))&&File.ReadAllText(config)=="[core]\n","git hooks and config cannot be written from the sandbox: "+protect.Output);
            check(!Path.Exists(Path.Combine(fresh,".mason"))&&!Path.Exists(Path.Combine(fresh,".envrc"))&&!Path.Exists(Path.Combine(fresh,".vscode"))&&protect.Output.Contains("[Sandbox:"),"protected paths a command creates are removed and the command is told: "+protect.Output);
            var protectFinding=CodeSandboxFailure.Detect("mkdir .mason",protect.Output,fresh,refused:protect.Refused);
            check(protect.Refused is { Count: > 0 } undone&&undone.Any(p=>p.EndsWith(".mason",StringComparison.OrdinalIgnoreCase))&&protectFinding is { Folder: null }&&protectFinding.Detail.Contains("may not change")&&CodeSandboxFailure.Choices(protectFinding,false).SequenceEqual(CodeSandboxFailure.BlockedChoices),"a command that needed protected paths gets the usual question to run outside the sandbox: "+protectFinding?.Detail);
            var gitGone=await Sandboxed("rmdir /s /q .git & ren .git moved");
            check(Directory.Exists(Path.Combine(fresh,".git"))&&File.ReadAllText(config)=="[core]\n"&&!Directory.Exists(Path.Combine(fresh,"moved")),"the sandbox cannot delete or rename .git: "+gitGone.Output);
            var hidden=await Sandboxed("type secret.env");
            check(hidden.ExitCode!=0&&!hidden.Output.Contains("TOKEN=fixture"),"a path hidden for the project cannot be read from the sandbox: "+hidden.Output);
            var env=await Sandboxed("echo [%MASON_FIXTURE_TOKEN%] [%MASON_FIXTURE_API_KEY%]");
            check(env.Output.Contains("[passed-through]")&&env.Output.Contains("[%MASON_FIXTURE_API_KEY%]"),"secret-named variables are removed unless the project passes them through: "+env.Output);
            var profile=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var profileRead=await Sandboxed("dir /b "+CodeCommand.Quote(profile));
            var dataRead=await Sandboxed("dir /b "+CodeCommand.Quote(CodeSandboxProject.DataRoot));
            // Names in the folders above the project may be listed (Windows resolves short-style names that way); contents stay closed.
            var sshRead=await Sandboxed("dir /b "+CodeCommand.Quote(Path.Combine(profile,".ssh")));
            check(dataRead.ExitCode!=0&&(sshRead.ExitCode!=0||!Directory.Exists(Path.Combine(profile,".ssh"))),"the sandbox cannot list Mason's data or the user's SSH folder: "+dataRead.Output+" | "+sshRead.Output);
            var home=CodeSandboxProject.For(fresh).Profile;
            await Sandboxed("echo kept> \"%USERPROFILE%\\keep.txt\"");
            var kept=await Sandboxed("type \"%USERPROFILE%\\keep.txt\"");
            check(kept.Output.Contains("kept")&&File.Exists(Path.Combine(home,"keep.txt"))&&!CodeSandboxProject.Within(fresh,home),"the project's sandbox home is outside the project and keeps files between commands: "+kept.Output);
            var target=Path.Combine(outside,"refused.txt");
            var refused=await Sandboxed("echo bad> "+CodeCommand.Quote(target));
            check(!File.Exists(target)&&refused.Refused is { Count: > 0 } paths&&paths.Any(p=>p.Equals(target,StringComparison.OrdinalIgnoreCase)),"the sandbox records the exact path of a refused write: "+string.Join(", ",refused.Refused??[]));
            var finding=CodeSandboxFailure.Detect("echo",refused.Output,fresh,refused:refused.Refused);
            var offer=finding==null?"":CodeSandboxFailure.Choices(finding,false)[0];
            check(finding?.Folder is { } folder&&folder.Equals(outside,StringComparison.OrdinalIgnoreCase)&&offer=="Allow writing to "+folder+" for this project","a refused write asks to allow writing to its folder for this project: "+offer);
            CodeSandboxRoots.AllowFolder(settings,fresh,outside);
            var allowed=await Sandboxed("echo ok> "+CodeCommand.Quote(target));
            check(allowed.ExitCode==0&&File.Exists(target),"a folder allowed for the project becomes writable for its commands: "+allowed.Output);
            CodeSandboxRoots.RemoveFolder(settings,fresh,outside);File.Delete(target);
            var revoked=await Sandboxed("echo bad> "+CodeCommand.Quote(target));
            check(!File.Exists(target),"removing the folder takes the write access away again: "+revoked.Output);
        }
        finally
        {
            CodeSandboxProject.SettingsRoot=oldSettings;
            Environment.SetEnvironmentVariable("MASON_FIXTURE_TOKEN",oldToken);Environment.SetEnvironmentVariable("MASON_FIXTURE_API_KEY",oldKey);
        }
    }
    [System.Runtime.Versioning.SupportedOSPlatform("windows")] static bool IsPackageRule(FileSystemAccessRule rule)=>rule.IdentityReference.Value.StartsWith("S-1-15-2-");
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool CreateHardLink(string link,string target,IntPtr security);
}

