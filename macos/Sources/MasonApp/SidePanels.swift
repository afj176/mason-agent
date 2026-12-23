import SwiftUI
import WebKit
import MasonCore

// The Files and Website panels of the side panel.

/// The project's files, and one of them to read. The filter box stays at the top (⌘P puts focus in it); below it the
/// folder tree, folders first, with an A or M on the files this session added or changed (FileMentions), or the
/// files matching the filter. The model can point at a line with open_file.
struct FilesPanel: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    @State private var filter = ""
    @State private var paths: [String] = []
    @State private var clipped = false
    /// The folders opened in the tree, by path.
    @State private var opened: Set<String> = []
    @FocusState private var filterFocused: Bool

    var marks: [String: String] { FileMentions.marks(session) }

    /// The tree rows inside open folders.
    var treeRows: [FileMentions.TreeRow] {
        var rows: [FileMentions.TreeRow] = []
        var closedAt: Int?
        for row in FileMentions.tree(paths, marks: marks) {
            if let depth = closedAt { if row.depth > depth { continue } else { closedAt = nil } }
            rows.append(row)
            if row.folder, !opened.contains(row.path) { closedAt = row.depth }
        }
        return rows
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            TextField(FileMentions.filterHint, text: $filter)
                .textFieldStyle(.roundedBorder)
                .focused($filterFocused)
                .padding(12)
                .accessibilityLabel("Filter files")
                .onSubmit { if !filter.trimmingCharacters(in: .whitespaces).isEmpty, let first = matches.first { show(first) } }
            if let open = model.fileShown {
                FileReader(session: session, path: open, pointed: model.fileLine).id(open)
            } else if paths.isEmpty {
                ContentUnavailableView("No files", systemImage: "folder", description: Text("This project has no files yet."))
            } else {
                ScrollView {
                    LazyVStack(alignment: .leading, spacing: 0) {
                        if filter.trimmingCharacters(in: .whitespaces).isEmpty {
                            ForEach(treeRows, id: \.path) { row in treeRow(row) }
                        } else if matches.isEmpty {
                            Text("No file matches \(filter).").font(.system(size: 12)).foregroundStyle(Brand.muted).padding(12)
                        } else {
                            ForEach(matches, id: \.self) { path in matchRow(path) }
                        }
                    }
                    .padding(.horizontal, 8).padding(.bottom, 8)
                }
                if clipped { Text("The first 2,000 files are listed.").font(.system(size: 11)).foregroundStyle(.secondary).padding(12) }
            }
        }
        .task(id: "\(session.workspace)|\(session.turns.count)") {
            let workspace = session.workspace
            let listing = await Task.detached(priority: .userInitiated) { try? Workspace(path: workspace).files(limit: 2000) }.value
            paths = listing?.paths ?? []
            clipped = listing?.truncated ?? false
            // The folders holding a changed file start open, so its mark shows.
            for path in marks.keys {
                var parts = path.split(separator: "/").map(String.init)
                parts.removeLast()
                var key = ""
                for part in parts { key = key.isEmpty ? part : key + "/" + part; opened.insert(key) }
            }
        }
        .onChange(of: filter) { _, text in if !text.isEmpty { model.fileShown = nil } }
        .onAppear { if model.focusFilesFilter { DispatchQueue.main.async { takeFocus() } } }
        .onChange(of: model.focusFilesFilter) { _, now in if now { takeFocus() } }
    }

    /// ⌘P: focus in the filter box; the field selects what is in it as it takes focus.
    func takeFocus() {
        filterFocused = true
        model.focusFilesFilter = false
    }

    var matches: [String] { FileMentions.suggest(filter, files: paths, limit: 200) }

    func show(_ path: String) {
        model.fileLine = 1
        model.fileShown = path
    }

    func treeRow(_ row: FileMentions.TreeRow) -> some View {
        Button {
            if row.folder { if opened.contains(row.path) { opened.remove(row.path) } else { opened.insert(row.path) } } else { show(row.path) }
        } label: {
            HStack(spacing: 6) {
                if row.folder {
                    Image(systemName: opened.contains(row.path) ? "chevron.down" : "chevron.right").font(.system(size: 9, weight: .semibold)).foregroundStyle(Brand.muted).frame(width: 10)
                    Image(systemName: "folder").font(.system(size: 11)).foregroundStyle(Brand.muted)
                    Text(String(row.name.dropLast())).foregroundStyle(Brand.ink)
                } else {
                    Color.clear.frame(width: 10)
                    Image(systemName: "doc").font(.system(size: 11)).foregroundStyle(Brand.muted)
                    Text(row.name).foregroundStyle(Brand.ink)
                }
                Spacer(minLength: 6)
                if !row.mark.isEmpty { mark(row.mark) }
            }
            .font(.system(size: 12.5))
            .lineLimit(1)
            .padding(.leading, CGFloat(row.depth) * 14 + 4).padding(.trailing, 8)
            .frame(height: 24)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(row.path)
        .accessibilityLabel(row.folder ? "Folder \(row.path)" : row.path + (row.mark == "A" ? ", added" : row.mark == "M" ? ", modified" : ""))
    }

    func matchRow(_ path: String) -> some View {
        Button { show(path) } label: {
            HStack(spacing: 8) {
                Image(systemName: "doc").font(.system(size: 11)).foregroundStyle(Brand.muted)
                Text((path as NSString).lastPathComponent).foregroundStyle(Brand.ink).lineLimit(1)
                Text(path).font(.system(size: 11.5)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.head)
                Spacer(minLength: 6)
                if let found = marks[path] { mark(found) }
            }
            .font(.system(size: 12.5))
            .padding(.horizontal, 4)
            .frame(height: 24)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(path)
    }

    /// A or M in the warning colour.
    func mark(_ text: String) -> some View {
        Text(text).font(.system(size: 11, weight: .semibold, design: .monospaced)).foregroundStyle(Brand.caution)
    }
}

/// One file with line numbers, for reading. A line the model pointed at is marked and brought into view.
/// The header matches the other platforms: Preview | Source for an HTML page, find in the source, reload, and open
/// in another app.
struct FileReader: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    let path: String
    let pointed: Int
    @State private var lines: [String] = []
    @State private var problem: String?
    @State private var previewing = false
    @State private var revision = 0
    @State private var finding = false
    @State private var needle = ""
    @State private var matchIndex = 0
    @StateObject private var page = FilePage()

    /// An HTML page also runs: Preview shows it running (scripts, canvas, WebGL), Source shows its text.
    var isPage: Bool { ["html", "htm"].contains((path as NSString).pathExtension.lowercased()) }

    /// The lines holding a match, one entry per match, up to 2,000.
    var matches: [Int] {
        guard !needle.isEmpty else { return [] }
        var found: [Int] = []
        for (index, text) in lines.enumerated() {
            var rest = text[...]
            while let range = rest.range(of: needle, options: .caseInsensitive), found.count < 2000 {
                found.append(index + 1)
                rest = rest[range.upperBound...]
            }
            if found.count >= 2000 { break }
        }
        return found
    }

    var body: some View {
        let found = matches
        let current = found.isEmpty ? 0 : found[min(matchIndex, found.count - 1)]
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 8) {
                Button { model.fileShown = nil } label: { Image(systemName: "chevron.left") }
                    .help("Back to the list of files").accessibilityLabel("Back to the list of files")
                Text(path).font(.system(size: Size.ui, weight: .semibold)).lineLimit(1).truncationMode(.head).textSelection(.enabled)
                Spacer()
                if isPage {
                    Picker("Show", selection: $previewing) {
                        Text("Preview").tag(true)
                        Text("Source").tag(false)
                    }
                    .pickerStyle(.segmented).labelsHidden().fixedSize()
                    .accessibilityLabel("Page preview or source")
                }
                Button { finding.toggle(); if finding { previewing = false } } label: { Image(systemName: "magnifyingglass") }
                    .help("Find in the source").accessibilityLabel("Find in the source")
                Button { if previewing { page.reload() } else { revision += 1 } } label: { Image(systemName: "arrow.clockwise") }
                    .help("Reload").accessibilityLabel("Reload")
                Button { NSWorkspace.shared.open(URL(fileURLWithPath: session.workspace).appendingPathComponent(path)) } label: { Image(systemName: "arrow.up.forward.app") }
                    .help("Open in another app").accessibilityLabel("Open in another app")
            }
            .padding(12)
            if finding {
                HStack(spacing: 8) {
                    TextField("Find in source…", text: $needle).textFieldStyle(.roundedBorder).frame(width: 175)
                        .onSubmit { if !found.isEmpty { matchIndex = (matchIndex + 1) % found.count } }
                        .accessibilityLabel("Find in the source")
                    Button { if !found.isEmpty { matchIndex = (matchIndex - 1 + found.count) % found.count } } label: { Image(systemName: "chevron.up") }
                        .help("Previous match").accessibilityLabel("Previous match").disabled(found.isEmpty)
                    Button { if !found.isEmpty { matchIndex = (matchIndex + 1) % found.count } } label: { Image(systemName: "chevron.down") }
                        .help("Next match").accessibilityLabel("Next match").disabled(found.isEmpty)
                    if !needle.isEmpty {
                        Text(found.isEmpty ? "No matches" : "\(min(matchIndex, found.count - 1) + 1) / \(found.count)\(found.count == 2000 ? "+" : "")")
                            .font(.system(size: 11)).foregroundStyle(.secondary)
                    }
                    Spacer()
                }
                .padding([.horizontal, .bottom], 12)
            }
            Divider()
            if isPage && previewing {
                if page.problem.isEmpty {
                    WebViewHost(view: page.view).frame(maxWidth: .infinity, maxHeight: .infinity)
                        .accessibilityLabel("Preview of \(path)")
                } else {
                    Text(page.problem).foregroundStyle(.secondary).padding(12)
                    Spacer()
                }
            } else if let problem {
                Text(problem).foregroundStyle(.secondary).padding(12)
                Spacer()
            } else {
                ScrollViewReader { proxy in
                    ScrollView([.vertical, .horizontal]) {
                        LazyVStack(alignment: .leading, spacing: 0) {
                            ForEach(Array(lines.enumerated()), id: \.offset) { index, text in
                                HStack(alignment: .top, spacing: 12) {
                                    Text("\(index + 1)").foregroundStyle(.secondary).frame(width: 44, alignment: .trailing)
                                    Text(text.isEmpty ? " " : text)
                                }
                                .font(.system(size: 12, design: .monospaced))
                                .frame(maxWidth: .infinity, alignment: .leading)
                                .background(index + 1 == current ? Brand.accent.opacity(0.28)
                                            : pointed > 1 && index + 1 == pointed ? Brand.caution.opacity(0.22) : Color.clear)
                                .id(index + 1)
                            }
                        }
                        .textSelection(.enabled)
                        .padding(.vertical, 8)
                    }
                    .onChange(of: lines.count) { _, _ in
                        if pointed > 1 { proxy.scrollTo(min(pointed, max(1, lines.count)), anchor: .center) }
                    }
                    .onChange(of: current) { _, line in
                        if line > 0 { proxy.scrollTo(line, anchor: .center) }
                    }
                }
                Divider()
                Text("\(lines.count) line\(lines.count == 1 ? "" : "s"). This is for reading; ask Mason to change the file.")
                    .font(.system(size: 11)).foregroundStyle(.secondary).padding(8)
            }
        }
        .task(id: path + "|\(pointed)|\(revision)") {
            do {
                lines = try Workspace(path: session.workspace).read(path).components(separatedBy: "\n")
                problem = nil
            } catch {
                lines = []
                problem = model.describe(error)
            }
        }
        .onChange(of: needle) { _, text in
            matchIndex = 0
            if !text.isEmpty { previewing = false }
        }
        .onChange(of: previewing) { _, now in
            if now { finding = false; page.show(path, in: session.workspace) } else { page.stop() }
        }
        .onDisappear { page.stop() }
    }
}

/// The running page behind an HTML file's Preview: the project served on this computer, in a web view that may
/// load nothing from anywhere else.
@MainActor
final class FilePage: NSObject, ObservableObject, WKNavigationDelegate {
    @Published var problem = ""
    let view: WKWebView
    private let gate: LoopbackGate
    private var pages: PagePreview?

    override init() {
        let configuration = WKWebViewConfiguration()
        gate = LoopbackGate(configuration)
        view = WKWebView(frame: .zero, configuration: configuration)
        super.init()
        view.navigationDelegate = self
    }

    func show(_ path: String, in workspace: String) {
        problem = ""
        do {
            let folder = try Workspace(path: workspace)
            let served = try pages ?? PagePreview(workspace: folder)
            pages = served
            guard let url = URL(string: served.address(of: path)) else { problem = "\(path) could not be shown."; return }
            gate.load { [view] in _ = view.load(URLRequest(url: url)) }
        } catch {
            problem = "The project's pages could not be served."
        }
    }

    func reload() { view.reload() }

    func stop() {
        view.stopLoading()
        gate.load { [view] in _ = view.loadHTMLString("", baseURL: nil) }
        pages?.stop(); pages = nil
    }

    func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction, decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        decisionHandler(navigationAction.request.url.map(WebsiteState.loopback) == true ? .allow : .cancel)
    }
}

/// The web view behind the Website panel, kept by the app so a page stays loaded while another panel is shown.
@MainActor
final class WebsiteState: NSObject, ObservableObject, WKScriptMessageHandler, WKNavigationDelegate {
    @Published var note = ""
    @Published var picked: PreviewPick?
    @Published var picking = false
    @Published var serving = false
    @Published var busy = false
    /// The command that starts the project's server, while the user is asked about it, and what a yes starts.
    @Published private(set) var question: (ask: ApprovalRequest, command: String, workflow: String, port: Int, session: UUID)?
    let view: WKWebView
    /// A page here may load only from this computer: its own requests to other hosts are blocked too.
    private let gate: LoopbackGate
    /// The project page shown, or empty when a server's address is shown.
    var page = ""
    private var pages: PagePreview?
    private var root = ""
    private var server: SitePreview.DevServer?

    override init() {
        let configuration = WKWebViewConfiguration()
        configuration.userContentController.addUserScript(WKUserScript(source: SitePreview.script, injectionTime: .atDocumentStart, forMainFrameOnly: true))
        gate = LoopbackGate(configuration)
        view = WKWebView(frame: .zero, configuration: configuration)
        super.init()
        configuration.userContentController.add(self, name: "mason")
        view.navigationDelegate = self
    }

    /// True for an address on this computer, which is all the panel shows.
    static func loopback(_ url: URL) -> Bool {
        if url.absoluteString == "about:blank" { return true }
        guard url.scheme == "http", let host = url.host else { return false }
        return host == "127.0.0.1" || host == "localhost" || host == "::1"
    }

    /// Serves the session's project, stopping what was started for another one.
    func use(_ workspace: String) {
        guard workspace != root else { return }
        pages?.stop(); pages = nil
        stopServer()
        root = workspace; page = ""; picked = nil; note = ""; question = nil
        guard let folder = try? Workspace(path: workspace), let made = try? PagePreview(workspace: folder) else { note = "The project's pages could not be served."; return }
        pages = made
        if folder.exists("index.html") { open("index.html") } else { note = "Type the path of an HTML page in this project, or start its development server." }
    }

    func open(_ given: String) {
        let text = given.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty, !root.isEmpty else { return }
        picked = nil; picking = false
        if text.hasPrefix("http://") || text.hasPrefix("https://") {
            guard let url = URL(string: text), WebsiteState.loopback(url) else { note = "The Website panel shows this project's pages and servers on this computer (127.0.0.1 or localhost), not the web."; return }
            page = ""
            note = "Showing \(text)."
            gate.load { [view] in _ = view.load(URLRequest(url: url)) }
            return
        }
        guard let folder = try? Workspace(path: root), folder.exists(text), ["html", "htm"].contains((text as NSString).pathExtension.lowercased()),
              let pages, let url = URL(string: pages.address(of: text)) else { note = "\(text) is not an HTML page in this project."; return }
        page = text
        note = "Showing \(text)."
        gate.load { [view] in _ = view.load(URLRequest(url: url)) }
    }

    func togglePick() {
        picking.toggle()
        view.evaluateJavaScript(picking ? SitePreview.arm : SitePreview.disarm, completionHandler: nil)
        if picking { note = "Click an element in the page." }
    }

    func verifyClick() {
        guard let picked, !page.isEmpty, !busy, let folder = try? Workspace(path: root) else { return }
        busy = true
        note = "Clicking it in a fresh browser…"
        let shown = page
        Task {
            do { note = try await SitePreview.verifyClick(folder, page: shown, selector: picked.selector) }
            catch { note = (error as? MasonError)?.description ?? error.localizedDescription }
            busy = false
        }
    }

    /// The command is one of the project's own, so it starts once a rule, the access level or the user allowed it
    /// (docs/design/review-fixes.md §4).
    func startServer(workflow: String, port: String, for session: Session) {
        guard !busy, let folder = try? Workspace(path: root) else { return }
        guard !workflow.isEmpty, let number = Int(port) else { note = "Name the workflow that starts the server, and the port it listens on."; return }
        question = nil
        do {
            switch try ProjectCommand.server(workflow, in: folder, session: session) {
            case .starts(let command): run(command, of: workflow, port: number, in: folder)
            case .refused: note = ProjectCommand.refusedWords
            case .asks(let ask, let command): question = (ask, command, workflow, number, session.id); note = ""
            }
        } catch { note = (error as? MasonError)?.description ?? error.localizedDescription }
    }

    private func run(_ command: String, of workflow: String, port: Int, in folder: Workspace) {
        busy = true
        note = "Starting \(workflow) with your account, and waiting for port \(port)…"
        Task {
            do {
                let started = try await SitePreview.DevServer(workspace: folder, workflow: workflow, command: command, port: port)
                server = started
                serving = true
                open(started.address)
            } catch { note = (error as? MasonError)?.description ?? error.localizedDescription }
            busy = false
        }
    }

    func answer(allow: Bool) {
        guard let asked = question, let folder = try? Workspace(path: root) else { return }
        question = nil
        guard allow else { note = "The server was not started."; return }
        ProjectCommand.allowServer(asked.command, session: asked.session)
        if !busy { run(asked.command, of: asked.workflow, port: asked.port, in: folder) }
    }

    func stopServer() {
        guard let running = server else { return }
        server = nil
        serving = false
        note = "Stopped the development server."
        Task { await running.stop() }
    }

    func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
        guard let text = message.body as? String else { return }
        picking = false
        picked = SitePreview.pick(from: text, page: page.isEmpty ? (view.url?.absoluteString ?? "the page") : page)
        if let picked { note = SitePreview.evidence(picked) }
    }

    /// A navigation to anywhere but this computer is refused: the panel is for the project, not for the web.
    func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction, decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        decisionHandler(navigationAction.request.url.map(WebsiteState.loopback) == true ? .allow : .cancel)
    }
}

struct WebViewHost: NSViewRepresentable {
    let view: WKWebView
    func makeNSView(context: Context) -> WKWebView { view }
    func updateNSView(_ nsView: WKWebView, context: Context) {}
}

/// The project's pages, or a development server on this computer: to look at, and to pick elements from.
struct WebsitePanel: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var state: WebsiteState
    let session: Session
    @State private var address = "index.html"
    @State private var workflow = ""
    @State private var port = ""
    @State private var projectPages: [PreviewItem] = []

    /// Charts, tables, diagrams, pictures and pages from this session's replies, in reply order.
    var conversation: [PreviewItem] {
        var seen: Set<String> = [], items: [PreviewItem] = []
        for turn in session.turns {
            for item in PreviewItem.items(in: turn.answer, changes: turn.undone ? [] : turn.changes) where seen.insert(item.id).inserted { items.append(item) }
        }
        return items
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 8) {
                PreviewPicker(conversation: conversation, project: projectPages, current: model.previewItem?.title ?? (state.page.isEmpty ? "The project" : state.page))
                Spacer()
                if model.previewItem != nil { Button("Project pages") { model.previewItem = nil }.buttonStyle(LinkButtonStyle()) }
            }
            .padding(.horizontal, 12).frame(height: 36)
            .overlay(alignment: .bottom) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
            if let item = model.previewItem {
                PreviewItemView(item: item).frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            } else {
                website
            }
        }
        .task(id: session.workspace) {
            let listing = try? Workspace(path: session.workspace).files(limit: 2000)
            projectPages = PreviewItem.projectPages(listing?.paths ?? [])
        }
    }

    func startServer() {
        let start = { [state, session, name = workflow.trimmingCharacters(in: .whitespaces), number = port.trimmingCharacters(in: .whitespaces)] in
            state.startServer(workflow: name, port: number, for: session)
        }
        if model.trusts(session.workspace, then: { _ in start() }) { start() }
    }

    var website: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                TextField("index.html, or http://127.0.0.1:3000/", text: $address).textFieldStyle(.roundedBorder).onSubmit { state.open(address) }
                    .help("A page of this project, or the address of a server on this computer")
                Button("Open") { state.open(address) }
            }
            HStack {
                Button(state.picking ? "Cancel Pick" : "Pick Element") { state.togglePick() }.help("Then click something in the page to tell Mason about it")
                Button("Verify Click") { state.verifyClick() }.disabled(state.picked == nil || state.page.isEmpty || state.busy)
                    .help("Click the picked element in a fresh browser, at a phone width and a desktop width")
                Spacer()
            }
            DisclosureGroup("Development server") {
                HStack {
                    TextField("Workflow", text: $workflow).textFieldStyle(.roundedBorder).help("A workflow in mason.workflows.json that starts the project's server")
                    TextField("Port", text: $port).textFieldStyle(.roundedBorder).frame(width: 70)
                    Button(state.serving ? "Stop" : "Start") { if state.serving { state.stopServer() } else { startServer() } }
                        .disabled(state.busy)
                }
            }
            if let asked = state.question?.ask {
                VStack(alignment: .leading, spacing: 8) {
                    CommandBox(text: asked.title)
                    if !asked.place.isEmpty { Text(asked.place).font(.system(size: 11)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.middle) }
                    Text(asked.detail).font(.system(size: 11)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                    HStack {
                        Button("Allow once") { state.answer(allow: true) }.buttonStyle(ShellButtonStyle(primary: true, size: 13))
                        Button("Decline") { state.answer(allow: false) }.buttonStyle(ShellButtonStyle(size: 13))
                    }
                }
            }
            if !state.note.isEmpty {
                Text(state.note).font(.system(size: 11)).textSelection(.enabled).frame(maxWidth: .infinity, alignment: .leading)
            }
            if state.picked != nil {
                Button("Add to Request") {
                    let existing = model.draft
                    model.draft = existing + (existing.isEmpty || existing.hasSuffix("\n") ? "" : "\n\n") + state.note + "\n"
                }
                .help("Put what is shown above into your next request")
            }
            WebViewHost(view: state.view).frame(minHeight: 320).clipShape(RoundedRectangle(cornerRadius: 8))
                .overlay(RoundedRectangle(cornerRadius: 8).stroke(Color.secondary.opacity(0.3)))
        }
        .padding(12)
        .task(id: session.workspace) { state.use(session.workspace) }
        .onChange(of: model.pageShown) { _, wanted in
            if let wanted { address = wanted; state.open(wanted); model.pageShown = nil }
        }
        .onAppear {
            if let wanted = model.pageShown { address = wanted; state.use(session.workspace); state.open(wanted); model.pageShown = nil }
        }
    }
}

extension AppModel {
    /// The mason command line tool inside the app, which is what runs a background task.
    var masonProgram: String { Bundle.main.resourceURL?.appendingPathComponent("bin/mason").path ?? "/usr/local/bin/mason" }

    /// Runs one of the commands the app shares with the command line, and shows what it says.
    func hostCommand(_ name: String, _ rest: String, in session: Session) {
        guard let workspace = try? Workspace(path: session.workspace) else { notice = "The project folder is no longer available."; return }
        let home = store?.folder.deletingLastPathComponent() ?? DataHome.url
        let automatic = session.permission.allowsAuto && !session.askOnly
        // Background runs belong to the project, also when this session is a background run's worktree.
        let project = (try? Workspace(path: session.listedProject)) ?? workspace
        Task {
            do {
                switch name {
                case "/experiment", "/experiments": notice = try await Experiments.command(rest, workspace: workspace, home: home)
                case "/deliver":
                    let said = try await Delivery.command(rest, workspace: workspace, home: home)
                    notice = said.text
                    // Feedback to act on is put in the request box for the user to send.
                    if let request = said.request { drafts.putBack(request, in: .session(session.id)) }
                case "/task", "/tasks": notice = try await BackgroundTasks.taskCommand(rest, workspace: project, endpoint: endpoint, permission: automatic ? .auto : (session.askOnly ? .readOnly : session.permission), program: masonProgram, home: home)
                case "/bg":
                    // A run in a folder without Git asks first, as the Run in the background button does.
                    let verbs = ["", "list", "help", "allow", "deny", "stop", "open", "apply", "discard", "here", "init"]
                    let first = rest.split(separator: " ").first.map { $0.lowercased() } ?? ""
                    if !verbs.contains(first), !BackgroundTasks.isRepository(project) {
                        backgroundAsk = rest
                        backgroundAsking = true
                        return
                    }
                    notice = try await BackgroundTasks.command(rest, workspace: project, endpoint: endpoint, permission: session.askOnly ? .readOnly : session.permission, program: masonProgram, home: home)
                    refreshBackground()
                case "/roles", "/role": notice = ModelsWords.oneModel
                case "/thinking", "/reasoning": thinkingCommand(rest)
                case "/model", "/models": modelCommand(rest)
                case "/policy": notice = try Policies.command(rest, workspace: workspace, home: home)
                case "/sandbox": notice = try SandboxSettings.command(rest, workspace: session.listedProject, home: home)
                case "/bundle", "/bundles": notice = try Bundles.command(rest, home: home)
                case "/skills": notice = try Skills.command(rest, workspace: workspace, home: home)
                case "/tools":
                    // "/tools add KIND" runs the existing command for that kind; without its details it opens Add tools there.
                    if case .add(let command, let more) = ToolRows.parse(rest) {
                        let kind = rest.split(separator: " ").dropFirst().first.map(String.init) ?? ""
                        if command == "/mcp" || more.split(separator: " ").count <= 1 { showAddTools(AddTools.section(forKind: kind)) }
                        else { hostCommand(command, more, in: session) }
                        return
                    }
                    notice = try ToolRows.command(rest, session: self.session ?? session, workspace: workspace, home: home)
                    toolsRevision += 1
                case "/access":
                    guard self.session?.id == session.id, var current = editable() else { return }
                    notice = Access.command(rest, session: &current, home: home)
                    save(current)
                case "/update":
                    // In the app, installing goes through the update card at the foot of the sidebar.
                    if rest.trimmingCharacters(in: .whitespaces).lowercased() == "install" {
                        _ = await UpdateCheck.refresh(home: home, force: true)
                        refreshUpdateNotice()
                        if updateRelease == nil, case .hidden = updateCard { notice = "Mason \(MasonVersion.current) is the latest release." } else { startUpdateDownload() }
                        return
                    }
                    notice = await UpdateCheck.command(rest, home: home)
                    refreshUpdateNotice()
                case "/notes", "/note":
                    notice = try ProjectNotes.command(ProjectNotes.arguments(name, rest), workspace: workspace, home: home)
                    reloadNotes()
                case "/generation": notice = try await commandText(name, rest).text
                case "/languages", "/language":
                    if rest.hasPrefix("install") { notice = "Installing. This can take a few minutes." }
                    notice = try await LanguageServers.command(rest, workspace: workspace, home: home)
                default: notice = try await commandText("/network", rest).text
                }
            } catch {
                notice = describe(error)
            }
        }
    }
}
