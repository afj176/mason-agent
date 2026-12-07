import SwiftUI
import AppKit
import MasonCore

// A session (docs/design/thread-first.md §2): one centred 720 point column. The request is a right-aligned bubble,
// Mason's reply is plain text, all of a run's tool steps fold into one "Worked …" line, and one result card ends the
// run. The composer sits under the thread at the same width.

/// The thread and the composer, with the side panel beside them when it is open.
struct SessionView: View {
    @EnvironmentObject var model: AppModel
    @Binding var showChanges: Bool

    var body: some View {
        if let session = model.session {
            if session.turns.isEmpty, !model.runningHere {
                NewSessionView(session: session)
            } else {
                HStack(spacing: 0) {
                    VStack(spacing: 0) {
                        SessionHeader(session: session, compact: showChanges)
                        ThreadView(session: session, narrow: showChanges)
                        if let pending = model.approval { ApprovalCard(pending: pending).frame(maxWidth: Size.thread).frame(maxWidth: .infinity) }
                        else if let run = model.backgroundRun(of: session), let asked = run.status.approval {
                            BackgroundApprovalCard(task: run.task, approval: asked).frame(maxWidth: Size.thread).frame(maxWidth: .infinity)
                        }
                        ThreadComposer(session: session)
                    }
                    .frame(width: showChanges ? Size.threadBeside : nil)
                    .frame(maxWidth: showChanges ? Size.threadBeside : .infinity)
                    if showChanges {
                        Rectangle().fill(Brand.seam).frame(width: 1)
                        SidePanel(session: session).frame(maxWidth: .infinity)
                    }
                }
                .sheet(item: $model.rewinding) { turn in RewindDialog(session: session, turn: turn).environmentObject(model) }
            }
        } else {
            WelcomeView()
        }
    }
}

/// The thread: each request and what Mason did about it, in one centred column.
struct ThreadView: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    var narrow = false
    /// Whether the reader is at the bottom; only then does the thread follow what streams in.
    @State private var pinned = true

    var body: some View {
        ScrollViewReader { proxy in
            ScrollView {
                LazyVStack(alignment: .leading, spacing: 18) {
                    ForEach(Array(session.turns.enumerated()), id: \.element.id) { index, turn in
                        ThreadTurn(turn: turn, activities: activities(for: index), live: model.runningHere && index == session.turns.count - 1,
                                   last: index == session.turns.count - 1)
                    }
                    // A request that failed or stopped says why, once, where no card says it already.
                    if !model.runningHere, !session.detail.isEmpty, !RunEnding.carded.contains(session.ending?.code ?? ""),
                       ["Failed", "Stopped", "Needs your answer", "Interrupted"].contains(session.state) {
                        Label(CheckWords.statusLine(session.detail), systemImage: session.state == "Failed" ? "xmark.octagon" : "info.circle")
                            .font(.system(size: Size.ui))
                            .foregroundStyle(session.state == "Failed" ? Brand.critical : Brand.muted)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    BottomMarker(pinned: $pinned).id("end")
                }
                .frame(maxWidth: narrow ? .infinity : Size.thread, alignment: .leading)
                .padding(.horizontal, narrow ? 22 : 24)
                .padding(.top, narrow ? 20 : 28)
                .padding(.bottom, 12)
                .frame(maxWidth: .infinity)
            }
            // The stream is followed once per frame by a view of its own, so a token never redraws the thread.
            .background { if model.runningHere { LiveFollower(live: model.live, proxy: proxy, pinned: pinned) } }
            .overlay(alignment: .bottom) {
                if !pinned, model.runningHere { JumpToLatest { proxy.scrollTo("end", anchor: .bottom) } }
            }
            .onChange(of: model.liveActivities.count) { if pinned { proxy.scrollTo("end", anchor: .bottom) } }
            .onChange(of: session.turns.count) { proxy.scrollTo("end", anchor: .bottom) }
            .onAppear { proxy.scrollTo("end", anchor: .bottom) }
        }
    }

    /// The calls of a finished turn; for the turn in progress, the ones reported live.
    func activities(for index: Int) -> [Activity] {
        if model.runningHere, index == session.turns.count - 1 { return model.liveActivities }
        let start = session.turns[index].firstActivity
        let end = index + 1 < session.turns.count ? session.turns[index + 1].firstActivity : session.activities.count
        guard start <= end, end <= session.activities.count else { return [] }
        return Array(session.activities[start..<end])
    }
}

/// One request and Mason's reply: the bubble, the folded steps, the answer and the result card.
struct ThreadTurn: View {
    @EnvironmentObject var model: AppModel
    let turn: Turn
    let activities: [Activity]
    let live: Bool
    let last: Bool

    var card: RunCard? {
        guard !live, let session = model.session else { return nil }
        let built = RunCard.build(turn: turn, activities: activities, mode: session.changes)
        return turn.changes.isEmpty && built.rows.isEmpty ? nil : built
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            RequestBubble(turn: turn)
            if !activities.isEmpty || live || !turn.answer.isEmpty || !turn.changes.isEmpty {
                VStack(alignment: .leading, spacing: 10) {
                    // While the run goes its items stay open, in order (docs/design/live-runs.md); once it is done the
                    // "Worked …" line folds the ones above the answer.
                    if live {
                        LiveTurnView(live: model.live)
                    } else if !activities.isEmpty || !(turn.notes ?? []).isEmpty || (turn.thought ?? 0) > 0 {
                        WorkFold(turn: turn, activities: activities, live: false)
                    }
                    if !live, !turn.answer.isEmpty, !(turn.checks != nil && CheckWords.repeatsCard(turn.answer)) {
                        MarkdownText(text: turn.answer).font(.system(size: Size.chat)).lineSpacing(5)
                    }
                    // Pages, PDFs, pictures and CSV files the reply made or names, each with Open (rich-replies.md §5).
                    if !live, case let files = ReplyFile.rows(answer: turn.answer, changes: turn.undone ? [] : turn.changes), !files.isEmpty {
                        ReplyFileRows(files: files)
                    }
                    if !live, let suggestion = model.session?.suggestedNote, suggestion.turn == turn.id { NoteSuggestionCard(suggestion: suggestion) }
                    if let card { ResultCard(turn: turn, card: card) }
                    if !live, last, let session = model.session, let ending = session.ending, RunEnding.carded.contains(ending.code), let style = ending.style {
                        EndingCard(session: session, ending: ending, style: style)
                    }
                }
            }
        }
    }
}

/// The request, right-aligned in a bubble at most 520 points wide. On hover or focus, small actions sit under it:
/// Copy · Edit · Rewind to here (docs/design/steps-and-rewind.md §4, board S3).
struct RequestBubble: View {
    @EnvironmentObject var model: AppModel
    let turn: Turn
    @State private var hovering = false
    @FocusState private var focused: Bool

    var body: some View {
        VStack(alignment: .trailing, spacing: 4) {
            HStack {
                Spacer(minLength: 60)
                Text(turn.request)
                    .font(.system(size: Size.chat)).lineSpacing(3)
                    .foregroundStyle(Brand.ink)
                    .textSelection(.enabled)
                    .padding(.horizontal, 14).padding(.vertical, 10)
                    .background(Brand.bubble, in: RoundedRectangle(cornerRadius: 12))
                    .frame(maxWidth: 520, alignment: .trailing)
                    .contextMenu {
                        Button("Copy") { copy() }
                        Button("Edit") { model.draft = turn.request }
                        Button("Rewind to Here…") { model.rewinding = turn }.disabled(model.running)
                        Divider()
                        Button("Fork From Before This Request") { model.forkSession(before: turn, restoreFiles: false) }
                        Button("Fork and Put the Files Back as They Were") { model.forkSession(before: turn, restoreFiles: true) }
                    }
            }
            HStack(spacing: 12) {
                Button("Copy") { copy() }
                Button("Edit") { model.draft = turn.request }
                    .help("Put this message in the box to change it and send again")
                Button("Rewind to here") { model.rewinding = turn }
                    .disabled(model.running)
                    .help(model.running ? RewindPlan.running : "Go back to before this message")
            }
            .buttonStyle(.plain)
            .font(.system(size: 12))
            .foregroundStyle(Brand.muted)
            .focused($focused)
            .opacity(hovering || focused ? 1 : 0)
            .accessibilityHidden(!(hovering || focused))
        }
        .onHover { hovering = $0 }
    }

    func copy() {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(turn.request, forType: .string)
    }
}

/// "Rewind to before this message?" (board S3): what goes, three choices, the files that change, Cancel · Rewind.
struct RewindDialog: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    let turn: Turn
    @State private var choice = RewindChoice.both

    var plan: RewindPlan? { session.turns.firstIndex { $0.id == turn.id }.flatMap { Rewind.plan(session, turn: $0) } }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            if let plan {
                VStack(alignment: .leading, spacing: 4) {
                    Text(RewindPlan.title).font(.system(size: 15, weight: .semibold)).foregroundStyle(Brand.ink)
                    Text(plan.line).font(.system(size: 13)).foregroundStyle(Brand.muted)
                }
                Text("What to rewind").font(.system(size: 11, weight: .semibold)).foregroundStyle(Brand.muted)
                VStack(alignment: .leading, spacing: 2) {
                    ForEach(RewindChoice.allCases, id: \.self) { option in
                        Button { choice = option } label: {
                            HStack(alignment: .firstTextBaseline, spacing: 10) {
                                Image(systemName: choice == option ? "largecircle.fill.circle" : "circle")
                                    .foregroundStyle(choice == option ? Brand.accent : Brand.muted)
                                VStack(alignment: .leading, spacing: 2) {
                                    Text(option.title).font(.system(size: 13, weight: .medium)).foregroundStyle(Brand.ink)
                                    Text(plan.detail(option)).font(.system(size: 12)).foregroundStyle(Brand.muted)
                                }
                                Spacer(minLength: 0)
                            }
                            .padding(.horizontal, 10).padding(.vertical, 8)
                            .background(choice == option ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: 8))
                            .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .accessibilityAddTraits(choice == option ? .isSelected : [])
                    }
                }
                if choice != .conversation, !plan.files.isEmpty {
                    RewindFileChips(files: plan.files)
                }
                Text(RewindPlan.note).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                HStack {
                    Spacer()
                    Button("Cancel") { model.rewinding = nil }.keyboardShortcut(.cancelAction)
                        .buttonStyle(ShellButtonStyle(height: 30, size: 13))
                    Button("Rewind") { model.rewind(to: turn, choice: choice) }.keyboardShortcut(.defaultAction)
                        .buttonStyle(ShellButtonStyle(primary: true, height: 30, size: 13))
                        .disabled(model.running)
                }
            }
        }
        .padding(20)
        .frame(width: 440)
        .background(Brand.surface)
    }
}

/// The files a rewind changes, as chips with their − / + counts.
struct RewindFileChips: View {
    let files: [RewindPlan.File]

    var body: some View {
        LazyVGrid(columns: [GridItem(.adaptive(minimum: 130), spacing: 6, alignment: .leading)], alignment: .leading, spacing: 6) {
            ForEach(files, id: \.path) { file in
                HStack(spacing: 6) {
                    Text((file.path as NSString).lastPathComponent).lineLimit(1).truncationMode(.middle).foregroundStyle(Brand.ink)
                    if file.removed > 0 { Text("−\(file.removed)").foregroundStyle(Brand.critical) }
                    if file.added > 0 { Text("+\(file.added)").foregroundStyle(Brand.success) }
                }
                .font(.system(size: 11.5, design: .monospaced))
                .padding(.horizontal, 8).frame(height: 24)
                .background(Brand.background, in: RoundedRectangle(cornerRadius: 6))
                .overlay(RoundedRectangle(cornerRadius: 6).stroke(Brand.seam, lineWidth: 1))
                .help(file.path)
            }
        }
    }
}

/// Esc Esc in an empty composer: your messages, newest first, each leading to the rewind dialog.
struct RewindPicker: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    @Binding var shown: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 2) {
            Text("Rewind to before…").font(.system(size: 11, weight: .semibold)).foregroundStyle(Brand.muted).padding(.horizontal, 10).padding(.bottom, 4)
            ForEach(Array(Rewind.list(session).reversed()), id: \.number) { row in
                Button {
                    shown = false
                    model.rewinding = session.turns[row.number - 1]
                } label: {
                    HStack(spacing: 10) {
                        Text(row.request).lineLimit(1).foregroundStyle(Brand.ink)
                        Spacer(minLength: 8)
                        Text(row.files).foregroundStyle(Brand.muted)
                    }
                    .font(.system(size: 13))
                    .padding(.horizontal, 10).frame(height: 30)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
            }
        }
        .padding(10)
        .frame(width: 420)
    }
}

// MARK: result card

/// The result card: the pose for the state (28 points), the headline, the count line and the files at the right; one
/// row per check; then the actions for the state.
struct ResultCard: View {
    @EnvironmentObject var model: AppModel
    let turn: Turn
    let card: RunCard
    @State private var trying: String?

    var body: some View {
        VStack(spacing: 0) {
            header
            if !card.rows.isEmpty {
                Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1)
                VStack(alignment: .leading, spacing: 0) {
                    ForEach(Array(card.rows.enumerated()), id: \.offset) { _, row in rowView(row) }
                }
                .padding(.horizontal, 14).padding(.vertical, 6)
            }
            if !card.changed.isEmpty {
                Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1)
                fileList
            }
            if !card.actions.isEmpty || turn.undone {
                Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1)
                footer
            }
        }
        .background(Brand.surface)
        .clipShape(RoundedRectangle(cornerRadius: 12))
        // A card with a failed check has a faint red edge, as on the boards.
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(card.rows.contains { $0.mark == .failed } ? Brand.critical.opacity(0.3) : Brand.seam, lineWidth: 1))
        .accessibilityElement(children: .contain)
        .accessibilityLabel(card.headline)
    }

    var header: some View {
        HStack(spacing: 10) {
            PoseImage(pose: card.pose, height: 28)
            Text(card.headline).font(.system(size: 14, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1)
            if !card.countLine.isEmpty { Text(card.countLine).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).lineLimit(1) }
            Spacer(minLength: 8)
            if card.files > 0 {
                HStack(spacing: 4) {
                    Text("\(card.files) \(card.files == 1 ? "file" : "files")").foregroundStyle(Brand.muted)
                    Text("+\(card.added)").foregroundStyle(Brand.success)
                    Text("−\(card.removed)").foregroundStyle(Brand.critical)
                }
                .font(.system(size: 12, design: .monospaced))
            }
        }
        .padding(.horizontal, 14).padding(.vertical, 12)
    }

    /// rich-replies.md §7: each file the run changed, its size, and Open — Preview for a page, the file viewer otherwise.
    var fileList: some View {
        VStack(alignment: .leading, spacing: 0) {
            ForEach(Array(card.changed.prefix(RunCard.listedFiles).enumerated()), id: \.offset) { _, file in
                HStack(spacing: 10) {
                    Text(file.path).font(.system(size: 12.5, design: .monospaced)).foregroundStyle(Brand.ink)
                        .lineLimit(1).truncationMode(.middle)
                        .frame(maxWidth: .infinity, alignment: .leading)
                    if !file.opaque {
                        HStack(spacing: 4) {
                            Text("+\(file.added)").foregroundStyle(Brand.success)
                            Text("−\(file.removed)").foregroundStyle(Brand.critical)
                        }
                        .font(.system(size: 12, design: .monospaced))
                    }
                    if !file.deleted {
                        Button("Open") { open(file) }
                            .buttonStyle(LinkButtonStyle())
                            .accessibilityLabel("Open " + file.path)
                    }
                }
                .frame(minHeight: 28)
            }
            if card.changed.count > RunCard.listedFiles {
                Text("\(card.changed.count - RunCard.listedFiles) more in Changes")
                    .font(.system(size: 12)).foregroundStyle(Brand.muted)
                    .padding(.top, 2).padding(.bottom, 4)
            }
        }
        .padding(.horizontal, 14).padding(.vertical, 4)
    }

    func open(_ file: RunCard.ChangedFile) {
        if file.isPage { model.openPreview(file.path) } else { model.openFile(file.path) }
    }

    @ViewBuilder
    func rowView(_ row: RunCard.Row) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            HStack(spacing: 10) {
                StatusDot(mark: row.mark)
                Text(row.what).font(.system(size: Size.ui)).foregroundStyle(Brand.ink).lineLimit(2)
                Spacer(minLength: 8)
                if row.mark == .toTry {
                    Button("Try it") { trying = trying == row.what ? nil : row.what }
                        .buttonStyle(LinkButtonStyle())
                        .help("Open preview, then say whether it looks right")
                } else {
                    Text(row.how).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1)
                }
            }
            .frame(minHeight: Size.row)
            if let expected = row.expected {
                Text("Expected " + expected).font(.system(size: 12)).foregroundStyle(Brand.muted).padding(.leading, 26)
            }
            if let saw = row.saw {
                Text("Saw " + saw).font(.system(size: 12)).foregroundStyle(Brand.ink.opacity(0.8)).padding(.leading, 26).padding(.bottom, 4)
            }
            if trying == row.what {
                // For you to try: open it, then say how it went. "Not quite…" puts it in the request box.
                VStack(alignment: .leading, spacing: 8) {
                    Text("One thing for you to try").font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                    Text(row.what.trimmingCharacters(in: CharacterSet(charactersIn: ".")) + "?").font(.system(size: Size.ui)).foregroundStyle(Brand.ink.opacity(0.85))
                        .fixedSize(horizontal: false, vertical: true)
                    HStack(spacing: 8) {
                        Button("Open preview") { model.openPreview(row.page ?? model.previewPage(of: turn, rows: card.rows)) }
                            .buttonStyle(ShellButtonStyle())
                        Button("Looks right") { model.confirmTried(turn.id, row.what); trying = nil }
                            .buttonStyle(GoodButtonStyle())
                        Button("Not quite…") { model.notQuite(row.what); trying = nil }
                            .buttonStyle(ShellButtonStyle())
                    }
                    Text("“Not quite” opens the request box with your note, so Mason fixes it next.")
                        .font(.system(size: 12)).foregroundStyle(Brand.muted)
                }
                .padding(.horizontal, 14).padding(.vertical, 12)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(Brand.surface, in: RoundedRectangle(cornerRadius: 10))
                .overlay(RoundedRectangle(cornerRadius: 10).stroke(Brand.seam, lineWidth: 1))
                .padding(.leading, 26).padding(.bottom, 8)
            }
        }
    }

    var footer: some View {
        HStack(spacing: 8) {
            if turn.undone {
                Text("Undone").font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                Spacer()
                Button("Redo run") { model.undo(redo: true) }.buttonStyle(ShellButtonStyle(height: 30, size: 13)).disabled(model.running)
            } else {
                ForEach(card.actions.filter { $0 != .commit }, id: \.self) { action in
                    Button(action.title) { perform(action) }
                        .buttonStyle(ShellButtonStyle(primary: action == card.primary, height: 30, size: 13, padding: 12))
                        .disabled(model.running)
                }
                Spacer(minLength: 0)
                if card.actions.contains(.commit) {
                    Button(RunCard.Action.commit.title) { perform(.commit) }
                        .buttonStyle(.plain).font(.system(size: 13)).foregroundStyle(Brand.muted)
                        .help("Commit the changes you choose and open a draft pull request")
                }
            }
        }
        .padding(.horizontal, 14).padding(.vertical, 10)
        .background(Brand.background)
    }

    func perform(_ action: RunCard.Action) {
        switch action {
        case .seeChanges, .reviewChanges, .reviewAnyway: model.openChanges(turn.changes.first?.path)
        case .undoRun: model.undoRun(turn.id)
        case .keepAll: model.keepAllFiles()
        case .undoAll: model.undoAllFiles()
        case .commit: model.openCommit()
        case .fixIt: model.fixFailures(card)
        case .openPreview: model.openPreview(model.previewPage(of: turn, rows: card.rows))
        }
    }
}

/// "Looks right": a 28 point button in the success tint.
struct GoodButtonStyle: ButtonStyle {
    func makeBody(configuration: Configuration) -> some View {
        let shape = RoundedRectangle(cornerRadius: Size.radius)
        return configuration.label
            .font(.system(size: 12))
            .lineLimit(1)
            .foregroundStyle(Brand.success)
            .padding(.horizontal, 10)
            .frame(height: Size.control)
            .background(Brand.success.opacity(0.10), in: shape)
            .overlay(shape.stroke(Brand.success.opacity(0.35), lineWidth: 1))
            .contentShape(shape)
            .opacity(configuration.isPressed ? 0.75 : 1)
            .fixedSize()
    }
}

/// A row's 16 point status dot: checked, failed, or an open ring for something to try.
struct StatusDot: View {
    let mark: RunCard.Mark
    var body: some View {
        Group {
            switch mark {
            case .checked:
                Image(systemName: "checkmark").font(.system(size: 8, weight: .bold)).foregroundStyle(Brand.success)
                    .frame(width: 16, height: 16).background(Brand.success.opacity(0.15), in: Circle())
            case .failed:
                Image(systemName: "xmark").font(.system(size: 8, weight: .bold)).foregroundStyle(Brand.critical)
                    .frame(width: 16, height: 16).background(Brand.critical.opacity(0.15), in: Circle())
            case .toTry:
                Circle().strokeBorder(Brand.muted.opacity(0.6), lineWidth: 1.5).frame(width: 16, height: 16)
            }
        }
        .accessibilityLabel(mark == .checked ? "Checked" : mark == .failed ? "Failed" : "For you to try")
    }
}

// MARK: composer

/// The request box: the message field, then one row: + (Notes, Access, Tools…), Build/Ask, When Mason changes files,
/// a gap, the context as `16k / 32k`, and Send. On the new-session screen the project picker leads the row.
struct ThreadComposer: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    var newSession = false
    @FocusState private var focused: Bool
    /// Esc Esc in an empty composer opens the rewind picker (docs/design/steps-and-rewind.md §4).
    @State private var lastEscape = Date.distantPast
    @State private var pickingRewind = false

    /// The second Esc within 0.6 s, in an empty box with nothing waiting, opens the picker of your messages.
    func escapeTwice() -> KeyPress.Result {
        guard model.draft.isEmpty, !session.turns.isEmpty, !model.running else { return .ignored }
        let now = Date()
        if now.timeIntervalSince(lastEscape) < 0.6 { lastEscape = .distantPast; pickingRewind = true; return .handled }
        lastEscape = now
        return .ignored
    }

    /// The new-session screen's composer is 680 points wide with a taller field; a session's is 720.
    var width: CGFloat { newSession ? 680 : Size.thread }

    var nothingToSend: Bool { model.draft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty && (session.comments ?? []).isEmpty }

    /// Beside the side panel the composer is the one-line box from the Review board.
    var compact: Bool { model.showChanges && !newSession }

    /// While the model loads, a message sent waits and goes when it is ready.
    var holding: Bool { model.modelChip.isLoading || (model.heldMessage.map { !$0.chat } ?? false) }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            if holding { HoldLine() }
            Group {
                if compact { oneLine } else { full }
            }
            .background(Brand.surface, in: RoundedRectangle(cornerRadius: compact ? 12 : 14))
            .overlay(RoundedRectangle(cornerRadius: compact ? 12 : 14).stroke(Brand.seam, lineWidth: 1))
            .shadow(color: .black.opacity(0.04), radius: 1, y: 1)
        }
        // The Notes tab and tray sit behind the request box, reaching up from its top edge.
        .background(alignment: .top) {
            if !newSession, !compact {
                NotesDrawer(session: session).alignmentGuide(.top) { dimensions in dimensions[.bottom] - NotesDrawer.tuck }
            }
        }
        .frame(maxWidth: compact ? .infinity : width)
        .frame(maxWidth: .infinity)
        .padding(.horizontal, newSession ? 0 : compact ? 16 : 24).padding(.top, newSession ? 0 : compact ? 10 : 12).padding(.bottom, newSession ? 0 : compact ? 16 : 18)
        .onAppear { focused = true }
        .onChange(of: model.approval == nil) { _, answered in focused = answered }
    }

    /// One line: the message, the comments going with it, and Send.
    var oneLine: some View {
        HStack(spacing: 8) {
            TextField("Ask for a change…", text: $model.draft, axis: .vertical)
                .textFieldStyle(.plain)
                .font(.system(size: Size.chat))
                .lineLimit(1...5)
                .focused($focused)
                .accessibilityLabel("Message")
                .onKeyPress(.return) {
                    if let pending = model.approval { model.answer(pending, allow: true); return .handled }
                    return .ignored
                }
                .onKeyPress(.escape) {
                    if let pending = model.approval { model.answer(pending, allow: false); return .handled }
                    return escapeTwice()
                }
                .popover(isPresented: $pickingRewind, arrowEdge: .top) { RewindPicker(session: session, shown: $pickingRewind).environmentObject(model) }
            if let comments = session.comments, !comments.isEmpty { CommentsPill(comments: comments) }
            if model.runningHere { RunningButtons() } else { SquareButton(icon: "arrow.up", help: "Send (⌘↩)", accent: true) { model.send() }.disabled(nothingToSend) }
        }
        .padding(.horizontal, 12).padding(.vertical, 10)
    }

    /// The full composer: the message field, then +, Build/Ask, When Mason changes files, the context and Send.
    var full: some View {
        VStack(alignment: .leading, spacing: 0) {
            TextEditor(text: $model.draft)
                .font(.system(size: Size.chat))
                .focused($focused)
                .frame(height: newSession ? 72 : 52)
                .scrollContentBackground(.hidden)
                .padding(.horizontal, newSession ? 11 : 9).padding(.top, newSession ? 14 : 10)
                .overlay(alignment: .topLeading) {
                    if model.draft.isEmpty {
                        Text(newSession ? "Describe a change, ask about the repo, or @ a file" : "Ask for a change, or @ a file")
                            .font(.system(size: Size.chat)).foregroundStyle(Brand.muted.opacity(0.8))
                            .padding(.horizontal, newSession ? 16 : 14).padding(.top, newSession ? 14 : 10).allowsHitTesting(false)
                    }
                }
                .accessibilityLabel("Message")
                // While an approval waits, Return allows once and Escape declines, even from the request box.
                .onKeyPress(.return) {
                    guard let pending = model.approval else { return .ignored }
                    model.answer(pending, allow: true)
                    return .handled
                }
                .onKeyPress(.escape) {
                    if let pending = model.approval { model.answer(pending, allow: false); return .handled }
                    if model.notesOpen { model.closeNotes(); return .handled }
                    return escapeTwice()
                }
                .popover(isPresented: $pickingRewind, arrowEdge: .top) { RewindPicker(session: session, shown: $pickingRewind).environmentObject(model) }
            HStack(spacing: 6) {
                if newSession { ProjectChip(session: session) } else { PlusButton(session: session) }
                BuildAsk(session: session)
                ChangesModeChip(session: session)
                Spacer(minLength: 6)
                if let comments = session.comments, !comments.isEmpty { CommentsPill(comments: comments) }
                if model.waitingFollowUps > 0 { Text("\(model.waitingFollowUps) waiting").font(.system(size: 11)).foregroundStyle(Brand.muted) }
                if !newSession, model.draft.isEmpty, !session.turns.isEmpty, !model.running {
                    Text("Esc Esc to rewind").font(.system(size: 11)).foregroundStyle(Brand.muted)
                }
                Text(LiveStrip.contextCount(session) == "none yet" ? "" : LiveStrip.contextCount(session))
                    .font(.system(size: 11)).foregroundStyle(Brand.muted).monospacedDigit()
                    .help("Context used of the model's window")
                if model.runningHere { RunningButtons() } else { SquareButton(icon: "arrow.up", help: "Send (⌘↩)", accent: true) { model.send() }.disabled(nothingToSend) }
            }
            .padding(.horizontal, 8).padding(.top, 6).padding(.bottom, 8)
        }
    }
}

/// "Your message will send when the model is ready." with Cancel, in a box of its own above the composer while the
/// model loads (board 5, D). Cancel puts a held message back in the box and stops the load, as on Windows.
struct HoldLine: View {
    @EnvironmentObject var model: AppModel

    var body: some View {
        HStack(spacing: 8) {
            Text(ModelChipState.holdLine).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).lineLimit(1)
            Spacer(minLength: 6)
            Button("Cancel") {
                model.cancelHeldMessage()
                if model.modelChip.isLoading { model.cancelModelWork() }
            }
            .buttonStyle(ShellButtonStyle())
            .help("Keep the message in the box and stop loading the model")
        }
        .padding(.horizontal, 12).padding(.vertical, 10)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(Brand.seam, lineWidth: 1))
    }
}

/// A 28 point square: Send in the accent, Stop and the rest quiet.
struct SquareButton: View {
    let icon: String
    let help: String
    var accent = false
    let action: () -> Void
    @Environment(\.isEnabled) private var enabled

    var body: some View {
        Button(action: action) {
            Image(systemName: icon).font(.system(size: 13, weight: .semibold))
                .foregroundStyle(accent ? Brand.onAccent : Brand.ink)
                .frame(width: Size.control, height: Size.control)
                .background(accent ? Brand.accent : Brand.selected, in: RoundedRectangle(cornerRadius: 7))
                .contentShape(RoundedRectangle(cornerRadius: 7))
        }
        .buttonStyle(.plain)
        .opacity(enabled ? 1 : 0.45)
        .help(help)
        .accessibilityLabel(help)
    }
}

/// While a request runs here: Steer and Queue for what is typed, and Stop.
struct RunningButtons: View {
    @EnvironmentObject var model: AppModel
    var body: some View {
        let blocked = model.draft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || model.approval != nil
        HStack(spacing: 6) {
            if !blocked {
                Button("Steer") { model.followUp(steer: true) }.buttonStyle(ShellButtonStyle()).help("Interrupt and handle this next (⇧⌘↩)")
                Button("Queue") { model.followUp(steer: false) }.buttonStyle(ShellButtonStyle()).help("Handle this after the current request (⌘↩)")
            }
            SquareButton(icon: "stop.fill", help: "Stop (⌘.)") { model.stop() }
        }
    }
}

/// Build or Ask, 28 points high.
struct BuildAsk: View {
    @EnvironmentObject var model: AppModel
    let session: Session

    var body: some View {
        HStack(spacing: 0) {
            segment("Build", !session.askOnly) { model.setAskOnly(false) }
            segment("Ask", session.askOnly) { model.setAskOnly(true) }
        }
        .padding(2)
        .frame(height: Size.control)
        .background(Brand.selected, in: RoundedRectangle(cornerRadius: Size.radius))
        .disabled(model.running)
        .help("Build changes the project; Ask only reads it and answers")
        .accessibilityElement(children: .contain)
        .accessibilityLabel("Mode")
    }

    func segment(_ title: String, _ on: Bool, _ action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(title)
                .font(.system(size: 12, weight: on ? .medium : .regular))
                .foregroundStyle(on ? Brand.ink : Brand.muted)
                .padding(.horizontal, 10)
                .frame(maxHeight: .infinity)
                .background(on ? Brand.surface : Color.clear, in: RoundedRectangle(cornerRadius: 5))
                .shadow(color: .black.opacity(on ? 0.06 : 0), radius: 0.5, y: 0.5)
                .contentShape(RoundedRectangle(cornerRadius: 5))
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(on ? .isSelected : [])
    }
}

/// `Review when done ▾`: the three ways Mason treats changed files, and the commit switch.
struct ChangesModeChip: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    @State private var open = false

    var body: some View {
        Button { open = true } label: {
            HStack(spacing: 4) {
                Text(session.changes.title)
                Image(systemName: "chevron.down").font(.system(size: 8, weight: .semibold))
            }
            .font(.system(size: 12))
            .foregroundStyle(Brand.muted)
            .padding(.horizontal, 8)
            .frame(height: Size.control)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .disabled(model.running || session.askOnly)
        .help(ChangesMode.menuTitle)
        .popover(isPresented: $open, arrowEdge: .bottom) {
            ChangesModeMenu(session: session) { open = false }.environmentObject(model)
        }
    }
}

struct ChangesModeMenu: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    let done: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(ChangesMode.menuTitle.uppercased())
                .font(.system(size: 11, weight: .semibold)).tracking(0.4).foregroundStyle(Brand.muted)
                .padding(.horizontal, 10).padding(.top, 4).padding(.bottom, 6)
            ForEach(ChangesMode.allCases, id: \.self) { mode in
                Button { model.setChangesMode(mode); done() } label: {
                    HStack(alignment: .top, spacing: 8) {
                        Image(systemName: "checkmark").font(.system(size: 11, weight: .semibold))
                            .foregroundStyle(Brand.accent).opacity(session.changes == mode ? 1 : 0).frame(width: 14).padding(.top, 2)
                        VStack(alignment: .leading, spacing: 2) {
                            Text(mode.title).font(.system(size: Size.ui, weight: .medium)).foregroundStyle(Brand.ink)
                            Text(mode.detail).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                        }
                        Spacer(minLength: 0)
                    }
                    .padding(.horizontal, 8).padding(.vertical, 6)
                    .background(session.changes == mode ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: Size.radius))
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
            }
            Divider().padding(.vertical, 4)
            Toggle(ChangesMode.commitTitle, isOn: Binding(get: { session.commitAfterRun == true }, set: { model.setCommitAfterRun($0) }))
                .toggleStyle(.switch).controlSize(.mini)
                .font(.system(size: Size.ui))
                .padding(.horizontal, 10).padding(.bottom, 4)
        }
        .padding(8)
        .frame(width: 300)
    }
}

/// `+`: Notes, the window Mason may operate, what Mason can touch and use, and running in the background.
struct PlusButton: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    @State private var open = false

    var body: some View {
        Button { open = true } label: {
            Image(systemName: "plus").font(.system(size: 14))
                .foregroundStyle(Brand.muted)
                .frame(width: Size.control, height: Size.control)
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help("Notes, access, tools and more")
        .accessibilityLabel("More for this request")
        .popover(isPresented: $open, arrowEdge: .bottom) {
            VStack(alignment: .leading, spacing: 10) {
                Button { open = false; model.toggleNotes() } label: {
                    Label(model.notesOpen ? "Hide Notes" : "Notes" + (model.projectNotes.isEmpty ? "" : " (\(model.projectNotes.count))"), systemImage: "note.text")
                }
                .buttonStyle(ShellButtonStyle(size: 13))
                .help("Notes Mason reads with every request (⌥⌘N)")
                HStack(spacing: 8) {
                    AccessChip(session: session)
                    ToolsChip(session: session)
                }
                HStack(spacing: 8) {
                    WindowMenu(session: session)
                    SessionStatusChips(session: session)
                }
                Divider()
                if let waiting = session.pendingInput, !waiting.isEmpty {
                    Button { open = false; model.runQueued() } label: { Label("Run \(waiting.count) queued", systemImage: "play") }
                        .buttonStyle(ShellButtonStyle(size: 13))
                }
                let blocked = model.draft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || model.draft.hasPrefix("/")
                Button { open = false; model.sendBackground() } label: { Label("Run in the background", systemImage: "arrow.triangle.branch") }
                    .buttonStyle(ShellButtonStyle(size: 13))
                    .disabled(blocked || model.runningHere)
                    .help("⇧⌘↩. " + BackgroundTasks.explainer)
            }
            .padding(12)
            .environmentObject(model)
        }
    }
}

/// `1 comment attached`: the line comments that go with the next message.
struct CommentsPill: View {
    @EnvironmentObject var model: AppModel
    let comments: [ReviewComment]
    @State private var open = false

    var body: some View {
        Button { open = true } label: {
            Text("\(comments.count) comment\(comments.count == 1 ? "" : "s") attached")
                .font(.system(size: 11)).foregroundStyle(Brand.muted)
                .padding(.horizontal, 7).padding(.vertical, 3)
                .background(Brand.selected, in: RoundedRectangle(cornerRadius: 5))
        }
        .buttonStyle(.plain)
        .popover(isPresented: $open, arrowEdge: .bottom) {
            CommentChips(comments: comments).padding(10).frame(width: 380).environmentObject(model)
        }
    }
}

/// The project picker at the left of the new-session composer.
struct ProjectChip: View {
    @EnvironmentObject var model: AppModel
    let session: Session

    var body: some View {
        Menu {
            ForEach(model.projects, id: \.self) { project in
                Button(URL(fileURLWithPath: project).lastPathComponent) { model.newSession(in: project) }
            }
            Divider()
            Button("Add Project…") { model.openFolder() }
        } label: {
            Label(URL(fileURLWithPath: session.listedProject).lastPathComponent, systemImage: "folder")
                .font(.system(size: 12))
        }
        .menuStyle(.borderlessButton)
        .foregroundStyle(Brand.muted)
        .fixedSize()
        .padding(.horizontal, 8)
        .frame(height: Size.control)
        .help("The project this session works in")
    }
}

// MARK: new session

/// A suggestion under the new-session composer: a 30 point pill with a hairline.
struct SuggestionStyle: ButtonStyle {
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.system(size: Size.ui))
            .lineLimit(1)
            .foregroundStyle(Brand.ink.opacity(0.85))
            .padding(.horizontal, 12)
            .frame(height: 30)
            .background(Brand.surface, in: Capsule())
            .overlay(Capsule().stroke(Brand.seam, lineWidth: 1))
            .contentShape(Capsule())
            .opacity(configuration.isPressed ? 0.75 : 1)
            .fixedSize()
    }
}

/// The new-session screen: the 88 point pose, "What should we build in <project>?", the composer, and three suggestions.
struct NewSessionView: View {
    @EnvironmentObject var model: AppModel
    let session: Session

    var project: String { URL(fileURLWithPath: session.listedProject).lastPathComponent }
    var suggestions: [String] {
        let page = FileManager.default.fileExists(atPath: URL(fileURLWithPath: session.workspace).appendingPathComponent("index.html").path)
        return ["Explain this project", page ? "Find bugs in index.html" : "Find likely bugs", page ? "Add a dark mode" : "Add tests for the main code"]
    }

    var body: some View {
        VStack(spacing: 22) {
            Spacer()
            PoseImage(pose: .listening, height: 88)
            Text("What should we build in \(project)?")
                .font(.system(size: 26, weight: .semibold))
                .foregroundStyle(Brand.ink)
                .multilineTextAlignment(.center)
            ThreadComposer(session: session, newSession: true)
            HStack(spacing: 8) {
                ForEach(suggestions, id: \.self) { text in
                    Button(text) { model.draft = text }.buttonStyle(SuggestionStyle())
                }
            }
            Spacer()
            Spacer()
        }
        .padding(.horizontal, 24)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}
