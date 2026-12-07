import SwiftUI
import Charts
import MasonCore

/// A chat (docs/design/thread-first.md §1): an Ask session with no project, in the same centred 720 point column and
/// composer as a session, without a result card. Its tools are the web, skills and MCP servers; it cannot read a
/// project or change anything.
struct ChatView: View {
    @EnvironmentObject var model: AppModel
    @FocusState private var focused: Bool

    var body: some View {
        VStack(spacing: 0) {
            if let chat = model.chat {
                if chat.messages.count <= 1, !model.chatRunning {
                    empty
                } else {
                    thread(chat)
                }
                if let pending = model.chatApproval { ChatApprovalCard(pending: pending) }
                composer
            } else {
                VStack(spacing: 14) {
                    PoseImage(pose: .listening, height: 88)
                    Text("No chat is open").font(.system(size: 20, weight: .semibold)).foregroundStyle(Brand.ink)
                    Text("Talk a problem through with the running model. Chats are saved on this Mac.")
                        .font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                    Button("New chat") { model.newChat() }
                        .buttonStyle(ShellButtonStyle(primary: true, size: 13))
                        .keyboardShortcut(.defaultAction)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            }
        }
    }

    /// A chat with no messages yet: the 88 point pose and what a chat can do.
    var empty: some View {
        VStack(spacing: 14) {
            Spacer()
            PoseImage(pose: .listening, height: 88)
            Text("Ask anything").font(.system(size: 26, weight: .semibold)).foregroundStyle(Brand.ink)
            Text("With Tools on, a chat can search and read the web, read your skills and use your MCP servers, asking before each new host or call. It can't read a project, edit files or run commands: start a session in a project for that.")
                .font(.system(size: Size.ui)).foregroundStyle(Brand.muted).multilineTextAlignment(.center).lineSpacing(2)
                .frame(maxWidth: 520)
            Spacer()
        }
        .padding(.horizontal, 24)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    func thread(_ chat: ChatConversation) -> some View {
        ScrollViewReader { proxy in
            ScrollView {
                LazyVStack(alignment: .leading, spacing: 18) {
                    ForEach(Array(chat.messages.enumerated()), id: \.offset) { _, message in
                        if message.role == "user" {
                            HStack {
                                Spacer(minLength: 60)
                                Text(ChatView.shown(message.content))
                                    .font(.system(size: Size.chat)).lineSpacing(3)
                                    .foregroundStyle(Brand.ink)
                                    .textSelection(.enabled)
                                    .padding(.horizontal, 14).padding(.vertical, 10)
                                    .background(Brand.bubble, in: RoundedRectangle(cornerRadius: 12))
                                    .frame(maxWidth: 520, alignment: .trailing)
                            }
                        } else if message.role == "assistant", let calls = message.toolCalls, !calls.isEmpty {
                            // A round of tools shows as compact steps: the host, query or tool, and how it ended.
                            VStack(alignment: .leading, spacing: 4) {
                                if !message.content.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                                    MarkdownText(text: message.content).font(.system(size: Size.chat)).lineSpacing(5)
                                }
                                ForEach(calls, id: \.id) { call in
                                    if let step = chat.steps?.first(where: { $0.id == call.id }) { ChatStepRow(step: step) }
                                }
                            }
                        } else if message.role == "assistant" {
                            VStack(alignment: .leading, spacing: 10) {
                                MarkdownText(text: Tables.prose(message.content)).font(.system(size: Size.chat)).lineSpacing(5)
                                // A table in the answer is laid out as a grid, with a chart of each numeric column.
                                ForEach(Array(Tables.find(in: message.content).enumerated()), id: \.offset) { _, table in
                                    TableCard(table: table)
                                }
                            }
                        }
                    }
                    if model.chatRunning {
                        VStack(alignment: .leading, spacing: 4) {
                            ForEach(Array(model.chatSteps.enumerated()), id: \.offset) { _, step in ChatStepRow(step: step) }
                        }
                        HStack(alignment: .top, spacing: 8) {
                            ProgressView().controlSize(.small)
                            if model.chatLive.isEmpty {
                                Text("Thinking").font(.system(size: Size.chat)).foregroundStyle(Brand.muted)
                            } else {
                                MarkdownText(text: model.chatLive).font(.system(size: Size.chat)).lineSpacing(5)
                            }
                        }
                    }
                    Color.clear.frame(height: 1).id("end")
                }
                .frame(maxWidth: Size.thread, alignment: .leading)
                .padding(.horizontal, 24).padding(.top, 28).padding(.bottom, 12)
                .frame(maxWidth: .infinity)
            }
            .onChange(of: chat.messages.count) { _, _ in proxy.scrollTo("end", anchor: .bottom) }
            .onChange(of: model.chatLive) { _, _ in proxy.scrollTo("end", anchor: .bottom) }
            .onChange(of: model.chatSteps.count) { _, _ in proxy.scrollTo("end", anchor: .bottom) }
            .onAppear { proxy.scrollTo("end", anchor: .bottom) }
        }
    }

    /// A message with attached files shows the file names, not their whole content.
    static func shown(_ content: String) -> String {
        var parts: [String] = []
        for piece in content.components(separatedBy: "\n\nAttached file ") {
            if parts.isEmpty, !piece.hasPrefix("Attached file ") { parts.append(piece); continue }
            let name = piece.replacingOccurrences(of: "Attached file ", with: "").prefix { $0 != ":" }
            parts.append("📎 " + name)
        }
        return parts.joined(separator: "\n")
    }

    var nothingToSend: Bool { model.chatDraft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty && model.chatAttachments.isEmpty }

    /// The same composer as a session's: the message field, then +, Build/Ask (a chat only asks), a gap and Send.
    var composer: some View {
        VStack(alignment: .leading, spacing: 8) {
            if model.modelChip.isLoading || (model.heldMessage.map(\.chat) ?? false) { HoldLine() }
            composerBox
        }
        .frame(maxWidth: Size.thread)
        .frame(maxWidth: .infinity)
        .padding(.horizontal, 24).padding(.top, 12).padding(.bottom, 18)
        // The message box takes the keyboard whenever a chat is shown. The short wait lets the pane finish appearing;
        // asking for focus in the same pass as the switch is ignored.
        .task(id: model.chatSelection) {
            try? await Task.sleep(nanoseconds: 200_000_000)
            focused = true
        }
    }

    var composerBox: some View {
        VStack(alignment: .leading, spacing: 0) {
            if !model.chatAttachments.isEmpty {
                HStack(spacing: 6) {
                    ForEach(model.chatAttachments, id: \.name) { file in
                        HStack(spacing: 4) {
                            Image(systemName: "paperclip")
                            Text(file.name).lineLimit(1)
                            Button { model.chatAttachments.removeAll { $0.name == file.name } } label: { Image(systemName: "xmark") }
                                .buttonStyle(.plain).accessibilityLabel("Remove \(file.name)")
                        }
                        .font(.system(size: 11)).foregroundStyle(Brand.muted)
                        .padding(.horizontal, 7).padding(.vertical, 3)
                        .background(Brand.selected, in: RoundedRectangle(cornerRadius: 5))
                    }
                }
                .padding(.horizontal, 14).padding(.top, 10)
            }
            TextEditor(text: $model.chatDraft)
                .font(.system(size: Size.chat))
                .focused($focused)
                .frame(height: 52)
                .scrollContentBackground(.hidden)
                .padding(.horizontal, 9).padding(.top, 10)
                .overlay(alignment: .topLeading) {
                    if model.chatDraft.isEmpty {
                        Text("Ask anything")
                            .font(.system(size: Size.chat)).foregroundStyle(Brand.muted.opacity(0.8))
                            .padding(.horizontal, 14).padding(.top, 10).allowsHitTesting(false)
                    }
                }
                .accessibilityLabel("Message")
            HStack(spacing: 6) {
                if let chat = model.chat { ChatPlusButton(chat: chat) }
                ChatModeSegment()
                Spacer(minLength: 6)
                if model.chatRunning {
                    SquareButton(icon: "stop.fill", help: "Stop (⌘.)") { model.stopChat() }
                } else {
                    SquareButton(icon: "arrow.up", help: "Send (⌘↩)", accent: true) { model.sendChat() }.disabled(nothingToSend)
                }
            }
            .padding(.horizontal, 8).padding(.top, 6).padding(.bottom, 8)
        }
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 14))
        .overlay(RoundedRectangle(cornerRadius: 14).stroke(Brand.seam, lineWidth: 1))
        .shadow(color: .black.opacity(0.04), radius: 1, y: 1)
    }
}

/// Build/Ask in a chat: Ask is on, and Build is off because a chat has no project.
struct ChatModeSegment: View {
    var body: some View {
        HStack(spacing: 0) {
            Text("Build")
                .font(.system(size: 12)).foregroundStyle(Brand.muted.opacity(0.6))
                .padding(.horizontal, 10).frame(maxHeight: .infinity)
            Text("Ask")
                .font(.system(size: 12, weight: .medium)).foregroundStyle(Brand.ink)
                .padding(.horizontal, 10).frame(maxHeight: .infinity)
                .background(Brand.surface, in: RoundedRectangle(cornerRadius: 5))
                .shadow(color: .black.opacity(0.06), radius: 0.5, y: 0.5)
        }
        .padding(2)
        .frame(height: Size.control)
        .background(Brand.selected, in: RoundedRectangle(cornerRadius: Size.radius))
        .help("A chat only asks. Start a session in a project to build.")
        .accessibilityElement(children: .ignore)
        .accessibilityLabel("Mode: Ask")
    }
}

/// `+` in a chat: attach files, this chat's options and its tools.
struct ChatPlusButton: View {
    @EnvironmentObject var model: AppModel
    let chat: ChatConversation
    @State private var open = false

    var body: some View {
        Button { open = true } label: {
            Image(systemName: "plus").font(.system(size: 14))
                .foregroundStyle(Brand.muted)
                .frame(width: Size.control, height: Size.control)
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help("Attach, options and tools")
        .accessibilityLabel("More for this message")
        .popover(isPresented: $open, arrowEdge: .bottom) {
            VStack(alignment: .leading, spacing: 10) {
                Button { open = false; model.attachToChat() } label: { Label("Attach files…", systemImage: "paperclip") }
                    .buttonStyle(ShellButtonStyle(size: 13))
                    .disabled(model.chatRunning || model.chatAttachments.count >= ChatAttachment.maxPerMessage)
                    .help("Attach text files, pictures, PDFs or Word documents to this message (up to 5)")
                HStack(spacing: 8) {
                    ChatOptionsButton(chat: chat).disabled(model.chatRunning)
                    ChatToolsMenu(chat: chat).disabled(model.chatRunning || !model.chatCanCallTools)
                }
                .buttonStyle(ShellButtonStyle(size: 13))
                if !model.chatCanCallTools {
                    Text("This model can't call tools.").font(.system(size: 12)).foregroundStyle(Brand.muted)
                }
            }
            .padding(12)
            .environmentObject(model)
        }
    }
}

/// A table from an answer: its cells in a grid, and its numeric columns as bars against the first column.
struct TableCard: View {
    let table: TableData

    struct Point: Identifiable {
        let id: Int
        let label: String
        let series: String
        let value: Double
    }

    var points: [Point] {
        var made: [Point] = []
        for series in table.series {
            for (index, value) in series.values.enumerated() { made.append(Point(id: made.count, label: table.labels[index], series: series.name, value: value)) }
        }
        return made
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            ScrollView(.horizontal) {
                Grid(alignment: .leading, horizontalSpacing: 16, verticalSpacing: 6) {
                    GridRow { ForEach(Array(table.headers.enumerated()), id: \.offset) { _, header in Text(header).font(.system(size: Size.ui, weight: .semibold)) } }
                    Divider()
                    ForEach(Array(table.rows.enumerated()), id: \.offset) { _, row in
                        GridRow { ForEach(Array(row.enumerated()), id: \.offset) { _, cell in Text(cell).font(.system(size: Size.ui)).textSelection(.enabled) } }
                    }
                }
            }
            // Each numeric column has its own chart, so columns on different scales can both be read.
            ForEach(Array(table.series.enumerated()), id: \.offset) { _, series in
                Text(series.name).font(.system(size: 11, weight: .semibold)).foregroundStyle(.secondary)
                Chart(points.filter { $0.series == series.name }) { point in
                    BarMark(x: .value(table.headers.first ?? "", point.label), y: .value(series.name, point.value))
                }
                .frame(height: 150)
                .accessibilityLabel("Chart of " + series.name)
            }
        }
        .padding(12)
        .background(RoundedRectangle(cornerRadius: 10).fill(Color.secondary.opacity(0.08)))
    }
}

/// One tool call in a chat, as a compact step: what it did, what it was about, and how it ended.
struct ChatStepRow: View {
    let step: ChatStep

    var symbol: String {
        switch step.tool {
        case "web_search": return "magnifyingglass"
        case "web_fetch": return "globe"
        case "read_skill": return "book"
        default: return "server.rack"
        }
    }

    var body: some View {
        HStack(spacing: 8) {
            Image(systemName: symbol).font(.system(size: 11)).foregroundStyle(Brand.muted).frame(width: 14)
            Text(Activity.label(step.tool)).font(.system(size: 12, weight: .medium)).foregroundStyle(Brand.ink.opacity(0.85))
            Text(step.subject).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.middle)
            Text(step.outcome).font(.system(size: 12))
                .foregroundStyle(step.state == .completed ? Brand.muted : step.state == .denied ? Brand.caution : Brand.critical)
                .lineLimit(1)
            Spacer(minLength: 0)
        }
        .frame(height: 24)
        .accessibilityElement(children: .combine)
    }
}

/// A question from a chat's tools: read a host, or call an MCP tool. Once, Always or No.
struct ChatApprovalCard: View {
    @EnvironmentObject var model: AppModel
    let pending: ChatPendingApproval

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Label(pending.request.title, systemImage: "hand.raised.fill").font(.system(size: Size.ui, weight: .semibold))
            if !pending.request.detail.isEmpty {
                ScrollView {
                    Text(pending.request.detail).font(.system(size: 11, design: .monospaced)).foregroundStyle(.secondary)
                        .textSelection(.enabled).frame(maxWidth: .infinity, alignment: .leading)
                }
                .frame(maxHeight: 120)
            }
            HStack {
                Button("Once") { model.answerChat(pending, .once) }.keyboardShortcut(.defaultAction)
                    .buttonStyle(ShellButtonStyle(primary: true, size: 13))
                Button(pending.request.tool == "network" ? "Always, in every chat" : "Always") { model.answerChat(pending, .always) }
                    .buttonStyle(ShellButtonStyle(size: 13))
                Spacer()
                Button("No", role: .cancel) { model.answerChat(pending, .no) }.keyboardShortcut(.cancelAction)
                    .buttonStyle(ShellButtonStyle(size: 13))
            }
        }
        .padding(14)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(Brand.caution.opacity(0.6), lineWidth: 1))
        .frame(maxWidth: Size.thread)
        .frame(maxWidth: .infinity)
        .padding(.horizontal, 24).padding(.top, 8)
    }
}

/// Which tools this chat may use: the web, skills and MCP servers. The choice is saved with the chat.
/// The chip reads `Tools <n>` and opens What Mason can use for this chat.
struct ChatToolsMenu: View {
    @EnvironmentObject var model: AppModel
    let chat: ChatConversation
    @State private var open = false

    var body: some View {
        let current = model.chat ?? chat
        let count = [current.switches.web, current.switches.skills, current.switches.mcp].filter { $0 }.count
        Button { open.toggle() } label: {
            HStack(spacing: 5) {
                Image(systemName: "wrench.and.screwdriver")
                Text("Tools")
                CountPill(count: count)
            }
        }
        .fixedSize()
        .accessibilityLabel("Tools, \(count) on")
        .help(model.chatCanCallTools ? "What this chat may use: the web, your skills and your MCP servers. Each new host and every MCP call asks first." : "This model can't call tools.")
        .popover(isPresented: $open, arrowEdge: .bottom) {
            VStack(alignment: .leading, spacing: 12) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(ToolRows.title).font(.system(size: 14, weight: .semibold))
                    Text("This chat · \(count) on").font(.system(size: 11)).foregroundStyle(.secondary)
                }
                VStack(alignment: .leading, spacing: 8) {
                    Toggle("Web search and pages", isOn: Binding(get: { current.switches.web }, set: { model.setChatTools("web", $0) }))
                    Toggle("Skills", isOn: Binding(get: { current.switches.skills }, set: { model.setChatTools("skills", $0) }))
                    Toggle("Connectors · MCP", isOn: Binding(get: { current.switches.mcp }, set: { model.setChatTools("mcp", $0) }))
                }
                .toggleStyle(.switch)
                .controlSize(.small)
                Button("Add tools…") {
                    open = false
                    model.showAddTools()
                }
                .buttonStyle(.borderedProminent)
            }
            .padding(16)
            .frame(width: 300, alignment: .leading)
        }
    }
}

/// This chat's reasoning level, answer length and pinned reference, in a popover.
struct ChatOptionsButton: View {
    @EnvironmentObject var model: AppModel
    let chat: ChatConversation
    @State private var shown = false
    @State private var reasoning = "default"
    @State private var limit = ""
    @State private var reference = ""

    var isSet: Bool { chat.reasoning != nil || chat.maxTokens != nil || chat.reference != nil }

    var body: some View {
        Button { load(); shown = true } label: { Label(isSet ? "Options •" : "Options", systemImage: "slider.horizontal.3") }
            .help("This chat's reasoning level, answer length and pinned reference")
            .popover(isPresented: $shown) {
                VStack(alignment: .leading, spacing: 10) {
                    Picker("Reasoning", selection: $reasoning) {
                        Text("Server's default").tag("default")
                        Text("Off").tag("off")
                        Text("Low").tag("low")
                        Text("Medium").tag("medium")
                        Text("High").tag("high")
                    }
                    TextField("Most tokens in one answer (left to the server)", text: $limit).textFieldStyle(.roundedBorder)
                    Toggle("Automatic conversation compaction", isOn: Binding(get: { chat.compactsAutomatically }, set: { model.setChatAutomaticCompaction($0) }))
                    Text("Reference: text the model is given with every message").font(.system(size: 11)).foregroundStyle(.secondary)
                    TextEditor(text: $reference).font(.system(size: Size.ui)).frame(height: 150)
                        .overlay(RoundedRectangle(cornerRadius: 6).stroke(Color.secondary.opacity(0.3)))
                        .accessibilityLabel("Reference")
                    HStack {
                        Spacer()
                        Button("Apply") {
                            let typed = limit.trimmingCharacters(in: .whitespaces)
                            guard typed.isEmpty || Int(typed) != nil else { model.notice = "An answer's limit is a number of tokens, or empty."; return }
                            model.configureChat(reasoning: reasoning, maxTokens: Int(typed) ?? 0, reference: reference)
                            shown = false
                        }
                        .keyboardShortcut(.defaultAction)
                    }
                }
                .padding(14)
                .frame(width: 380)
            }
    }

    func load() {
        reasoning = chat.reasoning ?? "default"
        limit = chat.maxTokens.map(String.init) ?? ""
        reference = chat.reference ?? ""
    }
}
