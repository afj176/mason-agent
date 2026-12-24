using System.Net;
using System.Text;
using Mason.Code;

/// <summary>The words and parsing behind the Access and Tools popovers (/access, /tools) and the update check's version
/// comparison and 24-hour throttle (docs/design/access-tools-updates.md). Each check writes only inside its own folder.</summary>
internal static class AccessToolsUpdateChecks
{
    sealed class ReleaseHandler(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Calls;
        public string? Agent;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++; Agent = request.Headers.UserAgent.ToString();
            if (request.RequestUri?.AbsoluteUri != CodeUpdates.Source) throw new InvalidOperationException("Unexpected address " + request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    static bool Throws<T>(Action action) where T : Exception { try { action(); return false; } catch (T) { return true; } }

    internal static async Task Run(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, "access-tools-updates");
        if (Directory.Exists(area)) Directory.Delete(area, true);
        var profile = Directory.CreateDirectory(Path.Combine(area, "profile")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(area, "project")).FullName;

        // ── version comparison ───────────────────────────────────────────────────────────────────────────────────
        check(CodeUpdates.IsNewer("2.10.0", "2.9.0") && !CodeUpdates.IsNewer("2.9.0", "2.10.0"), "Update check: 2.9.0 < 2.10.0, compared numerically");
        check(CodeUpdates.Compare("2.9.0", "v2.9.0") == 0 && !CodeUpdates.IsNewer("v2.9.0", "2.9.0"), "Update check: 2.9.0 = v2.9.0");
        check(CodeUpdates.IsNewer("2.9.1", "2.9.0") && CodeUpdates.IsNewer("v3.0.0", "2.99.99"), "Update check: 2.9.1 > 2.9.0");
        check(CodeUpdates.Compare("junk", "2.9.0") == null && !CodeUpdates.IsNewer("junk", "2.9.0") && CodeUpdates.IsNewer("2.10", "2.9.0") && CodeUpdates.Compare("3", "3.0.0") == 0 &&!CodeUpdates.IsNewer("", "2.9.0") && !CodeUpdates.IsNewer(null, "2.9.0") && !CodeUpdates.IsNewer("3.0.0", "junk"),
            "Update check: junk gives no notice");
        check(CodeUpdates.Compare("2.9.0+abc123", "2.9.0") == 0, "Update check: build metadata after + is ignored");

        // ── 24-hour throttle with the cache file ─────────────────────────────────────────────────────────────────
        var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var release = new ReleaseHandler("{\"tag_name\":\"v2.10.0\",\"html_url\":\"https://github.com/afj176/mason-agent/releases/tag/v2.10.0\"}");
        var first = await CodeUpdates.Check(profile, handler: release, now: now);
        check(release.Calls == 1 && release.Agent == CodeUpdates.UserAgent && first.Latest == "2.10.0" && first.Url!.EndsWith("/v2.10.0") && first.Checked == now &&
              File.Exists(Path.Combine(profile, "update-check.json")), "Update check: the first check asks GitHub with the generic User-Agent and caches the version, URL and time");
        await CodeUpdates.Check(profile, handler: release, now: now.AddHours(23));
        check(release.Calls == 1, "Update check: no second request within 24 hours of the cached check");
        var later = await CodeUpdates.Check(profile, handler: release, now: now.AddHours(24));
        check(release.Calls == 2 && later.Checked == now.AddHours(24), "Update check: asks again once 24 hours have passed");
        check(CodeUpdates.Newer(CodeUpdates.Load(profile), "2.9.0") == "2.10.0" && CodeUpdates.Newer(CodeUpdates.Load(profile), "2.10.0") == null, "Update check: the cached release is offered only when newer than this build");
        CodeUpdates.Dismiss(profile, "2.10.0");
        check(CodeUpdates.Notice(CodeUpdates.Load(profile), "2.9.0") == null && CodeUpdates.Newer(CodeUpdates.Load(profile), "2.9.0") == "2.10.0", "Update check: dismissing hides the app notice for that version only");
        CodeUpdates.SetEnabled(profile, false);
        await CodeUpdates.Check(profile, force: true, handler: release, now: now.AddDays(5));
        check(release.Calls == 2 && CodeUpdates.Newer(CodeUpdates.Load(profile), "2.9.0") == null, "Update check: when switched off, no request is made and no notice is shown");
        CodeUpdates.SetEnabled(profile, true);
        var broken = new ReleaseHandler("not json", HttpStatusCode.InternalServerError);
        var failed = await CodeUpdates.Check(profile, handler: broken, now: now.AddDays(6));
        check(broken.Calls == 1 && failed.Latest == "2.10.0" && failed.Checked == now.AddDays(6), "Update check: a failure is silent, keeps the last result and counts as the day's check");
        var junk = new ReleaseHandler("{\"tag_name\":\"nightly\",\"html_url\":\"https://example.com/x\"}");
        var odd = await CodeUpdates.Check(profile, force: true, handler: junk, now: now.AddDays(7));
        check(odd.Latest == null && odd.Url == null && CodeUpdates.Newer(odd, "2.9.0") == null, "Update check: a release tag that is not a version gives no notice");

        // ── /access ──────────────────────────────────────────────────────────────────────────────────────────────
        check(CodeAccess.Parse("") == new CodeAccessRequest(null, null), "/access with no words only prints");
        check(CodeAccess.Parse("plan").Permission == CodePermission.ReadOnly && CodeAccess.Parse("look").Permission == CodePermission.ReadOnly && CodeAccess.Parse("ASK").Permission == CodePermission.ReviewEdits &&
              CodeAccess.Parse("edits").Permission == CodePermission.WorkspaceEdits && CodeAccess.Parse("auto").Permission == CodePermission.Auto, "/access plan|ask|edits|auto set the level; look still means plan");
        check(CodeAccess.Parse("internet off").Internet == CodeNetworkMode.Off && CodeAccess.Parse("internet web").Internet == CodeNetworkMode.Default &&
              CodeAccess.Parse("internet all").Internet == CodeNetworkMode.Default, "/access internet off|web set Internet; the retired all reads as web");
        check(Throws<ArgumentException>(() => CodeAccess.Parse("everything")) && Throws<ArgumentException>(() => CodeAccess.Parse("internet")) && Throws<ArgumentException>(() => CodeAccess.Parse("internet maybe")),
            "/access refuses unknown words with its usage");
        var session = new CodeSession { Workspace = project, Permission = CodePermission.Auto, Network = CodeNetworkMode.Default, Shell = CodeShellKind.CommandPrompt };
        check(CodeAccess.Label(session) == "Auto · Internet asks" && CodeAccess.Level(session).Name == "Auto", "The access chip reads Auto; /access reads Auto · Internet asks");
        var printed = CodeAccess.Render(session).Split('\n');
        check(printed.Length == 5 && printed[0] == "Auto · Internet asks" && printed[1] == "  Level     ○ plan   ○ ask   ○ edits   ● auto   ○ full" &&
              printed[2] == "  Internet  ○ off    ● web asks" && printed[3] == "  Shell     Command Prompt" && printed[4] == "/access plan|ask|edits|auto|full · /access internet off|web", "/access prints the spec's block");
        CodeAccess.Command("internet off", session);
        CodeAccess.Command("look", session);
        check(session.Network == CodeNetworkMode.Off && session.Mode == "ask" && session.Permission == CodePermission.Auto && CodeAccess.Label(session) == "Plan · Offline",
            "/access plan is the ask mode and keeps the stored permission; internet is the session's network");
        CodeAccess.Command("edits", session);
        check(session.Mode == "build" && session.Permission == CodePermission.WorkspaceEdits && CodeAccess.Level(session).Name == "Edit files", "/access edits is build with workspace edits");
        session.Mode = "ask"; session.Permission = CodePermission.Auto;
        check(CodeAccess.EffectivePermission(session) == CodePermission.ReadOnly && CodeAccess.Level(session).Name == "Plan", "Ask mode is Plan whatever the stored permission");
        session.Mode = "build"; session.Permission = CodePermission.ReadOnly;
        check(CodeAccess.Level(session).Name == "Plan", "A build session left on Look only shows as Plan, never as Build");
        CodeAccess.Apply(session, CodeAccess.Next(session));
        check(session.Mode == "build" && session.Permission == CodePermission.ReviewEdits, "Shift+Tab from Plan goes to Ask before changes");
        CodeAccess.Apply(session, CodePermission.FullAccess); CodeAccess.Apply(session, CodeAccess.Next(session));
        check(session.Mode == "ask" && CodeAccess.Level(session).Name == "Plan", "Shift+Tab wraps from Full access to Plan");
        CodeAccess.Apply(session, CodeAccess.Next(session));
        check(session.Mode == "build" && session.Permission == CodePermission.ReviewEdits, "Leaving Plan never lands on Look only");
        // What the model is told (access.md): the level by the name the user sees, and how the user changes it.
        var askLine = CodeAccess.PromptLine(session);
        check(askLine.StartsWith("\nAccess level: Ask before changes. You OK each edit and each command.", StringComparison.Ordinal) && askLine.Contains("access chip", StringComparison.Ordinal)
              && CodeAccess.PromptAllowsChanges(askLine), "The model hears Ask before changes and that the access chip changes it");
        var planPrompt = new CodeSession { Workspace = project, Mode = "ask" };
        var planLine = CodeAccess.PromptLine(planPrompt);
        check(planLine.StartsWith("\nAccess level: Plan.", StringComparison.Ordinal) && !CodeAccess.PromptAllowsChanges(planLine), "The model hears Plan, which allows no changes");
        var told = CodeProtocol.Instructions + askLine + planLine;
        check(new[] { "Build mode", "Ask mode", "Read-only mode", "read-only mode", "Ask/read-only", "permission mode", "write permission", "Agent mode" }.All(old => !told.Contains(old, StringComparison.Ordinal)),
            "Nothing the model is told about access uses the old Build/Ask/read-only words");
        var switchSession = new CodeSession { Workspace = project, ChangesMode = "" };
        CodeChangesSettings.SetReview(switchSession, false);
        check(!CodeChangesSettings.ReviewOf(switchSession, profile) && switchSession.ChangesMode == CodeChangesSettings.Keep, "Review changes when done off keeps changes");
        CodeChangesSettings.SetReview(switchSession, true);
        check(CodeChangesSettings.ReviewOf(switchSession, profile) && switchSession.Permission == CodePermission.ReadOnly, "The review switch never changes the access level");
        session.Mode = "build"; session.Permission = CodePermission.Auto;

        // ── /tools ───────────────────────────────────────────────────────────────────────────────────────────────
        check(CodeToolRows.Parse("") == new CodeToolsRequest("list", null, "") && CodeToolRows.Parse("on Web") == new CodeToolsRequest("on", "Web", "") &&
              CodeToolRows.Parse("off Run commands") == new CodeToolsRequest("off", "Run commands", ""), "/tools, /tools on NAME and /tools off NAME parse, names may have spaces");
        check(CodeToolRows.Parse("add") == new CodeToolsRequest("add", null, "") && CodeToolRows.Parse("add connector docs http://127.0.0.1:9/mcp") == new CodeToolsRequest("add", "connector", "docs http://127.0.0.1:9/mcp") &&
              CodeToolRows.Parse("add Skill") .Target == "skill" && CodeToolRows.Parse("add extension").Target == "extension" && CodeToolRows.Parse("add language python").Target == "language", "/tools add lists, or names skill, connector, extension or language");
        check(Throws<ArgumentException>(() => CodeToolRows.Parse("on")) && Throws<ArgumentException>(() => CodeToolRows.Parse("add widget")) && Throws<ArgumentException>(() => CodeToolRows.Parse("toggle web")),
            "/tools refuses incomplete or unknown words");
        Directory.CreateDirectory(Path.Combine(project, ".mason", "skills", "release-notes"));
        File.WriteAllText(Path.Combine(project, ".mason", "skills", "release-notes", "SKILL.md"), "---\nname: release-notes\ndescription: Write release notes\n---\nSteps.");
        CodeMcpRegistry.Save(profile, [new McpRegistration("docs", "http://127.0.0.1:9/mcp", ["search", "read"])]);
        session.Permission = CodePermission.Auto; session.Network = CodeNetworkMode.Default;
        var groups = CodeToolRows.Groups(profile, session);
        check(groups.Select(g => g.Title).SequenceEqual(["Built in", "Skills", "Connectors · MCP"]), "Tools groups: Built in, Skills, Connectors · MCP, in that order");
        var files = CodeToolRows.Find(groups, "files")!; var commands = CodeToolRows.Find(groups, "RUN COMMANDS")!; var web = CodeToolRows.Find(groups, "web")!;
        check(files.Name == "Files and search" && files.Tools!.Contains("read_file") && files.Tools.Contains("list_files") && files.Tools.Contains("search_text") && !files.Tools.Contains("run_command"),
            "Files and search holds read_file, list_files and search");
        check(commands.Name == "Run commands" && new[] { "run_command", "run_shell", "run_workflow", "start_job", "start_terminal" }.All(commands.Tools!.Contains) && commands.Detail == "Asks before each run",
            "Run commands holds the command, workflow, job and terminal tools; they ask before each run at every level");
        check(CodeToolRows.Find(groups, "browser")!.Tools!.Contains("open_preview") && CodeToolRows.Find(groups, "Computer use") is { } computerRow && computerRow.Tools!.SequenceEqual(CodeComputer.Tools), "Browser preview and Computer use rows");
        check(CodeToolRows.Find(groups, "release-notes") is { Kind: CodeToolRowKind.Skill, Detail: "Project skill", On: true } &&
              CodeToolRows.Find(groups, "docs") is { Kind: CodeToolRowKind.Connector, Detail: "HTTP on this computer · 2 tools", On: true }, "Skill and connector rows with their details");
        check(CodeToolRows.ConnectorDetail(new McpRegistration("wiki", "https://Docs.example.com/mcp", ["search"])) == "HTTPS on docs.example.com · 1 tool", "A connector on another computer says which one");
        int before = CodeToolRows.CountOn(groups);
        session.Permission = CodePermission.ReadOnly; session.Network = CodeNetworkMode.Off;
        var locked = CodeToolRows.Groups(profile, session);
        check(CodeToolRows.Find(locked, "commands") is { Locked: true, Detail: "Off in Plan", EffectivelyOn: false } && CodeToolRows.Find(locked, "web") is { Locked: true, Detail: "Off while Internet is off" } &&
              CodeToolRows.CountOn(locked) == before - 2 && CodeProjectPolicy.Load(profile, project) == null, "Plan and Internet off lock rows off for display only; nothing stored changes");
        session.Permission = CodePermission.ReviewEdits; session.Network = CodeNetworkMode.Default;
        check(CodeToolRows.Find(CodeToolRows.Groups(profile, session), "commands")!.Detail == "Asks before each run" && CodeToolRows.Find(CodeToolRows.Groups(profile, session), "web")!.Detail == "Asks before each new site",
            "Ask first asks before each run; web tools ask before each new site");
        CodeToolRows.SwitchCommand(profile, session, "Run Commands", false);
        var offPolicy = CodeProjectPolicy.Load(profile, project)!;
        // run_shell is an older name of run_command (harness-like-codex-claude.md §3), so the policy keeps one entry for both.
        check(new[] { "run_command", "run_shell", "start_job", "start_terminal" }.All(offPolicy.Disables) && !CodeToolRows.Find(CodeToolRows.Groups(profile, session), "commands")!.On, "/tools off NAME switches every tool in the row through the project policy");
        CodeToolRows.SwitchCommand(profile, session, "commands", true);
        check(CodeProjectPolicy.Load(profile, project)!.DisabledTools.Length == 0, "/tools on NAME switches the row back on");
        CodeToolRows.SwitchCommand(profile, session, "release-notes", false); CodeToolRows.SwitchCommand(profile, session, "DOCS", false);
        check(!CodeSkills.List(profile, project).Single().Enabled && !CodeMcpRegistry.ReadAll(profile).Single().Enabled, "/tools off switches a skill and a connector with their own switches");
        CodeToolRows.SwitchCommand(profile, session, "git_status", false);
        check(CodeProjectPolicy.Load(profile, project)!.DisabledTools.Contains("git_status") && Throws<ArgumentException>(() => CodeToolRows.SwitchCommand(profile, session, "nonsense", true)),
            "/tools on|off still takes a single tool name, and refuses unknown names");
        var text = CodeToolRows.Render(CodeToolRows.Groups(profile, session)).Split('\n');
        check(text[0].StartsWith("What Mason can use · in this project · ") && text.Contains("BUILT IN") && text.Contains("SKILLS") && text.Contains("CONNECTORS · MCP") &&
              text.Any(l => l.StartsWith("  ○ docs") && l.Contains("HTTP on this computer")) && text[^1] == "/tools on NAME · /tools off NAME · /tools add", "/tools prints groups in caps, a mark, a short id, the name and the detail");
        check(CodeToolRows.AddList().Contains("skill") && CodeToolRows.AddList().Contains("connector") && CodeToolRows.AddList().Contains("extension") && CodeToolRows.AddList().Contains("language"), "/tools add lists the four kinds");
    }
}
