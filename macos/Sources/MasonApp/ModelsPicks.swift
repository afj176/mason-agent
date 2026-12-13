import SwiftUI
import MasonCore

/// M2 · Picks for this PC: this Mac, three picks sized to it, how your models do on Mason's coding test, and the
/// code-search model.
struct ModelsPicks: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @State private var adapter = ""

    var picks: [ModelPick] { model.picks }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 24) {
                thisMac
                pickRow
                Text(ModelsWords.picksFootnote).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                if model.libraryRows.contains(where: { $0.job.writesCode || $0.job == .pages }) { testTable }
                searchCard
            }
            .padding(.horizontal, 32).padding(.vertical, 24)
        }
        .onAppear { model.loadPicks() }
        .task { adapter = await Task.detached { Gpu.read().adapters.first?.name ?? "" }.value }
    }

    // MARK: this Mac

    var thisMac: some View {
        let total = Double(max(1, model.graphicsBytes))
        let loaded = model.loadedFile
        let balanced = picks.first { $0.kind == .balanced }
        return VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                CapsLabel(text: "THIS PC")
                Text(adapter.isEmpty ? "This Mac" : adapter).font(.system(size: 13, weight: .semibold))
                Text("\(ModelsWords.gb(model.memoryBytes)) unified memory · \(LlamaRuntime.backend)").font(.system(size: 12)).foregroundStyle(Brand.muted)
                Spacer()
            }
            Text("Graphics memory models can use about \(ModelsWords.gb(model.graphicsBytes))").font(.system(size: 12)).foregroundStyle(Brand.muted)
            ZStack(alignment: .leading) {
                SegmentBar(parts: [(Double(loaded?.bytes ?? 0) / total, Brand.muted.opacity(0.6))], height: 10)
                if let balanced {
                    GeometryReader { geometry in
                        Rectangle().fill(Brand.accent).frame(width: 2, height: 16)
                            .offset(x: geometry.size.width * min(1, Double(balanced.build.bytes) / total) - 1, y: -3)
                    }
                    .frame(height: 10)
                }
            }
            HStack(spacing: 16) {
                if let loaded { legend(Brand.muted.opacity(0.6), "In use now: \(loaded.name) · \(ModelsWords.gb(loaded.bytes))") }
                if let balanced { legend(Brand.accent, "Balanced pick · about \(ModelsWords.gb(balanced.build.bytes))") }
            }
        }
        .padding(18)
        .modelsCard(radius: 12)
    }

    func legend(_ color: Color, _ text: String) -> some View {
        HStack(spacing: 6) {
            RoundedRectangle(cornerRadius: 2).fill(color).frame(width: 10, height: 10)
            Text(text).font(.system(size: 12)).foregroundStyle(Brand.muted)
        }
    }

    // MARK: the three picks

    @ViewBuilder var pickRow: some View {
        if let busy = page.picksBusy {
            HStack(spacing: 8) { ProgressView().controlSize(.small); Text(busy).font(.system(size: 12)).foregroundStyle(Brand.muted) }
        } else if picks.isEmpty {
            HStack(spacing: 10) {
                Text(page.picksRead ? ModelPicks.emptyMessage(page.candidates) : "Mason's picks are read from Hugging Face.")
                    .font(.system(size: 13)).foregroundStyle(Brand.muted)
                QuietButton(title: "Discover models") { page.tab = .discover }
                QuietButton(title: ModelsWords.lookAgain) { model.loadPicks(force: true) }
            }
        } else {
            HStack(alignment: .top, spacing: 14) {
                ForEach(picks, id: \.repository) { pick in pickCard(pick) }
            }
        }
    }

    func pickCard(_ pick: ModelPick) -> some View {
        let balanced = pick.kind == .balanced
        let local = model.localFile(for: pick.build)
        let family = ModelPicks.familyLine(pick: pick, inUse: model.loadedFile?.name ?? (model.endpointName.isEmpty ? nil : model.endpointName),
                                           record: model.loadedFile.flatMap { ModelRecords.record(ModelRecords.key(file: $0.path), home: model.dataHome) })
        let fill = Double(PickSizing.needed(weights: pick.build.bytes, context: 16384)) / Double(max(1, model.graphicsBytes))
        return VStack(alignment: .leading, spacing: 10) {
            CapsLabel(text: pick.kind.rawValue, color: balanced ? Brand.accent : Brand.muted)
            Text(pick.purpose).font(.system(size: 12)).foregroundStyle(Brand.muted)
            Text(pick.name).font(.system(size: 17, weight: .semibold)).lineLimit(2)
            Text(pick.detail).font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.muted)
            SegmentBar(parts: [(fill, pick.fit.green ? Brand.fitGood : Brand.fitTight)], height: 6)
            Text(PickSizing.sentence(pick.fit)).font(.system(size: 12)).foregroundStyle(pick.fit.green ? Brand.fitGood : Brand.fitTight)
            VStack(alignment: .leading, spacing: 4) {
                Text("✓ " + pick.declares).font(.system(size: 12))
                Text(pick.pictureReader).font(.system(size: 12)).foregroundStyle(pick.projector == nil ? Brand.muted : Brand.ink)
                if let family { Text(family).font(.system(size: 12)) }
            }
            Spacer(minLength: 0)
            Group {
                if balanced {
                    AccentButton(title: local == nil ? "Review download" : "Set up model") { model.takePick(pick) }
                } else {
                    QuietButton(title: local == nil ? "Review download" : "Set up model") { model.takePick(pick) }
                }
            }
            .disabled(local == nil ? model.download != nil : model.modelBusy != nil)
        }
        .padding(18)
        .frame(maxWidth: .infinity, minHeight: 300, alignment: .topLeading)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(balanced ? Brand.accent : Brand.seam, lineWidth: balanced ? 2 : 1))
    }

    // MARK: the coding test

    var testTable: some View {
        let records = ModelRecords.load(home: model.dataHome).models
        let rows = model.libraryRows.filter { $0.job != .search && $0.job != .notForMason }
        let measured = rows.compactMap { row in records[ModelRecords.key(file: row.model.path)]?.jobs.test.map { (bytes: row.model.bytes, seconds: $0.seconds) } }
        return VStack(alignment: .leading, spacing: 10) {
            ModelsSectionTitle(title: ModelsWords.testTitle, note: ModelsWords.testNote)
            VStack(spacing: 0) {
                HStack(spacing: 12) {
                    CapsLabel(text: "MODEL").frame(maxWidth: .infinity, alignment: .leading)
                    CapsLabel(text: "FINISHED").frame(width: 120, alignment: .leading)
                    CapsLabel(text: "TOOL CALLS").frame(width: 170, alignment: .leading)
                    CapsLabel(text: "TESTS").frame(width: 90, alignment: .leading)
                    CapsLabel(text: "SPEED").frame(width: 80, alignment: .leading)
                    Color.clear.frame(width: 120, height: 1)
                }
                .padding(.horizontal, 16).frame(height: 34)
                ForEach(rows, id: \.model.path) { row in
                    Rectangle().fill(Brand.seam).frame(height: 1)
                    testRow(row.model, job: row.job, test: records[ModelRecords.key(file: row.model.path)]?.jobs.test, measured: measured)
                }
            }
            .modelsCard(radius: 12)
        }
    }

    func testRow(_ item: LocalModel, job: LibraryJob, test: ModelTestRecord?, measured: [(bytes: Int64, seconds: Int)]) -> some View {
        let inUse = model.loadedFile?.path == item.path
        let running = page.testing?.path == item.path
        return HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 1) {
                Text(item.name).font(.system(size: 13, weight: .medium)).lineLimit(1).truncationMode(.middle)
                Text([item.precisionLabel, inUse ? "in use" : "", job.writesCode ? "" : "reads pictures, can't write code"].filter { !$0.isEmpty }.joined(separator: " · "))
                    .font(.system(size: 11, design: .monospaced)).foregroundStyle(Brand.muted)
                if let warning = item.precision?.warning {
                    Text(warning).font(.system(size: 11)).foregroundStyle(Brand.caution).lineLimit(1)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            if !job.writesCode {
                Text(ModelsWords.notForCoding).font(.system(size: 12)).foregroundStyle(Brand.muted).frame(width: 120 + 170 + 90 + 80 + 36, alignment: .leading)
                Color.clear.frame(width: 120, height: 1)
            } else if running, let step = page.testing?.step {
                HStack(spacing: 8) { ProgressView().controlSize(.small); Text(step).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1) }
                    .frame(width: 120 + 170 + 90 + 80 + 36, alignment: .leading)
                QuietButton(title: "Cancel") { model.cancelCodingTest() }.frame(width: 120, alignment: .trailing)
            } else if let test {
                Text(ModelTest.finished(test)).font(.system(size: 12)).foregroundStyle(test.finished ? Brand.fitGood : Brand.caution).frame(width: 120, alignment: .leading)
                Text(ModelTest.tools(test)).font(.system(size: 12)).frame(width: 170, alignment: .leading)
                Text(ModelTest.tests(test)).font(.system(size: 12)).foregroundStyle(test.passing == test.of ? Brand.fitGood : Brand.caution).frame(width: 90, alignment: .leading)
                Text(ModelTest.speed(test)).font(.system(size: 12)).frame(width: 80, alignment: .leading)
                QuietButton(title: ModelsWords.runAgain) { model.runCodingTest(item) }.frame(width: 120, alignment: .trailing)
                    .disabled(page.testing != nil || model.modelBusy != nil)
            } else {
                Text(ModelsWords.notTested).font(.system(size: 12)).foregroundStyle(Brand.muted).frame(width: 120 + 170 + 90 + 80 + 36, alignment: .leading)
                QuietButton(title: ModelTest.testButton(bytes: item.bytes, measured: measured)) { model.runCodingTest(item) }.frame(width: 120, alignment: .trailing)
                    .disabled(page.testing != nil || model.modelBusy != nil || !model.pickState(item).isSelectable)
            }
        }
        .padding(.horizontal, 16).frame(minHeight: 46)
    }

    // MARK: code search

    var searchCard: some View {
        let embeddings = EmbeddingSettings.load(home: model.dataHome)
        let file = model.libraryRows.first { $0.job == .search }?.model
        return VStack(alignment: .leading, spacing: 8) {
            CapsLabel(text: "SEARCHES CODE")
            if let embeddings {
                Text("\(embeddings.model) · \(embeddings.url)").font(.system(size: 13, weight: .medium))
            } else if let file {
                Text("\(file.name) · \(ModelsWords.gb(file.bytes)) · on this PC").font(.system(size: 13, weight: .medium))
                Text("Mason doesn't start code-search models on a Mac yet; serve it with llama-server --embedding and choose it with /embeddings URL MODEL in mason.")
                    .font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
            } else {
                Text("None").font(.system(size: 13)).foregroundStyle(Brand.muted)
            }
            Button(ModelsWords.seeCodeSearchModels) { page.discoverJob = "Searches code"; model.searchText = "embedding"; page.tab = .discover; model.search() }
                .buttonStyle(.link).font(.system(size: 12))
        }
        .padding(18)
        .frame(maxWidth: .infinity, alignment: .leading)
        .modelsCard(radius: 12)
    }
}
