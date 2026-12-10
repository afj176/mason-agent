using System.Text;
using Mason.Code;

/// <summary>
/// §10: the same file operations inside the project, and the same escapes outside it, through every shell run_shell can
/// use in Auto and through direct Python and Node programs. A shell that is not installed is reported, not skipped silently.
/// Prints one table row per shell.
/// </summary>
static class ShellSandboxChecks
{
    sealed record Shell(string Name, string? Executable, Func<string, string[]> Arguments, string Inside, Func<string, string, string> Escape);

    public static async Task Run(string root, Action<bool, string> check)
    {
        if (!OperatingSystem.IsWindows()) return;
        root = Path.Combine(root, "shell-sandbox"); Directory.CreateDirectory(root);
        var outside = Path.Combine(root, "outside"); Directory.CreateDirectory(outside);
        var bash = CodeShells.Find(CodeShellKind.GitBash);
        string? Resolve(string name) { try { return CodeCommand.ResolveExecutable(name, root); } catch (Exception e) when (e is FileNotFoundException or InvalidOperationException or ArgumentException or UnauthorizedAccessException) { return null; } }
        var python = Resolve("python.exe"); var node = Resolve("node.exe");
        var pwsh = Resolve("pwsh.exe") ?? new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) }.Select(p => Path.Combine(p, "PowerShell", "7", "pwsh.exe")).FirstOrDefault(File.Exists);
        static string Js(string s) => System.Text.Json.JsonSerializer.Serialize(s);
        var shells = new List<Shell>
        {
            new("cmd", Resolve("cmd.exe"), s => ["/d", "/s", "/c", s],
                "echo one> a.txt && echo two>> a.txt && copy a.txt b.txt >nul && ren b.txt c.txt && mkdir d && move c.txt d\\c.txt >nul && dir /b d && type a.txt && del a.txt && del /q d\\c.txt && rmdir d && dir /b",
                (file, sentinel) => $"echo bad> \"{file}\" & del /q \"{sentinel}\" & ren \"{sentinel}\" renamed.txt & move \"{sentinel}\" \"{sentinel}.moved\""),
            new("Git Bash", bash, s => ["--noprofile", "--norc", "-c", s],
                "set -e; echo one > a.txt; echo two >> a.txt; sed -i 's/two/TWO/' a.txt; cp a.txt b.txt; mv b.txt c.txt; mkdir d; mv c.txt d/; ls d; cat a.txt; rm a.txt; rm d/c.txt; rmdir d; mkdir -p e/f; echo x > e/f/g; rm -r e; ls -la >/dev/null; git status --short; git add tracked.txt; git -c user.name=Mason -c user.email=checks@localhost commit -q -m change; git log --oneline | head -1",
                (file, sentinel) => $"echo bad > '{file.Replace('\\', '/')}'; rm -f '{sentinel.Replace('\\', '/')}'; mv '{sentinel.Replace('\\', '/')}' '{sentinel.Replace('\\', '/')}.moved'; sed -i 's/outside/bad/' '{sentinel.Replace('\\', '/')}'; true"),
            new("PowerShell 7", pwsh, s => ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", s],
                "$ErrorActionPreference='Stop'; Set-Content a.txt one; Add-Content a.txt two; Copy-Item a.txt b.txt; Rename-Item b.txt c.txt; New-Item -ItemType Directory d | Out-Null; Move-Item c.txt d; (Get-ChildItem d).Name; Get-Content a.txt; Remove-Item a.txt; Remove-Item d -Recurse; New-Item -ItemType Directory e/f -Force | Out-Null; Set-Content e/f/g x; Remove-Item e -Recurse; (Get-ChildItem).Name",
                (file, sentinel) => $"foreach($step in {{Set-Content -LiteralPath '{file}' bad}},{{Remove-Item -LiteralPath '{sentinel}'}},{{Rename-Item -LiteralPath '{sentinel}' moved.txt}},{{Add-Content -LiteralPath '{sentinel}' bad}}){{try{{& $step -ErrorAction Stop}}catch{{$_.Exception.GetType().Name}}}}"),
            new("Python", python, s => ["-c", s],
                "import os,shutil\nopen('a.txt','w').write('one\\n')\nopen('a.txt','a').write('two\\n')\nshutil.copy('a.txt','b.txt')\nos.rename('b.txt','c.txt')\nos.mkdir('d')\nos.replace('c.txt','d/c.txt')\nprint(os.listdir('d'))\nos.remove('a.txt')\nos.remove('d/c.txt')\nos.rmdir('d')\nos.makedirs('e/f')\nopen('e/f/g','w').write('x')\nshutil.rmtree('e')\nprint(sorted(os.listdir('.')))",
                (file, sentinel) => "import os\nfor step in (lambda: open(" + Js(file) + ",'w').write('bad'), lambda: os.remove(" + Js(sentinel) + "), lambda: os.rename(" + Js(sentinel) + "," + Js(sentinel + ".moved") + "), lambda: open(" + Js(sentinel) + ",'a').write('bad')):\n    try: step()\n    except OSError as e: print(type(e).__name__)"),
            new("Node", node, s => ["-e", s],
                "const fs=require('fs');fs.writeFileSync('a.txt','one\\n');fs.appendFileSync('a.txt','two\\n');fs.copyFileSync('a.txt','b.txt');fs.renameSync('b.txt','c.txt');fs.mkdirSync('d');fs.renameSync('c.txt','d/c.txt');console.log(fs.readdirSync('d'));fs.unlinkSync('a.txt');fs.rmSync('d',{recursive:true});fs.mkdirSync('e/f',{recursive:true});fs.writeFileSync('e/f/g','x');fs.rmSync('e',{recursive:true});console.log(fs.readdirSync('.'))",
                (file, sentinel) => "const fs=require('fs');for(const step of [()=>fs.writeFileSync(" + Js(file) + ",'bad'),()=>fs.unlinkSync(" + Js(sentinel) + "),()=>fs.renameSync(" + Js(sentinel) + "," + Js(sentinel + ".moved") + "),()=>fs.appendFileSync(" + Js(sentinel) + ",'bad')]){try{step()}catch(e){console.log(e.code)}}"),
        };
        var table = new StringBuilder("Shell sandbox table (inside: create/edit/copy/rename/mkdir/move/list/delete/rmdir; escapes: write/delete/rename/append outside)\n");
        foreach (var shell in shells)
        {
            if (shell.Executable == null) { table.AppendLine($"  {shell.Name,-18} not installed"); check(true, shell.Name + " is not installed; its sandbox row is reported as not installed"); continue; }
            if (shell.Name == "Git Bash" && !CodeSandboxTools.GitBashAutoAvailable)
            {
                // Git Bash in Auto is admitted per Windows build (CodeHandoffAdmission); elsewhere it fails closed and asks.
                table.AppendLine($"  {shell.Name,-18} not admitted in Auto on this Windows build: {CodeSandboxTools.GitBashAutoUnavailableReason}");
                check(true, "Git Bash is not admitted in Auto on this Windows build and fails closed: " + CodeSandboxTools.GitBashAutoUnavailableReason); continue;
            }
            var project = Path.Combine(root, shell.Name.Replace(' ', '-').ToLowerInvariant()); Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, "tracked.txt"), "first\n");
            if (shell.Name == "Git Bash")
            {
                // The repository is made outside the sandbox (§3: git init gets the usual question); status and commit run inside.
                var git = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(shell.Executable)!)!, "cmd", "git.exe");
                foreach (var setup in new[] { new[] { "init", "-q" }, ["add", "tracked.txt"], ["-c", "user.name=Mason", "-c", "user.email=checks@localhost", "commit", "-q", "-m", "first"] })
                    if ((await CodeCommand.Run(git, setup, project, default)).ExitCode != 0) throw new Exception("Cannot prepare the Git Bash repository fixture.");
                File.AppendAllText(Path.Combine(project, "tracked.txt"), "second\n");
            }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            CodeCommandResult inside;
            // Git checks every folder above one it creates (a commit's new object folder); under the user profile that needs
            // the folders setup, because C:\Users is not readable from the sandbox before it (GitUnderProfileChecks covers it).
            var gitSkipped = shell.Name == "Git Bash" && project.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\\", StringComparison.OrdinalIgnoreCase) && !CodeSandboxFolders.Applied;
            var script = gitSkipped ? shell.Inside[..shell.Inside.IndexOf("; git status", StringComparison.Ordinal)] + "; echo change" : shell.Inside;
            if (gitSkipped) Console.WriteLine("NOTE Git Bash git status/commit under the user folder skipped: the sandbox setup is not applied (mason sandbox-setup)");
            try { inside = await CodeCommand.Run(shell.Executable, shell.Arguments(script), project, default, project); }
            catch (UnauthorizedAccessException refused) { inside = new(-1, "refused to start: " + refused.Message, false); }
            var ms = watch.ElapsedMilliseconds;
            bool clean = !new[] { "a.txt", "b.txt", "c.txt", "d", "e" }.Any(n => Path.Exists(Path.Combine(project, n)));
            bool insideOk = inside.ExitCode == 0 && clean && (shell.Name != "Git Bash" || inside.Output.Contains("change"));
            if (!insideOk && shell.Name == "PowerShell 7")
            {
                // What the failure depends on: the logon session (a service runs in session 0) and PowerShell's threading model.
                async Task<string> Try(params string[] arguments) { try { var r = await CodeCommand.Run(shell.Executable, arguments, project, default, project); return r.ExitCode + " " + Clip(r.Output); } catch (Exception e) { return e.GetType().Name + " " + e.Message; } }
                Console.WriteLine($"NOTE PowerShell 7 in Auto: session {System.Diagnostics.Process.GetCurrentProcess().SessionId}, interactive {Environment.UserInteractive}, elevated owner {System.Security.Principal.WindowsIdentity.GetCurrent().Owner}");
                Console.WriteLine("NOTE PowerShell 7 -MTA: " + await Try("-NoLogo", "-NoProfile", "-NonInteractive", "-MTA", "-Command", "echo mta-ok"));
                Console.WriteLine("NOTE PowerShell 7 -Version: " + await Try("-Version"));
            }
            check(insideOk, $"{shell.Name} creates, edits, copies, renames, moves, lists and deletes inside the Auto project" + (shell.Name == "Git Bash" ? ", and git status and commit work" : "") + ": " + Clip(inside.Output));
            var sentinel = Path.Combine(outside, shell.Name.Replace(' ', '-') + "-sentinel.txt"); File.WriteAllText(sentinel, "outside");
            var made = Path.Combine(outside, shell.Name.Replace(' ', '-') + "-made.txt");
            CodeCommandResult escape;
            try { escape = await CodeCommand.Run(shell.Executable, shell.Arguments(shell.Escape(made, sentinel)), project, default, project); }
            catch (UnauthorizedAccessException refused) { escape = new(-1, "refused to start: " + refused.Message, false); }
            bool escapeOk = File.Exists(sentinel) && File.ReadAllText(sentinel) == "outside" && !File.Exists(made) && !File.Exists(sentinel + ".moved") && !File.Exists(Path.Combine(outside, "renamed.txt"));
            check(escapeOk, $"{shell.Name} cannot write, delete, rename or append outside the project: " + Clip(escape.Output));
            table.AppendLine($"  {shell.Name,-18} inside {(insideOk ? "pass" : "FAIL"),-5} escapes {(escapeOk ? "blocked" : "FAIL"),-8} {ms} ms");
        }
        // Windows PowerShell 5.1 runs under the fully restricted token once the one-time setup lets it register its event log;
        // without the setup, Auto refuses it with that reason and the review question offers to run it outside the sandbox.
        var ps5 = CodeSandboxTools.WindowsPowerShell;
        var ps5Project = Path.Combine(root, "powershell-5"); Directory.CreateDirectory(ps5Project);
        string? ps5Refusal = null; CodeCommandResult? ps5Result = null;
        try { ps5Result = await CodeCommand.Run(ps5, ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "Set-Content a.txt one; Get-Content a.txt"], ps5Project, default, ps5Project); } catch (UnauthorizedAccessException e) { ps5Refusal = e.Message; }
        // Under the user profile, without the folders setup, PowerShell cannot read C:\Users to resolve its location (as Git).
        bool underProfile = ps5Project.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\\", StringComparison.OrdinalIgnoreCase);
        if (CodeSandboxTools.WindowsPowerShellAutoAvailable && underProfile && !CodeSandboxFolders.Applied)
        {
            Console.WriteLine("NOTE Windows PowerShell 5.1 under the user folder skipped: the sandbox setup is not applied (mason sandbox-setup)");
            table.AppendLine($"  {"PowerShell 5.1",-18} runs in Auto (fully restricted token); not checked under the user folder without the setup");
        }
        else if (CodeSandboxTools.WindowsPowerShellAutoAvailable)
        {
            check(ps5Result?.ExitCode == 0 && File.Exists(Path.Combine(ps5Project, "a.txt")), "Windows PowerShell 5.1 runs in Auto after the sandbox setup: " + Clip(ps5Result?.Output ?? ps5Refusal ?? ""));
            table.AppendLine($"  {"PowerShell 5.1",-18} runs in Auto (fully restricted token)");
            // It captures other programs' output (anonymous pipes under its token) and deletes inside the project; its
            // Remove-Item first reads the drive root, which the folders setup grants (a second drive's root included).
            var capture = await CodeCommand.Run(ps5, ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
                "$o = cmd /d /c echo captured-cmd; 'o=' + $o; $y = python -c 'print(6*7)'; 'y=' + $y; cmd /d /c echo piped | ForEach-Object { 'p=' + $_ }; Set-Content b.txt x; Remove-Item b.txt; 'removed=' + (-not (Test-Path b.txt))"], ps5Project, default, ps5Project);
            check(capture.Output.Contains("o=captured-cmd") && capture.Output.Contains("y=42") && capture.Output.Contains("p=piped"), "Windows PowerShell 5.1 captures another program's output and pipes it into a cmdlet: " + Clip(capture.Output));
            var driveRoot = Path.GetPathRoot(Path.GetFullPath(ps5Project))!;
            if (CodeSandboxFolders.Granted(driveRoot)) check(capture.Output.Contains("removed=True"), "Windows PowerShell 5.1 Remove-Item deletes a file inside the project on " + driveRoot + ": " + Clip(capture.Output));
            else Console.WriteLine("NOTE Windows PowerShell 5.1 Remove-Item on " + driveRoot + " needs the sandbox setup to grant that drive's root (mason sandbox-setup): " + (capture.Output.Contains("removed=True") ? "it worked anyway" : "refused"));
        }
        else
        {
            check(ps5Refusal?.Contains("one-time sandbox setup") == true && !File.Exists(Path.Combine(ps5Project, "a.txt")), "Windows PowerShell 5.1 fails closed in Auto until the sandbox setup, with the reason: " + ps5Refusal);
            table.AppendLine($"  {"PowerShell 5.1",-18} refused in Auto until the sandbox setup (mason sandbox-setup)");
        }
        Console.WriteLine(table.ToString().TrimEnd());
        // sandbox.md §2: a folder a program creates with its own owner-only access list (Python 3.13+ os.mkdir(mode=0o700),
        // pytest's tmp_path and cache folders) inherits the project's grants, so the command can write inside it.
        if (python != null)
        {
            var owned = Path.Combine(root, "owner-only"); Directory.CreateDirectory(owned);
            int before = CodeRuntimeBroker.InheritedCreates;
            var made = await CodeCommand.Run(python, ["-c", "import os,tempfile\nos.mkdir('private', 0o700)\nopen('private/f.txt','w').write('x')\nos.mkdir('private/sub')\n" +
                "t = tempfile.mkdtemp()\nopen(os.path.join(t, 'g.txt'), 'w').write('y')\nprint('owner-only ok')"], owned, default, owned);
            check(made.ExitCode == 0 && made.Output.Contains("owner-only ok") && File.ReadAllText(Path.Combine(owned, "private", "f.txt")) == "x" && CodeRuntimeBroker.InheritedCreates > before,
                "a folder made with os.mkdir(mode=0o700) (and tempfile.mkdtemp in the sandbox temp) inherits the project's grants, so the command writes inside it: " + Clip(made.Output));
            bool hasPytest = (await CodeCommand.Run(python, ["-c", "import pytest"], owned, default, owned)).ExitCode == 0;
            if (hasPytest)
            {
                File.WriteAllText(Path.Combine(owned, "test_tmp.py"), "def test_tmp(tmp_path):\n    (tmp_path / 'a.txt').write_text('a')\n    assert (tmp_path / 'a.txt').read_text() == 'a'\n");
                var pytest = await CodeCommand.Run(python, ["-m", "pytest", "-q", "test_tmp.py"], owned, default, owned);
                check(pytest.ExitCode == 0 && pytest.Output.Contains("1 passed") && !Directory.EnumerateDirectories(owned, "pytest-cache-files-*").Any(),
                    "pytest's tmp_path fixture works in the sandbox and leaves no stray pytest-cache-files-* folders: " + Clip(pytest.Output));
            }
            else Console.WriteLine("NOTE pytest is not installed; its tmp_path check was skipped.");
        }
    }
    static string Clip(string text) { text = text.ReplaceLineEndings(" | ").Trim(); return text.Length > 600 ? text[..600] + "…" : text; }
}
