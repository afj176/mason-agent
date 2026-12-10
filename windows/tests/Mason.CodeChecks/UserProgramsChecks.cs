using Mason.Code;

/// <summary>
/// docs/design/sandbox.md §1a and the benchmark blockers: Auto runs the user's own programs from their PATH, with no list
/// of admitted programs. git (directly, from cmd and from Git Bash), pytest from Python's user site, a .NET project built
/// and run with dotnet (MSBuild's pipes), node and npm. A case whose program is not installed here is noted, not passed.
/// </summary>
static class UserProgramsChecks
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        if (!OperatingSystem.IsWindows()) return;
        var workspace = Path.Combine(root, "user-programs-" + Guid.NewGuid().ToString("N")[..6]); Directory.CreateDirectory(workspace);
        var cmd = CodeCommand.ResolveExecutable("cmd.exe", workspace);
        async Task<CodeCommandResult> Cmd(string line, int seconds = 300) => await CodeCommand.Run(cmd, ["/d", "/c", line], workspace, default, workspace, timeout: TimeSpan.FromSeconds(seconds));
        bool Has(string program) => CodeSandboxPrograms.SearchPath().Any(folder => File.Exists(Path.Combine(folder, program)));

        // A program that is on PATH but on no list starts directly.
        if (Has("git.exe"))
        {
            var git = CodeCommand.ResolveExecutable("git.exe", workspace);
            var version = await CodeCommand.Run(git, ["--version"], workspace, default, workspace);
            check(version.ExitCode == 0 && version.Output.StartsWith("git version", StringComparison.Ordinal), "git.exe starts directly in Auto; no program list stands in the way: " + version.Output);
            bool underProfile = CodeSandboxProject.Within(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), workspace);
            if (underProfile && !CodeSandboxFolders.Applied) Console.WriteLine("NOTE git commit cases skipped: this folder is under the user profile and the sandbox setup is not applied (see GitUnderProfileChecks)");
            else
            {
                var commit = await Cmd("git -c init.templateDir= init -q repo && cd repo && echo x> a.txt && git add a.txt && git -c user.name=QA -c user.email=qa@localhost commit -qm from-cmd && git status --short && git log -1 --format=%s");
                check(commit.ExitCode == 0 && commit.Output.Trim().EndsWith("from-cmd", StringComparison.Ordinal), "git init, add, commit and status run from cmd: " + commit.Output);
                if (CodeShells.Find(CodeShellKind.GitBash) is string bash && CodeSandboxTools.GitBashAutoAvailable)
                {
                    var viaBash = await CodeCommand.Run(bash, ["--noprofile", "--norc", "-c", "set -e; cd repo; echo y > b.txt; git add b.txt; git -c core.hooksPath=/dev/null -c user.name=QA -c user.email=qa@localhost commit -qm from-bash; git status --short; git log -1 --format=%s"], workspace, default, workspace);
                    check(viaBash.ExitCode == 0 && viaBash.Output.Trim().EndsWith("from-bash", StringComparison.Ordinal), "git add, commit and status run from Git Bash: " + viaBash.Output);
                }
                var direct = await CodeCommand.Run(git, ["-C", Path.Combine(workspace, "repo"), "status", "--porcelain=v1"], workspace, default, workspace);
                check(direct.ExitCode == 0, "git status runs directly: " + direct.Output);
            }
        }
        else Console.WriteLine("NOTE git is not on PATH here; its cases did not run");

        // pytest installed with pip install --user is found from Python's real user site.
        var python = CodeSandboxPrograms.SearchPath().Select(folder => Path.Combine(folder, "python.exe")).FirstOrDefault(File.Exists);
        if (python != null)
        {
            var site = await Cmd("python -c \"import site;print(site.ENABLE_USER_SITE)\"");
            check(site.ExitCode == 0 && site.Output.Trim() == "True", "Python's user site is enabled in Auto: " + site.Output);
            var hasPytest = await Cmd("python -c \"import pytest\"");
            if (hasPytest.ExitCode == 0)
            {
                File.WriteAllText(Path.Combine(workspace, "test_sample.py"), "def test_adds():\n    assert 1 + 1 == 2\n");
                // pytest imports asyncio (through pdb), which opens a socket at import: the plain AppContainer allows that.
                var pytest = await Cmd("python -m pytest -q -p no:cacheprovider test_sample.py");
                check(pytest.ExitCode == 0 && pytest.Output.Contains("1 passed"), "pytest from Python's user site runs a test in Auto: " + pytest.Output);
            }
            else Console.WriteLine("NOTE pytest is not installed for " + python + "; the pytest case did not run");
        }
        else Console.WriteLine("NOTE Python is not on PATH here; its cases did not run");

        // A .NET project builds (MSBuild's worker pipes) and runs.
        if (Has("dotnet.exe"))
        {
            var app = Path.Combine(workspace, "app"); Directory.CreateDirectory(app);
            File.WriteAllText(Path.Combine(app, "app.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net" + Environment.Version.Major + ".0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(app, "Program.cs"), "Console.WriteLine(\"dotnet-run-ok\");\n");
            var build = await Cmd("cd app && dotnet build -nologo -v q && dotnet run --no-build", 600);
            check(build.ExitCode == 0 && build.Output.Contains("dotnet-run-ok"), "dotnet builds and runs a project in Auto: " + build.Output);
        }
        else Console.WriteLine("NOTE dotnet is not on PATH here; its case did not run");

        if (Has("node.exe"))
        {
            var node = await Cmd("node -e \"console.log('node-ok')\" && npm --version");
            check(node.ExitCode == 0 && node.Output.Contains("node-ok"), "node and npm run in Auto: " + node.Output);
        }
        else Console.WriteLine("NOTE node is not on PATH here; its case did not run");

        // where.exe (and GetLongPathName) resolve a short-style folder name such as Windows or Users by listing its
        // parent, so they need the folders above the program and the project to be listable (names only).
        var roots = CodeSandboxFolders.Folders().Append(Path.GetPathRoot(Path.GetFullPath(workspace))!).Distinct(StringComparer.OrdinalIgnoreCase);
        if (roots.All(folder => CodeSandboxFolders.Granted(folder)))
        {
            var where = await Cmd("where cmd");
            check(where.ExitCode == 0 && where.Output.Contains(@"\system32\cmd.exe", StringComparison.OrdinalIgnoreCase), "where finds a System32 program in Auto: " + where.Output);
            var here = await Cmd("echo x> where-here.txt && where .:where-here.txt && where /r . where-here.txt");
            check(here.ExitCode == 0 && here.Output.Contains("where-here.txt"), "where finds a file inside the project, also with /r: " + here.Output);
        }
        else Console.WriteLine("NOTE where.exe cases skipped: the sandbox setup does not yet let commands list the folders above the profile and this drive's root (run mason sandbox-setup again)");
    }
}
