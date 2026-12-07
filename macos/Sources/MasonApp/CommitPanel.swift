import SwiftUI
import AppKit
import MasonCore

// Commit… (docs/design/thread-first.md §4, "Nothing is final until you commit"): the existing delivery flow, opened in
// the side panel beside the thread, as Windows opens its delivery tab. Mason reads what the project has that the
// target branch does not, a part at a time; the parts you choose become one commit on top of that branch without
// touching your files, index or branches; publishing pushes it to a new branch and opens a draft pull request.

extension AppModel {
    /// The result card's Commit…: the side panel on Commit.
    func openCommit() {
        panel = "commit"
        showChanges = true
    }
}

struct CommitPanel: View {
    @EnvironmentObject var model: AppModel
    let session: Session

    @State private var base = "main"
    @State private var title = ""
    @State private var parts: [(path: String, hunk: ExperimentHunk)] = []
    @State private var revision: String?
    @State private var chosen: Set<String> = []
    @State private var draft: DeliveryDraft?
    @State private var said = ""
    @State private var feedback: [String] = []
    @State private var feedbackRequest: String?
    @State private var busy = false
    @State private var confirmPublish = false

    var workspace: Workspace? { try? Workspace(path: session.workspace) }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                Text("One commit made from the changes you choose, on top of the branch you name. Your files, index and branches stay as they are. Publishing pushes it to a new branch and opens a draft pull request.")
                    .font(.system(size: 12)).foregroundStyle(Brand.muted).lineSpacing(2)
                    .fixedSize(horizontal: false, vertical: true)
                if let draft { draftCard(draft) }
                choose
                if !said.isEmpty {
                    Text(said).font(.system(size: 12)).foregroundStyle(Brand.ink).textSelection(.enabled)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            .padding(16)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .task(id: session.id) { load() }
        .confirmationDialog("Push and open a draft pull request?", isPresented: $confirmPublish) {
            Button("Push and publish") { publish() }
            Button("Cancel", role: .cancel) {}
        } message: {
            if let draft { Text("\(draft.title)\n\(draft.repository): a new branch onto \(draft.base). Nothing is pushed with force.") }
        }
    }

    // MARK: choosing the parts

    var choose: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                Text("Onto").font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                TextField("main", text: $base)
                    .textFieldStyle(.roundedBorder).font(.system(size: Size.ui)).frame(width: 160)
                    .onSubmit(review)
                    .accessibilityLabel("Target branch")
                Button(revision == nil ? "Load changes" : "Load again") { review() }
                    .buttonStyle(ShellButtonStyle(size: 13))
                    .disabled(busy || base.trimmingCharacters(in: .whitespaces).isEmpty)
                if busy { ProgressView().controlSize(.small) }
            }
            if revision != nil {
                if parts.isEmpty {
                    Text("This project has nothing that \(base) does not.").font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                } else {
                    HStack {
                        Text("\(chosen.count) of \(parts.count) \(parts.count == 1 ? "part" : "parts") chosen").font(.system(size: 12)).foregroundStyle(Brand.muted)
                        Spacer()
                        Button(chosen.count == parts.count ? "Choose none" : "Choose all") {
                            chosen = chosen.count == parts.count ? [] : Set(parts.map(\.hunk.id))
                        }
                        .buttonStyle(LinkButtonStyle())
                    }
                    VStack(spacing: 0) {
                        ForEach(Array(parts.enumerated()), id: \.offset) { index, part in
                            if index > 0 { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
                            partRow(part)
                        }
                    }
                    .background(Brand.surface, in: RoundedRectangle(cornerRadius: 10))
                    .overlay(RoundedRectangle(cornerRadius: 10).stroke(Brand.seam, lineWidth: 1))
                    VStack(alignment: .leading, spacing: 4) {
                        Text("Pull request title").font(.system(size: 12)).foregroundStyle(Brand.muted)
                        TextField("What this change does", text: $title)
                            .textFieldStyle(.roundedBorder).font(.system(size: Size.ui))
                    }
                    Button("Make the commit") { makeCommit() }
                        .buttonStyle(ShellButtonStyle(primary: draft == nil, size: 13))
                        .disabled(busy || chosen.isEmpty || title.trimmingCharacters(in: .whitespaces).isEmpty)
                        .help(draft == nil ? "Build one commit from the chosen parts" : "Replace the current draft with one made from the chosen parts")
                }
            }
        }
    }

    func partRow(_ part: (path: String, hunk: ExperimentHunk)) -> some View {
        let on = chosen.contains(part.hunk.id)
        return Button {
            if on { chosen.remove(part.hunk.id) } else { chosen.insert(part.hunk.id) }
        } label: {
            HStack(spacing: 8) {
                Image(systemName: on ? "checkmark.square.fill" : "square")
                    .font(.system(size: 13)).foregroundStyle(on ? Brand.accent : Brand.muted)
                Text((part.path as NSString).lastPathComponent).font(.system(size: Size.ui)).foregroundStyle(Brand.ink).lineLimit(1)
                Text(part.hunk.title).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.tail)
                Spacer(minLength: 0)
            }
            .padding(.horizontal, 10)
            .frame(height: Size.row)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(part.path)
        .accessibilityAddTraits(on ? .isSelected : [])
    }

    // MARK: the draft

    func draftCard(_ draft: DeliveryDraft) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(draft.title).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
            Text("Onto \(draft.base) · \(draft.paths.count) \(draft.paths.count == 1 ? "file" : "files") · " + (draft.url == nil ? "not published yet" : "draft pull request open"))
                .font(.system(size: 12)).foregroundStyle(Brand.muted)
            HStack(spacing: 8) {
                if let url = draft.url, let link = URL(string: url) {
                    Button("Open pull request ↗") { NSWorkspace.shared.open(link) }.buttonStyle(ShellButtonStyle(size: 13))
                    Button("Bring back feedback") { bringFeedback(draft) }.buttonStyle(ShellButtonStyle(size: 13)).disabled(busy)
                        .help("Failed checks, requested changes and review comments on the pull request")
                } else {
                    Button("Publish draft pull request…") { confirmPublish = true }
                        .buttonStyle(ShellButtonStyle(primary: true, size: 13))
                        .disabled(busy || draft.repository.isEmpty)
                        .help(draft.repository.isEmpty ? "This project has no GitHub origin to publish to." : "Needs the GitHub command line (gh), signed in")
                }
            }
            if !feedback.isEmpty {
                VStack(alignment: .leading, spacing: 4) {
                    ForEach(Array(feedback.enumerated()), id: \.offset) { _, line in
                        Text(line).font(.system(size: 12)).foregroundStyle(Brand.ink).lineLimit(3).textSelection(.enabled)
                    }
                }
                if let request = feedbackRequest {
                    Button("Ask Mason to fix") { model.draft = request; model.showChanges = false }
                        .buttonStyle(ShellButtonStyle(size: 13))
                        .help("Puts the feedback in the request box for you to send")
                }
            }
        }
        .padding(14)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(Brand.seam, lineWidth: 1))
    }

    // MARK: work

    func load() {
        guard let workspace else { said = "The project folder is no longer available."; return }
        draft = Delivery.current(workspace, home: model.dataHome)
        base = draft?.base ?? AppModel.defaultBase(session.workspace)
        title = draft?.title ?? String(session.title.prefix(120))
        review()
    }

    func review() {
        guard let workspace, !busy else { return }
        let target = base.trimmingCharacters(in: .whitespaces)
        busy = true; said = ""
        Task {
            do {
                let found = try await Delivery.review(workspace, base: target)
                parts = found.patches
                revision = found.revision
                chosen = Set(found.patches.map(\.hunk.id))
            } catch {
                parts = []; revision = nil
                said = model.describe(error)
            }
            busy = false
        }
    }

    func makeCommit() {
        guard let workspace, let revision, !busy else { return }
        let target = base.trimmingCharacters(in: .whitespaces), name = title, picked = chosen, receipt = session.passedReceipt, home = model.dataHome
        busy = true; said = ""
        Task {
            do {
                draft = try await Delivery.draft(workspace, base: target, pinned: revision, title: name, selected: picked, receipt: receipt, home: home)
                said = "Made the commit onto \(target). Publish it when you're ready."
                feedback = []; feedbackRequest = nil
            } catch {
                said = model.describe(error)
            }
            busy = false
        }
    }

    func publish() {
        guard let workspace, let current = draft, !busy else { return }
        let home = model.dataHome
        busy = true; said = ""
        Task {
            do {
                let url = try await Delivery.publish(workspace, current, home: home)
                draft = Delivery.current(workspace, home: home) ?? current
                said = "Opened a draft pull request: " + url
            } catch {
                said = model.describe(error)
            }
            busy = false
        }
    }

    func bringFeedback(_ current: DeliveryDraft) {
        guard let workspace, !busy else { return }
        let home = model.dataHome
        busy = true; said = ""
        Task {
            do {
                let result = try await Delivery.command("feedback send", workspace: workspace, home: home)
                if let request = result.request {
                    feedback = Array(result.text.split(separator: "\n").dropFirst().map(String.init).prefix(12))
                    feedbackRequest = request
                    said = ""
                } else {
                    feedback = []; feedbackRequest = nil
                    said = result.text
                }
            } catch {
                said = model.describe(error)
            }
            busy = false
        }
    }
}

extension AppModel {
    /// The branch a commit goes onto by default: main, or master when the project has that and no main.
    static func defaultBase(_ workspace: String) -> String {
        let refs = URL(fileURLWithPath: workspace).appendingPathComponent(".git/refs/heads")
        let has = { (name: String) in FileManager.default.fileExists(atPath: refs.appendingPathComponent(name).path) }
        return !has("main") && has("master") ? "master" : "main"
    }
}
