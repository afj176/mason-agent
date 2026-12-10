using Mason.Code;

/// <summary>
/// Git in a project under the user folder (most projects live there). Git walks every folder above the project; the
/// ones above the profile (C:\Users, C:\) belong to the system and become readable only after the administrator setup
/// (`mason sandbox-setup`, or Mason.SandboxSetup.exe install-folders) grants Mason's folder capability. Without the
/// setup the Git cases are skipped with a note; the setup's own pieces are checked either way.
/// </summary>
static class GitUnderProfileChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        if (!OperatingSystem.IsWindows()) return;
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folders = CodeSandboxFolders.Folders(profile);
        check(folders.Count > 0 && folders.All(f => !CodeSandboxProject.Within(profile, f)) && Path.GetDirectoryName(profile)!.Equals(folders[0], StringComparison.OrdinalIgnoreCase), "the setup covers only the folders above the user profile: " + string.Join(", ", folders));
        check(CodeSandboxFolders.Folders(@"C:\Users\someone").SequenceEqual([@"C:\Users", @"C:\"]), @"for C:\Users\someone those are C:\Users and C:\");
        check(CodeSandboxFolders.CapabilitySid.StartsWith("S-1-15-3-1024-", StringComparison.Ordinal), "the folder capability is a named app capability: " + CodeSandboxFolders.CapabilitySid);

        // A command whose token carries the extra capability starts and passes the exact capability check.
        var area = Path.Combine(Path.GetTempPath(), "mason-git-profile-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(area);
        try
        {
            var cmd = CodeCommand.ResolveExecutable("cmd.exe", area);
            CodeSandboxFolders.ForceCapability = true;
            try
            {
                var forced = await CodeCommand.Run(cmd, ["/d", "/c", "echo capability-ok"], area, default, area);
                check(forced.ExitCode == 0 && forced.Output.Contains("capability-ok"), "a command carrying the folder capability starts and passes the exact capability check: " + forced.Output);
            }
            finally { CodeSandboxFolders.ForceCapability = false; CodeSandboxFolders.Forget(); }

            if (!CodeSandboxProject.Within(profile, area))
            {
                Console.WriteLine("NOTE the temporary folder " + area + " is not under the user profile; Git under the profile was not checked");
                return;
            }
            var missing = CodeSandboxFolders.Missing();
            if (missing.Count > 0)
            {
                Console.WriteLine("NOTE Git under the user folder skipped: the sandbox setup is not applied (missing on " + string.Join(", ", missing) + "). Run `mason sandbox-setup`, or elevated: Mason.SandboxSetup.exe install-folders");
                return;
            }
            const string script = "set -euo pipefail; git -c init.templateDir= init -q repo; cd repo; printf 'under profile\\n' > a.txt; git add a.txt; git -c core.hooksPath=/dev/null -c user.name='Mason QA' -c user.email=qa@localhost commit -qm 'Under the profile'; git log -1 --format=%s";
            if (CodeShells.Find(CodeShellKind.GitBash) is string bash && CodeSandboxTools.GitBashAutoAvailable)
            {
                var git = await CodeCommand.Run(bash, ["--noprofile", "--norc", "-c", script], area, default, area);
                check(git.ExitCode == 0 && git.Output.Trim().EndsWith("Under the profile", StringComparison.Ordinal), "Git Bash runs git init, add and commit in a project under the user folder: " + git.Output);
            }
            else Console.WriteLine("NOTE Git Bash is not available in Auto here; its Git case did not run");
            var viaCmd = await CodeCommand.Run(cmd, ["/d", "/c", "git -c init.templateDir= init -q repo2 && cd repo2 && echo x> b.txt && git add b.txt && git -c user.name=QA -c user.email=qa@localhost commit -qm cmd-commit && git log -1 --format=%s"], area, default, area);
            // An elevated administrator's new folders belong to the Administrators group, which Git refuses for a
            // sandboxed command (the group is deny-only in its token). That is the account, as on a CI runner, not the sandbox.
            using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
            if (viaCmd.Output.Contains("dubious ownership", StringComparison.Ordinal) && me.Owner != me.User)
            {
                Console.WriteLine("NOTE git from cmd under the user folder skipped: this account is an elevated administrator, so new folders are owned by Administrators and Git refuses them");
                return;
            }
            check(viaCmd.ExitCode == 0 && viaCmd.Output.Trim().EndsWith("cmd-commit", StringComparison.Ordinal), "git from cmd runs init, add and commit in a project under the user folder: " + viaCmd.Output);
        }
        finally { try { Directory.Delete(area, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }
}
