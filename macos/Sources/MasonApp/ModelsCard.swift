import SwiftUI
import MasonCore

// The card on the Models page, top to bottom: the model, its context window, how the graphics memory is shared, where
// it runs, and the buttons. Every word and number comes from MasonCore's ModelCard.

struct ModelCardView: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let item: LocalModel

    /// What the settings remembered for the model and its earlier starts depend on.
    func key(_ card: ModelCard) -> String {
        let cache = card.setup.cache
        let parts: [String] = [item.path, String(card.setup.cpu), cache.kv, String(cache.layers), String(card.running == nil),
                               model.runtimePath ?? "", String(model.memoryProfiles.count)]
        return parts.joined(separator: "|")
    }

    var body: some View {
        let card = model.card(item)
        VStack(alignment: .leading, spacing: 20) {
            CardHead(page: page, item: item, card: card)
            CardContext(card: card) { tokens in model.changeSetup(item) { $0.context = tokens } }
            CardMemoryBar(card: card, graphics: page.graphics)
            CardChoices(item: item, card: card)
            CardFoot(page: page, item: item, card: card)
        }
        .padding(.horizontal, 24).padding(.vertical, 20)
        .modelsCard(radius: 12)
        .task(id: key(card)) { await model.readCard(item) }
    }
}

// MARK: the model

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

    var name: some View {
        Button { page.imagesOnly = false; page.picking = true } label: {
            HStack(spacing: 10) {
                Text(card.name).font(Brand.display(24, weight: .bold)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.middle)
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
        .accessibilityLabel("Model: \(card.name). Choose another model")
        .popover(isPresented: $page.picking, arrowEdge: .bottom) { ModelsPicker(page: page).environmentObject(model) }
        .padding(.leading, -10)
    }

    var abilities: some View {
        let marks = AbilityMarks.of(model.fileDeclarations[item.path])
        return HStack(spacing: 16) {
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

// MARK: the context window

struct CardContext: View {
    let card: ModelCard
    let pick: (Int) -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 9) {
            HStack {
                Text("Context window").font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                Spacer()
                Text("More context uses more graphics memory").font(.system(size: 12)).foregroundStyle(Brand.muted)
            }
            HStack(spacing: 8) {
                ForEach(card.tiles) { tile in ContextTileView(tile: tile) { pick(tile.tokens) } }
            }
            .disabled(card.loading)
        }
    }
}

struct ContextTileView: View {
    let tile: ContextTile
    let pick: () -> Void

    var verdict: Color {
        switch tile.verdict {
        case .fits: return Brand.fitGood
        case .tight, .spills: return Brand.fitTight
        case .unknown: return Brand.muted
        }
    }
    var bar: Color {
        if tile.verdict == .spills { return Brand.fitTight }
        return tile.selected ? Brand.accent : Brand.muted.opacity(0.7)
    }

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 7)
        Button(action: pick) {
            VStack(alignment: .leading, spacing: 8) {
                HStack(alignment: .firstTextBaseline) {
                    Text(tile.label).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                    Spacer(minLength: 4)
                    Text(tile.need).font(.system(size: 12)).foregroundStyle(Brand.muted)
                }
                SegmentBar(fraction: tile.fill, color: bar)
                Text(tile.words).font(.system(size: 12)).foregroundStyle(verdict).lineLimit(1)
            }
            .padding(.horizontal, 12).padding(.vertical, 10)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(tile.selected ? Brand.accent.opacity(0.12) : Color.clear, in: shape)
            .overlay(shape.strokeBorder(tile.selected ? Brand.accent : Brand.seam))
            .contentShape(shape)
        }
        .buttonStyle(.plain)
        .accessibilityLabel("\(tile.label) context. \(tile.need). \(tile.words)")
        .accessibilityAddTraits(tile.selected ? .isSelected : [])
    }
}

// MARK: graphics memory

struct CardMemoryBar: View {
    let card: ModelCard
    let graphics: String

    /// A Mac's graphics use the computer's own memory, up to a share of it.
    var total: String {
        let share = "\(ModelsWords.gb(card.memory.ceiling)) of this Mac's \(ModelsWords.gb(card.memory.physical))"
        return graphics.isEmpty ? share : graphics + " · " + share
    }

    var spoken: String { card.bar.map { $0.label + ", " + ModelsWords.gb($0.bytes) }.joined(separator: "; ") }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text("Graphics memory").font(Brand.display(15, weight: .bold)).foregroundStyle(Brand.ink)
                Spacer()
                Text(total).font(.system(size: 12)).foregroundStyle(Brand.muted)
            }
            MemoryParts(parts: card.bar, total: card.barTotal)
                .accessibilityElement(children: .ignore)
                .accessibilityLabel("How the graphics memory is shared")
                .accessibilityValue(spoken)
            Text(card.sentence).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
        }
    }
}

/// The bar: other apps, the model, its context, then any other loaded model. A part too narrow for its name has none.
struct MemoryParts: View {
    let parts: [BarPart]
    let total: Int64

    func share(_ part: BarPart) -> CGFloat { total > 0 ? CGFloat(Double(part.bytes) / Double(total)) : 0 }

    var body: some View {
        GeometryReader { space in
            let width: CGFloat = space.size.width - 3 * CGFloat(max(0, parts.count - 1))
            HStack(spacing: 3) {
                ForEach(parts) { part in
                    MemoryPart(part: part, named: share(part) >= 0.1).frame(width: max(0, width * share(part)))
                }
                Spacer(minLength: 0)
            }
        }
        .frame(height: 36)
        .background(Brand.track)
        .clipShape(RoundedRectangle(cornerRadius: 8))
    }
}

struct MemoryPart: View {
    let part: BarPart
    let named: Bool

    var fill: Color {
        switch part.kind {
        case .others: return Brand.muted.opacity(0.55)
        case .model: return Brand.accent.opacity(part.live ? 1 : 0.32)
        case .context: return Brand.accent.opacity(part.live ? 0.55 : 0.2)
        case .loaded: return Brand.muted.opacity(0.35)
        }
    }

    var body: some View {
        ZStack {
            Rectangle().fill(fill)
            if named {
                Text(part.label).font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(part.kind == .model && part.live ? Brand.onAccent : Brand.ink)
                    .lineLimit(1).truncationMode(.middle).padding(.horizontal, 8)
            }
        }
        .help(part.label + " · " + ModelsWords.gb(part.bytes))
    }
}

// MARK: where it runs

struct CardChoices: View {
    @EnvironmentObject var model: AppModel
    let item: LocalModel
    let card: ModelCard

    var blocks: Int { card.profile.blocks }

    var places: [CardOption<RunOn>] {
        let splits = blocks > 1 && !item.transformers
        return RunOn.allCases.map { CardOption(value: $0, name: $0.name, hint: $0.hint, enabled: $0 != .split || splits) }
    }
    var memories: [CardOption<ContextMemory>] {
        ContextMemory.allCases.map { CardOption(value: $0, name: $0.name, hint: $0.hint, enabled: true) }
    }
    var fixed: String? { card.setup.cpu || item.transformers ? "Always at full quality here" : nil }

    var body: some View {
        HStack(alignment: .top, spacing: 20) {
            CardChoice(title: "Run on", options: places, chosen: card.setup.runOn) { place in
                model.changeSetup(item) { $0.run(on: place, blocks: blocks) }
            }
            CardChoice(title: "Context memory", options: memories, chosen: card.setup.contextMemory, fixed: fixed) { memory in
                model.changeSetup(item) { $0.keep(memory) }
            }
        }
        .disabled(card.loading)
    }
}

struct CardOption<Value: Hashable>: Identifiable {
    let value: Value
    let name: String
    let hint: String
    let enabled: Bool
    var id: Value { value }
}

/// A 32 point select with its hint below. `fixed` says why there is nothing to choose.
struct CardChoice<Value: Hashable>: View {
    let title: String
    let options: [CardOption<Value>]
    let chosen: Value
    var fixed: String? = nil
    let pick: (Value) -> Void
    @State private var open = false

    var now: CardOption<Value>? { options.first { $0.value == chosen } }

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(title).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
            Button { open = true } label: { select(now?.name ?? "") }
                .buttonStyle(.plain)
                .disabled(fixed != nil)
                .opacity(fixed == nil ? 1 : 0.55)
                .accessibilityLabel(title + ": " + (now?.name ?? ""))
                .popover(isPresented: $open, arrowEdge: .bottom) { menu }
            Text(fixed ?? now?.hint ?? "").font(.system(size: 12)).foregroundStyle(Brand.muted)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    func select(_ name: String) -> some View {
        let shape = RoundedRectangle(cornerRadius: Size.radius)
        return HStack {
            Text(name).font(.system(size: Size.ui)).foregroundStyle(Brand.ink)
            Spacer()
            Image(systemName: "chevron.down").font(.system(size: 10, weight: .semibold)).foregroundStyle(Brand.muted)
        }
        .padding(.horizontal, 11).frame(height: 32)
        .background(Brand.selected, in: shape)
        .overlay(shape.strokeBorder(Brand.seam))
        .contentShape(shape)
    }

    var menu: some View {
        VStack(alignment: .leading, spacing: 2) {
            ForEach(options) { option in
                ChoiceRow(name: option.name, hint: option.hint, selected: option.value == chosen) { open = false; pick(option.value) }
                    .disabled(!option.enabled)
                    .opacity(option.enabled ? 1 : 0.45)
            }
        }
        .padding(5)
        .frame(width: 300, alignment: .leading)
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

struct CardFoot: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let item: LocalModel
    let card: ModelCard

    static let style = ShellButtonStyle(height: 30, size: 13, padding: 14)

    var testing: RunningTest? { page.testing?.path == item.path ? page.testing : nil }

    var body: some View {
        HStack(spacing: 8) {
            Text(note).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.middle)
            Spacer(minLength: 8)
            if let testing {
                Text(testing.step).font(.system(size: 12)).foregroundStyle(Brand.accent).lineLimit(1)
                Button("Cancel") { model.cancelCodingTest() }.buttonStyle(CardFoot.style)
            } else if card.loading {
                Text(loading).font(.system(size: Size.ui)).foregroundStyle(Brand.accent)
                Button("Cancel") { model.cancelModelWork() }.buttonStyle(CardFoot.style)
            } else {
                ForEach(card.buttons, id: \.title) { button in action(button) }
            }
        }
    }

    func action(_ button: CardButton) -> some View {
        Button(button.action == .testSpeed && page.measuring ? "Testing…" : button.title) { model.press(button.action, item) }
            .buttonStyle(ShellButtonStyle(primary: button.primary, height: 30, size: 13, padding: 14))
            .disabled(blocked(button.action))
    }

    /// What Mason remembers, or the speed just measured.
    var note: String {
        guard case .inUse = card.state, let speed = page.speed else { return card.remembers }
        var words: [String] = []
        if let rate = speed.tokensPerSecond { words.append(ModelsWords.speed(rate)) }
        if let first = speed.firstToken { words.append("first word in \(ModelsWords.seconds(first)) s") }
        return words.isEmpty ? "Answered in \(ModelsWords.seconds(speed.answered)) s" : words.joined(separator: " · ")
    }

    var loading: String { model.loadPercent.map { "Loading… \($0)%" } ?? "Loading…" }

    func blocked(_ action: CardAction) -> Bool {
        if model.modelBusy != nil || page.testing != nil { return true }
        switch action {
        case .testSpeed: return page.measuring || model.runWorking
        case .load, .loadAlongside, .switchTo: return !model.pickState(item).isSelectable
        case .use, .reload, .unload: return false
        }
    }
}
