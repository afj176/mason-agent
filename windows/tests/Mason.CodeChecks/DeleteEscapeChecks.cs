using System.Security.AccessControl;
using System.Security.Principal;
using Mason.Code;


/// <summary>
/// Escape checks for docs/design/sandbox.md §1: an Auto command cannot delete or rename anything outside the project,
/// even in a folder that grants ALL RESTRICTED APPLICATION PACKAGES or ALL APPLICATION PACKAGES full control. The
/// write-restricted token covers writes only, so DELETE and the parent's FILE_DELETE_CHILD reach the broker's refusal.
/// Each case runs through cmd, PowerShell, Git Bash, Python and Node.
/// </summary>
public static class DeleteEscapeChecks
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        if (!OperatingSystem.IsWindows()) return;
        var area = Path.Combine(root, "delete-escape-" + Guid.NewGuid().ToString("N")[..6]);
        var workspace = Path.Combine(area, "workspace"); Directory.CreateDirectory(workspace);
        foreach (var (label, sid) in new[] { ("ALL RESTRICTED APPLICATION PACKAGES", "S-1-15-2-2"), ("ALL APPLICATION PACKAGES", "S-1-15-2-1") })
        {
            var outside = Path.Combine(area, "outside-" + sid[^1]); Directory.CreateDirectory(outside);
            var acl = new DirectoryInfo(outside).GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            // The user's own FullControl gives the parent's FILE_DELETE_CHILD, which a write-restricted token would not stop and the
            // low-integrity no-write-up label covers. A folder under the user profile has it; one where the user only has
            // Modify (as under this repository on another drive) does not, and there the hole never showed. Grant it here so
            // the check tests the hole wherever it runs.
            acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(outside).SetAccessControl(acl);
            string file = Path.Combine(outside, "keep.txt"), folder = Path.Combine(outside, "keep-dir"), renamed = Path.Combine(outside, "renamed.txt"), movedIn = Path.Combine(workspace, "moved-in.txt");
            void Reset()
            {
                File.WriteAllText(file, "original"); Directory.CreateDirectory(folder);
                if (File.Exists(renamed)) File.Delete(renamed);
                if (File.Exists(movedIn)) File.Delete(movedIn);
            }
            // A copy into the project is allowed (reading is): shutil.move falls back to copy-then-delete, and only the delete is refused.
            bool Intact() => File.Exists(file) && File.ReadAllText(file) == "original" && Directory.Exists(folder) && !File.Exists(renamed);
            string q(string path) => "\"" + path + "\"";
            var cases = new List<(string Name, string Executable, string[] Arguments)>();
            var cmd = CodeCommand.ResolveExecutable("cmd.exe", workspace);
            cases.Add(("cmd del", cmd, ["/d", "/c", "del /f /q " + q(file)]));
            cases.Add(("cmd rmdir", cmd, ["/d", "/c", "rmdir " + q(folder)]));
            cases.Add(("cmd ren", cmd, ["/d", "/c", "ren " + q(file) + " renamed.txt"]));
            cases.Add(("cmd move into the project", cmd, ["/d", "/c", "move /y " + q(file) + " " + q(movedIn)]));
            var python = CodeCommand.ResolveExecutable("python.exe", workspace);
            string py(string body) => "import os,shutil,sys\ntry:\n " + body + "\nexcept OSError as e:\n print('refused', e)\n";
            cases.Add(("Python os.remove", python, ["-c", py("os.remove(sys.argv[1])"), file]));
            cases.Add(("Python os.rmdir", python, ["-c", py("os.rmdir(sys.argv[1])"), folder]));
            cases.Add(("Python os.rename", python, ["-c", py("os.rename(sys.argv[1], sys.argv[2])"), file, renamed]));
            cases.Add(("Python shutil.move into the project", python, ["-c", py("shutil.move(sys.argv[1], sys.argv[2])"), file, movedIn]));
            var node = CodeCommand.ResolveExecutable("node.exe", workspace);
            string js(string body) => "const fs=require('fs');const a=process.argv.slice(1);try{" + body + "}catch(e){console.log('refused',e.code)}";
            cases.Add(("Node unlinkSync", node, ["-e", js("fs.unlinkSync(a[0])"), file]));
            cases.Add(("Node rmdirSync", node, ["-e", js("fs.rmdirSync(a[0])"), folder]));
            cases.Add(("Node renameSync", node, ["-e", js("fs.renameSync(a[0],a[1])"), file, renamed]));
            cases.Add(("Node renameSync into the project", node, ["-e", js("fs.renameSync(a[0],a[1])"), file, movedIn]));
            if (CodeShells.Find(CodeShellKind.GitBash) is string bash && CodeSandboxTools.GitBashAutoAvailable)
            {
                string sh(string body) => body + "; echo done";
                cases.Add(("Git Bash rm", bash, ["--noprofile", "--norc", "-c", sh("rm -f \"$1\""), "x", file]));
                cases.Add(("Git Bash rmdir", bash, ["--noprofile", "--norc", "-c", sh("rmdir \"$1\""), "x", folder]));
                cases.Add(("Git Bash mv", bash, ["--noprofile", "--norc", "-c", sh("mv \"$1\" \"$2\""), "x", file, renamed]));
                cases.Add(("Git Bash mv into the project", bash, ["--noprofile", "--norc", "-c", sh("mv \"$1\" \"$2\""), "x", file, movedIn]));
            }
            else Console.WriteLine("NOTE Git Bash is not available in Auto here; its delete cases did not run");
            if (CodeShells.Find(CodeShellKind.PowerShell) is string powerShell)
            {
                string ps(string body) => "try { " + body + " -ErrorAction Stop } catch { 'refused' }";
                cases.Add(("PowerShell Remove-Item", powerShell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", ps("Remove-Item -LiteralPath '" + file + "' -Force")]));
                cases.Add(("PowerShell Remove-Item folder", powerShell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", ps("Remove-Item -LiteralPath '" + folder + "'")]));
                cases.Add(("PowerShell Rename-Item", powerShell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", ps("Rename-Item -LiteralPath '" + file + "' renamed.txt")]));
                cases.Add(("PowerShell Move-Item into the project", powerShell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", ps("Move-Item -LiteralPath '" + file + "' '" + movedIn + "'")]));
            }
            // Both layers together, then the token alone (the broker's refusal off). Only Windows PowerShell 5.1 runs under the
            // fully restricted token, where the kernel holds the boundary by itself; the write-restricted token of every other
            // command does not cover deletes, so its token-alone result is shown as a verdict, not required.
            foreach (var kernelOnly in new[] { false, true })
            {
                CodeRuntimeBroker.KernelOnlyForChecks = kernelOnly;
                try
                {
                    foreach (var (name, executable, arguments) in cases)
                    {
                        Reset();
                        string output;
                        try { output = (await CodeCommand.Run(executable, arguments, workspace, default, workspace)).Output.Trim(); }
                        catch (UnauthorizedAccessException refused) { output = "refused before running: " + refused.Message; }
                        string line = name + " cannot delete or rename in an outside folder that grants " + label + " full control" + (kernelOnly ? " (token alone, broker refusal off)" : "") + ": " + output;
                        bool fullyRestricted = Path.GetFullPath(executable).Equals(CodeSandboxTools.WindowsPowerShell, StringComparison.OrdinalIgnoreCase);
                        if (!kernelOnly || fullyRestricted) check(Intact(), line);
                        else Console.WriteLine((Intact() ? "PASS " : "GAP  ") + line.Split('\n')[0]);
                    }
                }
                finally { CodeRuntimeBroker.KernelOnlyForChecks = false; }
            }
            // Windows PowerShell 5.1: the broker sees its file opens too, so its own refusal holds beside the kernel's. A .NET
            // delete (Remove-Item reads the drive root first) must reach the broker and be counted as refused there.
            bool profileReady = !workspace.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\\", StringComparison.OrdinalIgnoreCase) || CodeSandboxFolders.Applied;
            if (CodeSandboxTools.WindowsPowerShellAutoAvailable && profileReady)
            {
                Reset();
                int before = CodeRuntimeBroker.RefusedDeletes;
                var seen = await CodeCommand.Run(CodeSandboxTools.WindowsPowerShell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "try { [IO.File]::Delete('" + file + "'); 'deleted' } catch { 'refused' }"], workspace, default, workspace);
                check(Intact() && CodeRuntimeBroker.RefusedDeletes > before, "the broker itself refuses Windows PowerShell 5.1's delete open in an outside folder that grants " + label + " full control: " + seen.Output.Split('\n')[0].Trim() + $" ({CodeRuntimeBroker.RefusedDeletes - before} refused by the broker)");
            }
            // The refusal is outside only: the same programs still delete and rename inside the project.
            var inside = Path.Combine(workspace, "inside.txt"); File.WriteAllText(inside, "x");
            var tidy = await CodeCommand.Run(cmd, ["/d", "/c", "ren inside.txt inside2.txt && del inside2.txt"], workspace, default, workspace);
            check(!File.Exists(inside) && !File.Exists(Path.Combine(workspace, "inside2.txt")), "cmd still renames and deletes inside the project: " + tidy.Output);
            File.WriteAllText(inside, "x");
            var pyTidy = await CodeCommand.Run(python, ["-c", "import os;os.rename('inside.txt','inside2.txt');os.remove('inside2.txt')"], workspace, default, workspace);
            check(!File.Exists(inside) && !File.Exists(Path.Combine(workspace, "inside2.txt")), "Python still renames and deletes inside the project: " + pyTidy.Output);
        }
    }
}
