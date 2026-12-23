import SwiftUI
import MasonCore

// Files access (option C): the Files button and ⌘⇧E, ⌘P to the filter box, the @ picker in the message box, the
// files a request references, and paths in replies that open in the side panel. The rules are in FileMentions.

extension AppModel {
    /// The Files button and ⌘⇧E: opens the side panel on Files; when it is already open on Files, closes it.
    func toggleFiles() {
        guard session != nil else { return }
        pane = .code
        if showChanges && panel == "files" { showChanges = false; return }
        panel = "files"
        showChanges = true
    }

    /// ⌘P: opens Files and puts focus in its filter box.
    func findFile() {
        guard session != nil else { return }
        pane = .code
        panel = "files"
        showChanges = true
        focusFilesFilter = true
    }

    /// A path in a reply: a page opens in Preview, any other file in the Files panel's viewer.
    func openLinked(_ url: URL) -> OpenURLAction.Result {
        guard let target = FileMentions.opened(url) else { return .systemAction }
        if ["html", "htm"].contains((target.path as NSString).pathExtension.lowercased()) { openPreview(target.path) }
        else { openFile(target.path, line: target.line) }
        return .handled
    }

    /// Takes one file off the session's references.
    func removeReference(_ path: String) {
        guard var current = editable() else { return }
        current.references?.removeAll { $0 == path }
        if current.references?.isEmpty == true { current.references = nil }
        save(current)
    }
}

/// The project's files, listed off the main thread; at most 2,000.
enum ProjectFiles {
    static func list(_ workspace: String) async -> [String] {
        await Task.detached(priority: .userInitiated) { (try? Workspace(path: workspace).files(limit: 2000).paths) ?? [] }.value
    }
}

/// Up to 8 files for the @partial being typed: Up/Down move, Return or Tab picks, Esc closes, a click picks.
struct MentionPicker: View {
    let paths: [String]
    let marks: [String: String]
    let chosen: Int
    let pick: (String) -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 1) {
            ForEach(Array(paths.enumerated()), id: \.element) { index, path in
                Button { pick(path) } label: {
                    HStack(spacing: 8) {
                        Image(systemName: "doc").font(.system(size: 11)).foregroundStyle(Brand.muted)
                        Text((path as NSString).lastPathComponent).font(.system(size: 13, weight: index == chosen ? .medium : .regular)).foregroundStyle(Brand.ink).lineLimit(1)
                        Text(path).font(.system(size: 11.5)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.head)
                        Spacer(minLength: 6)
                        if let mark = marks[path] {
                            Text(mark).font(.system(size: 11, weight: .semibold, design: .monospaced)).foregroundStyle(Brand.caution)
                        }
                    }
                    .padding(.horizontal, 10)
                    .frame(height: 28)
                    .background(index == chosen ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: 6))
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityAddTraits(index == chosen ? .isSelected : [])
            }
        }
        .padding(4)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 10))
        .overlay(RoundedRectangle(cornerRadius: 10).stroke(Brand.seam, lineWidth: 1))
        .shadow(color: .black.opacity(0.06), radius: 4, y: 2)
        .accessibilityLabel("Files to mention")
    }
}

/// The files the session references, as `@name ×` chips over the message box; × takes one off.
struct ReferenceChips: View {
    @EnvironmentObject var model: AppModel
    let references: [String]

    var body: some View {
        HStack(spacing: 6) {
            ForEach(references, id: \.self) { path in
                Button { model.removeReference(path) } label: {
                    HStack(spacing: 4) {
                        Text("@" + (path as NSString).lastPathComponent).lineLimit(1)
                        Image(systemName: "xmark").font(.system(size: 9))
                    }
                    .font(.system(size: 12))
                    .foregroundStyle(Brand.ink)
                    .padding(.horizontal, 8)
                    .frame(height: 22)
                    .background(Brand.selected, in: Capsule())
                    .contentShape(Capsule())
                }
                .buttonStyle(.plain)
                .disabled(model.running)
                .help(path + " goes with each request. Click to remove it.")
                .accessibilityLabel("Remove \(path) from the request")
            }
            Spacer(minLength: 0)
        }
    }
}

/// ⌘⇧E and ⌘P while a session is open. The buttons are invisible: the Files button in the header is the visible
/// control, and the session ⋯ menu stays as it is.
struct FilesShortcuts: View {
    @EnvironmentObject var model: AppModel

    var body: some View {
        ZStack {
            Button("Files") { model.toggleFiles() }.keyboardShortcut("e", modifiers: [.command, .shift])
            Button("Find a File") { model.findFile() }.keyboardShortcut("p", modifiers: .command)
        }
        .buttonStyle(.plain)
        .opacity(0)
        .frame(width: 0, height: 0)
        .accessibilityHidden(true)
    }
}

private struct LinksPathsKey: EnvironmentKey {
    static let defaultValue: Set<String> = []
}

extension EnvironmentValues {
    /// The project's files, so paths a reply names become links (FileMentions.linkPaths). Empty: no links.
    var projectFiles: Set<String> {
        get { self[LinksPathsKey.self] }
        set { self[LinksPathsKey.self] = newValue }
    }
}
