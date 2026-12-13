import SwiftUI
import MasonCore

/// Ranked downloads and search, with a detail view for the selected build.
struct ModelsPicks: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @State private var smallestFirst = false
    @State private var index = 0
    @State private var selection: String?

    func search(_ query: String) {
        model.searchText = query
        page.discoverJob = "Any"
        page.tab = .discover
        model.search()
    }

    var body: some View {
        let list = model.picks(budget: model.graphicsBytes)
        let ordered = smallestFirst ? list.sorted { $0.bytes < $1.bytes } : list
        let current = min(index, max(0, ordered.count - 1) / 5)
        let visible = Array(ordered.dropFirst(current * 5).prefix(5))
        return ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                HStack {
                    TextField("Search Hugging Face", text: $model.searchText).onSubmit { search(model.searchText) }
                    QuietButton(title: "Search") { search(model.searchText) }
                    QuietButton(title: "Refresh") { model.loadPicks(force: true) }.disabled(page.picksBusy != nil)
                }
                if let busy = page.picksBusy {
                    HStack { ProgressView().controlSize(.small); Text(busy) }
                } else if let pick = visible.first(where: { $0.repository == selection }) ?? visible.first {
                    HStack(alignment: .top, spacing: 20) {
                        VStack(spacing: 8) {
                            HStack {
                                Text("\(list.count) picks for this Mac").font(.headline)
                                Spacer()
                                Picker("Sort", selection: $smallestFirst) {
                                    Text("Recommended").tag(false)
                                    Text("Smallest first").tag(true)
                                }.labelsHidden().frame(width: 150)
                            }
                            ForEach(visible,id: \.repository) { item in
                                Button { selection = item.repository } label: {
                                    HStack {
                                        VStack(alignment: .leading, spacing: 4) {
                                            Text(item.name).font(.headline).lineLimit(1)
                                            Text(item.detail).font(.caption).foregroundStyle(Brand.muted).lineLimit(1)
                                        }
                                        Spacer()
                                        Image(systemName: "chevron.right")
                                    }.padding(10).frame(height: 56)
                                        .background(item.repository == pick.repository ? Brand.track : .clear, in: RoundedRectangle(cornerRadius: 6))
                                        .contentShape(Rectangle())
                                }.buttonStyle(.plain)
                            }
                            ModelsPager(page: $index, count: ordered.count, size: 5)
                        }.frame(minWidth: 350,maxWidth: .infinity)
                        Divider()
                        detail(pick, top: pick.repository == list.first?.repository)
                            .frame(maxWidth: .infinity, alignment: .leading)
                    }
                } else {
                    Text(page.picksRead ? ModelPicks.emptyMessage(page.candidates) : "Checking Hugging Face…")
                }
                codeSearchLink
            }.padding(12)
        }.onAppear { model.loadPicks() }.onChange(of: smallestFirst) { _,_ in index = 0; selection = nil }
    }

    func detail(_ pick: ModelPick, top: Bool) -> some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack {
                VStack(alignment: .leading, spacing: 6) {
                    if top { CapsLabel(text: "TOP PICK", color: Brand.accent) }
                    Text(pick.name).font(.title2.bold())
                    Text(pick.detail).foregroundStyle(Brand.muted)
                }
                Spacer()
                PoseImage(pose: .readingFiles, height: 98)
            }
            Text(pick.declares + " · " + ModelsWords.k(pick.context) + " context")
            if pick.projector != nil { Text("Picture reader included") }
            Button("All builds and picture readers") { search(pick.repository) }.buttonStyle(.link)
            Divider()
            Text("Your running model stays active during a download.").foregroundStyle(Brand.muted)
            AccentButton(title: model.localFile(for: pick.build) == nil ? "Review download · " + ModelsWords.gb(pick.bytes) : "Set up model") {
                model.takePick(pick)
            }.disabled(model.download != nil || model.modelBusy != nil)
        }.padding(12)
    }

    // MARK: code search

    var codeSearchLink: some View {
        Button(ModelsWords.seeCodeSearchModels) { page.discoverJob = "Searches code"; model.searchText = "embedding"; page.tab = .discover; model.search() }
            .buttonStyle(.link).font(.system(size: 12))
    }
}
