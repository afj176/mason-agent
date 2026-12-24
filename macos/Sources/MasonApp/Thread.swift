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
    /// The thread's width beside the side panel, saved; 0 is the spec's 520 points (thread-first.md §3).
    @AppStorage("threadBesidePanel") private var savedBeside: Double = 0
    /// The width while the seam is being moved; nil follows the saved one.
    @State private var beside: CGFloat?
    @State private var available: CGFloat = 0

    /// At least 420 points of thread and 360 of panel, whatever was dragged or saved.
    var besideWidth: CGFloat {
        // Opened by a frame being drawn in a window under 1200 points: the panel takes half (design-live.md §0).
        if beside == nil, model.design.halfWidth, model.panel == "design", available > 0, Double(available) < DesignLive.narrowWindow {
            let panel = CGFloat(DesignLive.panelWidth(window: Double(available), current: Double(available - savedBesideWidth)))
            return max(420, available - PanelSeam.width - panel)
        }
        return savedBesideWidth
    }

    /// The thread's width as dragged or saved.
    var savedBesideWidth: CGFloat {
        let wanted = beside ?? CGFloat(savedBeside)
        let width = wanted > 0 ? wanted : Size.threadBeside
        let most = available > 0 ? max(420, available - PanelSeam.width - 360) : .infinity
        return min(max(width, 420), most)
    }

    var body: some View {
        if let session = model.session {
            if session.turns.isEmpty, !model.runningHere {
                NewSessionView(session: session)
            } else {
                HStack(spacing: 0) {
                    VStack(spacing: 0) {
                        SessionHeader(session: session, compact: showChanges)
                        ThreadView(session: session, narrow: showChanges)
                        if let ask = model.imageAsk { ImageAskCard(ask: ask) }
                        else if let pending = model.approval { ApprovalCard(pending: pending).frame(maxWidth: Size.thread).frame(maxWidth: .infinity) }
                        else if let pending = model.choice, pending.request.tool == "request_app_access" { AppAccessCard(pending: pending).frame(maxWidth: Size.thread).frame(maxWidth: .infinity) }
                        else if let pending = model.choice { ChoiceCard(pending: pending).frame(maxWidth: Size.thread).frame(maxWidth: .infinity) }
                        else if let run = model.backgroundRun(of: session), let asked = run.status.approval {
                            BackgroundApprovalCard(task: run.task, approval: asked).frame(maxWidth: Size.thread).frame(maxWidth: .infinity)
                        }
                        ThreadComposer(session: session)
                    }
                    .frame(width: showChanges ? besideWidth : nil)
                    .frame(maxWidth: showChanges ? besideWidth : .infinity)
                    if showChanges {
                        PanelSeam(label: "Resize side panel",
                                  moved: { change in let from = besideWidth; model.design.halfWidth = false; beside = from + change },
                                  finished: { savedBeside = Double(besideWidth); beside = nil },
                                  reset: { beside = nil; savedBeside = 0 })
                        SidePanel(session: session).frame(maxWidth: .infinity)
                    }
                }
                .background(GeometryReader { space in
                    Color.clear
                        .onAppear { available = space.size.width }
                        .onChange(of: space.size.width) { _, width in available = width }
                })
                .sheet(item: $model.rewinding) { turn in RewindDialog(session: session, turn: turn).environmentObject(model) }
            }
        } else {
            WelcomeView()
        }
    }
}

/// A seam that resizes what is beside it: the sidebar, the side panel beside the thread, the list of changed files.
/// Dragging it, or Left/Right while it has focus, moves it;
/// a double-click puts it back where it starts. `moved` reports each change in points (positive = right),
/// `finished` the end of a move, `reset` a double-click.
struct PanelSeam: View {
    static let width: CGFloat = 7
    let label: String
    var moved: (CGFloat) -> Void
    var finished: () -> Void
    var reset: () -> Void
    @State private var hovering = false
    /// Where the pointer was at the last change of a drag, in window points; nil when not dragging.
    @State private var last: CGFloat?
    @State private var cursorPushed = false

    var body: some View {
        Rectangle().fill(Brand.seam)
            .frame(width: hovering || last != nil ? 3 : 1)
            .frame(width: PanelSeam.width)
            .frame(maxHeight: .infinity)
            .contentShape(Rectangle())
            .onHover { inside in hovering = inside; syncCursor() }
            .gesture(DragGesture(minimumDistance: 1, coordinateSpace: .global)
                .onChanged { drag in
                    let from = last ?? drag.startLocation.x
                    if drag.location.x != from { moved(drag.location.x - from) }
                    last = drag.location.x
                }
                .onEnded { _ in last = nil; syncCursor(); finished() })
            .onTapGesture(count: 2) { reset() }
            .focusable()
            .onKeyPress(.leftArrow) { moved(-16); finished(); return .handled }
            .onKeyPress(.rightArrow) { moved(16); finished(); return .handled }
            .accessibilityElement()
            .accessibilityLabel(label)
            .accessibilityHint("Drag, or press Left and Right, to change the width. Double-click to reset.")
            .accessibilityAdjustableAction { direction in
                switch direction {
                case .increment: moved(16); finished()
                case .decrement: moved(-16); finished()
                @unknown default: break
                }
            }
            .onDisappear { if cursorPushed { NSCursor.pop(); cursorPushed = false } }
    }

    /// The resize cursor shows while the pointer is over the seam or dragging it, even when a drag leaves the seam.
    private func syncCursor() {
        let wanted = hovering || last != nil
        if wanted, !cursorPushed { NSCursor.resizeLeftRight.push(); cursorPushed = true }
        else if !wanted, cursorPushed { NSCursor.pop(); cursorPushed = false }
    }
}

/// The thread: each request and what Mason did about it, in one centred column.
struct ThreadView: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    var narrow = false
    /// Whether the reader is at the bottom; only then does the thread follow what streams in.
    @State private var pinned = true
    /// The project's files, so the paths a reply names open in the side panel.
    @State private var known: Set<String> = []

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
                        Label(session.detail, systemImage: session.state == "Failed" ? "xmark.octagon" : "info.circle")
                            .font(.system(size: Size.ui))
                            .foregroundStyle(session.state == "Failed" ? Brand.critical : Brand.muted)
                            .fixedSize(horizontal: false, vertical: true)
                    } else if !model.runningHere, !session.finishedNote.isEmpty {
                        // One that finished says what became of its commit.
                        Label(session.finishedNote, systemImage: "info.circle")
                            .font(.system(size: Size.ui))
                            .foregroundStyle(Brand.muted)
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
            .environment(\.projectFiles, known)
            .environment(\.openURL, OpenURLAction { url in model.openLinked(url) })
            .task(id: "\(session.workspace)|\(session.turns.count)") { known = Set(await ProjectFiles.list(session.workspace)) }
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

    /// No card while the run goes, and none when the run changed no file (docs/design/asks.md §3).
    var card: RunCard? {
        guard !live, let session = model.session else { return nil }
        return RunCard.build(turn: turn, mode: session.changes)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            RequestBubble(turn: turn)
            // Messages sent to steer the request while it ran, each its own bubble under the request (agent-loop.md §7).
            ForEach(Array((turn.steering ?? []).enumerated()), id: \.offset) { _, steered in
                VStack(alignment: .trailing, spacing: 2) {
                    Text(Agent.steeredCaption).font(.system(size: 11)).foregroundStyle(Brand.muted)
                    Text(steered)
                        .font(.system(size: Size.chat)).lineSpacing(3)
                        .foregroundStyle(Brand.ink)
                        .textSelection(.enabled)
                        .padding(.horizontal, 14).padding(.vertical, 10)
                        .background(Brand.bubble, in: RoundedRectangle(cornerRadius: 12))
                        .frame(maxWidth: 520, alignment: .trailing)
                }
                .frame(maxWidth: .infinity, alignment: .trailing)
            }
            // A steer sent during this run shows at once; the caption under it goes once the model has been given it
            // (run-fixes.md §2).
            if live {
                ForEach(Array(model.waitingSteers.texts.enumerated()), id: \.offset) { _, waiting in
                    VStack(alignment: .trailing, spacing: 3) {
                        Text(waiting)
                            .font(.system(size: Size.chat)).lineSpacing(3)
                            .foregroundStyle(Brand.ink)
                            .textSelection(.enabled)
                            .padding(.horizontal, 14).padding(.vertical, 10)
                            .background(Brand.bubble, in: RoundedRectangle(cornerRadius: 12))
                            .frame(maxWidth: 520, alignment: .trailing)
                        Text(Agent.steerWaiting).font(.system(size: 11)).foregroundStyle(Brand.muted)
                    }
                    .frame(maxWidth: .infinity, alignment: .trailing)
                }
            }
            if !activities.isEmpty || live || !turn.answer.isEmpty || !turn.changes.isEmpty || !(turn.reasoning ?? "").isEmpty {
                VStack(alignment: .leading, spacing: 10) {
                    // While the run goes its items stay open, in order (docs/design/live-runs.md); once it is done the
                    // "Worked …" line folds the ones above the answer.
                    if live {
                        LiveTurnView(live: model.live)
                    } else if !activities.isEmpty || !(turn.notes ?? []).isEmpty || (turn.thought ?? 0) > 0 {
                        WorkFold(turn: turn, activities: activities, live: false)
                    }
                    // While the run goes, its own view shows this line.
                    if !live, turn.leftOut == true { Text(Trust.leftOut).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true) }
                    if !live, let unread = turn.rulesUnread { Text(unread).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true) }
                    // The thinking stays in the conversation, folded, above the reply it led to (run-fixes.md §1).
                    if !live, let thought = turn.reasoning, !thought.isEmpty {
                        ThoughtView(text: thought, seconds: turn.thought)
                    }
                    // The model's final message is the answer, always; a status is shown beside it, never in its place (agent-loop.md §11).
                    if !live, !turn.answer.isEmpty {
                        MarkdownText(text: turn.answer).font(.system(size: Size.chat)).lineSpacing(5)
                        // ```svg blocks drawn as still pictures; ```html blocks get Open in Design (design-tools.md §4.1).
                        if ["```svg", "```xml", "```html"].contains(where: { turn.answer.contains($0) }) { DesignInlineBlocks(answer: turn.answer, live: false) }
                    }
                    // Pages, PDFs, pictures and CSV files the reply made or names, each with Open (rich-replies.md §5).
                    if !live, case let files = ReplyFile.rows(answer: turn.answer, changes: turn.undone ? [] : turn.changes), !files.isEmpty {
                        ReplyFileRows(files: files)
                    }
                    if !live, let suggestion = model.session?.suggestedNote, suggestion.turn == turn.id { NoteSuggestionCard(suggestion: suggestion) }
                    // Frames drawn or a design system made: their own card; Ready to review follows only when the run
                    // also changed other files (design-tools.md §4.6).
                    let designCards = live ? [] : DesignThread.cards(turn, model: model)
                    ForEach(Array(designCards.enumerated()), id: \.offset) { _, designCard in DesignResultCard(card: designCard) }
                    if let card, designCards.isEmpty || DesignCard.otherChanges(turn, state: model.design.state) { ResultCard(turn: turn, card: card) }
                    else if !live, turn.undone, !turn.changes.isEmpty { UndoneLine() }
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

/// The result card (docs/design/asks.md §3, board Q3), only when the run changed files: the pose (28 points), the
/// headline and `N files changed +A −D`; the first three changed files, then `N more files`; then the actions.
struct ResultCard: View {
    @EnvironmentObject var model: AppModel
    let turn: Turn
    let card: RunCard

    var body: some View {
        VStack(spacing: 0) {
            ResultCardHeader(card: card)
            seam
            ResultCardFiles(card: card, open: open, more: { model.openChanges(turn.changes.first?.path) })
            seam
            footer
        }
        .background(Brand.surface)
        .clipShape(RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(Brand.seam, lineWidth: 1))
        .accessibilityElement(children: .contain)
        .accessibilityLabel(card.headline)
    }

    var seam: some View { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }

    func open(_ file: RunCard.ChangedFile) {
        if file.isPage { model.openPreview(file.path) } else { model.openFile(file.path) }
    }

    var footer: some View {
        HStack(spacing: 8) { Spacer(minLength: 8); actions }
            .padding(.horizontal, 14).padding(.vertical, 10)
            .background(Brand.background)
    }

    var actions: some View {
        HStack(spacing: 8) {
            ForEach(card.actions.filter { $0 != .commit }, id: \.self) { action in
                Button(action.title) { perform(action) }
                    .buttonStyle(ShellButtonStyle(primary: action == card.primary, height: 30, size: 13, padding: 12))
                    .disabled(model.running)
            }
            if card.actions.contains(.commit) {
                Button(RunCard.Action.commit.title) { perform(.commit) }
                    .buttonStyle(.plain).font(.system(size: 13)).foregroundStyle(Brand.muted)
                    .help("Commit the changes you choose and open a draft pull request")
            }
        }
        .fixedSize()
    }

    func perform(_ action: RunCard.Action) {
        switch action {
        case .seeChanges, .reviewChanges: model.openChanges(turn.changes.first?.path)
        case .undoRun: model.undoRun(turn.id)
        case .keepAll: model.keepAllFiles()
        case .undoAll: model.undoAllFiles()
        case .commit: model.openCommit()
        case .openPreview: model.openPreview(card.page)
        }
    }
}

/// An undone run has no card: `Undone` and Redo run, in a quiet line.
struct UndoneLine: View {
    @EnvironmentObject var model: AppModel

    var body: some View {
        HStack(spacing: 8) {
            Text("Undone").font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
            Button("Redo run") { model.undo(redo: true) }
                .buttonStyle(LinkButtonStyle())
                .disabled(model.running)
        }
    }
}

/// The card's header: the pose, the headline, and `N files changed +A −D` at the right.
struct ResultCardHeader: View {
    let card: RunCard

    var body: some View {
        HStack(spacing: 10) {
            PoseImage(pose: card.pose, height: 28)
            Text(card.headline).font(.system(size: 14, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1)
            Spacer(minLength: 8)
            counts
        }
        .padding(.horizontal, 14).padding(.vertical, 12)
    }

    var counts: some View {
        HStack(spacing: 4) {
            Text("\(card.files) \(card.files == 1 ? "file" : "files") changed").foregroundStyle(Brand.muted)
            Text("+\(card.added)").foregroundStyle(Brand.success)
            Text("−\(card.removed)").foregroundStyle(Brand.critical)
        }
        .font(.system(size: 12, design: .monospaced))
    }
}

/// The first three changed files (12 point mono path, `+A` in green, Open), then `N more files`, which opens Changes.
struct ResultCardFiles: View {
    let card: RunCard
    let open: (RunCard.ChangedFile) -> Void
    let more: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            ForEach(Array(card.changed.prefix(RunCard.listedFiles).enumerated()), id: \.offset) { _, file in
                ResultCardFileRow(file: file) { open(file) }
            }
            if card.moreFiles > 0 {
                Button(card.moreText, action: more)
                    .buttonStyle(LinkButtonStyle())
                    .help("Open the Changes panel")
                    .padding(.top, 2).padding(.bottom, 4)
            }
        }
        .padding(.horizontal, 14).padding(.vertical, 4)
    }
}

/// One changed file: its path, `+A`, and Open (Preview for a page, the file viewer otherwise).
struct ResultCardFileRow: View {
    let file: RunCard.ChangedFile
    let open: () -> Void

    var body: some View {
        HStack(spacing: 10) {
            Text(file.path).font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.ink)
                .lineLimit(1).truncationMode(.middle)
                .frame(maxWidth: .infinity, alignment: .leading)
            if !file.opaque {
                Text("+\(file.added)").font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.success)
            }
            if !file.deleted {
                Button("Open", action: open)
                    .buttonStyle(LinkButtonStyle())
                    .accessibilityLabel("Open " + file.path)
            }
        }
        .frame(minHeight: 28)
    }
}

// MARK: composer

/// The request box: the message field, then one row: + (Notes, Tools…), the access chip (docs/design/access.md), Thinking, a gap,
/// `Shift+Tab to switch`, the context as `16k / 32k`, and Send. On the new-session screen the project picker leads the row.
struct ThreadComposer: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    var newSession = false
    @FocusState private var focused: Bool
    /// Esc Esc in an empty composer opens the rewind picker (docs/design/steps-and-rewind.md §4).
    @State private var lastEscape = Date.distantPast
    @State private var pickingRewind = false
    /// The project's files for the @ picker, and the row chosen in it.
    @State private var projectFiles: [String] = []
    @State private var mentionChoice = 0
    /// The draft the picker was closed on with Esc; it stays closed until the draft changes.
    @State private var mentionClosedOn: String?

    /// The @partial at the end of the message, where typing happens (FileMentions.typing). SwiftUI does not report the
    /// caret, so the end of the text stands for it.
    var mention: String? { FileMentions.typing(model.draft, caret: model.draft.count) }

    /// Up to 8 files for the @partial being typed.
    var mentionPicks: [String] {
        guard let typed = mention, mentionClosedOn != model.draft, !projectFiles.isEmpty else { return [] }
        return FileMentions.suggest(typed, files: projectFiles)
    }

    /// Up/Down in the picker.
    func moveMention(_ by: Int) -> KeyPress.Result {
        let picks = mentionPicks
        guard !picks.isEmpty else { return .ignored }
        mentionChoice = (min(mentionChoice, picks.count - 1) + by + picks.count) % picks.count
        return .handled
    }

    /// Return or Tab in the picker: the chosen file replaces the @partial.
    func pickMention() -> Bool {
        let picks = mentionPicks
        guard !picks.isEmpty else { return false }
        pickMention(picks[min(mentionChoice, picks.count - 1)])
        return true
    }

    func pickMention(_ path: String) {
        model.draft = FileMentions.insert(model.draft, caret: model.draft.count, path: path).text
        mentionChoice = 0
        focused = true
    }

    /// Esc in the picker closes it.
    func closeMention() -> Bool {
        guard !mentionPicks.isEmpty else { return false }
        mentionClosedOn = model.draft
        return true
    }

    /// The second Esc within 0.6 s, in an empty box with nothing waiting, opens the picker of your messages.
    func escapeTwice() -> KeyPress.Result {
        guard model.draft.isEmpty, !session.turns.isEmpty, !model.running else { return .ignored }
        let now = Date()
        if now.timeIntervalSince(lastEscape) < 0.6 { lastEscape = .distantPast; pickingRewind = true; return .handled }
        lastEscape = now
        return .ignored
    }

    /// Shift+Tab in the message box moves to the next access level; a plain Tab is left to the box.
    func shiftTab(_ press: KeyPress) -> KeyPress.Result {
        guard press.modifiers.contains(.shift) || press.key == KeyEquivalent("\u{19}") else { return pickMention() ? .handled : .ignored }
        guard !model.running else { return .handled }
        model.nextLevel()
        return .handled
    }

    /// The new-session screen's composer is 680 points wide with a taller field; a session's is 720.
    var width: CGFloat { newSession ? 680 : Size.thread }

    var nothingToSend: Bool {
        model.draft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty && (session.comments ?? []).isEmpty && session.designState.marks.isEmpty
    }

    /// Beside the side panel the composer is the one-line box from the Review board.
    var compact: Bool { model.showChanges && !newSession }

    /// The answers panel sits on top of the box while the session waits on an ask with answers (docs/design/asks.md).
    var asking: Bool { !newSession && model.showsAskPanel(session) }

    /// While the model loads, a message sent waits and goes when it is ready. A model the running request waits for is
    /// said on its card instead.
    var holding: Bool { model.modelChip.isLoading && model.imageQuestion == nil || model.held.holds(model.box) }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            if let words = model.elsewhere { ElsewhereLine(words: words) }
            else if holding { HoldLine() } else if case let gate = model.composerGate, gate.blocksSend { GateLine(gate: gate) }
            if asking, let ask = session.ask {
                AskPanel(session: session, ask: ask).id(model.askKey(session))
            } else {
                // Start a design, and Select's pending adjustments (design-live.md §6, §3).
                DesignComposerExtras(design: model.design, session: session)
            }
            if case let picks = mentionPicks, !picks.isEmpty {
                MentionPicker(paths: picks, marks: FileMentions.marks(session), chosen: min(mentionChoice, picks.count - 1)) { pickMention($0) }
            }
            Group {
                if compact { oneLine } else { full }
            }
            .background(Brand.surface, in: RoundedRectangle(cornerRadius: compact ? 12 : 14))
            .overlay(RoundedRectangle(cornerRadius: compact ? 12 : 14).stroke(Brand.seam, lineWidth: 1))
            .shadow(color: .black.opacity(0.04), radius: 1, y: 1)
        }
        // The Notes tab and tray sit behind the request box, reaching up from its top edge.
        .background(alignment: .top) {
            if !newSession, !compact, !asking {
                NotesDrawer(session: session).alignmentGuide(.top) { dimensions in dimensions[.bottom] - NotesDrawer.tuck }
            }
        }
        .frame(maxWidth: compact ? .infinity : width)
        .frame(maxWidth: .infinity)
        .padding(.horizontal, newSession ? 0 : compact ? 16 : 24).padding(.top, newSession ? 0 : compact ? 10 : 12).padding(.bottom, newSession ? 0 : compact ? 16 : 18)
        .onAppear { focused = true }
        .onChange(of: model.approval == nil) { _, answered in focused = answered }
        .onChange(of: model.focusComposer) { focused = true }
        .onChange(of: mention) { mentionChoice = 0 }
        .task(id: "\(session.workspace)|\(session.turns.count)") { projectFiles = await ProjectFiles.list(session.workspace) }
    }

    /// One line: the message, the comments going with it, and Send.
    var oneLine: some View {
        HStack(spacing: 8) {
            TextField(designCommented ? DesignWords.chipPlaceholder : "Ask for a change…", text: $model.draft, axis: .vertical)
                .textFieldStyle(.plain)
                .font(.system(size: Size.chat))
                .lineLimit(1...5)
                .focused($focused)
                .overlay(alignment: .topLeading) {
                    // After `Design `: what to name (run-fixes.md §6).
                    if model.designStarting, model.draft == DesignWords.startDraft {
                        (Text(DesignWords.startDraft).foregroundColor(.clear) + Text(DesignWords.startPlaceholder).foregroundColor(Brand.muted.opacity(0.8)))
                            .font(.system(size: Size.chat)).lineLimit(1).allowsHitTesting(false)
                    }
                }
                .accessibilityLabel("Message")
                .onKeyPress(.return) {
                    if let pending = model.approval { model.answer(pending, allow: true); return .handled }
                    return pickMention() ? .handled : .ignored
                }
                .onKeyPress(.escape) {
                    if let pending = model.approval { model.answer(pending, allow: false); return .handled }
                    if closeMention() { return .handled }
                    return escapeTwice()
                }
                .onKeyPress(.upArrow) { moveMention(-1) }
                .onKeyPress(.downArrow) { moveMention(1) }
                .onKeyPress(keys: [.tab, KeyEquivalent("\u{19}")], phases: .down) { shiftTab($0) }
                .popover(isPresented: $pickingRewind, arrowEdge: .top) { RewindPicker(session: session, shown: $pickingRewind).environmentObject(model) }
            if let comments = session.comments, !comments.isEmpty { CommentsPill(comments: comments) }
            if !session.designState.marks.isEmpty { DesignMarksChip(marks: session.designState.marks) }
            if model.runningHere { RunningButtons() } else { SquareButton(icon: "arrow.up", help: "Send (⌘↩)", accent: true) { model.send() }.disabled(nothingToSend || model.elsewhere != nil || model.composerGate.blocksSend) }
        }
        .padding(.horizontal, 12).padding(.vertical, 10)
    }

    /// Comments on frames are waiting: the box says `Add anything else, or send the comments`.
    var designCommented: Bool { (session.comments ?? []).contains(where: \.isDesign) }

    /// `Esc Esc to rewind` shows in an empty box of a session that has requests, while nothing runs.
    var rewindHint: Bool { !newSession && model.draft.isEmpty && !session.turns.isEmpty && !model.running }
    /// `Shift+Tab to switch` is hidden when Esc Esc to rewind shows and when the row is already crowded.
    var switchHintShown: Bool { !rewindHint && (session.comments ?? []).isEmpty && model.waitingFollowUps == 0 && !model.running }

    /// The full composer: the message field, then +, the access chip, Thinking, `Shift+Tab to switch`, the context and Send.
    var full: some View {
        VStack(alignment: .leading, spacing: 0) {
            if !newSession, let references = session.references, !references.isEmpty {
                ReferenceChips(references: references).padding(.horizontal, 12).padding(.top, 10)
            }
            TextEditor(text: $model.draft)
                .font(.system(size: Size.chat))
                .focused($focused)
                .frame(height: newSession ? 72 : 52)
                .scrollContentBackground(.hidden)
                .padding(.horizontal, newSession ? 11 : 9).padding(.top, newSession ? 14 : 10)
                .overlay(alignment: .topLeading) {
                    if model.draft.isEmpty {
                        Text(model.design.startShown ? DesignWords.describePlaceholder
                             : newSession ? "Describe a change, ask about the repo, or @ a file" : designCommented ? DesignWords.chipPlaceholder : "Ask for a change, or @ a file")
                            .font(.system(size: Size.chat)).foregroundStyle(Brand.muted.opacity(0.8))
                            .padding(.horizontal, newSession ? 16 : 14).padding(.top, newSession ? 14 : 10).allowsHitTesting(false)
                    } else if model.designStarting, model.draft == DesignWords.startDraft {
                        // After `Design `: what to name (run-fixes.md §6). The typed words are laid out unseen in front of it.
                        (Text(DesignWords.startDraft).foregroundColor(.clear) + Text(DesignWords.startPlaceholder).foregroundColor(Brand.muted.opacity(0.8)))
                            .font(.system(size: Size.chat))
                            .padding(.horizontal, newSession ? 16 : 14).padding(.top, newSession ? 14 : 10).allowsHitTesting(false)
                    }
                }
                .accessibilityLabel("Message")
                // While an approval waits, Return allows once and Escape declines, even from the request box.
                .onKeyPress(.return) {
                    guard let pending = model.approval else { return pickMention() ? .handled : .ignored }
                    model.answer(pending, allow: true)
                    return .handled
                }
                .onKeyPress(.escape) {
                    if let pending = model.approval { model.answer(pending, allow: false); return .handled }
                    if closeMention() { return .handled }
                    if model.notesOpen { model.closeNotes(); return .handled }
                    return escapeTwice()
                }
                .onKeyPress(.upArrow) { moveMention(-1) }
                .onKeyPress(.downArrow) { moveMention(1) }
                .onKeyPress(keys: [.tab, KeyEquivalent("\u{19}")], phases: .down) { shiftTab($0) }
                .popover(isPresented: $pickingRewind, arrowEdge: .top) { RewindPicker(session: session, shown: $pickingRewind).environmentObject(model) }
            HStack(spacing: 6) {
                if newSession { ProjectChip(session: session) } else { PlusButton(session: session) }
                AccessChip(session: session)
                if model.commandsAllowed(session) { CommandsAllowedPill(session: session) }
                ThinkingChip(level: ThinkingLevel(saved: session.reasoning), chat: false)
                Spacer(minLength: 6)
                if let comments = session.comments, !comments.isEmpty { CommentsPill(comments: comments) }
                if !session.designState.marks.isEmpty { DesignMarksChip(marks: session.designState.marks) }
                if model.waitingFollowUps > 0 { Text("\(model.waitingFollowUps) waiting").font(.system(size: 11)).foregroundStyle(Brand.muted) }
                if rewindHint {
                    Text("Esc Esc to rewind").font(.system(size: 11)).foregroundStyle(Brand.muted)
                } else if switchHintShown {
                    Text(AccessLevel.switchHint).font(.system(size: 11)).foregroundStyle(Brand.muted).lineLimit(1)
                }
                Text(LiveStrip.contextCount(session) == "none yet" ? "" : LiveStrip.contextCount(session))
                    .font(.system(size: 11)).foregroundStyle(Brand.muted).monospacedDigit()
                    .help("Context used of the model's window")
                if model.runningHere { RunningButtons() } else { SquareButton(icon: "arrow.up", help: "Send (⌘↩)", accent: true) { model.send() }.disabled(nothingToSend || model.elsewhere != nil || model.composerGate.blocksSend) }
            }
            .padding(.horizontal, 8).padding(.top, 6).padding(.bottom, 8)
        }
    }
}

/// "Your message will send when the model is ready." with Cancel, in a box of its own above the composer while the
/// model loads (board 5, D). Cancel puts a held message back in the box and stops the load, as on Windows.
struct HoldLine: View {
    @EnvironmentObject var model: AppModel
    var chat = false

    var body: some View {
        HStack(spacing: 8) {
            Text(model.holdLine(chat: chat)).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).lineLimit(1)
            Spacer(minLength: 6)
            Button("Cancel") { model.cancelHold(chat: chat) }
            .buttonStyle(ShellButtonStyle())
            .help(model.modelChip.isLoading ? "Keep the message in the box and stop loading the model" : "Keep the message in the box")
        }
        .padding(.horizontal, 12).padding(.vertical, 10)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(Brand.seam, lineWidth: 1))
    }
}

/// "No model is running." with Load <model> and Open Models, or "Choose a model to start." with Open Models, in the
/// hold line's box above the composer while no model can answer (small-model-harness.md §7). Send is disabled meanwhile.
struct GateLine: View {
    @EnvironmentObject var model: AppModel
    let gate: ComposerGate

    var body: some View {
        HStack(spacing: 8) {
            Text(gate.line ?? "").font(.system(size: Size.ui)).foregroundStyle(Brand.muted).lineLimit(1)
            Spacer(minLength: 6)
            if case .stopped(let name, _) = gate {
                Button(ComposerGate.load(name)) { model.loadGatedModel() }
                    .buttonStyle(ShellButtonStyle(primary: true))
                    .disabled(model.modelBusy != nil)
            }
            Button(ComposerGate.openModels) { model.pane = .models }
                .buttonStyle(ShellButtonStyle())
        }
        .padding(.horizontal, 12).padding(.vertical, 10)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(Brand.seam, lineWidth: 1))
    }
}

/// Why the session in view can only be read, with New session: another mason has it open, or its background run is
/// still going (docs/design/review-fixes.md §14). Send is disabled meanwhile.
struct ElsewhereLine: View {
    @EnvironmentObject var model: AppModel
    let words: String

    var body: some View {
        HStack(spacing: 8) {
            Text(words).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 6)
            Button("New session") { model.newSession() }
                .buttonStyle(ShellButtonStyle())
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

/// `+`: Notes, the window Mason may operate, the tools Mason can use, and running in the background. Access is the
/// chip beside it.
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
        .help("Notes, tools and more")
        .accessibilityLabel("More for this request")
        .popover(isPresented: $open, arrowEdge: .bottom) {
            VStack(alignment: .leading, spacing: 10) {
                Button { open = false; model.toggleNotes() } label: {
                    Label(model.notesOpen ? "Hide Notes" : "Notes" + (model.projectNotes.isEmpty ? "" : " (\(model.projectNotes.count))"), systemImage: "note.text")
                }
                .buttonStyle(ShellButtonStyle(size: 13))
                .help("Notes Mason reads with every request (⌥⌘N)")
                HStack(spacing: 8) {
                    ToolsChip(session: session)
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
        // Comments on frames: `{N} comment · {frame} ×` (design-tools.md §4.2); line comments keep their pill.
        let design = comments.filter(\.isDesign), lines = comments.filter { !$0.isDesign }
        HStack(spacing: 6) {
            if !design.isEmpty { DesignCommentsChip(comments: design) }
            if !lines.isEmpty { pill(lines) }
        }
    }

    func pill(_ comments: [ReviewComment]) -> some View {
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
                Button(URL(fileURLWithPath: project).lastPathComponent) { model.pickProject(project) }
            }
            Divider()
            Button("Add Project…") { model.pickProject(nil) }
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
                // Start a design: the box reads `Design `, marked as design work (run-fixes.md §6).
                Button(DesignWords.startDesign) { model.startDesign() }.buttonStyle(SuggestionStyle())
            }
            Spacer()
            Spacer()
        }
        .padding(.horizontal, 24)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}
