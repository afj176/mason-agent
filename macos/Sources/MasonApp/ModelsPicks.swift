import SwiftUI
import MasonCore

/// Ranked local models, coding tests and code search.
struct ModelsPicks: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @State private var adapter = ""
    @State private var smallestFirst = false

    var body: some View {
        let budget = model.graphicsBytes
        let picks = model.picks(budget: budget)
        ScrollView {
            VStack(alignment: .leading, spacing: 20) {
                HStack(spacing: 14) {
                    Image(systemName: "memorychip").font(.title2).foregroundStyle(Brand.accent).accessibilityHidden(true)
                    VStack(alignment: .leading, spacing: 4) {
                        Text("\(adapter.isEmpty ? "This Mac" : adapter) · \(ModelsWords.gb(model.memoryBytes)) unified memory · \(LlamaRuntime.backend)")
                            .font(.system(size: 13, weight: .semibold))
                        Text("About \(ModelsWords.gb(budget)) available for a model, including context. This changes as other apps use memory.")
                            .font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                    }
                    Spacer()
                    QuietButton(title: ModelsWords.lookAgain) { model.loadPicks(force: true) }.disabled(page.picksBusy != nil)
                }
                .padding(16).modelsCard(radius: 12)
                if let busy = page.picksBusy {
                    HStack { ProgressView().controlSize(.small); Text(busy).foregroundStyle(Brand.muted) }
                } else if picks.isEmpty {
                    VStack(alignment: .leading, spacing: 10) {
                        Text(page.picksRead ? ModelPicks.emptyMessage(page.candidates) : "Checking Hugging Face…")
                        QuietButton(title: "Discover models") { page.tab = .discover }
                    }
                } else {
                    ranked(picks, budget: budget)
                }
                if model.libraryRows.contains(where: { $0.job.writesCode || $0.job == .pages }) { testTable }
                if EmbeddingSettings.load(home: model.dataHome) != nil || model.libraryRows.contains(where: { $0.job == .search }) {
                    searchCard
                } else {
                    codeSearchLink
                }
            }
            .padding(.horizontal, 32).padding(.vertical, 24)
        }
        .onAppear { model.loadPicks() }
        .task { adapter = await Task.detached { Gpu.read().adapters.first?.name ?? "" }.value }
    }

    func ranked(_ picks: [ModelPick], budget: Int64) -> some View {
        let displayed = smallestFirst ? picks.sorted { $0.bytes < $1.bytes } : picks
        let record = model.loadedFile.flatMap { ModelRecords.record(ModelRecords.key(file: $0.path), home: model.dataHome) }
        return VStack(alignment: .leading, spacing: 10) {
            HStack {
                ModelsSectionTitle(title: "\(picks.count) model\(picks.count == 1 ? "" : "s") likely to fit")
                Spacer()
                Picker("Sort models", selection: $smallestFirst) {
                    Text("Recommended").tag(false)
                    Text("Smallest download").tag(true)
                }.labelsHidden().pickerStyle(.segmented).frame(width: 264)
            }
            Text(ModelsWords.picksFootnote).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
            VStack(spacing: 0) {
                ForEach(displayed, id: \.repository) { pick in
                    if pick.repository != displayed.first?.repository { Rectangle().fill(Brand.seam).frame(height: 1) }
                    pickRow(pick, top: pick.repository == picks.first?.repository, budget: budget, record: record)
                }
            }.modelsCard(radius: 12)
        }
    }

    func pickRow(_ pick: ModelPick, top: Bool, budget: Int64, record: ModelRecord?) -> some View {
        let local = model.localFile(for: pick.build)
        let family = ModelPicks.familyLine(pick: pick, inUse: model.loadedFile?.name ?? model.endpointName, record: record)
        let title = local == nil ? "Review download" : "Set up model"
        let name = VStack(alignment: .leading, spacing: 5) {
            HStack(spacing: 8) {
                Text(pick.name).font(.system(size: 14, weight: .semibold)).textSelection(.enabled)
                if top { CapsLabel(text: "TOP PICK", color: Brand.accent).fixedSize() }
            }
            Text(pick.detail).font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.muted)
            if let family { Text(family).font(.system(size: 12)) }
        }.frame(maxWidth: .infinity, alignment: .leading)
        let features = [pick.thinking ? "Thinking" : nil, pick.projector != nil ? "Picture reader" : nil].compactMap { $0 }
        let tools = VStack(alignment: .leading, spacing: 5) {
            Text(pick.toolCalls ? "Declares tool calls" : "Tool calls not declared")
            if !pick.toolCalls { Text("Mason action format").foregroundStyle(Brand.muted) }
            if !features.isEmpty { Text(features.joined(separator: " · ")).foregroundStyle(Brand.muted) }
        }.font(.system(size: 12)).frame(width: 170, alignment: .leading)
        let memory = VStack(alignment: .leading, spacing: 6) {
            Text("~\(ModelsWords.gb(pick.estimatedBytes)) at \(ModelsWords.k(pick.context)) context")
                .font(.system(size: 12)).monospacedDigit()
            SegmentBar(parts: [(Double(pick.estimatedBytes) / Double(max(1, budget)), pick.fit.green ? Brand.fitGood : Brand.fitTight)], height: 5)
        }.frame(width: 166)
        let action = Group {
            if top { AccentButton(title: title) { model.takePick(pick) } }
            else { QuietButton(title: title) { model.takePick(pick) } }
        }.fixedSize().frame(width: 130, alignment: .trailing)
            .accessibilityLabel("\(title) for \(pick.name)")
            .disabled(local == nil ? model.download != nil : model.modelBusy != nil)
        return ViewThatFits(in: .horizontal) {
            HStack(spacing: 18) { name.frame(minWidth: 225); tools; memory; action }
            VStack(alignment: .leading, spacing: 10) {
                HStack { name; action }
                HStack { tools; Spacer(); memory }
            }
        }
        .padding(16).background(top ? Brand.accent.opacity(0.07) : .clear)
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

    var codeSearchLink: some View {
        Button(ModelsWords.seeCodeSearchModels) { page.discoverJob = "Searches code"; model.searchText = "embedding"; page.tab = .discover; model.search() }
            .buttonStyle(.link).font(.system(size: 12))
    }

    var searchCard: some View {
        let embeddings = EmbeddingSettings.load(home: model.dataHome)
        let file = model.libraryRows.first { $0.job == .search }?.model
        return VStack(alignment: .leading, spacing: 8) {
            CapsLabel(text: "SEARCHES CODE")
            if let embeddings {
                Text("\(embeddings.model) · \(embeddings.url)").font(.system(size: 13, weight: .medium))
            } else if let file {
                Text("\(file.name) · \(ModelsWords.gb(file.bytes)) · on this Mac").font(.system(size: 13, weight: .medium))
                Text("Mason doesn't start code-search models on a Mac yet; serve it with llama-server --embedding and choose it with /embeddings URL MODEL in mason.")
                    .font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
            }
            codeSearchLink
        }
        .padding(18)
        .frame(maxWidth: .infinity, alignment: .leading)
        .modelsCard(radius: 12)
    }
}
