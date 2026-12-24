import XCTest
@testable import MasonCore

/// A file that can't be read is never written over (docs/design/review-fixes.md §26): every file Mason keeps for the user
/// and for itself, damaged in three ways, with every change that is made to it.
final class UnreadableFileTests: XCTestCase {
    private var base: URL!
    private var home: URL { base.appendingPathComponent("home") }
    private var project: URL { base.appendingPathComponent("project") }
    private var workspace: Workspace!
    private var savedHome: String?

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-unreadable-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: project, withIntermediateDirectories: true)
        workspace = try Workspace(path: project.path)
        // Settings are read from the data folder of the program.
        savedHome = ProcessInfo.processInfo.environment["MASON_DATA_HOME"]
        setenv("MASON_DATA_HOME", home.path, 1)
    }
    override func tearDownWithError() throws {
        if let savedHome { setenv("MASON_DATA_HOME", savedHome, 1) } else { unsetenv("MASON_DATA_HOME") }
        try? FileManager.default.removeItem(at: base)
    }

    private func put(_ relative: String, _ text: String) throws {
        let file = project.appendingPathComponent(relative)
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try text.write(to: file, atomically: true, encoding: .utf8)
    }

    /// As a file is found that was cut off, that holds something else, or that got something behind its end.
    private func damages(_ good: Data) -> [(name: String, data: Data)] {
        let other = good.first == UInt8(ascii: "[") ? #"{"a": 1}"# : "[1]"
        return [("cut off", good.prefix(good.count / 2)), ("something else", Data(other.utf8)), ("more at the end", good + Data("x".utf8))]
    }

    private func names(_ file: URL) throws -> [String] {
        try FileManager.default.contentsOfDirectory(atPath: file.deletingLastPathComponent().path).sorted()
    }

    // MARK: what the user entered

    private struct Entered {
        let what: String
        let file: URL
        /// Makes the file, with "first" in it.
        let make: () throws -> Void
        /// The first one adds "second".
        let changes: [() throws -> Void]
        let holds: () -> String
    }

    private var entered: [Entered] {
        let home = self.home, workspace = self.workspace!, root = workspace.root.path
        let endpoint = ModelEndpoint(url: "http://127.0.0.1:9/", model: "scripted")
        let paint = ComputerAppRef(id: "first", name: "Paint"), mail = ComputerAppRef(id: "second", name: "Mail")
        let one = McpServer(name: "first", endpoint: "http://127.0.0.1:9/mcp", tools: ["add"], enabled: true)
        let two = McpServer(name: "second", endpoint: "http://127.0.0.1:9/mcp", tools: [], enabled: false)
        var all: [Entered] = []
        all.append(Entered(what: "The saved connections", file: home.appendingPathComponent("model-connections.json"),
                           make: { try Connections.add("http://127.0.0.1:9001/first", home: home) },
                           changes: [{ try Connections.add("http://127.0.0.1:9002/second", home: home) }],
                           holds: { Connections.load(home: home).joined(separator: " ") }))
        all.append(Entered(what: "The model settings", file: home.appendingPathComponent("model-places.json"),
                           make: { try LibraryPlaces.change("add", self.folder("first"), home: home) },
                           changes: [{ try LibraryPlaces.change("add", self.folder("second"), home: home) }, { try LibraryPlaces.change("common", "off", home: home) }],
                           holds: { LibraryPlaces.load(home: home).folders.joined(separator: " ") }))
        all.append(Entered(what: "The list of MCP servers", file: home.appendingPathComponent("mcp-servers.json"),
                           make: { try Mcp.save([one], home: home) },
                           changes: [{ _ = try Mcp.importProject(workspace.root, home: home) }, { try Mcp.save([one, two], home: home) }, { try Mcp.save([], home: home) }],
                           holds: { ((try? Mcp.all(home: home)) ?? []).map(\.name).joined(separator: " ") }))
        all.append(Entered(what: "The settings for computer use", file: home.appendingPathComponent("computer-use.json"),
                           make: { try ComputerUseSettings.update(home: home) { $0.alwaysAllow(paint) } },
                           changes: [{ try ComputerUseSettings.update(home: home) { $0.deny(mail) } }, { try ComputerUseSettings().save(home: home) }],
                           holds: { let saved = ComputerUseSettings.load(home: home); return (saved.alwaysAllowed + saved.denied).map(\.id).joined(separator: " ") }))
        all.append(Entered(what: "The sites always allowed in Chat", file: home.appendingPathComponent("chat-hosts.json"),
                           make: { try NetworkSettings.addChatHost("first", home: home) },
                           changes: [{ try NetworkSettings.addChatHost("second", home: home) }, { try NetworkSettings.removeChatHost("first", home: home) }],
                           holds: { NetworkSettings.chatHosts(home: home).joined(separator: " ") }))
        all.append(Entered(what: "The internet setting of this computer", file: home.appendingPathComponent("network.json"),
                           make: { try NetworkSettings.setComputer("web", home: home) },
                           changes: [{ try NetworkSettings.setComputer("off", home: home) }, { try NetworkSettings.setComputer("ask", home: home) }],
                           holds: { ["web": "first", "off": "first second"][NetworkSettings.mode(home: home)] ?? "" }))
        all.append(Entered(what: "The internet settings of your projects", file: home.appendingPathComponent("project-network.json"),
                           make: { try NetworkSettings.setProject("ask", home: home, workspace: "/first") },
                           changes: [{ try NetworkSettings.setProject("off", home: home, workspace: "/second") }, { try NetworkSettings.setProject(nil, home: home, workspace: "/first") }],
                           holds: { ["/first", "/second"].map { NetworkSettings.project(home: home, workspace: $0) == nil ? "" : $0 }.joined(separator: " ") }))
        all.append(Entered(what: "The web search settings", file: home.appendingPathComponent("web-search.json"),
                           make: { try WebSearchSettings.use(["searxng", "http://first:1"], home: home) },
                           changes: [{ try WebSearchSettings.use(["searxng", "http://second:1/first"], home: home) }, { try WebSearchSettings.save(WebSearchSettings(), home: home) }],
                           holds: { WebSearchSettings.load(home: home).searxng }))
        all.append(Entered(what: "The saved web search keys", file: home.appendingPathComponent("web-search-keys.json"),
                           make: { try WebSearchSettings.saveKey("first", for: .brave, home: home) },
                           changes: [{ try WebSearchSettings.saveKey("second", for: .tavily, home: home) }, { try WebSearchSettings.removeKey(for: .brave, home: home) }],
                           holds: { [SearchProvider.brave, .tavily].map { WebSearchSettings.key(for: $0, home: home) ?? "" }.joined(separator: " ") }))
        all.append(Entered(what: "The generation settings", file: home.appendingPathComponent("generation.json"),
                           make: { _ = try Generation.command("temperature 0.5", endpoint: endpoint, home: home) },
                           changes: [{ _ = try Generation.command("top_p 0.5", endpoint: endpoint, home: home) }, { _ = try Generation.command("clear", endpoint: endpoint, home: home) }],
                           holds: { Generation.values(for: endpoint, home: home).keys.map { $0 == "temperature" ? "first" : "second" }.joined(separator: " ") }))
        all.append(Entered(what: "The saved settings", file: home.appendingPathComponent("preferences.json"),
                           make: { try Agent.saveStepLimit(50) },
                           changes: [{ try Agent.saveTimeLimit(minutes: 30) }, { try Agent.saveStepLimit(nil) }, { try LlamaRuntime.choose("/bin/sh") }, { try LlamaRuntime.choose(nil) }],
                           holds: { (Agent.savedStepLimit() == 50 ? "first " : "") + (Agent.savedTimeLimit() == 1800 ? "second" : "") }))
        all.append(Entered(what: "The settings for reviewing changes", file: home.appendingPathComponent("changes-mode.json"),
                           make: { try ChangesDefaults().save(home: home) },
                           changes: [{ var set = ChangesDefaults.load(home: home); set.commit = true; try set.save(home: home) }],
                           holds: { "first " + (ChangesDefaults.load(home: home).commit ? "second" : "") }))
        all.append(Entered(what: "The sandbox settings", file: home.appendingPathComponent("project-sandbox.json"),
                           make: { _ = try SandboxSettings.command("pass first", workspace: root, home: home) },
                           changes: [{ _ = try SandboxSettings.command("pass second", workspace: root, home: home) }, { _ = try SandboxSettings.command("hide /tmp/other", workspace: root, home: home) },
                                     { _ = try SandboxSettings.command("local on", workspace: root, home: home) }, { _ = try SandboxSettings.command("remove first", workspace: root, home: home) },
                                     { try SandboxSettings.save(ProjectSandbox(), home: home, workspace: root) }],
                           holds: { SandboxSettings.project(home: home, workspace: root).environment.joined(separator: " ") }))
        all.append(Entered(what: "The saved design systems", file: home.appendingPathComponent("design-systems.json"),
                           make: { try JSONEncoder().encode(["/other": "first"]).write(to: home.appendingPathComponent("design-systems.json")) },
                           changes: [{ try DesignState.chooseSystem("second", workspace: workspace, home: home) }],
                           holds: { (try? String(contentsOf: home.appendingPathComponent("design-systems.json"), encoding: .utf8)) ?? "" }))
        all.append(Entered(what: "The list of what you left as it is", file: workspace.root.appendingPathComponent(".mason/design-match.json"),
                           make: { try DesignMatch.leaveIt(workspace, key: "first") },
                           changes: [{ try DesignMatch.leaveIt(workspace, key: "second") }],
                           holds: { DesignMatch.left(workspace).joined(separator: " ") }))
        func draft(_ name: String) -> DeliveryDraft {
            DeliveryDraft(id: name, workspace: root, base: "main", baseCommit: "a", commit: "b", title: name, body: "", repository: "", branch: "b", paths: [])
        }
        all.append(Entered(what: "The list of draft pull requests", file: home.appendingPathComponent("deliveries.json"),
                           make: { try Delivery.save([draft("first")], home: home) },
                           changes: [{ try Delivery.save(Delivery.load(home: home) + [draft("second")], home: home) }],
                           holds: { Delivery.load(home: home).map(\.id).joined(separator: " ") }))
        func experiment(_ name: String) -> Experiment { Experiment(name: name, parent: root, path: root, branch: "b", revision: "r", created: Date()) }
        all.append(Entered(what: "The list of experiments", file: home.appendingPathComponent("experiments.json"),
                           make: { try Experiments.save([experiment("first")], home: home) },
                           changes: [{ try Experiments.save(Experiments.load(home: home) + [experiment("second")], home: home) }],
                           holds: { Experiments.load(home: home).map(\.name).joined(separator: " ") }))
        let gone = ProjectNote(id: UUID(), text: "removed", source: nil, sourceHash: nil, saved: Date())
        all.append(Entered(what: "The saved notes", file: ProjectNotes.file(home: home, workspace: root),
                           make: { try ProjectNotes.add("first", workspace: workspace, home: home) },
                           changes: [{ try ProjectNotes.add("second", workspace: workspace, home: home) }, { _ = try ProjectNotes.command("add second", workspace: workspace, home: home) },
                                     { try ProjectNotes.edit(gone.id, text: "second", workspace: workspace, home: home) }, { try ProjectNotes.refresh(gone.id, workspace: workspace, home: home) },
                                     { try ProjectNotes.remove(gone.id, workspace: root, home: home) }, { try ProjectNotes.clear(workspace: root, home: home) },
                                     { try ProjectNotes.restore([gone], workspace: root, home: home) }],
                           holds: { ProjectNotes.load(home: home, workspace: root).map(\.text).joined(separator: " ") }))
        all.append(Entered(what: "This project's policy", file: Policies.file(home, root),
                           make: { _ = try Policies.command("disable first", workspace: workspace, home: home) },
                           changes: [{ _ = try Policies.command("disable second", workspace: workspace, home: home) }, { _ = try Policies.command("hooks on", workspace: workspace, home: home) },
                                     { _ = try ToolCatalogue.set("run_command", on: false, workspace: workspace, home: home) }, { _ = try Skills.set("tidy", on: false, workspace: workspace, home: home) }],
                           holds: { (Policies.load(home: home, workspace: root)?.disabledTools ?? []).joined(separator: " ") }))
        return all
    }

    /// A folder the user looks for models in.
    private func folder(_ name: String) throws -> String {
        let place = base.appendingPathComponent("models-" + name)
        try FileManager.default.createDirectory(at: place, withIntermediateDirectories: true)
        return place.path
    }

    func testWhatTheUserEnteredIsNeverWrittenOver() throws {
        try put(".mcp.json", #"{"mcpServers": {"second": {"url": "http://127.0.0.1:9/mcp"}}}"#)
        try put(".mason/skills/tidy/SKILL.md", "---\ndescription: Tidy\n---\nTidy up.")
        for entry in entered {
            try entry.make()
            XCTAssertTrue(entry.holds().contains("first"), "\(entry.what) begins with what was entered: \(entry.holds())")
            let good = try Data(contentsOf: entry.file), around = try names(entry.file)
            for damage in damages(good) {
                try damage.data.write(to: entry.file)
                for (index, change) in entry.changes.enumerated() {
                    let which = "\(entry.what), \(damage.name), change \(index + 1)"
                    XCTAssertThrowsError(try change(), which) { error in
                        XCTAssertEqual("\(error)", entry.what + " could not be read, so nothing was changed. Repair or remove this file first: " + entry.file.path, which)
                    }
                    XCTAssertEqual(try? Data(contentsOf: entry.file), damage.data, which + ": the file stays as it is")
                    XCTAssertEqual(try names(entry.file), around, which + ": nothing is left beside it")
                    // The next change finds the damaged file again, also where this one wrote over it.
                    try damage.data.write(to: entry.file)
                }
            }
            // Once the file is right again the same change works, and nothing is lost.
            try good.write(to: entry.file)
            XCTAssertNoThrow(try entry.changes[0](), entry.what)
            let after = entry.holds()
            XCTAssertTrue(after.contains("first") && after.contains("second"), "\(entry.what) after the repair: \(after)")
        }
    }

    func testAnEmptyFileIsNoFile() throws {
        try put(".mcp.json", #"{"mcpServers": {"second": {"url": "http://127.0.0.1:9/mcp"}}}"#)
        for entry in entered where entry.what != "The saved design systems" {
            try FileManager.default.createDirectory(at: entry.file.deletingLastPathComponent(), withIntermediateDirectories: true)
            for (name, data) in [("empty", Data()), ("only zero bytes, as a power cut leaves it", Data(count: 64)), ("only spaces", Data(" \n".utf8))] {
                try data.write(to: entry.file)
                XCTAssertNoThrow(try entry.make(), "\(entry.what), \(name)")
                XCTAssertTrue(entry.holds().contains("first"), "\(entry.what), \(name): \(entry.holds())")
            }
        }
    }

    // MARK: what Mason remembers for itself

    private struct Remembered {
        let file: URL
        /// Remembers a word.
        let keep: (String) throws -> Void
        let holds: () -> String
    }

    private var remembered: [Remembered] {
        let home = self.home, workspace = self.workspace!, root = workspace.root.path
        func own(_ name: String) -> URL { home.appendingPathComponent(name) }
        func server(_ name: String) -> McpServer { McpServer(name: name, executable: "/bin/" + name) }
        let box = Drafts.Box.session(UUID())
        var all: [Remembered] = []
        all.append(Remembered(file: own("model-records.json"), keep: { ModelRecords.update($0, name: $0, home: home) { _ in } },
                              holds: { ModelRecords.load(home: home).models.keys.joined(separator: " ") }))
        all.append(Remembered(file: own("model-keys.json"), keep: { ModelKeys.register(ModelEndpoint(url: "http://127.0.0.1:9/", model: $0), file: "/m/\($0).gguf", home: home) },
                              holds: { ModelKeys.load(home).values.joined(separator: " ") }))
        all.append(Remembered(file: own("model-downloads.json"), keep: { DownloadRecords.add(DownloadRecord(repository: $0, file: $0, path: "/m/" + $0, task: "", tags: []), home: home) },
                              holds: { DownloadRecords.load(home: home).map(\.repository).joined(separator: " ") }))
        all.append(Remembered(file: own("hooks-approved.json"), keep: { Hooks.approve($0, fingerprint: "f", home: home) },
                              holds: { ["one", "two"].filter { Hooks.approved($0, fingerprint: "f", home: home) }.joined(separator: " ") }))
        all.append(Remembered(file: own("mcp-started.json"), keep: { Mcp.rememberStart(server($0), home: home) },
                              holds: { ["one", "two"].filter { Mcp.startApproved(server($0), home: home) }.joined(separator: " ") }))
        all.append(Remembered(file: own("mcp-tokens.json"),
                              keep: { name in
                                  var tokens = McpOAuth.load(home)
                                  tokens[name] = McpOAuth.Saved(accessToken: "t", refreshToken: nil, expiresAt: nil, clientId: "c", tokenEndpoint: "e", endpoint: "e")
                                  McpOAuth.store(tokens, home: home)
                              }, holds: { McpOAuth.load(home).keys.joined(separator: " ") }))
        all.append(Remembered(file: own("drafts.json"), keep: { var drafts = Drafts(); drafts[box] = $0; drafts.save(home: home) }, holds: { Drafts.load(home: home)[box] }))
        all.append(Remembered(file: own("discover-state.json"), keep: { var kept = DiscoverKept.load(home: home); kept.putAway($0); kept.save(home: home) },
                              holds: { DiscoverKept.load(home: home).putAway.joined(separator: " ") }))
        all.append(Remembered(file: own("appearance.json"), keep: { try ThemeFamilies.save(ThemeFamilies.find($0 == "one" ? "Kiln" : "Graphite"), home: home) },
                              holds: { ["Kiln": "one", "Graphite": "two"][ThemeFamilies.saved(home: home).name] ?? "" }))
        all.append(Remembered(file: workspace.root.appendingPathComponent(DesignVersions.folder(for: "design/home.html")).appendingPathComponent("index.json"),
                              keep: { DesignVersions.save(workspace, frame: "design/home.html", content: $0, who: "you", request: $0) },
                              holds: { DesignVersions.list(workspace, frame: "design/home.html").map(\.request).joined(separator: " ") }))
        all.append(Remembered(file: ProjectNotes.dismissedFile(home: home, workspace: root), keep: { try ProjectNotes.dismiss($0, workspace: root, home: home) },
                              holds: { ProjectNotes.dismissed(home: home, workspace: root).joined(separator: " ") }))
        return all
    }

    func testWhatMasonRemembersIsPutAsideAndBeginsAgain() throws {
        for entry in remembered {
            let name = entry.file.lastPathComponent, folder = entry.file.deletingLastPathComponent()
            let aside = folder.appendingPathComponent(entry.file.deletingPathExtension().lastPathComponent + ".damaged.json")
            try entry.keep("one")
            XCTAssertTrue(entry.holds().contains("one"), "\(name): \(entry.holds())")
            let good = try Data(contentsOf: entry.file)
            for damage in damages(good) {
                try damage.data.write(to: entry.file)
                let before = entry.holds()
                XCTAssertFalse(before.contains("one"), "\(name), \(damage.name)")
                XCTAssertNoThrow(try entry.keep("two"), "\(name), \(damage.name)")
                XCTAssertEqual(try? Data(contentsOf: aside), damage.data, "\(name), \(damage.name): kept beside it")
                XCTAssertTrue(entry.holds().contains("two"), "\(name), \(damage.name): \(entry.holds())")
                try? FileManager.default.removeItem(at: aside)
            }
        }
    }
}
