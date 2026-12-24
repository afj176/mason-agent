using System.Net;
using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §26: a saved file that can't be read is never written over. What the user entered
/// stays as it is and is named; what Mason remembers for itself is put aside.</summary>
static class SavedFileChecks
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        var area = Directory.CreateDirectory(Path.Combine(root, "saved-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        Refused(area, check);
        Shown(area, check);
        Empty(area, check);
        Nulls(area, check);
        PutAside(area, check);
        await Downloads(area, check);
        await Always(area, check);
        Helper(area, check);
    }

    static Exception? Thrown(Action change) { try { change(); return null; } catch (Exception e) { return e; } }
    /// <summary>The one file with this name in a folder or below it.</summary>
    static string Only(string folder, string pattern) => Directory.GetFiles(folder, pattern, SearchOption.AllDirectories).Single();

    static void Refused(string area, Action<bool, string> check)
    {
        var home = Directory.CreateDirectory(Path.Combine(area, "home")).FullName; var project = Directory.CreateDirectory(Path.Combine(area, "project")).FullName;
        var scope = new CodeWorkspace(project); var paint = new CodeComputerApp("c:\\windows\\paint.exe", "Paint"); var word = new CodeComputerApp("c:\\apps\\word.exe", "Word");
        McpRegistration Server(string name) => new(name, "http://127.0.0.1:9000/" + name, ["search"]);
        CodeApprovalRule Rule(string command, bool allow = true) => new("run_command", command, allow, DateTimeOffset.UtcNow);
        CodeComputerSettings Computer() => CodeComputerSettings.Load(home);
        // The file, what is saved in it first, the changes that must leave it alone while it can't be read, and whether
        // the first one works, with everything else still there, when it can be read again.
        (string File, Action First, Action[] Changes, Func<bool> After)[] stores =
        [
            ("mcp-servers.json", () => CodeMcpRegistry.Save(home, [Server("docs")]),
                [() => { var all = new List<McpRegistration>(); try { all = CodeMcpRegistry.ReadAll(home); } catch (JsonException) { } all.Add(Server("notes")); CodeMcpRegistry.Save(home, all); }, () => CodeMcpRegistry.Save(home, [])],
                () => CodeMcpRegistry.ReadAll(home).Select(s => s.Name).SequenceEqual(["docs", "notes"])),
            ("remote-model-servers.json", () => RemoteModelServers.Add("http://192.168.1.9:8080/", "secret", home),
                [() => RemoteModelServers.Add("http://192.168.1.10:8080/", "", home), () => RemoteModelServers.Remove("http://192.168.1.9:8080/", home)],
                () => RemoteModelServers.List(home).Select(s => s.Url + " " + s.Key).SequenceEqual(["http://192.168.1.9:8080/ secret", "http://192.168.1.10:8080/ "])),
            ("chat-hosts.json", () => CodeNetworkSettings.SetChatHost(home, "docs.example.org", true),
                [() => CodeNetworkSettings.SetChatHost(home, "start.example.com", true), () => CodeNetworkSettings.SetChatHost(home, "docs.example.org", false)],
                () => CodeNetworkSettings.ChatHosts(home).SequenceEqual(["docs.example.org", "start.example.com"])),
            ("network.json", () => CodeNetworkSettings.SetComputer(home, CodeNetworkMode.Off),
                [() => CodeNetworkSettings.SetComputer(home, CodeNetworkMode.Off), () => CodeNetworkSettings.SetComputer(home, CodeNetworkMode.Default)],
                () => CodeNetworkSettings.Computer(home) == CodeNetworkMode.Off),
            ("chat-mcp-rules.json", () => ChatTools.SetMcpRule(home, "docs/search", true),
                [() => ChatTools.SetMcpRule(home, "notes/read", true), () => ChatTools.SetMcpRule(home, "docs/search", false)],
                () => ChatTools.McpRules(home).SequenceEqual(["docs/search", "notes/read"])),
            ("computer-use.json", () => { CodeComputerSettings.SetEnabled(home, true); CodeComputerSettings.Deny(home, word); },
                [() => CodeComputerSettings.AlwaysAllow(home, paint), () => CodeComputerSettings.SetEnabled(home, false), () => CodeComputerSettings.SetShowHiddenAppsAfter(home, false), () => CodeComputerSettings.Deny(home, paint), () => CodeComputerSettings.Forget(home, "Word")],
                () => Computer() is { Enabled: true } now && now.IsAlwaysAllowed(paint.Id) && now.IsDenied(word.Id)),
            ("web-search.json", () => CodeWebSearchSettings.SetSearXNG(home, "http://localhost:8888"),
                [() => CodeWebSearchSettings.SetProvider(home, CodeWebSearchProvider.DuckDuckGo), () => CodeWebSearchSettings.SetSearXNG(home, "http://localhost:9999")],
                () => CodeWebSearchSettings.Saved(home) is { SearXNG: "http://localhost:8888", Provider: CodeWebSearchProvider.DuckDuckGo }),
            ("changes.json", () => CodeChangesSettings.Write(home, new(CodeChangesSettings.Keep, true)),
                [() => CodeChangesSettings.Write(home, CodeChangesSettings.Read(home) with { Mode = CodeChangesSettings.Review })],
                () => CodeChangesSettings.Read(home) is { Mode: CodeChangesSettings.Review, CommitAfterRun: true }),
            ("approval-rules", () => { CodeApprovalRules.Add(home, project, Rule("git push", false)); CodeNetworkSettings.Allow(home, project, "docs.example.org"); },
                [() => CodeApprovalRules.Add(home, project, Rule("npm test")), () => CodeApprovalRules.Remove(home, project, Rule("git push", false)), () => CodeNetworkSettings.Allow(home, project, "start.example.com"), () => CodeNetworkSettings.Forget(home, project, "docs.example.org")],
                () => CodeApprovalRules.Load(home, project).Select(r => r.Tool + " " + r.Subject + " " + r.Allow).SequenceEqual(["run_command git push False", "network docs.example.org True", "run_command npm test True"])),
            ("update-check.json", () => { CodeUpdates.SetEnabled(home, false); CodeUpdates.Dismiss(home, "2.40.0"); },
                [() => CodeUpdates.SetAutoInstall(home, true), () => CodeUpdates.SetEnabled(home, true), () => CodeUpdates.Dismiss(home, "2.41.0")],
                () => CodeUpdates.Load(home) is { Enabled: false, AutoInstall: true, Dismissed: "2.40.0" }),
            ("appearance.json", () => File.WriteAllText(Path.Combine(home, "appearance.json"), "{\"Theme\":\"Light\",\"SidebarWidth\":312}"),
                [() => ThemeFamilies.SaveMode(home, "dark"), () => ThemeFamilies.Save(home, ThemeFamilies.All[1])],
                () => ThemeFamilies.SavedMode(home) == "Dark" && File.ReadAllText(Path.Combine(home, "appearance.json")).Contains("312")),
            ("project-notes", () => CodeNotes.Add(home, scope, "We use pnpm."),
                [() => CodeNotes.Add(home, scope, "Tests live in tests/.")],
                () => CodeNotes.Load(home, project, []).Select(n => n.Text).Order().SequenceEqual(["Tests live in tests/.", "We use pnpm."])),
            ("project-policies", () => CodeProjectPolicy.Edit(home, project, p => p with { DisabledTools = ["web_search"] }),
                [() => CodeProjectPolicy.Edit(home, project, p => p with { DisabledTools = [.. p.DisabledTools, "web_fetch"] })],
                () => CodeProjectPolicy.Load(home, project, true)!.DisabledTools.Order().SequenceEqual(["web_fetch", "web_search"])),
            ("design-match.json", () => DesignMatch.LeaveIt(project, "index.html · header"),
                [() => DesignMatch.LeaveIt(project, "index.html · footer")],
                () => File.ReadAllText(Path.Combine(project, ".mason", "design-match.json")) is { } left && left.Contains("header") && left.Contains("footer")),
        ];
        var wrong = new List<string>(); int tries = 0;
        foreach (var store in stores)
        {
            store.First();
            var file = store.File == "design-match.json" ? Path.Combine(project, ".mason", store.File) : store.File.EndsWith(".json") ? Path.Combine(home, store.File) : Only(Path.Combine(home, store.File), "*.json");
            var good = File.ReadAllBytes(file); var name = Path.GetFileName(file);
            List<byte[]> damages = [good[..(good.Length / 2)], Encoding.UTF8.GetBytes(good[0] == '[' ? "{\"a\":1}" : "[1]"), [.. good, (byte)'x']];
            foreach (var damaged in damages)
            {
                File.WriteAllBytes(file, damaged);
                for (int i = 0; i < store.Changes.Length; i++)
                {
                    tries++;
                    var error = Thrown(store.Changes[i]); var others = Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp");
                    if (!File.ReadAllBytes(file).SequenceEqual(damaged)) { wrong.Add($"{store.File} #{i}: written over"); File.WriteAllBytes(file, damaged); }
                    else if (error is not (IOException or InvalidDataException) || !error.Message.Contains(name)) wrong.Add($"{store.File} #{i}: {error?.GetType().Name ?? "nothing said"} {error?.Message}");
                    else if (others.Length > 0) wrong.Add($"{store.File} #{i}: left {others[0]}");
                }
            }
            File.WriteAllBytes(file, good);
            if (Thrown(store.Changes[0]) is { } later) wrong.Add($"{store.File}: still refused when it can be read again: {later.Message}");
            else if (!store.After()) wrong.Add($"{store.File}: something was lost: {File.ReadAllText(file)}");
        }
        check(wrong.Count == 0, $"{stores.Length} saved files, damaged in three ways, {tries} changes: nothing is written over, the file is named, and the change works when it can be read again" + (wrong.Count == 0 ? "" : ": " + string.Join(" | ", wrong)));

        // A server's key that this Windows user can't read stays with its server when another one is added.
        var servers = Path.Combine(home, "remote-model-servers.json");
        File.WriteAllText(servers, "[{\"url\":\"http://192.168.1.9:8080/\",\"key\":\"bm90IG1pbmU=\"}]");
        RemoteModelServers.Add("http://192.168.1.10:8080/", "", home);
        check(File.ReadAllText(servers).Contains("bm90IG1pbmU="), "a saved key that can't be read is not lost when another server is added");
        // Nothing in it, as after a power cut: there is nothing to lose.
        File.WriteAllBytes(Path.Combine(home, "chat-hosts.json"), new byte[64]);
        check(Thrown(() => CodeNetworkSettings.SetChatHost(home, "docs.example.org", true)) == null && CodeNetworkSettings.ChatHosts(home).Contains("docs.example.org"), "a file without anything in it is begun again");
    }

    /// <summary>Where such a list is shown, it says that its file can't be read, and doesn't look empty.</summary>
    static void Shown(string area, Action<bool, string> check)
    {
        var home = Directory.CreateDirectory(Path.Combine(area, "shown")).FullName; var project = Directory.CreateDirectory(Path.Combine(area, "shown-project")).FullName;
        var session = new CodeSession { Workspace = project };
        string Tools() => CodeToolRows.Render(CodeToolRows.Groups(home, session));
        // The file, what is saved in it, how it is shown, a word of it that is seen then, and what the file is called.
        (string File, string Good, Func<string> Show, string Seen, string What)[] lists =
        [
            ("mcp-servers.json", "[{\"Name\":\"docs\",\"Endpoint\":\"http://127.0.0.1:9000/mcp\",\"Tools\":[\"search\"]}]", Tools, "docs ", "The list of MCP servers"),
            ("remote-model-servers.json", "[{\"url\":\"http://192.168.1.9:8080/\",\"key\":\"\"}]", () => RemoteModelServers.Command("", home), "192.168.1.9", "The list of model servers on other computers"),
            ("computer-use.json", "{\"enabled\":true,\"denied\":[{\"id\":\"c:\\\\apps\\\\word.exe\",\"name\":\"Word\"}]}", () => CodeComputerSettings.Status(home), "Denied: Word", "The settings for computer use"),
            ("web-search.json", "{\"provider\":\"searxng\",\"searxng\":\"http://localhost:8888\"}", () => CodeWebSearchSettings.Status(home), "SearXNG · http://localhost:8888", "The web search settings"),
            ("changes.json", "{\"mode\":\"keep\",\"commit\":true}", () => CodeChangesSettings.Command("", session, home), "Keep automatically", "The settings for reviewing changes"),
            ("network.json", "{\"mode\":\"offline\"}", () => CodeNetworkSettings.Command("", home), "new sessions start with: Off", "The internet setting of this computer"),
            ("chat-hosts.json", "[\"docs.example.org\"]", () => CodeNetworkSettings.ChatHostsProblem(home) ?? string.Join(", ", CodeNetworkSettings.ChatHosts(home)), "docs.example.org", "The sites always allowed in Chat"),
        ];
        foreach (var list in lists)
        {
            var file = Path.Combine(home, list.File); var line = list.What + " could not be read: " + list.File + "."; var wrong = new List<string>();
            void Try(string how, byte[]? content, Func<string, bool> right)
            {
                if (content != null) File.WriteAllBytes(file, content); else File.Delete(file);
                var said = list.Show();
                if (!right(said)) wrong.Add(how + ": " + said.ReplaceLineEndings(" / "));
            }
            var good = Encoding.UTF8.GetBytes(list.Good);
            Try("no file yet", null, said => !said.Contains("could not be read"));
            foreach (var damaged in new[] { good[..(good.Length / 2)], Encoding.UTF8.GetBytes(good[0] == '[' ? "{\"a\":1}" : "[1]"), [.. good, (byte)'x'] })
                Try(Encoding.UTF8.GetString(damaged), damaged, said => said.Contains(line) && !said.Contains(list.Seen));
            Try("nothing in it", new byte[32], said => !said.Contains("could not be read"));
            Try("right again", good, said => said.Contains(list.Seen) && !said.Contains("could not be read"));
            check(wrong.Count == 0, "where it is shown: " + line + (wrong.Count == 0 ? "" : " " + string.Join(" | ", wrong)));
        }

        // The file may say "off", so it counts as off until it can be read again.
        var internet = Path.Combine(home, "network.json"); File.WriteAllText(internet, "{\"mode\":\"offli");
        using (var store = new CodeStore(Path.Combine(area, "shown-sessions"), home))
            check(CodeNetworkSettings.Computer(home) == CodeNetworkMode.Off && store.New(project).Network == CodeNetworkMode.Off && !ChatTools.InternetOn(home) && ChatTools.Offered(home, new ChatToolSwitches()).All(t => !t.StartsWith("web_")), "while the internet setting can't be read, a new session and Chat have no web tools");
        File.Delete(internet); check(CodeNetworkSettings.Computer(home) == CodeNetworkMode.Default && ChatTools.InternetOn(home), "without the file, web tools ask as before");

        // What is switched off for a project: neither group with its switches says that everything is as it should be.
        CodeProjectPolicy.Edit(home, project, p => p with { DisabledTools = ["web_search"] });
        var policy = Only(Path.Combine(home, "project-policies"), "*.json"); var saved = File.ReadAllText(policy);
        File.WriteAllText(policy, saved[..^5]);
        var groups = CodeToolRows.Groups(home, session); File.WriteAllText(policy, saved);
        check(groups[0].Problem?.Contains(policy) == true && groups[1].Problem?.Contains(policy) == true && groups[2].Problem == null && CodeToolRows.Groups(home, session).All(g => g.Problem == null), "the switches of a project whose policy can't be read name the file: " + groups[0].Problem);
    }

    /// <summary>A power cut can leave a file that is there without its content. It counts as no file: nothing stops at it,
    /// and the next change begins a new one.</summary>
    static void Empty(string area, Action<bool, string> check)
    {
        var home = Directory.CreateDirectory(Path.Combine(area, "empty")).FullName; var project = Directory.CreateDirectory(Path.Combine(area, "empty-project")).FullName;
        var scope = new CodeWorkspace(project); var library = Path.Combine(home, "model-library.json");
        int Chats() { using var chats = new ChatLibrary(home); return chats.State.Conversations.Count; }
        void Chat() { using var chats = new ChatLibrary(home); chats.State.Conversations.Add(new ChatConversation { Title = "Bread" }); chats.Save(); }
        // The file, what saves one thing in it, and how many are found in it.
        (string File, Action Save, Func<int> Found)[] stores =
        [
            ("project-notes", () => CodeNotes.Add(home, scope, "We use pnpm."), () => CodeNotes.Load(home, project).Length),
            ("project-policies", () => CodeProjectPolicy.Edit(home, project, p => p with { DisabledTools = ["web_search"] }), () => CodeProjectPolicy.Load(home, project)?.DisabledTools.Length ?? 0),
            ("mcp-servers.json", () => CodeMcpRegistry.Save(home, [new("docs", "http://127.0.0.1:9000/mcp", ["search"])]), () => CodeMcpRegistry.Active(home).Length),
            ("model-library.json", () => CodeSavedFile.Write(library, new ModelLibrarySettings([], "C:\\llama\\llama-server.exe", ""), "The model settings"), () => ModelLibrarySettings.ReadSaved(library) == null ? 0 : 1),
            ("chat-library.json", Chat, Chats),
            ("harness-bundles", () => CodeBundles.Save(home, new("docs", "1.0", new() { ["review"] = "Read the change." }, [], []), true), () => CodeBundles.List(home).Length),
        ];
        foreach (var store in stores)
        {
            store.Save();
            var file = store.File.EndsWith(".json") ? Path.Combine(home, store.File) : Only(Path.Combine(home, store.File), "*.json"); var wrong = new List<string>();
            foreach (var empty in new byte[][] { [], new byte[256] })
            {
                File.WriteAllBytes(file, empty); int found = -1;
                if (Thrown(() => found = store.Found()) is { } error) wrong.Add(error.Message); else if (found != 0) wrong.Add(found + " found");
                if (Thrown(store.Save) is { } refused) wrong.Add("not saved: " + refused.Message); else if (store.Found() != 1) wrong.Add("it was not saved");
            }
            check(wrong.Count == 0, store.File + ": one with nothing in it counts as none, and the next change begins a new one" + (wrong.Count == 0 ? "" : ": " + string.Join(" | ", wrong)));
        }

        // All chats are in one file. When it is damaged as a whole, they stay in it, also when Mason has it open.
        var chatFile = Path.Combine(home, "chat-library.json"); var damaged = File.ReadAllText(chatFile)[..^20]; using var open = new ChatLibrary(home); File.WriteAllText(chatFile, damaged);
        open.State.Conversations.Add(new ChatConversation { Title = "Later" }); var saving = Thrown(open.Save); var opening = Thrown(() => Chats());
        check(saving is InvalidDataException && opening is InvalidDataException && saving.Message == "The saved chats could not be read: chat-library.json." && opening.Message == saving.Message && File.ReadAllText(chatFile) == damaged, "a damaged chat library is named and stays as it is: " + saving?.Message);
    }

    static void PutAside(string area, Action<bool, string> check)
    {
        var home = Directory.CreateDirectory(Path.Combine(area, "aside")).FullName; var project = Directory.CreateDirectory(Path.Combine(area, "aside-project")).FullName;
        var program = new McpRegistration("docs", "", ["search"], Environment.ProcessPath!, []); int at = 0;
        (string File, Action Change, Func<bool> Works)[] stores =
        [
            ("background-folders.json", () => CodeBackground.RememberRunsInFolder(home, project), () => CodeBackground.RunsInFolder(home, project)),
            ("mcp-started.json", () => CodeMcpNative.RememberStart(program, home), () => File.ReadAllText(Path.Combine(home, "mcp-started.json")).Contains("docs")),
            ("model-records.json", () => ModelRecords.RecordSpeed(home, "model", "Model", 40 + at), () => ModelRecords.Find(home, "model")?.Speed?.TokensPerSecond == 40 + at),
            ("index.json", () => DesignVersions.Save(project, "design/index.html", "<p>" + at + "</p>", "you", "Change it"), () => DesignVersions.List(project, "design/index.html").Count == 1),
        ];
        foreach (var store in stores)
        {
            store.Change();
            var file = store.File == "index.json" ? Only(project, store.File) : Path.Combine(home, store.File); var folder = Path.GetDirectoryName(file)!;
            var stem = Path.GetFileNameWithoutExtension(file); bool kept = true;
            foreach (var aside in new[] { stem + ".damaged.json", stem + ".damaged-2.json" })
            {
                at++; var damaged = "{\"cut off " + at;
                File.WriteAllText(file, damaged); store.Change();
                kept &= File.Exists(Path.Combine(folder, aside)) && File.ReadAllText(Path.Combine(folder, aside)) == damaged && store.Works();
            }
            check(kept, store.File + ": one that can't be read is put aside under a name of its own, and Mason goes on with a new one");
        }
    }

    /// <summary>A list of downloads that can't be read doesn't stop new ones, and it is said where it is kept.</summary>
    static async Task Downloads(string area, Action<bool, string> check)
    {
        var home = Directory.CreateDirectory(Path.Combine(area, "downloads")).FullName; var file = Path.Combine(home, "model-downloads.json");
        using var hub = new HubClient(handler: new HttpClientHandler());
        async Task<(string? Lost, int Count)> Queue(string? content) { if (content != null) File.WriteAllText(file, content); await using var queue = new ModelDownloads(home, hub); return (queue.Lost, queue.Snapshot().Length); }
        check(await Queue(null) == (null, 0) && await Queue("") == (null, 0) && await Queue(new string('\0', 64)) == (null, 0) && Directory.GetFiles(home, "*damaged*").Length == 0, "no list of downloads, or one with nothing in it: there are none");
        var cut = "[{\"Id\":\"0b0e"; var first = await Queue(cut);
        check(first == ("The list of downloads could not be read. It is kept as model-downloads.damaged.json.", 0) && File.ReadAllText(Path.Combine(home, "model-downloads.damaged.json")) == cut && await Queue(null) == (null, 0), "one that can't be read is put aside and named, and downloads work: " + first.Lost);
    }

    /// <summary>The user's "Always" in Chat counts for the message when the list can't be changed, and the row says so.</summary>
    static async Task Always(string area, Action<bool, string> check)
    {
        var home = Directory.CreateDirectory(Path.Combine(area, "chat")).FullName; var hosts = Path.Combine(home, "chat-hosts.json"); int asked = 0;
        File.WriteAllText(hosts, "[\"docs.exam");
        var chat = new ChatTools.Session(home, (_, _) => { asked++; return Task.FromResult(ChatApprovalAnswer.Always); })
        {
            Send = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html><body><h1>Hello</h1></body></html>", Encoding.UTF8, "text/html") }),
            Resolve = (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") })
        };
        async Task<(string Answer, ChatToolStep Step)> Fetch(string page)
        {
            var step = new ChatToolStep();
            return (await ChatTools.Execute("web_fetch", JsonSerializer.Serialize(new { url = "https://docs.example.org/" + page }), chat, new ChatToolSwitches(), step, default), step);
        }
        var first = await Fetch("one"); var second = await Fetch("two");
        check(first.Answer.Contains("Hello") && second.Answer.Contains("Hello") && asked == 1 && !first.Step.Failed && !second.Step.Failed, "an \"Always\" that can't be saved still counts for the message: " + asked + " asked, " + first.Answer.Split('\n')[0]);
        check(File.ReadAllText(hosts) == "[\"docs.exam" && first.Step.Outcome.Contains("was not saved") && first.Step.Outcome.Contains("chat-hosts.json") && !second.Step.Outcome.Contains("not saved"), "the list is left alone, and the first row says why: " + first.Step.Outcome);
    }

    /// <summary>null where an entry or a text belongs, as another program can leave it.</summary>
    static void Nulls(string area, Action<bool, string> check)
    {
        var home = Directory.CreateDirectory(Path.Combine(area, "nulls")).FullName; var connections = Path.Combine(home, "ai-connections.json");
        File.WriteAllText(connections, "[null,{\"Name\":null,\"Endpoint\":null,\"Model\":null,\"Checks\":null},{\"Name\":\"Mine\",\"Endpoint\":\"http://127.0.0.1:8080/\",\"Model\":\"m\"}]");
        var said = Thrown(() => { if (CodeSavedFile.Read<List<AiEndpointProfile>>(connections, "The saved connections") is not [{ DisplayName.Length: > 0, Endpoint: "", Model: "", ForChat: true, Health.Length: > 0 }, { Name: "Mine" }]) throw new Exception("another list"); });
        check(said == null, "a connection without a name or an address doesn't hide the others, and an empty entry is none: " + said?.Message);
        foreach (var text in new[] { "null", "[1]", "\"Dark\"" })
        {
            File.WriteAllText(Path.Combine(home, "appearance.json"), text);
            said = Thrown(() => { if (ThemeFamilies.Saved(home) != ThemeFamilies.Default || ThemeFamilies.SavedMode(home) != "Default") throw new Exception("another theme"); });
            check(said == null, "appearance.json holding " + text + ": Mason looks as it does without one: " + said?.Message);
        }
        var project = Directory.CreateDirectory(Path.Combine(area, "nulls-project")).FullName;
        using (var store = new CodeStore(home)) foreach (var title in new[] { "First", "Second" }) { var session = store.New(project); session.Turns.Add(new CodeTurn { Role = "user", Text = title }); session.Title = title; store.Save(session); }
        var first = Directory.GetFiles(Path.Combine(home, "code-sessions"), "*.json").Single(f => File.ReadAllText(f).Contains("\"Title\": \"First\""));
        File.WriteAllText(first, File.ReadAllText(first).Replace("\"Title\": \"First\"", "\"Title\": null")); File.WriteAllText(Only(home, "code-sessions.index.json"), "[null]");
        said = Thrown(() => { using var store = new CodeStore(home, lazy: true); if (!store.Summaries.Select(s => s.Title).Order().SequenceEqual(["New session", "Second"])) throw new Exception(string.Join(", ", store.Summaries.Select(s => s.Title))); });
        check(said == null, "a session without a title is listed with the others, and an index with an empty row is made again: " + said?.Message);
    }

    sealed record Thing(string Name, int Count = 0);
    static void Helper(string area, Action<bool, string> check)
    {
        var folder = Path.Combine(area, "helper"); var file = Path.Combine(folder, "things.json"); const string what = "The saved things";
        check(CodeSavedFile.Read<List<Thing>>(file, what) == null && CodeSavedFile.ToChange<List<Thing>>(file, what) == null && CodeSavedFile.ReadOrPutAside<List<Thing>>(file, out var none) == null && none == null, "no file and no folder yet: there is nothing saved");
        CodeSavedFile.Write(file, new List<Thing> { new("one", 1) }, what);
        check(CodeSavedFile.Read<List<Thing>>(file, what) is [{ Name: "one", Count: 1 }] && Directory.GetFiles(folder).Length == 1, "what is written can be read, and nothing else is left beside it");

        File.WriteAllText(file, "[{\"Name\":\"one\"");
        check(Thrown(() => CodeSavedFile.Read<List<Thing>>(file, what))?.Message == "The saved things could not be read: things.json.", "reading names the file");
        check(Thrown(() => CodeSavedFile.ToChange<List<Thing>>(file, what))?.Message == "The saved things could not be read, so nothing was changed. Repair or remove this file first: " + file, "a change says that nothing was changed, and where the file is");
        // A program that could not read it has only defaults in memory, also after someone has repaired the file.
        File.WriteAllText(file, "[{\"Name\":\"repaired\"}]");
        check(Thrown(() => CodeSavedFile.Write(file, new List<Thing>(), what)) is IOException && File.ReadAllText(file).Contains("repaired"), "defaults are not saved over a file that was repaired meanwhile");
        var again = CodeSavedFile.ToChange<List<Thing>>(file, what)!; again.Add(new("two"));
        CodeSavedFile.Write(file, again, what);
        check(CodeSavedFile.Read<List<Thing>>(file, what) is [{ Name: "repaired" }, { Name: "two" }], "once it was read again, it can be changed");

        // Another program has it open: a moment is waited for, longer is refused.
        using (var brief = new ManualResetEventSlim())
        {
            var holding = Task.Run(() => { using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { brief.Set(); Thread.Sleep(90); } });
            brief.Wait();
            check(CodeSavedFile.ToChange<List<Thing>>(file, what)?.Count == 2, "a file that another program has open for a moment is waited for");
            holding.Wait();
        }
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            check(Thrown(() => CodeSavedFile.ToChange<List<Thing>>(file, what)) is IOException && Thrown(() => CodeSavedFile.ReadOrPutAside<List<Thing>>(file)) is IOException, "one that stays open is refused, and not put aside either");
        check(CodeSavedFile.Read<List<Thing>>(file, what)?.Count == 2 && Directory.GetFiles(folder).Length == 1, "and it is as it was");

        // The other Mason and some other program read it all the time. Windows replaces no file that anyone has open.
        int saved = 0, read = 0; var wrong = new List<string>();
        void Save(int count) { CodeSavedFile.Write(file, Enumerable.Repeat(new Thing("many", count), count).ToList(), what); saved++; }
        Save(2);
        using (var stop = new CancellationTokenSource())
        {
            Task Reading(Action look, Action<Exception> refused) => Task.Run(() =>
            {
                while (!stop.IsCancellationRequested) { try { look(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { refused(e); } Thread.Sleep(1); }
            });
            var mason = Reading(() => { if (CodeSavedFile.Read<List<Thing>>(file, what) is { Count: > 1 } now && now.All(t => t.Count == now.Count)) read++; else wrong.Add("half a file"); }, e => wrong.Add(e.Message + " " + e.InnerException?.Message));
            var other = Reading(() => File.ReadAllText(file), _ => { });
            SpinWait.SpinUntil(() => read > 0, TimeSpan.FromSeconds(10));
            var error = Thrown(() => { for (int count = 3; count <= 61; count++) Save(count); });
            stop.Cancel(); Task.WaitAll(mason, other);
            check(error == null && wrong.Count == 0 && saved == 60 && read > 0, "while others read a file all the time, each save gets through and each read finds a whole file: " + saved + " of 60 saves, " + read + " reads. " + error?.Message + string.Join(", ", wrong.Distinct()));
        }
        var before = File.ReadAllText(file);
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            check(Thrown(() => CodeSavedFile.Write(file, new List<Thing> { new("lost") }, what)) is IOException { Message: var why } && why == "Another program has " + file + " open, or it may not be changed.", "one that a program keeps open is not replaced in the end, and it is named");
        File.SetAttributes(file, FileAttributes.ReadOnly); var clock = System.Diagnostics.Stopwatch.StartNew();
        try { check(Thrown(() => CodeSavedFile.Write(file, new List<Thing> { new("lost") }, what)) is UnauthorizedAccessException { Message: var why } && why == file + " is marked read-only." && clock.Elapsed < TimeSpan.FromSeconds(2), "one that is marked read-only isn't either, and that is said at once"); }
        finally { File.SetAttributes(file, FileAttributes.Normal); }
        check(File.ReadAllText(file) == before && Directory.GetFiles(folder).Length == 1, "it still holds what it held, and nothing is left beside it");
    }
}
