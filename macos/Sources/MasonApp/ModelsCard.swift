import SwiftUI
import MasonCore

// The card on the Models page, top to bottom: the model, the size in view with the buttons beside it, one slim memory
// bar, the other sizes, the fit question when the size is too big, and what Mason remembers. Every word, size and
// number comes from MasonCore's ModelCard (docs/design/models-page.md).

struct ModelCardView: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let item: LocalModel

    /// What the settings remembered for the model and its earlier starts depend on.
    func key(_ card: ModelCard) -> String {
        let cache = card.setup.cache
        let parts: [String] = [item.path, String(card.setup.cpu), cache.kv, String(cache.layers), String(card.running == nil),
                               model.runtimePath ?? "", String(model.memoryProfiles.count), String(model.runWorking)]
        return parts.joined(separator: "|")
    }

    var body: some View {
        let card = model.card(item)
        let sizes = card.sizeView
        VStack(alignment: .leading, spacing: 20) {
            CardHead(page: page, item: item, card: card)
            if let off = model.loaded.file(item.path)?.readerNote { ReaderNotice(note: off) }
            HStack(alignment: .bottom, spacing: 28) {
                CardSizeInView(sizes: sizes)
                CardButtons(page: page, item: item, card: card)
            }
            CardMemoryBar(card: card)
            CardOtherSizes(card: card, sizes: sizes, pick: { tokens in model.changeSetup(item) { $0 = card.choosing(tokens) } },
                           custom: { text in model.useCustomSize(item, card: card, text) })
            if let question = sizes.question {
                CardFitQuestion(question: question) { kv in model.changeSetup(item) { $0 = card.answering(kv) } }
                    .disabled(card.loading)
            }
            CardFoot(page: page, card: card)
        }
        .padding(.horizontal, 24).padding(.vertical, 20)
        .modelsCard(radius: 12)
        .task(id: key(card)) { await model.readCard(item); await model.measureNeeds(item) }
    }
}

/// A model on Hugging Face on the same card, before anything is downloaded: what its file says, and Get. While the
/// file is read, and when it can't be, there is only the name, Get and why.
struct HubCardView: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let pick: HubPick

    var note: String { page.hubFailed.contains(pick.key) ? HubCardWords.failed : HubCardWords.reading }

    var body: some View {
        VStack(alignment: .leading, spacing: 20) {
            HubCardHead(page: page, pick: pick)
            if let card = model.hubCard(pick) {
                HubCardFacts(page: page, pick: pick, card: card)
            } else {
                HStack(spacing: 28) {
                    Text(note).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                        .frame(maxWidth: .infinity, alignment: .leading)
                    HubGetButton(page: page, row: pick.row, large: true)
                }
            }
        }
        .padding(.horizontal, 24).padding(.vertical, 20)
        .modelsCard(radius: 12)
        .task(id: pick.key + "|" + String(page.hubAttempt)) { await model.readHub(pick) }
    }
}

struct HubCardHead: View {
    @ObservedObject var page: ModelsPage
    let pick: HubPick

    var facts: String {
        let size = ModelsWords.gb(pick.build.bytes)
        return pick.build.variant.isEmpty ? size : pick.build.variant + " · " + size
    }

    var body: some View {
        HStack(alignment: .center, spacing: 14) {
            VStack(alignment: .leading, spacing: 5) {
                Text(HubCardWords.place(pick.repository.id)).font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.muted).lineLimit(1)
                CardName(page: page, name: pick.row.name)
                Text(facts).font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.muted)
                if let file = page.hubFiles[pick.key] {
                    CardAbilities(page: page, marks: AbilityMarks.of(file.declared)).padding(.top, 2)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            PoseImage(pose: .chooseModel, height: 93)
        }
    }
}

/// The size in view, the bar, the other sizes and the fit question, as for a model on this Mac.
struct HubCardFacts: View {
    @ObservedObject var page: ModelsPage
    let pick: HubPick
    let card: ModelCard

    var body: some View {
        let sizes = card.sizeView
        HStack(alignment: .bottom, spacing: 28) {
            CardSizeInView(sizes: sizes)
            HubGetButton(page: page, row: pick.row, large: true)
        }
        CardMemoryBar(card: card)
        CardOtherSizes(card: card, sizes: sizes, pick: { tokens in page.change(pick.key, to: card.choosing(tokens)) },
                       custom: { text in useCustom(text) })
        if let question = sizes.question {
            CardFitQuestion(question: question) { kv in page.change(pick.key, to: card.answering(kv)) }
        }
        CardFoot(page: page, card: card)
    }

    func useCustom(_ text: String) -> String? {
        let asked = card.custom(text)
        guard let setup = asked.setup else { return asked.problem ?? ContextSizes.howToType }
        page.change(pick.key, to: setup)
        return nil
    }
}

// MARK: the model

/// A model that runs without its picture reader, and the newer llama.cpp that may read it.
struct ReaderNotice: View {
    @EnvironmentObject var model: AppModel
    let note: String

    var body: some View {
        let newer = model.runtimeStatus.available
        PanelNotice(title: note, warn: true) {
            if let newer { Text(ReaderWords.out(newer)) }
        } action: {
            if newer != nil {
                AccentButton(title: RuntimeCheck.updateButton) { model.installRuntime() }.disabled(model.modelBusy != nil)
            } else if let path = model.runtimePath, !LlamaRuntime.isManaged(path) {
                Button(RuntimeGate.releasePage) { NSWorkspace.shared.open(LlamaRuntime.releasesPage) }.buttonStyle(LinkButtonStyle())
            }
        }
    }
}

/// The state, the name that opens the list, what the model can do, and the bear.
struct CardHead: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let item: LocalModel
    let card: ModelCard

    var tone: Color {
        switch card.state {
        case .inUse: return Brand.success
        case .loading: return Brand.accent
        case .notLoaded, .loaded: return Brand.muted
        }
    }

    var facts: String {
        (item.quantization.isEmpty ? item.format : item.quantization) + " · " + ModelsWords.gb(item.bytes)
    }

    var body: some View {
        HStack(alignment: .center, spacing: 14) {
            VStack(alignment: .leading, spacing: 5) {
                Text(card.stateLine).font(.system(size: 12, weight: .semibold)).foregroundStyle(tone).lineLimit(1)
                name
                Text(facts).font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.muted)
                abilities.padding(.top, 2)
                if let warning = item.precision?.warning {
                    Text(warning).font(.system(size: 12)).foregroundStyle(Brand.caution).fixedSize(horizontal: false, vertical: true)
                }
                runtimeNeed
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            bear
        }
    }

    var name: some View { CardName(page: page, name: card.name) }

    var abilities: some View { CardAbilities(page: page, marks: AbilityMarks.of(declared)) }

    /// What the file declares, without images while the model runs without its reader.
    var declared: DeclaredAbilities? {
        var said = model.fileDeclarations[item.path]
        if model.loaded.file(item.path)?.readerNote != nil { said?.vision = false; said?.companion = nil }
        return said
    }

    /// A model this llama.cpp can't load yet, and the way forward.
    @ViewBuilder var runtimeNeed: some View {
        let state = model.pickState(item)
        if let text = state.text {
            HStack(spacing: 10) {
                Text(text).font(.system(size: 12)).foregroundStyle(Brand.caution).fixedSize(horizontal: false, vertical: true)
                if case .needsRuntime = state {
                    QuietButton(title: RuntimeGate.updateAndLoad) { model.updateRuntimeAndLoad(item) }.disabled(model.modelBusy != nil)
                } else {
                    Button(RuntimeGate.releasePage) { NSWorkspace.shared.open(LlamaRuntime.releasesPage) }.buttonStyle(LinkButtonStyle())
                }
            }
            .padding(.top, 4)
        }
    }

    @ViewBuilder var bear: some View {
        switch card.state {
        case .loading: PoseImage(pose: .loadingModel, height: 82)
        case .inUse: PoseImage(pose: .running, height: 82)
        case .notLoaded, .loaded: PoseImage(pose: .chooseModel, height: 93)
        }
    }
}

/// The name of the model on the card, which opens the list.
struct CardName: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let name: String

    var body: some View {
        Button { page.imagesOnly = false; page.picking = true } label: {
            HStack(spacing: 10) {
                Text(name).font(Brand.display(24, weight: .bold)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.middle)
                Image(systemName: "chevron.down").font(.system(size: 13, weight: .semibold)).foregroundStyle(Brand.muted)
            }
            .padding(.horizontal, 10).padding(.vertical, 2)
            .background(Brand.selected, in: RoundedRectangle(cornerRadius: 8))
            .overlay(RoundedRectangle(cornerRadius: 8).strokeBorder(Brand.seam))
            .contentShape(RoundedRectangle(cornerRadius: 8))
        }
        .buttonStyle(.plain)
        .disabled(page.testing != nil)
        .help("Choose another model")
        .accessibilityLabel("Model: \(name). Choose another model")
        .popover(isPresented: $page.picking, arrowEdge: .bottom) { ModelsPicker(page: page).environmentObject(model) }
        .padding(.leading, -10)
    }
}

/// What the model can do: a tick or a cross for each.
struct CardAbilities: View {
    @ObservedObject var page: ModelsPage
    let marks: [AbilityMark]

    var body: some View {
        HStack(spacing: 16) {
            ForEach(marks, id: \.text) { mark in
                HStack(spacing: 6) {
                    Image(systemName: mark.has ? "checkmark" : "xmark").font(.system(size: 10, weight: .semibold))
                        .foregroundStyle(mark.has ? Brand.success : Brand.caution)
                    Text(mark.text).font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                    if mark.findsOthers {
                        Button(AbilityMarks.showOthers) { page.showImageModels() }.buttonStyle(LinkButtonStyle(size: Size.ui))
                    }
                }
                .fixedSize()
            }
        }
    }
}

// MARK: the size in view

/// The size the model loads with: a small label, the size as a headline, and three lines (coding, placement, memory).
/// A size that is too big for this Mac has a red label, what it needs as the headline, and two lines.
struct CardSizeInView: View {
    let sizes: CardSizes

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(sizes.label).font(.system(size: 12, weight: .semibold)).foregroundStyle(sizes.tooBig ? Brand.fitOver : Brand.accent)
            Text(sizes.headline).font(Brand.display(40, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1).minimumScaleFactor(0.6)
            VStack(alignment: .leading, spacing: 6) {
                ForEach(sizes.lines, id: \.text) { line in CardLineView(line: line) }
            }
            .padding(.top, 4)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .accessibilityElement(children: .combine)
    }
}

/// One line under the headline: a tick when it is good, a caution mark when it is not.
struct CardLineView: View {
    let line: CardLine

    var symbol: String {
        switch line.tone {
        case .good: return "checkmark"
        case .caution, .bad: return "exclamationmark.triangle"
        case .plain: return "minus"
        }
    }
    var color: Color {
        switch line.tone {
        case .good: return Brand.fitGood
        case .caution: return Brand.fitTight
        case .plain: return Brand.muted
        case .bad: return Brand.fitOver
        }
    }

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 10) {
            Image(systemName: symbol).font(.system(size: 11, weight: .semibold)).foregroundStyle(color).frame(width: 14)
            Text(line.text).font(.system(size: Size.ui)).foregroundStyle(Brand.ink).fixedSize(horizontal: false, vertical: true)
        }
    }
}

// MARK: memory

/// One slim bar, with a sentence under it only when there is something to say.
struct CardMemoryBar: View {
    let card: ModelCard

    var spoken: String { card.bar.map { $0.label + ", " + ModelsWords.gb($0.bytes) }.joined(separator: "; ") }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            MemoryParts(parts: card.bar, total: card.barTotal)
                .accessibilityElement(children: .ignore)
                .accessibilityLabel("How this Mac's memory is shared")
                .accessibilityValue(spoken)
            if let note = card.barNote {
                Text(note).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
            }
        }
    }
}

/// The bar: other apps, the model, its context, then any other loaded model. Each part says what it is on hover.
struct MemoryParts: View {
    let parts: [BarPart]
    let total: Int64

    func share(_ part: BarPart) -> CGFloat { total > 0 ? CGFloat(Double(part.bytes) / Double(total)) : 0 }

    var body: some View {
        GeometryReader { space in
            let width: CGFloat = space.size.width - 2 * CGFloat(max(0, parts.count - 1))
            HStack(spacing: 2) {
                ForEach(parts) { part in
                    MemoryPart(part: part).frame(width: max(0, width * share(part)))
                }
                Spacer(minLength: 0)
            }
        }
        .frame(height: 10)
        .background(Brand.track)
        .clipShape(RoundedRectangle(cornerRadius: 5))
    }
}

struct MemoryPart: View {
    let part: BarPart

    var fill: Color {
        switch part.kind {
        // The model in the accent, its context in a clearly dimmer accent, other apps grey: easy to tell apart in
        // dark and light.
        case .others: return Brand.muted.opacity(0.6)
        case .model: return Brand.accent
        case .context: return Brand.accent.opacity(0.4)
        case .loaded: return Brand.muted.opacity(0.3)
        }
    }

    var body: some View {
        Rectangle().fill(fill).help(part.label + " · " + ModelsWords.gb(part.bytes))
    }
}

// MARK: other sizes

/// Four chips, and under them the list of every size and the box for a custom one.
struct CardOtherSizes: View {
    let card: ModelCard
    let sizes: CardSizes
    /// A size was picked.
    let pick: (Int) -> Void
    /// A custom size was typed: nil when it was taken, else why not.
    let custom: (String) -> String?
    @State private var showsAll = false
    @State private var showsCustom = false
    @State private var typed = ""
    @State private var problem: String? = nil

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text(ModelCard.otherSizes).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                Spacer()
                Text(sizes.floorNote).font(.system(size: 12)).foregroundStyle(Brand.muted)
            }
            HStack(alignment: .top, spacing: 10) {
                ForEach(sizes.chips) { chip in SizeChipView(chip: chip) { pick(chip.tokens) } }
            }
            .fixedSize(horizontal: false, vertical: true)
            if sizes.hasMore {
                HStack(spacing: 20) {
                    Button(sizes.allTitle) { showsAll = true }
                        .buttonStyle(LinkButtonStyle())
                        .popover(isPresented: $showsAll, arrowEdge: .bottom) { allSizes }
                    Button(ModelCard.customSize) { typed = ""; problem = nil; showsCustom = true }
                        .buttonStyle(LinkButtonStyle())
                        .popover(isPresented: $showsCustom, arrowEdge: .bottom) { customSize }
                }
                .padding(.top, 2)
            }
        }
        .disabled(card.loading)
    }

    /// Every size with its memory and the same line the chips have.
    var allSizes: some View {
        VStack(alignment: .leading, spacing: 2) {
            ForEach(sizes.all) { size in
                SizeRowView(size: size) { showsAll = false; pick(size.tokens) }
            }
        }
        .padding(5)
        .frame(width: 340, alignment: .leading)
    }

    var customSize: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(ModelCard.customSize).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
            HStack(spacing: 8) {
                TextField("48k, 200000 or 1m", text: $typed)
                    .textFieldStyle(.roundedBorder)
                    .frame(width: 170)
                    .onSubmit { useCustom() }
                    .accessibilityLabel(ModelCard.customSize)
                Button("Use size") { useCustom() }
                    .buttonStyle(ShellButtonStyle(primary: true))
                    .disabled(typed.trimmingCharacters(in: .whitespaces).isEmpty)
            }
            if let problem {
                Text(problem).font(.system(size: 12)).foregroundStyle(Brand.caution).fixedSize(horizontal: false, vertical: true)
            }
        }
        .padding(12)
        .frame(width: 290, alignment: .leading)
    }

    func useCustom() {
        problem = custom(typed)
        if problem == nil { showsCustom = false }
    }
}

func sizeTone(_ tone: CardTone) -> Color {
    switch tone {
    case .good: return Brand.fitGood
    case .caution: return Brand.fitTight
    case .plain: return Brand.muted
    case .bad: return Brand.fitOver
    }
}

/// One chip: a size and one line about it.
struct SizeChipView: View {
    let chip: SizeChoice
    let pick: () -> Void

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 8)
        Button(action: pick) {
            VStack(alignment: .leading, spacing: 2) {
                Text(chip.label).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                Text(chip.line).font(.system(size: 12)).foregroundStyle(sizeTone(chip.tone)).lineLimit(2).multilineTextAlignment(.leading).fixedSize(horizontal: false, vertical: true)
            }
            .padding(.horizontal, 12).padding(.vertical, 9)
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            .background(chip.selected ? Brand.accent.opacity(0.12) : Color.clear, in: shape)
            .overlay(shape.strokeBorder(chip.selected ? Brand.accent : Brand.seam))
            .contentShape(shape)
        }
        .buttonStyle(.plain)
        .accessibilityLabel("\(chip.label) context. \(chip.line)")
        .accessibilityAddTraits(chip.selected ? .isSelected : [])
    }
}

/// One row of "All sizes": the size, what it needs, its line, and a tick on the one in view.
struct SizeRowView: View {
    let size: SizeChoice
    let pick: () -> Void

    var body: some View {
        Button(action: pick) {
            HStack(spacing: 10) {
                Text(size.label).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).frame(width: 52, alignment: .leading)
                Text(size.memory).font(.system(size: 12)).foregroundStyle(Brand.muted).frame(width: 64, alignment: .trailing)
                Text(size.line).font(.system(size: 12)).foregroundStyle(sizeTone(size.tone)).fixedSize(horizontal: false, vertical: true)
                Spacer(minLength: 8)
                if size.selected { Image(systemName: "checkmark").font(.system(size: 11, weight: .semibold)).foregroundStyle(Brand.accent) }
            }
            .padding(.horizontal, 10).padding(.vertical, 6)
            .background(size.selected ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: 7))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel("\(size.label) context. \(size.memory). \(size.line)")
        .accessibilityAddTraits(size.selected ? .isSelected : [])
    }
}

// MARK: how should it fit?

/// Shown only when the chosen size is too big and packing the conversation makes it fit: pack it, or load it at full
/// accuracy anyway. One of the two is always chosen.
struct CardFitQuestion: View {
    let question: FitQuestion
    let answer: (String) -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(question.title).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).fixedSize(horizontal: false, vertical: true)
            ForEach(question.options) { option in
                FitOptionRow(option: option) { answer(option.kv) }
            }
        }
    }
}

struct FitOptionRow: View {
    let option: FitQuestion.Option
    let pick: () -> Void

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 10)
        Button(action: pick) {
            HStack(alignment: .top, spacing: 12) {
                Image(systemName: option.selected ? "checkmark.circle.fill" : "circle").font(.system(size: 14))
                    .foregroundStyle(option.selected ? Brand.accent : Brand.muted).padding(.top, 1)
                VStack(alignment: .leading, spacing: 2) {
                    Text(option.title).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                    Text(option.detail).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                }
                Spacer(minLength: 0)
            }
            .padding(.horizontal, 14).padding(.vertical, 12)
            .background(option.selected ? Brand.accent.opacity(0.12) : Color.clear, in: shape)
            .overlay(shape.strokeBorder(option.selected ? Brand.accent : Brand.seam))
            .contentShape(shape)
        }
        .buttonStyle(.plain)
        .accessibilityLabel(option.title + ". " + option.detail)
        .accessibilityAddTraits(option.selected ? .isSelected : [])
    }
}

/// One choice in a small menu: its name, what it does, and a tick on the one in use.
struct ChoiceRow: View {
    let name: String
    let hint: String
    let selected: Bool
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            HStack(spacing: 10) {
                VStack(alignment: .leading, spacing: 1) {
                    Text(name).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                    Text(hint).font(.system(size: 12)).foregroundStyle(Brand.muted)
                }
                Spacer(minLength: 8)
                if selected { Image(systemName: "checkmark").font(.system(size: 11, weight: .semibold)).foregroundStyle(Brand.accent) }
            }
            .padding(.horizontal, 10).padding(.vertical, 7)
            .background(selected ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: 7))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel(name + ". " + hint)
        .accessibilityAddTraits(selected ? .isSelected : [])
    }
}

// MARK: the buttons

/// The buttons beside the size in view, the main one first. While the model loads or is tested, what is happening and Cancel.
struct CardButtons: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let item: LocalModel
    let card: ModelCard

    static let style = ShellButtonStyle(height: 30, size: 13, padding: 14)

    var testing: RunningTest? { page.testing?.path == item.path ? page.testing : nil }
    var ordered: [CardButton] { card.buttons.filter(\.primary) + card.buttons.filter { !$0.primary } }
    var loading: String { model.loadPercent.map { "Loading… \($0)%" } ?? "Loading…" }

    var body: some View {
        VStack(alignment: .trailing, spacing: 8) {
            if let testing {
                Text(testing.step).font(.system(size: 12)).foregroundStyle(Brand.accent).lineLimit(2).multilineTextAlignment(.trailing)
                Button("Cancel") { model.cancelCodingTest() }.buttonStyle(CardButtons.style)
            } else if card.loading {
                Text(loading).font(.system(size: Size.ui)).foregroundStyle(Brand.accent)
                Button("Cancel") { model.cancelModelWork() }.buttonStyle(CardButtons.style)
            } else {
                ForEach(ordered, id: \.title) { button in action(button) }
            }
        }
        .frame(maxWidth: 220, alignment: .trailing)
    }

    func action(_ button: CardButton) -> some View {
        Button(button.action == .testSpeed && page.measuring ? "Testing…" : button.title) { model.press(button.action, item) }
            .buttonStyle(ShellButtonStyle(primary: button.primary, height: 30, size: 13, padding: 14))
            .disabled(blocked(button.action))
    }

    func blocked(_ action: CardAction) -> Bool {
        if model.modelBusy != nil || page.testing != nil { return true }
        switch action {
        case .testSpeed: return page.measuring || model.runWorking
        case .load, .loadAlongside, .switchTo: return !model.pickState(item).isSelectable
        case .use, .reload, .unload: return false
        }
    }
}

/// The last line of the card: what Mason remembers, or the speed just measured.
struct CardFoot: View {
    @ObservedObject var page: ModelsPage
    let card: ModelCard

    var note: String {
        guard case .inUse = card.state, let speed = page.speed else { return card.remembers }
        var words: [String] = []
        if let rate = speed.tokensPerSecond { words.append(ModelsWords.speed(rate)) }
        if let first = speed.firstToken { words.append("first word in \(ModelsWords.seconds(first)) s") }
        return words.isEmpty ? "Answered in \(ModelsWords.seconds(speed.answered)) s" : words.joined(separator: " · ")
    }

    var body: some View {
        Text(note).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.middle)
            .frame(maxWidth: .infinity, alignment: .leading)
    }
}
