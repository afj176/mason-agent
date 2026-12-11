import SwiftUI
import AppKit
import MasonCore

// The side panel (docs/design/thread-first.md §3): Changes, Preview and Files, closed until asked for. Changes lists
// each file the session changed with what you decided, and shows one file's diff a part at a time: Undo this part,
// Undo file, Keep file, and a comment box under any line, sent with the next message or now with Ask Mason to fix.

struct SidePanel: View {
    @EnvironmentObject var model: AppModel
    let session: Session

    var changedCount: Int { ActivityScenes.sessionChanges(session).count }
    var filter: ChangesFilter { model.changesFilter ?? ChangesFilter.preferred(session) }

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 4) {
                tab(changedCount > 0 ? "Changes \(changedCount)" : "Changes", "changes")
                tab("Preview", "website")
                tab("Files", "files")
                DesignTabButton(design: model.design, workspace: session.workspace)
                if model.panel == "plan" { tab("Plan", "plan") }
                if model.panel == "commit" { tab("Commit", "commit") }
                Spacer(minLength: 8)
                if model.panel == "changes", changedCount > 0 {
                    // The header buttons follow the filter: "Undo these" / "Keep these" for This run.
                    Button(filter.undoTitle) { filter == .thisRun ? model.undoFiles(ChangesFilter.latestPaths(session)) : model.undoAllFiles() }
                        .buttonStyle(ShellButtonStyle(height: Size.toolbarControl, size: 13)).disabled(model.running || filter == .notCommitted)
                    Button(filter.keepTitle) { filter == .thisRun ? model.keepFiles(ChangesFilter.latestPaths(session)) : model.keepAllFiles() }
                        .buttonStyle(ShellButtonStyle(primary: true, height: Size.toolbarControl, size: 13)).disabled(model.running || filter == .notCommitted)
                }
                if model.panel == "design" { DesignHeaderButtons(design: model.design) }
                Button { model.showChanges = false } label: {
                    Image(systemName: "xmark").font(.system(size: 12)).foregroundStyle(Brand.muted)
                        .frame(width: Size.toolbarControl, height: Size.toolbarControl).contentShape(Rectangle())
                }
                .buttonStyle(.plain).help("Close the panel").accessibilityLabel("Close panel")
            }
            .padding(.horizontal, 12)
            .frame(height: Size.header)
            .overlay(alignment: .bottom) { Rectangle().fill(Brand.seam).frame(height: 1) }
            Group {
                switch model.panel {
                case "changes": ChangesReview(session: session)
                case "website": WebsitePanel(state: model.website, session: session)
                case "files": FilesPanel(session: session)
                case "plan": MilestonesView(session: session)
                case "commit": CommitPanel(session: session)
                case "design": DesignPanel(design: model.design, session: session)
                default: ChangesReview(session: session)
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
        .background(Brand.surface)
    }

    func tab(_ title: String, _ key: String) -> some View {
        let on = model.panel == key
        return Button { model.panel = key } label: {
            Text(title)
                .font(.system(size: Size.ui, weight: on ? .medium : .regular))
                .foregroundStyle(on ? Brand.ink : Brand.muted)
                .padding(.horizontal, 10)
                .frame(height: Size.toolbarControl)
                .background(on ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: Size.radius))
                .contentShape(RoundedRectangle(cornerRadius: Size.radius))
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(on ? .isSelected : [])
    }
}

/// Changes (board S2): This run · Whole session · Not committed with its caption, the file list (220 points) with what
/// the filter leaves out, and the chosen file's diff.
struct ChangesReview: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    /// Every file the session changed.
    @State private var all: [Keeping.File] = []
    /// Git's not-committed files, or nil when the project is not a Git repository.
    @State private var uncommitted: [Keeping.File]?
    /// The list of changed files beside the diff, saved; 0 is 220 points. Its edge drags from 160 to half the panel.
    @AppStorage("changesListWidth") private var savedList: Double = 0
    @State private var listDrag: CGFloat?
    @State private var panelWidth: CGFloat = 0

    var listWidth: CGFloat {
        let wanted = listDrag ?? CGFloat(savedList)
        let width = wanted > 0 ? wanted : 220
        return min(max(width, 160), panelWidth > 0 ? max(160, panelWidth / 2) : .infinity)
    }

    var key: String { "\(session.id)-\(model.reviewRevision)-\(session.updated.timeIntervalSince1970)-\(session.turns.count)-\(session.decisions?.count ?? 0)" }
    var filter: ChangesFilter {
        let chosen = model.changesFilter ?? ChangesFilter.preferred(session)
        return chosen == .notCommitted && uncommitted == nil ? .wholeSession : chosen
    }
    var files: [Keeping.File] {
        filter == .notCommitted ? (uncommitted ?? []) : ChangesFilter.files(all, filter: filter, session: session)
    }
    var chosen: Keeping.File? { files.first { $0.path == model.reviewPath } ?? files.first }

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 10) {
                FilterSegments(options: ChangesFilter.offered(git: uncommitted != nil), chosen: filter, title: \.title) { model.changesFilter = $0 }
                Text(ChangesFilter.caption(session, filter: filter, count: files.count))
                    .font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.middle)
                Spacer(minLength: 0)
            }
            .padding(.horizontal, 14)
            .frame(height: 44)
            .overlay(alignment: .bottom) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
            HStack(spacing: 0) {
                VStack(alignment: .leading, spacing: 1) {
                    ScrollView {
                        VStack(alignment: .leading, spacing: 1) {
                            ForEach(files, id: \.path) { file in fileRow(file) }
                        }
                    }
                    .scrollIndicators(.never)
                    Text(ChangesFilter.footer(session, filter: filter, all: filter == .notCommitted ? files : all, shown: files))
                        .font(.system(size: 11.5)).foregroundStyle(Brand.muted).lineSpacing(2)
                        .fixedSize(horizontal: false, vertical: true)
                        .padding(8)
                }
                .padding(8)
                .frame(width: listWidth)
                .frame(maxHeight: .infinity, alignment: .top)
                PanelSeam(label: "Resize the list of changed files",
                          moved: { change in listDrag = listWidth + change },
                          finished: { savedList = Double(listWidth); listDrag = nil },
                          reset: { listDrag = nil; savedList = 0 })
                if let file = chosen {
                    FileReview(session: session, file: file, next: { step($0) }, ours: all.contains { $0.path == file.path }).id(file.path + key + filter.rawValue)
                } else {
                    Text("No changes yet.").font(.system(size: Size.ui)).foregroundStyle(Brand.muted).frame(maxWidth: .infinity, maxHeight: .infinity)
                }
            }
        }
        .background(GeometryReader { space in
            Color.clear
                .onAppear { panelWidth = space.size.width }
                .onChange(of: space.size.width) { _, width in panelWidth = width }
        })
        .task(id: key) { await load() }
        .onChange(of: session.turns.count) { model.changesFilter = nil }
    }

    func load() async {
        let workspace = try? Workspace(path: session.workspace)
        all = Keeping.files(session, workspace: workspace)
        if let workspace { uncommitted = await ChangesFilter.uncommitted(session, files: all, workspace: workspace) } else { uncommitted = nil }
        if let path = model.reviewPath, !files.contains(where: { $0.path == path }) { model.reviewPath = nil }
    }

    /// J / K: the next or previous file.
    func step(_ by: Int) {
        guard !files.isEmpty else { return }
        let at = files.firstIndex { $0.path == chosen?.path } ?? 0
        model.reviewPath = files[max(0, min(files.count - 1, at + by))].path
    }

    func fileRow(_ file: Keeping.File) -> some View {
        let selected = file.path == chosen?.path
        let name = (file.path as NSString).lastPathComponent
        return Button { model.reviewPath = file.path } label: {
            HStack(spacing: 6) {
                switch file.state {
                case .kept: Image(systemName: "checkmark").font(.system(size: 10, weight: .bold)).foregroundStyle(Brand.success).frame(width: 10)
                case .undone: Image(systemName: "arrow.uturn.backward").font(.system(size: 10, weight: .bold)).foregroundStyle(Brand.critical).frame(width: 10)
                case .open: Circle().fill(selected ? Brand.accent : Brand.muted.opacity(0.45)).frame(width: 7, height: 7).frame(width: 10)
                }
                Text(name).lineLimit(1).truncationMode(.middle)
                    .strikethrough(file.state == .undone)
                    .foregroundStyle(file.state == .undone ? Brand.muted : Brand.ink)
                Spacer(minLength: 4)
                Group {
                    switch file.state {
                    case .kept: Text("kept").foregroundStyle(Brand.muted)
                    case .undone: Text("undone").foregroundStyle(Brand.muted)
                    case .open: Text(file.opaque ? "binary" : "+\(file.added)").foregroundStyle(file.opaque ? Brand.muted : Brand.success)
                    }
                }
                .font(.system(size: 11, design: .monospaced))
            }
            .font(.system(size: 12.5, weight: selected ? .medium : .regular))
            .padding(.horizontal, 8)
            .frame(height: 28)
            .background(selected ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: 5))
            .contentShape(RoundedRectangle(cornerRadius: 5))
        }
        .buttonStyle(.plain)
        .help(file.path)
    }
}

/// One file: its header with Undo file, Keep file and Open ↗; the diff with a header per part; the comment box; and
/// the hint line.
struct FileReview: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    let file: Keeping.File
    let next: (Int) -> Void
    /// False for a file Git sees as not committed that this session did not change: there is nothing to keep or undo.
    var ours = true
    @State private var commenting: Int?
    @State private var note = ""
    @FocusState private var focused: Bool

    enum Entry { case part(Keeping.Hunk), line(Int, DiffLine), gap }

    var rows: [DiffLine] { file.opaque || file.state == .undone ? [] : Diff.lines(before: file.before, after: file.current ?? "") }

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 8) {
                Text((file.path as NSString).lastPathComponent).font(.system(size: Size.ui, weight: .medium)).lineLimit(1).truncationMode(.middle).help(file.path)
                Text(file.created ? "new file" : file.deleted ? "deleted" : "changed").font(.system(size: 12)).foregroundStyle(Brand.muted)
                Spacer(minLength: 6)
                Button("Undo file") { model.undoFile(file.path) }.buttonStyle(ShellButtonStyle(height: 26)).disabled(model.running || file.state == .undone || !ours)
                Button("Keep file") { model.keepFile(file.path) }.buttonStyle(ShellButtonStyle(height: 26)).disabled(model.running || file.state != .open || !ours)
                    .keyboardShortcut(.return, modifiers: .control)
                Button("Open ↗") { open() }.buttonStyle(.plain).font(.system(size: 12)).foregroundStyle(Brand.muted).disabled(file.state == .undone && file.created)
                    .help("Open in the app that edits this kind of file")
            }
            .padding(.horizontal, 14)
            .frame(height: 40)
            .overlay(alignment: .bottom) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
            diff
            Text("Click a line number to comment · J / K next file · ⌃↩ keep file")
                .font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1)
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.horizontal, 14)
                .frame(height: 36)
                .overlay(alignment: .top) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
        }
        .focusable()
        .focusEffectDisabled()
        .onKeyPress("j") { next(1); return .handled }
        .onKeyPress("k") { next(-1); return .handled }
    }

    @ViewBuilder
    var diff: some View {
        if file.state == .undone {
            Text(file.created ? "Removed. Mason created this file in this session." : "Put back as it was before this session.")
                .font(.system(size: Size.ui)).foregroundStyle(Brand.muted).frame(maxWidth: .infinity, maxHeight: .infinity)
        } else if file.opaque {
            Text("A binary or very large file: there is no text to show. Undo file or Keep file still work.")
                .font(.system(size: Size.ui)).foregroundStyle(Brand.muted).multilineTextAlignment(.center).padding(24).frame(maxWidth: .infinity, maxHeight: .infinity)
        } else {
            ScrollView([.vertical, .horizontal]) {
                LazyVStack(alignment: .leading, spacing: 0) {
                    ForEach(Array(entries.enumerated()), id: \.offset) { _, entry in
                        switch entry {
                        case .part(let hunk): partHeader(hunk)
                        case .gap: Text("⋯").font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.muted).padding(.leading, 30).frame(height: 22)
                        case .line(let index, let row): lineView(index, row)
                        }
                    }
                }
                .padding(.vertical, 6)
                .frame(minWidth: 400, alignment: .leading)
            }
        }
    }

    /// The rows to show: every changed line with three lines around it, a header before each part, and gaps between.
    var entries: [Entry] {
        let rows = self.rows
        let parts = Keeping.hunks(before: file.before, current: file.current ?? "")
        var keep = [Bool](repeating: false, count: rows.count)
        for (index, row) in rows.enumerated() where row.kind != .same {
            for near in max(0, index - 3)...min(rows.count - 1, index + 3) { keep[near] = true }
        }
        var list: [Entry] = [], part = -1, inChange = false, gap = false
        for (index, row) in rows.enumerated() where list.count < 2000 {
            if row.kind == .same { inChange = false } else if !inChange {
                inChange = true; part += 1
                if part < parts.count, !(file.created && parts.count == 1) { list.append(.part(parts[part])) }
            }
            if !keep[index] { gap = true; continue }
            if gap, !list.isEmpty { list.append(.gap) }
            gap = false
            list.append(.line(index, row))
        }
        return list
    }

    func partHeader(_ hunk: Keeping.Hunk) -> some View {
        HStack(spacing: 8) {
            Text(hunk.label).lineLimit(1)
            Spacer(minLength: 8)
            Button("Undo this part") { model.undoPart(file.path, hunk) }.buttonStyle(LinkButtonStyle()).disabled(model.running)
        }
        .font(.system(size: 12))
        .foregroundStyle(Brand.muted)
        .padding(.horizontal, 14)
        .frame(height: 30)
        .frame(maxWidth: .infinity)
        .background(Brand.background)
        .overlay(alignment: .top) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
        .overlay(alignment: .bottom) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
        .padding(.top, 6)
    }

    @ViewBuilder
    func lineView(_ index: Int, _ row: DiffLine) -> some View {
        let tint: Color = row.kind == .added ? Brand.success.opacity(0.08) : row.kind == .removed ? Brand.critical.opacity(0.08) : Color.clear
        let selected = commenting == index
        HStack(spacing: 0) {
            Button { startComment(index) } label: {
                Text("\(row.number)").frame(width: 44, alignment: .trailing).padding(.trailing, 10)
                    .foregroundStyle(selected ? Brand.accent : Brand.muted.opacity(0.8))
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help("Comment on this line")
            .accessibilityLabel("Comment on line \(row.number)")
            Text((row.kind == .removed ? "- " : row.kind == .added ? "+ " : "  ") + row.text)
                .foregroundStyle(row.kind == .removed ? Brand.critical : Brand.ink)
                .fixedSize()
                .textSelection(.enabled)
            Spacer(minLength: 0)
        }
        .font(.system(size: 12, design: .monospaced))
        .frame(height: 22)
        .background(tint)
        .overlay(alignment: .leading) { if selected { Rectangle().fill(Brand.accent).frame(width: 2) } }
        ForEach(pinned(row)) { comment in pinnedView(comment) }
        if selected { commentBox(row) }
    }

    /// Comments already waiting on this line.
    func pinned(_ row: DiffLine) -> [ReviewComment] {
        (session.comments ?? []).filter { $0.path == file.path && $0.line == row.number && $0.original == (row.kind == .removed) }
    }

    func pinnedView(_ comment: ReviewComment) -> some View {
        HStack(alignment: .top, spacing: 10) {
            Text("L\(comment.line)").font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.accent)
            VStack(alignment: .leading, spacing: 2) {
                Text("Your comment on " + (file.path as NSString).lastPathComponent).font(.system(size: 12)).foregroundStyle(Brand.muted)
                Text(comment.note).font(.system(size: Size.ui)).foregroundStyle(Brand.ink).fixedSize(horizontal: false, vertical: true)
            }
            Spacer(minLength: 0)
            Button { model.removeComment(comment.id) } label: { Image(systemName: "xmark").font(.system(size: 10)) }
                .buttonStyle(.plain).foregroundStyle(Brand.muted).accessibilityLabel("Delete the comment")
        }
        .padding(.horizontal, 14).padding(.vertical, 10)
        .background(Brand.accent.opacity(0.05), in: RoundedRectangle(cornerRadius: 10))
        .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(Brand.accent.opacity(0.3), style: StrokeStyle(lineWidth: 1, dash: [4, 3])))
        .frame(maxWidth: 520, alignment: .leading)
        .padding(.leading, 54).padding(.trailing, 14).padding(.vertical, 6)
    }

    func commentBox(_ row: DiffLine) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            TextField("Your comment", text: $note, axis: .vertical)
                .textFieldStyle(.plain)
                .font(.system(size: Size.ui))
                .lineLimit(1...6)
                .focused($focused)
                .onSubmit { save(row) }
            HStack(spacing: 8) {
                Text("Sent with your next message — or now:").font(.system(size: 12)).foregroundStyle(Brand.muted)
                Spacer(minLength: 6)
                Button("Delete") { note = ""; commenting = nil }.buttonStyle(ShellButtonStyle(height: 26))
                Button("Ask Mason to fix") {
                    if save(row) { model.send() }
                }
                .buttonStyle(ShellButtonStyle(primary: true, height: 26))
                .disabled(note.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || model.running)
            }
        }
        .padding(.horizontal, 12).padding(.vertical, 10)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 8))
        .overlay(RoundedRectangle(cornerRadius: 8).stroke(Brand.seam, lineWidth: 1))
        .shadow(color: .black.opacity(0.06), radius: 4, y: 2)
        .frame(maxWidth: 560, alignment: .leading)
        .padding(.leading, 54).padding(.trailing, 14).padding(.vertical, 6)
        .onAppear { focused = true }
    }

    /// Opens the comment box under a line; a comment typed under another line is kept first.
    func startComment(_ index: Int) {
        if let open = commenting, open != index, open < rows.count { save(rows[open]) }
        commenting = commenting == index ? nil : index
    }

    /// Pins the comment so it goes with the next message.
    @discardableResult
    func save(_ row: DiffLine) -> Bool {
        let text = note.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else { return false }
        guard model.addComment(path: file.path, row: row, note: text) else { return false }
        note = ""; commenting = nil
        return true
    }

    func open() {
        NSWorkspace.shared.open(URL(fileURLWithPath: session.workspace).appendingPathComponent(file.path))
    }
}
