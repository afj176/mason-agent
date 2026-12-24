import SwiftUI
import MasonCore

// Pieces the thread (Thread.swift) and the side panel use: the ending card, answers in Markdown, the approval card,
// the + menu's status chips, and a moment's step rows and file diff.

/// At the end of a request that ended on a model loop, a stuck model, a limit, a project block or an unreachable
/// model server: a calm card with a bar in the ending's tone, what happened, what to do next and what was kept.
struct EndingCard: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    let ending: RunEnding
    let style: RunEnding.Style

    /// The explanation for a model loop, otherwise the session's detail.
    var message: String {
        if ending.code == "model_loop", let repeated = session.repeatStop { return repeated.explanation(kept: ending.kept > 0) }
        return session.detail
    }

    var body: some View {
        let color = Brand.tone(style.tone)
        HStack(alignment: .top, spacing: 12) {
            Image(systemName: Brand.endingIcon(ending.code))
                .font(.system(size: 16, weight: .semibold))
                .foregroundStyle(color)
                .frame(width: 22)
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 4) {
                Text(style.headline).fontWeight(.semibold).foregroundStyle(Brand.ink)
                if !message.isEmpty {
                    Text(message).foregroundStyle(Brand.ink)
                        .fixedSize(horizontal: false, vertical: true).textSelection(.enabled)
                }
                if let hint = RunEnding.hint(ending.code, terminal: false) {
                    Text(hint).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                }
                if Agent.continuable(session) {
                    Button("Continue") { model.continueRequest() }
                        .buttonStyle(ShellButtonStyle(primary: true, size: 13))
                        .disabled(model.running)
                        .help("Go on with this request with a fresh budget")
                }
                if ending.kept > 0 {
                    HStack(spacing: 6) {
                        Text(RunEnding.keptText(ending.kept)).foregroundStyle(Brand.muted)
                        Text("·").foregroundStyle(Brand.muted)
                        Button("Review changes") { model.panel = "changes"; model.showChanges = true }
                            .buttonStyle(.plain).fontWeight(.semibold).foregroundStyle(Brand.accent)
                            .help("Show what changed")
                    }
                    .font(.system(size: 12))
                }
            }
            Spacer(minLength: 0)
        }
        .font(.system(size: Size.ui))
        .padding(12).padding(.leading, 4)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(color.opacity(0.08))
        // The tone bar down the leading edge, as tall as the card.
        .overlay(alignment: .leading) { Rectangle().fill(color).frame(width: 4).accessibilityHidden(true) }
        .clipShape(RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(color.opacity(0.30)))
        .accessibilityElement(children: .contain)
        .accessibilityLabel(style.headline)
    }
}

struct ActivityRow: View {
    let activity: Activity
    @State private var expanded = false

    var body: some View {
        DisclosureGroup(isExpanded: $expanded) {
            Text(activity.result.isEmpty ? "No output." : activity.result)
                .font(.system(size: 11, design: .monospaced))
                .textSelection(.enabled)
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(8)
                .background(.quaternary.opacity(0.5), in: RoundedRectangle(cornerRadius: 6))
        } label: {
            HStack(spacing: 6) {
                switch activity.state {
                case .running: ProgressView().controlSize(.mini)
                case .completed: Image(systemName: "checkmark.circle.fill").foregroundStyle(Brand.success)
                case .failed: Image(systemName: "xmark.circle.fill").foregroundStyle(Brand.critical)
                case .denied: Image(systemName: "nosign").foregroundStyle(Brand.caution)
                case .skipped: Image(systemName: "arrow.triangle.2.circlepath").foregroundStyle(Brand.caution)
                }
                Text(Activity.label(activity.tool)).fontWeight(.medium)
                Text(activity.subject).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
                if activity.state == .denied { Text(activity.refusedBy ?? "declined").foregroundStyle(Brand.caution) }
                if activity.state == .skipped { Text("Skipped · repeated").foregroundStyle(Brand.caution) }
                if let note = activity.allowedBy, activity.state != .denied { Text(note).foregroundStyle(.secondary) }
            }
            .font(.system(size: Size.ui))
            .accessibilityElement(children: .combine)
        }
    }
}

/// Renders an answer from its Markdown blocks: fenced code as monospaced blocks, tables as grids, everything else with
/// inline Markdown. The same view shows a reply while it streams, so nothing changes look when it finishes.
struct MarkdownText: View {
    let text: String

    var body: some View { StreamingMarkdown(text: text, final: true) }
}

/// Markdown that may still be arriving (docs/design/live-runs.md, "Rendering"): every closed block is an equatable
/// view, built once; only the open tail block is parsed again as text arrives. A table is laid out when it closes.
struct StreamingMarkdown: View {
    let text: String
    var final = false

    var body: some View {
        let blocks = MarkdownBlocks.split(text, final: final)
        VStack(alignment: .leading, spacing: 8) {
            ForEach(Array(blocks.enumerated()), id: \.offset) { index, block in
                // A code block can name its file on the line before it.
                let before = index > 0 && blocks[index - 1].kind == .prose ? blocks[index - 1].text.components(separatedBy: "\n").last : nil
                MarkdownBlockView(block: block, lineBefore: before).equatable()
            }
        }
    }
}

/// One block of a reply (docs/design/rich-replies.md): code, ```chart```, ```mermaid```, a table, pictures and prose.
struct MarkdownBlockView: View, Equatable {
    let block: MarkdownBlock
    var lineBefore: String?

    var body: some View {
        switch block.kind {
        case .code:
            if !block.closed {
                // Still arriving: plain until the fence closes, so a chart or diagram is drawn once.
                ScrollView(.horizontal) {
                    Text(block.text).font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.muted).padding(10)
                }
                .background(Brand.surface, in: RoundedRectangle(cornerRadius: 10))
                .overlay(RoundedRectangle(cornerRadius: 10).stroke(Brand.seam, lineWidth: 1))
            } else {
                switch block.shown {
                case .chart(let spec): ChartCard(spec: spec, source: block.text)
                case .diagram(let diagram): DiagramCard(diagram: diagram, source: block.text)
                case .notDrawn: CodeCard(block: block, note: block.undrawn)
                default: CodeCard(block: block, lineBefore: lineBefore)
                }
            }
        case .table:
            if block.closed, case .table(let table) = block.shown {
                TableCard(table: table, source: block.text)
            } else if block.closed, block.shown == .notDrawn {
                CodeCard(block: block, note: RichBlocks.notDrawn)
            } else {
                Text(block.text).font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.muted)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
        case .prose:
            let pictures = ReplyPicture.find(block.text)
            if pictures.isEmpty {
                ProseView(lines: ProseLine.parse(block.text))
            } else {
                // Lines that are only a picture show it inline; the rest stays text.
                VStack(alignment: .leading, spacing: 8) {
                    ForEach(Array(block.text.components(separatedBy: "\n").enumerated()), id: \.offset) { _, line in
                        if let picture = ReplyPicture.only(line) { PictureCard(picture: picture) }
                        else if !line.trimmingCharacters(in: .whitespaces).isEmpty { ProseView(lines: ProseLine.parse(line)) }
                    }
                }
            }
        }
    }

    /// Inline Markdown (`code`, **bold**, links) as styled text.
    static func inline(_ text: String) -> AttributedString {
        (try? AttributedString(markdown: text, options: .init(interpretedSyntax: .inlineOnlyPreservingWhitespace))) ?? AttributedString(text)
    }
}

/// A prose block: headings, real lists (bullets and numbers, nested by depth, wrapped text hanging under its marker),
/// quotes and plain lines.
struct ProseView: View {
    let lines: [ProseLine]
    /// In a session's thread, the project's files: the paths a line names become links that open in the side panel.
    @Environment(\.projectFiles) private var projectFiles

    func styled(_ text: String) -> AttributedString { MarkdownBlockView.inline(FileMentions.linkPaths(text, known: projectFiles)) }

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            ForEach(Array(lines.enumerated()), id: \.offset) { _, line in
                switch line.kind {
                case .text:
                    Text(styled(line.text)).fixedSize(horizontal: false, vertical: true)
                case .heading(let level):
                    Text(styled(line.text))
                        .font(.system(size: level <= 1 ? Size.chat + 5 : level == 2 ? Size.chat + 3 : Size.chat + 1, weight: .semibold))
                        .padding(.top, 4)
                case .quote:
                    Text(styled(line.text)).foregroundStyle(Brand.muted)
                        .padding(.leading, 10)
                        .overlay(alignment: .leading) { Rectangle().fill(Brand.seam).frame(width: 2) }
                case .item(let depth, let marker):
                    HStack(alignment: .firstTextBaseline, spacing: 6) {
                        Text(marker == "•" ? (depth % 2 == 0 ? "•" : "◦") : marker)
                            .monospacedDigit()
                            .foregroundStyle(Brand.muted)
                            .frame(minWidth: 14, alignment: .trailing)
                        Text(styled(line.text)).fixedSize(horizontal: false, vertical: true)
                    }
                    .padding(.leading, CGFloat(depth) * 18)
                }
            }
        }
        .textSelection(.enabled)
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

/// The sandbox question (harness-speed.md §6): "This needs the internet" or "This was blocked by the sandbox", with
/// the command and its choices. The last choice keeps it blocked. The same card asks "The model keeps repeating …"
/// with Keep going and Stop (harness-like-codex-claude.md §5).
struct ChoiceCard: View {
    @EnvironmentObject var model: AppModel
    let pending: PendingChoice

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .center, spacing: 12) {
                PoseImage(pose: .awaitingApproval, height: 28)
                Label(Visible.text(pending.request.title), systemImage: pending.request.tool == "repeat" ? "arrow.triangle.2.circlepath" : "lock.shield").font(.system(size: Size.ui, weight: .semibold))
            }
            if !pending.request.detail.isEmpty { CommandBox(text: pending.request.detail) }
            HStack {
                ForEach(Array(pending.request.choices.enumerated()), id: \.offset) { index, choice in
                    if index == pending.request.choices.count - 1 {
                        Spacer()
                        Button(choice, role: .cancel) { model.choose(pending, index) }.keyboardShortcut(.cancelAction)
                            .buttonStyle(ShellButtonStyle(size: 13))
                    } else {
                        Button(choice) { model.choose(pending, index) }
                            .buttonStyle(ShellButtonStyle(primary: index == 0, size: 13))
                    }
                }
            }
        }
        .padding(14)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(Brand.caution.opacity(0.6), lineWidth: 1))
        .padding(.horizontal, 24).padding(.top, 8)
    }
}

/// Text in the monospace face, where what would hide or turn a part of it shows as a sign (review-fixes.md §22). It is as
/// tall as it is up to so many lines; a longer one scrolls in that height, in a card as in a row of a list.
struct ScrolledText: View {
    let text: String
    var size = Size.ui
    var lines = 8

    var body: some View {
        // The hidden copy gives the height; what is read lies over it.
        words.lineLimit(lines).fixedSize(horizontal: false, vertical: true).hidden()
            .overlay {
                ScrollView(.vertical) { words.fixedSize(horizontal: false, vertical: true).textSelection(.enabled) }
                    .scrollBounceBehavior(.basedOnSize)
            }
    }

    private var words: some View {
        Text(Visible.text(text)).font(.system(size: size, design: .monospaced)).frame(maxWidth: .infinity, alignment: .leading)
    }
}

/// A command in a monospace box: it wraps, and past eight lines it scrolls instead of growing.
struct CommandBox: View {
    let text: String

    var body: some View {
        ScrolledText(text: text).padding(8).background(Brand.bubble, in: RoundedRectangle(cornerRadius: 8))
    }
}

struct ApprovalCard: View {
    @EnvironmentObject var model: AppModel
    let pending: PendingApproval
    @State private var showRule = false
    @State private var rule = ""
    /// Why the text beside "Always allow…" can't be a rule.
    @State private var problem: String?

    var body: some View {
        let request = pending.request, tool = request.tool.replacingOccurrences(of: "_", with: " ")
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .center, spacing: 12) {
                PoseImage(pose: .awaitingApproval, height: 28)
                Label("Review \(tool)", systemImage: "hand.raised.fill").font(.system(size: Size.ui, weight: .semibold))
            }
            // The command as the model wrote it, in a box that wraps and scrolls past about eight lines; the shell and
            // the folder on one small line under it (small-model-harness.md §4).
            CommandBox(text: request.title)
            if !request.place.isEmpty {
                Text(Visible.line(request.place)).font(.system(size: 11)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
            }
            if !request.detail.isEmpty {
                ScrollView {
                    VStack(alignment: .leading, spacing: 0) {
                        ForEach(Array(Visible.lines(request.detail, most: 200).enumerated()), id: \.offset) { _, line in
                            Text(line.isEmpty ? " " : line)
                                .font(.system(size: 11, design: .monospaced))
                                .foregroundStyle(line.hasPrefix("+") ? Brand.success : line.hasPrefix("-") ? Brand.critical : Color.secondary)
                                .frame(maxWidth: .infinity, alignment: .leading)
                        }
                    }
                }
                .frame(maxHeight: 180)
            }
            HStack {
                Button("Allow once") { model.answer(pending, allow: true) }.keyboardShortcut(.defaultAction)
                    .buttonStyle(ShellButtonStyle(primary: true, size: 13))
                // A command ask also offers every command for the rest of this session (board B).
                if SessionAllow.isCommand(request.tool) {
                    Button(SessionAllow.button) { model.answer(pending, allow: true, allCommands: true) }
                        .buttonStyle(ShellButtonStyle(size: 13))
                        .help("Runs this command and every later one in this session without asking. Deny rules still refuse.")
                }
                // Only when a rule could answer the next question like this one.
                if let offer = request.offer {
                    if request.tool == "network" {
                        // A host is kept as it is: one list per project, for commands and for the web tools.
                        Button("Always for this project") { if let wrong = model.alwaysAllow(pending, offer) { model.notice = wrong } }
                            .buttonStyle(ShellButtonStyle(size: 13))
                    } else {
                        Button("Always allow…") { rule = offer; problem = nil; showRule = true }
                            .buttonStyle(ShellButtonStyle(size: 13))
                    }
                }
                Spacer()
                Button("Decline", role: .cancel) { model.answer(pending, allow: false) }.keyboardShortcut(.cancelAction)
                    .buttonStyle(ShellButtonStyle(size: 13))
            }
        }
        .padding(14)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(Brand.caution.opacity(0.6), lineWidth: 1))
        .padding(.horizontal, 24).padding(.top, 8)
        .popover(isPresented: $showRule) {
            VStack(alignment: .leading, spacing: 10) {
                Text("Always allow \(tool)").font(.system(size: Size.ui, weight: .semibold))
                VStack(alignment: .leading, spacing: 4) {
                    let label = request.ruleWords
                    Text(label).font(.system(size: 12)).foregroundStyle(.secondary).accessibilityHidden(true)
                    TextField(label, text: $rule, prompt: Text(request.offer ?? ""))
                        .labelsHidden().autocorrectionDisabled()
                        .font(.system(size: Size.ui, design: .monospaced))
                        .onSubmit(save)
                        .onChange(of: rule) { _, _ in problem = nil }
                }
                if let problem {
                    Text(problem).font(.system(size: 12)).foregroundStyle(Brand.critical).fixedSize(horizontal: false, vertical: true)
                }
                Text(request.ruleNote)
                    .font(.system(size: 12)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                Button("Save rule and allow", action: save)
            }
            .frame(width: 340, alignment: .leading)
            .padding(16)
        }
    }

    func save() {
        problem = model.alwaysAllow(pending, rule)
        if problem == nil { showRule = false }
    }
}

/// Beside the session's controls: "Pull request" while the project's delivery has an open pull request, and
/// "N background" while background runs work for the project. The pull request chip opens Settings; the background
/// chip opens the Background list, the same as Settings, Project, Background.
struct SessionStatusChips: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    @State private var pullRequest: String?
    @State private var background = 0
    @State private var showBackground = false

    var home: URL { model.store?.folder.deletingLastPathComponent() ?? DataHome.url }

    var body: some View {
        HStack(spacing: 6) {
            if let pullRequest {
                Button { model.openCommit() } label: { Label("Pull request", systemImage: "arrow.triangle.pull").lineLimit(1) }
                    .buttonStyle(.plain).controlChip()
                    .help("The draft pull request (\(pullRequest)) and its feedback")
            }
            if let label = SessionChips.backgroundLabel(background) {
                // The same Background list as Settings, Project, opened here.
                Button { showBackground = true } label: { Label(label, systemImage: "arrow.triangle.branch").lineLimit(1) }
                    .buttonStyle(.plain).controlChip()
                    .help("This project's background runs")
                    .popover(isPresented: $showBackground, arrowEdge: .bottom) {
                        Form { BackgroundSection() }
                            .formStyle(.grouped)
                            .frame(width: 560, height: 420)
                            .environmentObject(model)
                    }
            }
        }
        .task(id: session.workspace) {
            // Both live in files other processes write, so they are read again every few seconds.
            while !Task.isCancelled {
                refresh()
                try? await Task.sleep(for: .seconds(2))
            }
        }
    }

    func refresh() {
        guard let workspace = try? Workspace(path: session.workspace) else { pullRequest = nil; background = 0; return }
        pullRequest = SessionChips.pullRequest(Delivery.current(workspace, home: home))
        // Background runs belong to the project, also when this session is one of their worktrees.
        let project = (try? Workspace(path: session.listedProject)) ?? workspace
        background = SessionChips.activeTasks(BackgroundTasks.all(workspace: project, home: home).map { $0.status })
    }
}

struct FileDiff: View {
    @EnvironmentObject var model: AppModel
    let change: FileChange
    /// The row whose comment is being written.
    @State private var commenting: Int?

    var body: some View {
        // A binary or very large file has no text to compare, so it is listed without lines.
        let rows = change.isOpaque ? [] : Diff.lines(before: change.before, after: change.deleted ? "" : change.after)
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text(change.path).fontWeight(.medium)
                Text("+\(rows.filter { $0.kind == .added }.count)").foregroundStyle(Brand.success)
                Text("−\(rows.filter { $0.kind == .removed }.count)").foregroundStyle(Brand.critical)
                if change.deleted { Text("deleted").foregroundStyle(.secondary) } else if change.created { Text("new file").foregroundStyle(.secondary) }
                if change.isOpaque { Text("binary or large file").foregroundStyle(.secondary) }
                if change.byCommand == true { Text("by a command").foregroundStyle(.secondary) }
            }
            .font(.system(size: Size.ui))
            ScrollView(.horizontal) {
                VStack(alignment: .leading, spacing: 0) {
                    ForEach(Array(visible(rows).enumerated()), id: \.offset) { offset, row in
                        if let row {
                            HStack(spacing: 4) {
                                let place = "\(change.path) · \(row.kind == .removed ? "original" : "updated") line \(row.number)"
                                Button { commenting = offset } label: { Image(systemName: "plus.bubble").font(.system(size: 11)) }
                                    .buttonStyle(.plain).foregroundStyle(.secondary)
                                    .help("Comment on this line").accessibilityLabel("Comment on \(place)")
                                    .popover(isPresented: Binding(get: { commenting == offset }, set: { if !$0 { commenting = nil } }), arrowEdge: .leading) {
                                        CommentEditor(location: place) { model.addComment(path: change.path, row: row, note: $0) }
                                    }
                                Text("\(String(row.number).leftPadded(5)) \(String(row.kind.rawValue)) \(row.text)")
                                    .font(.system(size: 11, design: .monospaced))
                                    .foregroundStyle(row.kind == .added ? Brand.success : row.kind == .removed ? Brand.critical : Color.primary)
                                    .frame(maxWidth: .infinity, alignment: .leading)
                            }
                            .background(row.kind == .added ? Brand.success.opacity(0.10) : row.kind == .removed ? Brand.critical.opacity(0.10) : Color.clear)
                        } else {
                            Text("      ⋯").font(.system(size: 11, design: .monospaced)).foregroundStyle(.secondary)
                        }
                    }
                }
                .textSelection(.enabled)
            }
            .padding(8)
            .background(.quaternary.opacity(0.4), in: RoundedRectangle(cornerRadius: 8))
        }
    }

    /// Changed lines with two lines of context; nil marks a gap. Capped so a huge file stays responsive.
    func visible(_ rows: [DiffLine]) -> [DiffLine?] {
        var keep = [Bool](repeating: false, count: rows.count)
        for (index, row) in rows.enumerated() where row.kind != .same {
            for near in max(0, index - 2)...min(rows.count - 1, index + 2) { keep[near] = true }
        }
        var result: [DiffLine?] = [], gap = false
        for (index, row) in rows.enumerated() where result.count < 600 {
            if !keep[index] { gap = true; continue }
            if gap, !result.isEmpty { result.append(nil) }
            gap = false
            result.append(row)
        }
        return result
    }
}

extension String {
    func leftPadded(_ width: Int) -> String { count >= width ? self : String(repeating: " ", count: width - count) + self }
}
