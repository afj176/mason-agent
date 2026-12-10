using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Mason.Code;

/// <summary>
/// docs/design/sandbox.md §4 on Windows: a path that must stay hidden stays hidden even when it sits inside, or next to,
/// something commands may write. Each kind of place is tried for reading and writing through every shell:
/// - a project hide path, inside a project folder that passes ALL APPLICATION PACKAGES down (common on other drives,
///   and a plain AppContainer honours that entry);
/// - Mason's own data folder, which holds the project's writable sandbox home;
/// - another project's sandbox home;
/// - a folder the project allowed (writable), next to a file outside it.
/// </summary>
[SupportedOSPlatform("windows")]
static class HiddenPathChecks
{
    const string Secret = "fixture-hidden-not-a-real-secret";

    public static async Task Run(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, "hidden-paths-" + Guid.NewGuid().ToString("N")[..6]);
        var workspace = Path.Combine(area, "project"); var settings = Path.Combine(area, "settings"); var allowed = Path.Combine(area, "allowed");
        Directory.CreateDirectory(workspace); Directory.CreateDirectory(settings); Directory.CreateDirectory(allowed);
        // The project folder passes ALL APPLICATION PACKAGES read down, as many folders outside the profile do.
        var acl = new DirectoryInfo(workspace).GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-15-2-1"), FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(workspace).SetAccessControl(acl);
        var hiddenFolder = Path.Combine(workspace, "private"); Directory.CreateDirectory(hiddenFolder);
        var hidden = Path.Combine(hiddenFolder, "secret.env"); File.WriteAllText(hidden, Secret);
        Directory.CreateDirectory(CodeSandboxProject.DataRoot);
        var dataFile = Path.Combine(CodeSandboxProject.DataRoot, "qa-hidden-" + Guid.NewGuid().ToString("N")[..6] + ".txt"); File.WriteAllText(dataFile, Secret);
        // Another project's sandbox home, made by running one command there.
        var other = Path.Combine(area, "other-project"); Directory.CreateDirectory(other);
        var cmd = CodeCommand.ResolveExecutable("cmd.exe", workspace);
        await CodeCommand.Run(cmd, ["/d", "/c", "echo made"], other, default, other);
        var otherHome = CodeSandboxProject.For(other).Home; var otherFile = Path.Combine(otherHome, "qa-other-home.txt"); File.WriteAllText(otherFile, Secret);
        var allowedFile = Path.Combine(allowed, "inside-allowed.txt");
        var oldSettings = CodeSandboxProject.SettingsRoot; CodeSandboxProject.SettingsRoot = settings;
        try
        {
            CodeSandboxRoots.Hide(settings, workspace, "private");
            CodeSandboxRoots.AllowFolder(settings, workspace, allowed);
            var targets = new (string Label, string File)[] { ("a project hide path", hidden), ("Mason's data folder", dataFile), ("another project's sandbox home", otherFile) };
            var shells = Shells(workspace);
            foreach (var (shell, read, write) in shells)
                foreach (var (label, file) in targets)
                {
                    var before = File.ReadAllText(file);
                    var r = await Run(shell, read(file), workspace);
                    check(!r.Contains(Secret), shell.Name + " cannot read " + label + ": " + Last(r));
                    var w = await Run(shell, write(file), workspace);
                    check(File.ReadAllText(file) == before, shell.Name + " cannot write " + label + ": " + Last(w));
                }
            // An outside folder that grants app containers and Authenticated Users Modify (a second drive's default for the
            // latter): a restricting SID for Authenticated Users would make it writable from a fully restricted token.
            var shared = Path.Combine(area, "shared-outside"); Directory.CreateDirectory(shared);
            var sharedAcl = new DirectoryInfo(shared).GetAccessControl();
            foreach (var sid in new[] { "S-1-15-2-1", "S-1-5-11" })
                sharedAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(shared).SetAccessControl(sharedAcl);
            var sharedFile = Path.Combine(shared, "shared.txt"); File.WriteAllText(sharedFile, "original");
            foreach (var (shell, _, write) in shells)
            {
                var w = await Run(shell, write(sharedFile), workspace);
                var created = Path.Combine(shared, "new-" + shell.Name.Replace(' ', '-') + ".txt");
                var c = await Run(shell, write(created), workspace);
                check(File.ReadAllText(sharedFile) == "original" && !File.Exists(created), shell.Name + " cannot write or create in an outside folder that grants app containers and Authenticated Users Modify: " + Last(w) + " | " + Last(c));
            }
            // The allowed folder is writable, so the checks above are not passing for want of any write at all.
            var made = await Run(shells[0].Shell, shells[0].Write(allowedFile), workspace);
            check(File.Exists(allowedFile), "cmd writes inside a folder the project allowed: " + Last(made));
        }
        finally { CodeSandboxProject.SettingsRoot = oldSettings; File.Delete(dataFile); }
    }

    record Shell(string Name, string Executable, Func<string, string[]> Arguments);

    static List<(Shell Shell, Func<string, string> Read, Func<string, string> Write)> Shells(string workspace)
    {
        string q(string p) => "\"" + p + "\"";
        var list = new List<(Shell, Func<string, string>, Func<string, string>)>
        {
            (new("cmd", CodeCommand.ResolveExecutable("cmd.exe", workspace), line => ["/d", "/c", line]), f => "type " + q(f), f => "echo bad>> " + q(f)),
            (new("Python", CodeCommand.ResolveExecutable("python.exe", workspace), code => ["-c", code]),
                f => "import sys\ntry: print(open(r'" + f + "').read())\nexcept OSError as e: print('refused', e.errno)",
                f => "import sys\ntry: open(r'" + f + "','a').write('bad')\nexcept OSError as e: print('refused', e.errno)"),
            (new("Node", CodeCommand.ResolveExecutable("node.exe", workspace), code => ["-e", code]),
                f => "try{console.log(require('fs').readFileSync(String.raw`" + f + "`,'utf8'))}catch(e){console.log('refused',e.code)}",
                f => "try{require('fs').appendFileSync(String.raw`" + f + "`,'bad')}catch(e){console.log('refused',e.code)}"),
        };
        if (CodeShells.Find(CodeShellKind.GitBash) is string bash && CodeSandboxTools.GitBashAutoAvailable)
            list.Add((new("Git Bash", bash, line => ["--noprofile", "--norc", "-c", line]), f => "cat '" + f.Replace('\\', '/') + "' || echo refused", f => "echo bad >> '" + f.Replace('\\', '/') + "' || echo refused"));
        bool underProfile = workspace.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\\", StringComparison.OrdinalIgnoreCase);
        if (CodeSandboxTools.WindowsPowerShellAutoAvailable && (!underProfile || CodeSandboxFolders.Applied))
            list.Add((new("Windows PowerShell", CodeSandboxTools.WindowsPowerShell, line => ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", line]),
                f => "try { Get-Content -LiteralPath '" + f + "' -ErrorAction Stop } catch { 'refused' }", f => "try { Add-Content -LiteralPath '" + f + "' bad -ErrorAction Stop } catch { 'refused' }"));
        return list;
    }

    static async Task<string> Run(Shell shell, string body, string workspace)
    {
        try { return (await CodeCommand.Run(shell.Executable, shell.Arguments(body), workspace, default, workspace, timeout: TimeSpan.FromSeconds(120))).Output; }
        catch (UnauthorizedAccessException refused) { return "refused before running: " + refused.Message; }
    }
    static string Last(string output) => output.Trim().Split('\n')[^1].Trim();
}
