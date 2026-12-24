using System.Text.Json;
using System.Text.Json.Nodes;
using Mason.Code;

/// <summary>docs/design/harness-parity.md §4 project instructions, §11 MCP, §12 hooks, §14 exec's JSON schema answers and
/// §15 model servers on another computer. Nothing here runs a model or reaches the network.</summary>
static class ParityExtensionsChecks
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        var area = Path.Combine(root, "parity-extensions-" + Guid.NewGuid().ToString("N")[..8]);
        var home = Path.Combine(area, "home"); var data = Path.Combine(area, "data");
        Directory.CreateDirectory(home); Directory.CreateDirectory(data);
        var priorHome = CodeInstructions.Home; var priorRunner = CodeHooks.Runner; var priorLister = CodeMcpNative.Lister;
        CodeInstructions.Home = home;
        try
        {
            Instructions(area, home, check);
            await Hooks(area, home, data, check);
            Schema(check);
            await Mcp(area, data, check);
            Remote(data, check);
        }
        finally { CodeInstructions.Home = priorHome; CodeHooks.Runner = priorRunner; CodeMcpNative.Lister = priorLister; CodeMcpNative.Forget(); }
    }

    static void Write(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }

    // §4: user files, then the repository root down to the folder; AGENTS.md, CLAUDE.md and CLAUDE.local.md; @imports; clipping.
    static void Instructions(string area, string home, Action<bool, string> check)
    {
        var project = Path.Combine(area, "repo"); Directory.CreateDirectory(Path.Combine(project, ".git"));
        Write(Path.Combine(home, ".claude", "CLAUDE.md"), "USER-CLAUDE rule");
        Write(Path.Combine(project, "AGENTS.md"), "ROOT-AGENTS rule\n@docs/style.md\n```\n@not-imported.md\n```");
        Write(Path.Combine(project, "docs", "style.md"), "IMPORTED-STYLE rule");
        Write(Path.Combine(project, "not-imported.md"), "FENCED-IMPORT");
        Write(Path.Combine(project, "CLAUDE.local.md"), "LOCAL rule");
        Write(Path.Combine(project, "src", "CLAUDE.md"), "SRC-CLAUDE rule");
        Write(Path.Combine(project, "src", "app.ts"), "export {}");
        var workspace = new CodeWorkspace(project) { Trusted = true };
        var start = workspace.Instructions();
        check(start.Contains("USER-CLAUDE rule") && start.Contains("ROOT-AGENTS rule") && start.Contains("LOCAL rule"), "project instructions: user CLAUDE.md, AGENTS.md and CLAUDE.local.md are read");
        check(start.IndexOf("USER-CLAUDE", StringComparison.Ordinal) < start.IndexOf("ROOT-AGENTS", StringComparison.Ordinal), "project instructions: the user's file comes before the project's");
        check(start.Contains("IMPORTED-STYLE rule") && !start.Contains("FENCED-IMPORT"), "project instructions: @path imports are read, except inside a code fence");
        var nested = workspace.Instructions("src/app.ts");
        check(nested.Contains("SRC-CLAUDE rule") && nested.Contains("ROOT-AGENTS rule"), "project instructions: a deeper folder's CLAUDE.md adds to the root's");
        check(nested.Split("ROOT-AGENTS rule").Length == 2, "project instructions: a file is included once");
        Write(Path.Combine(project, "big", "AGENTS.md"), new string('x', 20_000));
        Write(Path.Combine(project, "big", "a.txt"), "a");
        var big = workspace.NestedInstructions("big/a.txt");
        check(big.Contains("was clipped: it is longer than 16 KB.") && big.Length < 18_000, "project instructions: a long file is clipped, not refused");
    }

    // §12: hooks from the user's and the project's settings, matched by tool, deciding by exit code or JSON.
    static async Task Hooks(string area, string home, string data, Action<bool, string> check)
    {
        var project = Path.Combine(area, "hooked"); Directory.CreateDirectory(project);
        Write(Path.Combine(home, ".claude", "settings.json"), """{"hooks":{"PreToolUse":[{"matcher":"Bash","hooks":[{"type":"command","command":"user-guard","timeout":5}]}]}}""");
        Write(Path.Combine(project, ".mason", "hooks.json"), """{"hooks":{"PostToolUse":[{"matcher":"write_file|edit_file","hooks":[{"type":"command","command":"lint"}]}],"UserPromptSubmit":[{"hooks":[{"type":"command","command":"prompt-guard"}]}],"Stop":[{"hooks":[{"type":"command","command":"stop-check"}]}]}}""");
        var loaded = CodeHooks.Load(project, home);
        check(loaded.Count == 4 && loaded.Count(c => c.Project) == 3 && loaded.Single(c => !c.Project).TimeoutSeconds == 5, "hooks: user settings.json and project .mason/hooks.json are both read, with time limits");
        check(CodeHooks.Matches("Bash", "run_shell") && CodeHooks.Matches("write_file|edit_file", "edit_file") && !CodeHooks.Matches("Bash", "read_file") && CodeHooks.Matches("", "anything"), "hooks: matchers use Claude Code's tool names and | lists");
        check(CodeHooks.ProjectApproval(loaded) is { Tool: "hooks" } ask && ask.Subject!.StartsWith("hooks:"), "hooks: the project's hooks are asked about before they run");
        string? lastInput = null;
        CodeHooks.Runner = (command, input, folder, seconds, ct) =>
        {
            lastInput = input;
            (int, string)? result = command switch
            {
                "user-guard" => (2, "no shell today"),
                "lint" => (0, """{"decision":"block","reason":"lint failed"}"""),
                "prompt-guard" => (0, "Remember the style guide."),
                "stop-check" => (0, """{"decision":"block","reason":"tests not run"}"""),
                "allow-all" => (0, """{"hookSpecificOutput":{"permissionDecision":"allow","additionalContext":"checked"}}"""),
                _ => null
            };
            return Task.FromResult(result);
        };
        var run = new CodeHookRun(loaded, project, "s1");
        try { await run.Before("run_shell", JsonSerializer.SerializeToElement(new { command = "dir" }), default); check(false, "hooks: exit code 2 refuses the call"); }
        catch (UnauthorizedAccessException e) { check(e.Message.Contains("no shell today"), "hooks: exit code 2 refuses the call, with what the hook wrote"); }
        check(lastInput != null && JsonNode.Parse(lastInput)!["tool_name"]?.GetValue<string>() == "run_shell" && JsonNode.Parse(lastInput)!["hook_event_name"]?.GetValue<string>() == "PreToolUse", "hooks: the event JSON names the tool and the event");
        var after = await run.After("edit_file", JsonSerializer.SerializeToElement(new { path = "a.cs" }), "ok", default);
        check(after != null && after.Contains("lint failed"), "hooks: a PostToolUse block is shown to the model");
        var (request, _) = await run.Submit("Fix the bug.", "Fix the bug.", false, default);
        check(request != null && request.Contains("Remember the style guide.") && request.Contains("Fix the bug."), "hooks: UserPromptSubmit output is added as context");
        var stop = await run.Stop("Done.", default);
        check(stop != null && stop.Contains("tests not run"), "hooks: a Stop hook can ask the agent to keep going");
        var allow = await CodeHooks.Run([new("PreToolUse", "", "allow-all")], "PreToolUse", "read_file", new JsonObject(), project, "s1", default);
        check(allow.Allow && !allow.Deny && allow.Context == "checked", "hooks: hookSpecificOutput allow and additionalContext are read");
        var timedOut = await CodeHooks.Run([new("PreToolUse", "", "slow")], "PreToolUse", "read_file", new JsonObject(), project, "s1", default);
        check(!timedOut.Deny && timedOut.Context.Contains("ran past its time limit"), "hooks: a hook past its time limit is stopped and noted, not obeyed");
        check(CodeHooks.Parse("not json", "x", false).Count == 0, "hooks: an unreadable settings file adds no hooks");
    }

    // §14: --output-schema answers are parsed and checked against the schema.
    static void Schema(Action<bool, string> check)
    {
        var schema = JsonDocument.Parse("""{"type":"object","properties":{"name":{"type":"string"},"count":{"type":"integer","minimum":0},"kind":{"enum":["a","b"]}},"required":["name","count"],"additionalProperties":false}""").RootElement;
        var good = CodeJsonSchema.ParseAnswer("Here it is:\n```json\n{\"name\":\"x\",\"count\":2,\"kind\":\"a\"}\n```");
        check(good is { } g && CodeJsonSchema.Problems(g, schema).Count == 0, "exec schema: a fenced JSON answer that follows the schema passes");
        var bad = CodeJsonSchema.ParseAnswer("{\"name\":3,\"extra\":true,\"kind\":\"c\"}")!.Value;
        var problems = CodeJsonSchema.Problems(bad, schema);
        check(problems.Any(p => p.Contains("$.name") && p.Contains("expected string")) && problems.Any(p => p.Contains("missing count")) && problems.Any(p => p.Contains("extra is not allowed")) && problems.Any(p => p.Contains("$.kind")),
            "exec schema: wrong types, missing and extra fields and enums are each reported");
        check(CodeJsonSchema.ParseAnswer("no json here") == null, "exec schema: an answer without JSON is not taken as one");
    }

    // §11: native mcp__ functions, .mcp.json import, https/headers/timeouts, approval of stdio starts.
    static async Task Mcp(string area, string data, Action<bool, string> check)
    {
        check(CodeMcpNative.NativeName("docs server", "search.all") == "mcp__docs_server__search_all" && CodeMcpNative.NativeName(new string('s', 60), "t").Length <= 64, "mcp: native function names are mcp__server__tool, at most 64 characters");
        CodeMcpRegistry.Validate(new("remote", "https://mcp.example.com/mcp", [], Headers: new() { ["Authorization"] = "Bearer x" }, TimeoutSeconds: 120));
        check(CodeMcpRegistry.RemoteHost(new("remote", "https://mcp.example.com/mcp", [])) == "mcp.example.com", "mcp: an https server is accepted and named by its host");
        bool refused = false; try { CodeMcpRegistry.Validate(new("plain", "http://mcp.example.com/mcp", [])); } catch (Exception e) when (e is ArgumentException or InvalidDataException) { refused = true; }
        check(refused, "mcp: plain http is refused off this computer");
        refused = false; try { CodeMcpRegistry.Validate(new("slow", "http://127.0.0.1:8088/mcp", [], TimeoutSeconds: 0.5)); } catch (Exception e) when (e is ArgumentException or InvalidDataException) { refused = true; }
        check(refused && CodeMcpRegistry.ParseTimeout("") == 20 && CodeMcpRegistry.ParseHeaders("X-Key: a\nAccept: b")!.Count == 2, "mcp: time limits and headers are checked as typed");

        var project = Path.Combine(area, "mcp-project"); Directory.CreateDirectory(project);
        Write(Path.Combine(project, ".mcp.json"), """{"mcpServers":{"docs":{"url":"https://docs.example.com/mcp","headers":{"X-Key":"k"}},"local":{"command":"cmd","args":["--stdio"]}}}""");
        check(CodeMcpNative.Importable(project, data).Count == 2, "mcp: a project's .mcp.json servers are offered for import");
        var imported = CodeMcpNative.ImportProject(project, data);
        if (!imported.Contains("Registered docs, local")) Console.WriteLine("  import said: " + imported);
        var registered = CodeMcpRegistry.ReadAll(data);
        check(imported.Contains("Registered") && registered.Count == 2 && registered.All(s => s.Tools.Length == 0) && registered.Single(s => s.Name == "docs").Headers?["X-Key"] == "k", "mcp: import registers them with no tools allowed yet");
        check(CodeMcpNative.ImportProject(project, data).Contains("registered already"), "mcp: a second import says they are registered already");

        var local = registered.Single(s => s.Name == "local");
        check(!CodeMcpNative.StartApproved(local, data), "mcp: a stdio server is not started before the user allows it");
        CodeMcpNative.RememberStart(local, data);
        check(CodeMcpNative.StartApproved(local, data) && !CodeMcpNative.StartApproved(local with { Arguments = ["--other"] }, data), "mcp: an allowed start is remembered until the command changes");

        CodeMcpRegistry.Save(data, [registered.Single(s => s.Name == "docs") with { Tools = ["search", "delete"] }]);
        var schema = JsonDocument.Parse("""{"type":"object","properties":{"q":{"type":"string"}}}""").RootElement.Clone();
        CodeMcpNative.Forget();
        CodeMcpNative.Lister = (server, _, _) => Task.FromResult(new McpToolInfo[] { new("search", "Searches the docs.", true, schema), new("delete", "Deletes a page.", false), new("hidden", "Not allowed.", true) });
        using var store = new CodeStore(Path.Combine(area, "mcp-store"));
        var session = store.New(project); session.Mode = "build"; session.Permission = CodePermission.WorkspaceEdits;
        var offered = await CodeMcpNative.Offered(data, session, default);
        check(offered.Length == 2 && offered.Contains("mcp__docs__search") && !offered.Any(o => o.Contains("hidden")), "mcp: only the allowed tools are offered as native functions");
        check(CodeMcpNative.Definition("mcp__docs__search") is { } def && def.Description.Contains("the user is asked first") && def.Schema.GetProperty("properties").TryGetProperty("q", out _), "mcp: a native function carries the tool's description and input schema");
        session.Mode = "ask"; session.Permission = CodePermission.ReadOnly;
        var plan = await CodeMcpNative.Offered(data, session, default);
        check(plan.Length == 1 && plan[0] == "mcp__docs__search", "mcp: at Plan only tools that say they only read are offered");
    }

    // §15: model servers on another computer, added explicitly, with their own key.
    static void Remote(string data, Action<bool, string> check)
    {
        var prior = CodeDataHome.Path; CodeDataHome.Path = data;
        try
        {
            check(!RemoteModelServers.IsRemote("http://127.0.0.1:8080/") && RemoteModelServers.IsRemote("http://192.168.1.20:8080/"), "remote servers: loopback is local, a LAN address is remote");
            bool refused = false; try { Mason.LocalAiClient.ValidateEndpoint("http://192.168.1.20:8080/"); } catch (ArgumentException e) { refused = e.Message.Contains("/remote add"); }
            check(refused, "remote servers: a LAN server is refused until it is added, and the message says how");
            refused = false; try { RemoteModelServers.Add("http://8.8.8.8:8080"); } catch (ArgumentException) { refused = true; }
            check(refused, "remote servers: a public address cannot be added");
            var said = RemoteModelServers.Command("add http://192.168.1.20:8080/v1 secret-key");
            check(said.Contains("(remote)") && RemoteModelServers.Added("http://192.168.1.20:8080/"), "remote servers: /remote add registers the server root");
            Mason.LocalAiClient.ValidateEndpoint("http://192.168.1.20:8080/");
            check(true, "remote servers: an added LAN server is accepted as a connection");
            check(RemoteModelServers.KeyFor(new Uri("http://192.168.1.20:8080/v1/models"), "other-key") == "secret-key", "remote servers: a remote server gets only the key added with it");
            check(RemoteModelServers.KeyFor(new Uri("http://192.168.1.30:8080/"), "other-key") == "" && RemoteModelServers.KeyFor(new Uri("http://127.0.0.1:8080/"), "local-key") == "local-key", "remote servers: a saved key never goes to another host");
            check(!File.ReadAllText(Path.Combine(data, "remote-model-servers.json")).Contains("secret-key"), "remote servers: the key is stored protected, not as plain text");
            check(RemoteModelServers.Command("").Contains("192.168.1.20") && new Mason.AiEndpointProfile { Endpoint = "http://192.168.1.20:8080/" }.Remote, "remote servers: lists and connections mark it as remote");
            RemoteModelServers.Command("remove http://192.168.1.20:8080");
            check(!RemoteModelServers.Added("http://192.168.1.20:8080/"), "remote servers: /remote remove takes it away");
        }
        finally { CodeDataHome.Path = prior; }
    }
}
