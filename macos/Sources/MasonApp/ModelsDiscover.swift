import SwiftUI
import AppKit
import MasonCore

/// M4 · Discover: search Hugging Face's GGUF releases, read one repository's files against this Mac, and download.
struct ModelsDiscover: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @State private var resultPage = 0
    @State private var names: LibraryNames?

    static let jobs = ["Writes code", "Looks at pages", "Searches code", "Any"]
    static let tries = ["unsloth", "bartowski", "ggml-org", "Qwen"]

    var results: [HubModel] {
        model.searchResults.filter { $0.isGGUF && Self.matches($0, job: page.discoverJob) }
    }

    static func matches(_ result: HubModel, job: String) -> Bool {
        switch job {
        case "Writes code": return result.verdict.hasPrefix("Coding agent")
        case "Looks at pages": return result.declared?.vision == true || result.task == "image-text-to-text"
        case "Searches code": return result.verdict.hasPrefix("Code search")
        default: return true
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            searchBar
            HStack(alignment: .top, spacing: 16) {
                resultList.frame(width: 440)
                // Downloads are listed under the header's Downloads button, on every tab.
                repositoryPanel
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
                    .modelsCard(radius: 12)
            }
        }
        .padding(.horizontal, 32).padding(.vertical, 24)
        .task(id: model.runtimePath) {
            guard let runtime = model.runtimePath else { names = nil; return }
            names = await Task.detached { LlamaRuntime.architectures(for: runtime) }.value
        }
    }

    // MARK: search

    var searchBar: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 10) {
                HStack(spacing: 6) {
                    Image(systemName: "magnifyingglass").foregroundStyle(Brand.muted)
                    TextField("Search Hugging Face", text: $model.searchText).textFieldStyle(.plain).onSubmit { model.search() }
                }
                .padding(.horizontal, 10).frame(height: 36)
                .modelsCard(radius: 8)
                .frame(maxWidth: 360)
                Picker("Job", selection: $page.discoverJob) {
                    ForEach(Self.jobs, id: \.self) { Text($0).tag($0) }
                }
                .pickerStyle(.segmented).labelsHidden().frame(width: 380)
                Spacer()
            }
            HStack(spacing: 6) {
                Text("Try").font(.system(size: 12)).foregroundStyle(Brand.muted)
                ForEach(Self.tries, id: \.self) { word in
                    Button(word) { model.searchText = word; model.search() }
                        .buttonStyle(.plain).font(.system(size: 12))
                        .padding(.horizontal, 8).frame(height: 22)
                        .overlay(Capsule().strokeBorder(Brand.seam))
                        .disabled(model.modelBusy != nil)
                }
                Spacer()
                Text(ModelsWords.discoverNote(budget: model.graphicsBytes)).font(.system(size: 12)).foregroundStyle(Brand.muted)
            }
        }
    }

    var resultList: some View {
        VStack(alignment: .leading, spacing: 0) {
            CapsLabel(text: results.isEmpty ? "RESULTS" : "\(results.count) RESULTS · MOST DOWNLOADED").padding(.horizontal, 14).frame(height: 32)
            Rectangle().fill(Brand.seam).frame(height: 1)
            ScrollView {
                VStack(spacing: 0) {
                    if results.isEmpty {
                        Text(model.searchResults.isEmpty ? "Search Hugging Face, or try a publisher above." : "No GGUF releases here have that job.")
                            .font(.system(size: 12)).foregroundStyle(Brand.muted).padding(14).frame(maxWidth: .infinity, alignment: .leading)
                    }
                    ForEach(Array(results.dropFirst(min(resultPage, max(0, results.count - 1) / 5) * 5).prefix(5)), id: \.id) { result in
                        resultRow(result)
                        Rectangle().fill(Brand.seam).frame(height: 1)
                    }
                }
            }
            ModelsPager(page: $resultPage, count: results.count, size: 5).padding(10)
        }
        .onChange(of: model.searchText) { _,_ in resultPage = 0 }
        .onChange(of: page.discoverJob) { _,_ in resultPage = 0 }
        .frame(maxHeight: .infinity, alignment: .top)
        .modelsCard(radius: 12)
    }

    func facts(_ result: HubModel) -> [(text: String, color: Color)] {
        var list: [(text: String, color: Color)] = []
        let declared = result.declared
        if declared?.toolCalls == true { list.append(("tool calls", Brand.ink)) }
        else if result.verdict.hasPrefix("Coding agent") { list.append(("tool calls not declared", Brand.muted)) }
        if declared?.vision == true { list.append(("reads pictures", Brand.ink)) }
        if declared?.reasoning == true { list.append(("thinking", Brand.ink)) }
        if let architecture = declared?.architecture, let names, !names.contains(architecture) { list.append(("needs a newer llama.cpp", Brand.caution)) }
        let here = model.localModels.filter { $0.repository?.lowercased() == result.id.lowercased() && $0.role != .projector && $0.role != .draft }.count
        if here > 0 { list.append(("\(here) on this Mac", Brand.fitGood)) }
        return list
    }

    func resultRow(_ result: HubModel) -> some View {
        let selected = model.repository?.id == result.id
        let parts = result.id.split(separator: "/").map(String.init)
        return Button { model.inspect(result) } label: {
            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 6) {
                    Text(parts.last ?? result.id).font(.system(size: 13, weight: .medium)).lineLimit(1)
                    Text(parts.first ?? "").font(.system(size: 12)).foregroundStyle(Brand.muted)
                    Spacer()
                    Text(ModelsWords.downloads(result.downloads)).font(.system(size: 11)).foregroundStyle(Brand.muted)
                    if let date = result.lastModified.flatMap({ ModelsWords.date($0) }) { Text(date).font(.system(size: 11)).foregroundStyle(Brand.muted) }
                }
                HStack(spacing: 8) {
                    ForEach(Array(facts(result).enumerated()), id: \.offset) { _, fact in
                        Text(fact.text).font(.system(size: 11)).foregroundStyle(fact.color)
                    }
                }
            }
            .padding(.horizontal, 14).padding(.vertical, 9)
            .background(selected ? Brand.track : .clear)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .disabled(model.modelBusy != nil)
    }

    // MARK: the repository

    @ViewBuilder var repositoryPanel: some View {
        if let repository = model.repository {
            ScrollView { RepositoryPanel(page: page, repository: repository, names: names).padding(18) }
        } else {
            VStack(spacing: 10) {
                PoseImage(pose: .chooseModel, height: 64)
                Text("Choose a result to see its files and how each fits this Mac.").font(.system(size: 12)).foregroundStyle(Brand.muted)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .padding(24)
        }
    }

}

/// One repository: what it is, its files against this Mac, and the picture reader.
struct RepositoryPanel: View {
    @State private var filePage = 0
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let repository: HubRepository
    let names: LibraryNames?

    var publisher: String { String(repository.id.split(separator: "/").first ?? "") }
    var projector: HubBuild? { ModelPicks.projector(repository.builds) }
    var extraBytes: Int64 { page.includeProjector ? projector?.bytes ?? 0 : 0 }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(alignment: .firstTextBaseline, spacing: 8) {
                Text(ModelPicks.name(repository.id)).font(.system(size: 17, weight: .semibold)).lineLimit(2)
                Text(publisher).font(.system(size: 12)).foregroundStyle(Brand.muted)
                Spacer()
                if let url = URL(string: "https://huggingface.co/" + repository.id) {
                    Button(ModelsWords.openOnHub) { NSWorkspace.shared.open(url) }.buttonStyle(.link).font(.system(size: 12))
                }
                Button { model.repository = nil } label: { Image(systemName: "xmark") }.buttonStyle(.borderless).accessibilityLabel("Close")
            }
            Text(summary).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
            if let projector {
                Toggle("Include the picture reader (+\(ModelsWords.gb(projector.bytes))) so it can also look at pages", isOn: $page.includeProjector)
                    .toggleStyle(.checkbox).font(.system(size: 12))
            }
            if repository.builds.filter({ !$0.isProjector }).isEmpty {
                Text("This repository has no GGUF builds to download.").font(.system(size: 12)).foregroundStyle(Brand.muted)
            } else {
                filesTable
            }
        }
    }

    /// Shape, what it is good for, and Mason's record for files of this repository already here.
    var summary: String {
        var parts: [String] = []
        if let count = repository.declared?.parameters, count > 0 { parts.append(ModelAbilities.parameterWords(count) + ".") }
        let declared = repository.declared
        var good: [String] = []
        if declared?.toolCalls == true { good.append("tool calls") }
        if declared?.reasoning == true { good.append("thinking") }
        if declared?.vision == true { parts.append("Reads pictures.") }
        if !good.isEmpty { parts.append("Declares " + good.joined(separator: " and ") + ".") }
        if declared?.toolCalls != true && ModelAbilities.specialty(declared) == nil { parts.append("Doesn't declare tool calls, so Mason works with it through its action format.") }
        if declared?.contextTrain != nil { parts.append(ModelAbilities.contextWords(declared!.contextTrain!) + ".") }
        let here = model.localModels.filter { $0.repository?.lowercased() == repository.id.lowercased() && $0.role != .projector && $0.role != .draft }
        for item in here {
            if let coding = ModelRecords.record(ModelRecords.key(file: item.path), home: model.dataHome)?.jobs.coding, coding.runs > 0 {
                parts.append("Mason's record on this Mac: the \(item.quantization.isEmpty ? item.name : item.quantization) file finished \(coding.completed) of \(coding.runs) runs.")
            }
        }
        return parts.joined(separator: " ")
    }

    var filesTable: some View {
        let builds = repository.builds.filter { !$0.isProjector }
        let budget = model.graphicsBytes
        let best = PickSizing.bestFit(builds, graphics: budget, maxContext: repository.declared?.contextTrain, extraBytes: extraBytes)
        return VStack(spacing: 0) {
            HStack(spacing: 10) {
                CapsLabel(text: "FILE").frame(width: 120, alignment: .leading)
                CapsLabel(text: "SIZE").frame(width: 70, alignment: .leading)
                Color.clear.frame(maxWidth: .infinity, maxHeight: 1)
                CapsLabel(text: "ON THIS MAC").frame(width: 170, alignment: .trailing)
            }
            .frame(height: 30)
            ForEach(Array(builds.dropFirst(min(filePage, max(0, builds.count - 1) / 6) * 6).prefix(6)), id: \.file) { build in
                Rectangle().fill(Brand.seam).frame(height: 1)
                fileRow(build, budget: budget, isBest: build == best)
            }
            if builds.count > 6 { ModelsPager(page: $filePage, count: builds.count, size: 6) }
        }
    }

    func fileRow(_ build: HubBuild, budget: Int64, isBest: Bool) -> some View {
        let fit = PickSizing.fit(weights: build.bytes + extraBytes, graphics: budget, memory: model.memoryBytes, maxContext: repository.declared?.contextTrain)
        let here = model.localFile(for: build) != nil
        let withProjector = build.bytes + extraBytes
        let color: Color = fit.green ? Brand.fitGood : fit == .tooLarge ? Brand.fitOver : Brand.fitTight
        return HStack(spacing: 10) {
            Text(build.variant.isEmpty ? URL(fileURLWithPath: build.file).deletingPathExtension().lastPathComponent : build.variant)
                .font(.system(size: 12, design: .monospaced)).lineLimit(1).truncationMode(.middle).frame(width: 120, alignment: .leading)
            Text(ModelsWords.gb(build.bytes)).font(.system(size: 12)).foregroundStyle(Brand.muted).frame(width: 70, alignment: .leading)
            HStack(spacing: 6) {
                Text(PickSizing.fileCell(fit, aboutTokensPerSecond: PickSizing.aboutSpeed(bytes: build.bytes, measured: model.measuredSpeeds)))
                    .font(.system(size: 12)).foregroundStyle(color).fixedSize(horizontal: false, vertical: true)
                if isBest {
                    Text(ModelsWords.bestFit).font(.system(size: 10, weight: .bold)).foregroundStyle(Brand.onAccent)
                        .padding(.horizontal, 6).padding(.vertical, 2).background(Brand.accent, in: Capsule())
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            Group {
                if let state = model.downloadState(of: build, in: repository.id) {
                    // A file in the downloads says where it stands; the Downloads list has its buttons.
                    Button(DownloadsWords.cell(state)) { page.downloadsShown = true }
                        .buttonStyle(.plain).font(.system(size: 12))
                        .foregroundStyle(state == .attention ? Brand.fitOver : Brand.muted)
                        .help("Show the downloads")
                } else if here {
                    Text(ModelsWords.onThisPC).font(.system(size: 12)).foregroundStyle(Brand.fitGood)
                } else if fit == .tooLarge {
                    QuietButton(title: "Review anyway") { fetch(build) }.disabled(model.download != nil)
                } else if isBest {
                    AccentButton(title: "Review " + ModelsWords.gb(withProjector)) { fetch(build) }.disabled(model.download != nil)
                } else {
                    QuietButton(title: "Review " + ModelsWords.gb(withProjector)) { fetch(build) }.disabled(model.download != nil)
                }
            }
            .frame(width: 170, alignment: .trailing)
        }
        .frame(minHeight: 40)
    }

    func fetch(_ build: HubBuild) {
        page.review = RunningDownload(build: build, repository: repository, projector: page.includeProjector ? projector : nil)
    }
}
