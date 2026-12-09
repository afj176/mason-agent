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
        static string Js(string s) => System.Text.Json.JsonSerializer.Serialize(s);
        var shells = new List<Shell>
        {
            new("cmd", Resolve("cmd.exe"), s => ["/d", "/s", "/c", s],
                "echo one> a.txt && echo two>> a.txt && copy a.txt b.txt >nul && ren b.txt c.txt && mkdir d && move c.txt d\\c.txt >nul && dir /b d && type a.txt && del a.txt && del /q d\\c.txt && rmdir d && dir /b",
                (file, sentinel) => $"echo bad> \"{file}\" & del /q \"{sentinel}\" & ren \"{sentinel}\" renamed.txt & move \"{sentinel}\" \"{sentinel}.moved\""),
            new("Git Bash", bash, s => ["--noprofile", "--norc", "-c", s],
                "set -e; echo one > a.txt; echo two >> a.txt; sed -i 's/two/TWO/' a.txt; cp a.txt b.txt; mv b.txt c.txt; mkdir d; mv c.txt d/; ls d; cat a.txt; rm a.txt; rm d/c.txt; rmdir d; mkdir -p e/f; echo x > e/f/g; rm -r e; ls -la >/dev/null; git status --short; git add tracked.txt; git -c user.name=Mason -c user.email=checks@localhost commit -q -m change; git log --oneline | head -1",
                (file, sentinel) => $"echo bad > '{file.Replace('\\', '/')}'; rm -f '{sentinel.Replace('\\', '/')}'; mv '{sentinel.Replace('\\', '/')}' '{sentinel.Replace('\\', '/')}.moved'; sed -i 's/outside/bad/' '{sentinel.Replace('\\', '/')}'; true"),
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
            try { inside = await CodeCommand.Run(shell.Executable, shell.Arguments(shell.Inside), project, default, project); }
            catch (UnauthorizedAccessException refused) { inside = new(-1, "refused to start: " + refused.Message, false); }
            var ms = watch.ElapsedMilliseconds;
            bool clean = !new[] { "a.txt", "b.txt", "c.txt", "d", "e" }.Any(n => Path.Exists(Path.Combine(project, n)));
            bool insideOk = inside.ExitCode == 0 && clean && (shell.Name != "Git Bash" || inside.Output.Contains("change"));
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
        // PowerShell: Auto runs only PowerShell 7 with the optional administrator logging setup; Windows PowerShell 5.1 fails closed.
        var ps5 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var ps5Project = Path.Combine(root, "powershell-5"); Directory.CreateDirectory(ps5Project);
        bool ps5Refused = false;
        try { await CodeCommand.Run(ps5, ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "Set-Content a.txt one; Remove-Item a.txt"], ps5Project, default, ps5Project); } catch (UnauthorizedAccessException) { ps5Refused = true; }
        check(ps5Refused, "Windows PowerShell 5.1 fails closed in Auto (it cannot run sandboxed without disabling its logging)");
        table.AppendLine($"  {"PowerShell 5.1",-18} {(ps5Refused ? "refused in Auto by design (runs only after the review question)" : "FAIL: ran in Auto")}");
        var pwsh = Resolve("pwsh.exe");
        table.AppendLine($"  {"PowerShell 7",-18} " + (pwsh == null ? "not installed" : CodeSandboxTools.PowerShellAutoAvailable ? "installed; Auto needs the logging setup check below" : "installed; Auto needs the optional administrator logging setup"));
        Console.WriteLine(table.ToString().TrimEnd());
    }
    static string Clip(string text) { text = text.ReplaceLineEndings(" | ").Trim(); return text.Length > 600 ? text[..600] + "…" : text; }
}
