import SwiftUI
import MasonCore

// Background runs in the app: the Background group of the Project settings, which lists this project's runs with
// their state pills and updates every second, and the Done card, where the user chooses the files to apply. The
// engine and the words are MasonCore's, shared with /bg in the mason command.

/// The colour of a run's state pill.
func backgroundTone(_ pill: String) -> Color {
    switch pill {
    case "Running", "Starting": return Brand.accent
    case "Done": return Brand.success
    case "Failed": return Brand.critical
    case "Stopped": return Brand.muted
    default: return Brand.caution
    }
}

struct BackgroundPill: View {
    let text: String
    var body: some View {
        Text(text).font(.system(size: 11)).fontWeight(.semibold).lineLimit(1).fixedSize()
            .padding(.horizontal, 7).padding(.vertical, 2)
            .foregroundStyle(backgroundTone(text))
            .background(backgroundTone(text).opacity(0.16), in: Capsule())
    }
}

/// Settings, Project: this project's background runs, newest first.
struct BackgroundSection: View {
    @EnvironmentObject var model: AppModel
    @State private var reviewing: String?

    var project: String? { model.session.flatMap { try? Workspace(path: $0.listedProject) }?.root.path }

    var body: some View {
        let runs = model.backgroundRuns.filter { $0.task.workspace == project }
        Section {
            if runs.isEmpty { Text("No background runs").foregroundStyle(.secondary) }
            ForEach(Array(runs.prefix(20)), id: \.task.id) { run in
                BackgroundRow(task: run.task, status: run.status, review: { reviewing = run.task.id })
            }
            CommandField(prompt: "What to do in the background", label: "Run in the background") { model.sendBackground($0) }
        } header: {
            Text("Background")
        } footer: {
            Text(BackgroundTasks.explainer + " Each run is a session in the sidebar. Outside Auto, a run waits here for your OK before each edit and command.")
        }
        .sheet(isPresented: Binding(get: { reviewing != nil }, set: { if !$0 { reviewing = nil } })) {
            if let reviewing { BackgroundDoneCard(id: reviewing).environmentObject(model) }
        }
    }
}

/// One run: its pill, its request, its state line, and what can be done with it now.
struct BackgroundRow: View {
    @EnvironmentObject var model: AppModel
    let task: MasonCore.BackgroundTask
    let status: TaskStatus
    let review: () -> Void
    /// When its question came into view. An answer counts from a moment later, as on every card.
    @State private var since = Date()

    var body: some View {
        let pill = BackgroundTasks.pill(status)
        VStack(alignment: .leading, spacing: 8) {
            HStack(alignment: .firstTextBaseline, spacing: 8) {
                BackgroundPill(text: pill)
                VStack(alignment: .leading, spacing: 2) {
                    Text(task.name).lineLimit(1)
                    Text(status.approval != nil ? BackgroundTasks.workplace(task) : BackgroundTasks.stateLine(task, status, outcome: BackgroundTasks.outcome(task.id, home: model.dataHome)))
                        .font(.system(size: 11)).foregroundStyle(.secondary).lineLimit(2)
                }
                Spacer(minLength: 4)
                if let approval = status.approval {
                    Button("Allow") { answer(approval, allow: true) }
                    Button("Deny") { answer(approval, allow: false) }
                }
                if pill == "Done" { Button("Review") { review() }.help("Choose the files to apply") }
                if status.session != nil { Button("Open") { model.openBackgroundSession(task.id) }.help("Watch the run in its session") }
                if status.active { Button("Stop") { stop() } }
            }
            // It is answered here, so all of the question stands here (docs/design/review-fixes.md §22).
            if let approval = status.approval { BackgroundQuestion(asked: approval) }
        }
        .onAppear { since = Date() }
        .onChange(of: status.approval?.id) { since = Date() }
    }

    func answer(_ approval: TaskApproval, allow: Bool) {
        guard Date().timeIntervalSince(since) >= QuestionLine.glance, !model.keyHeldDown else { return }
        do { try BackgroundTasks.decide(task.id, request: approval.id, allow: allow, home: model.dataHome) } catch { model.notice = model.describe(error) }
        model.refreshBackground()
    }

    func stop() {
        do { try BackgroundTasks.cancel(task.id, home: model.dataHome) } catch { model.notice = model.describe(error) }
        model.refreshBackground()
    }
}

/// The Done card: where the run worked, what Mason caught, and the files it changed, each with a checkbox, +/− and
/// its hunk count. Apply copies the chosen files into the project; Discard removes the worktree and its branch.
struct BackgroundDoneCard: View {
    @EnvironmentObject var model: AppModel
    @Environment(\.dismiss) private var dismiss
    let id: String
    @State private var files: [BackgroundFile] = []
    @State private var chosen: Set<String> = []
    @State private var said: String?
    @State private var loading = true
    @State private var busy = false
    @State private var confirmDiscard = false

    var run: (task: MasonCore.BackgroundTask, status: TaskStatus)? { model.backgroundRuns.first { $0.task.id == id } }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            if let run {
                let outcome = BackgroundTasks.outcome(id, home: model.dataHome)
                HStack(alignment: .firstTextBaseline) {
                    Text(run.task.title + (BackgroundTasks.pill(run.status) == "Done" ? " is done" : "")).font(.system(size: 14)).fontWeight(.semibold).lineLimit(2)
                    Spacer()
                    BackgroundPill(text: BackgroundTasks.pill(run.status))
                }
                Text(BackgroundTasks.doneHeader(run.task, run.status)).font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                if loading {
                    ProgressView().controlSize(.small)
                } else if !files.isEmpty {
                    ScrollView {
                        VStack(alignment: .leading, spacing: 6) {
                            ForEach(files, id: \.path) { file in
                                Toggle(isOn: Binding(get: { chosen.contains(file.path) }, set: { on in if on { chosen.insert(file.path) } else { chosen.remove(file.path) } })) {
                                    HStack(spacing: 8) {
                                        Text(file.path).lineLimit(1).truncationMode(.middle)
                                        Spacer(minLength: 8)
                                        Text("+\(file.added)").foregroundStyle(Brand.success)
                                        Text("−\(file.removed)").foregroundStyle(Brand.critical)
                                        Text("\(file.hunks) hunk\(file.hunks == 1 ? "" : "s")").foregroundStyle(Brand.muted)
                                        if outcome.applied.contains(file.path) { Text("applied").foregroundStyle(Brand.muted) }
                                    }
                                    .font(.system(size: Size.ui).monospacedDigit())
                                }
                                .toggleStyle(.checkbox)
                            }
                        }
                    }
                    .frame(maxHeight: 280)
                }
                if let said { Text(said).font(.system(size: Size.ui)).foregroundStyle(Brand.ink).textSelection(.enabled) }
                HStack {
                    Button("Discard", role: .destructive) { confirmDiscard = true }
                        .disabled(run.task.branch == nil || outcome.discarded || run.status.active || busy)
                    Spacer()
                    Button("Close") { dismiss() }.keyboardShortcut(.cancelAction)
                    Button("Open the run") { model.openBackgroundSession(id); dismiss() }.disabled(run.status.session == nil)
                    Button("Apply \(chosen.count) file\(chosen.count == 1 ? "" : "s")") { apply(run.task) }
                        .keyboardShortcut(.defaultAction)
                        .disabled(chosen.isEmpty || busy || run.status.active || outcome.discarded)
                }
            } else {
                Text("This background run is no longer listed.")
                Button("Close") { dismiss() }
            }
        }
        .padding(20)
        .frame(width: 580)
        .task { await load() }
        .confirmationDialog("Discard this run?", isPresented: $confirmDiscard) {
            Button("Discard", role: .destructive) { if let run { discard(run.task) } }
        } message: {
            Text("This removes the worktree and the branch \(run?.task.branch ?? ""), with every change in them.")
        }
    }

    func load() async {
        loading = true
        defer { loading = false }
        guard let run else { return }
        do {
            files = try await BackgroundTasks.changes(run.task)
            let applied = Set(BackgroundTasks.outcome(id, home: model.dataHome).applied)
            chosen = Set(files.map(\.path)).subtracting(applied)
            if files.isEmpty { said = "It changed no files." }
        } catch {
            files = []; chosen = []
            said = model.describe(error)
        }
    }

    func apply(_ task: MasonCore.BackgroundTask) {
        busy = true
        let paths = files.map(\.path).filter { chosen.contains($0) }
        Task {
            do {
                let result = try await BackgroundTasks.apply(task, paths: paths, home: model.dataHome)
                let count: Int = result.applied.count
                let noun: String = count == 1 ? "file" : "files"
                let names: String = result.applied.joined(separator: ", ")
                var message: String = count == 0 ? "Applied nothing." : "Applied \(count) \(noun) to the project: \(names)."
                if !result.refused.isEmpty {
                    let refused: String = result.refused.joined(separator: "; ")
                    message += "\nNot applied: \(refused)"
                }
                said = message
                chosen.subtract(result.applied)
            } catch { said = model.describe(error) }
            busy = false
            model.refreshBackground()
        }
    }

    func discard(_ task: MasonCore.BackgroundTask) {
        busy = true
        Task {
            do {
                try await BackgroundTasks.discard(task, home: model.dataHome)
                said = "Discarded: removed the worktree and the branch \(task.branch ?? "")."
                files = []; chosen = []
            } catch { said = model.describe(error) }
            busy = false
            model.refreshBackground()
        }
    }
}

/// All of what a run asks: the command or the edit, a command's shell and folder, and why or what changes.
struct BackgroundQuestion: View {
    let asked: TaskApproval

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            CommandBox(text: asked.title)
            if let place = asked.place {
                Text(Visible.line(place)).font(.system(size: 11)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
            }
            if !asked.detail.isEmpty { ScrolledText(text: asked.detail, size: 11, lines: 11).foregroundStyle(.secondary) }
        }
    }
}

/// In a background run's session: what the run is waiting on, with Allow and Deny. The answer goes to the run's
/// worker, as /bg allow and /bg deny do.
struct BackgroundApprovalCard: View {
    @EnvironmentObject var model: AppModel
    let task: MasonCore.BackgroundTask
    let approval: TaskApproval
    /// When this question came into view. An answer counts from a moment later, as on every card.
    @State private var since = Date()

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Label(BackgroundTasks.needsOK, systemImage: "hand.raised.fill").font(.system(size: Size.ui, weight: .semibold))
            BackgroundQuestion(asked: approval)
            HStack {
                Button("Allow") { answer(true) }.keyboardShortcut(.defaultAction)
                Spacer()
                Button("Deny", role: .cancel) { answer(false) }
            }
        }
        .padding(14)
        .background(Brand.caution.opacity(0.12), in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(Brand.caution.opacity(0.5)))
        .padding(.horizontal, 16).padding(.top, 8)
        .onAppear { since = Date() }
        .onChange(of: approval.id) { since = Date() }
    }

    func answer(_ allow: Bool) {
        guard Date().timeIntervalSince(since) >= QuestionLine.glance, !model.keyHeldDown else { return }
        do { try BackgroundTasks.decide(task.id, request: approval.id, allow: allow, home: model.dataHome) } catch { model.notice = model.describe(error) }
        model.refreshBackground()
    }
}
