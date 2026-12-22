import SwiftUI
import AppKit
import MasonCore

// The tab Files (docs/design/models-page.md): where the models are on the left, every file on the right. Nothing
// is left out: a file Mason can't run says why.

struct ModelsFiles: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @State private var trashing: LocalModel?
    @State private var testing: LocalModel?

    var body: some View {
        VStack(alignment: .leading, spacing: 20) {
            HeadRow {
                ModelsTabs(page: page, place: .files, showsGraphics: false)
                HStack(spacing: 10) {
                    filter
                    Button { model.chooseFolder("add") } label: { Label("Add folder", systemImage: "plus") }
                        .buttonStyle(ShellButtonStyle(height: 32, size: 13, padding: 12))
                }
            }
            ModelsNotices(shown: nil)
            HStack(alignment: .top, spacing: 28) {
                FoldersColumn(page: page).frame(width: 280)
                FilesColumn(page: page, trash: { trashing = $0 }, test: { testing = $0 })
            }
            .frame(maxHeight: .infinity, alignment: .top)
        }
        .frame(maxWidth: 1116)
        .padding(.horizontal, 24).padding(.vertical, 22)
        .backToInUse(page)
        .sheet(isPresented: Binding(get: { page.details != nil }, set: { if !$0 { page.details = nil } })) {
            if let item = model.localModels.first(where: { $0.path == page.details }) {
                ModelDetails(page: page, item: item).environmentObject(model)
            }
        }
        .alert("Move \(trashing?.displayName ?? "") to the Trash?", isPresented: Binding(get: { trashing != nil }, set: { if !$0 { trashing = nil } }), presenting: trashing) { item in
            Button("Move to Trash", role: .destructive) { model.trash(item) }
            Button("Cancel", role: .cancel) {}
        } message: { item in
            Text("\(ModelsWords.gb(item.bytes)) in \(item.path). You can put it back from the Trash.")
        }
        .alert("Run the coding test on \(testing?.displayName ?? "")?", isPresented: Binding(get: { testing != nil }, set: { if !$0 { testing = nil } }), presenting: testing) { item in
            Button("Run test") { model.runCodingTest(item) }
            Button("Cancel", role: .cancel) {}
        } message: { item in
            Text("Mason has it fix and extend a small sample project on this Mac. It can take several minutes."
                 + (model.loaded.file(item.path) == nil && model.server != nil ? " \(model.modelName) stops meanwhile and comes back afterwards." : ""))
        }
    }

    var filter: some View {
        HStack(spacing: 8) {
            Image(systemName: "magnifyingglass").font(.system(size: 12)).foregroundStyle(Brand.muted)
            TextField("Filter", text: $page.filterText).textFieldStyle(.plain).font(.system(size: Size.ui))
                .accessibilityLabel("Filter the files")
                .onKeyPress(.escape) { page.filterText = ""; return .handled }
        }
        .padding(.horizontal, 10).frame(width: 200, height: 32)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 7))
        .overlay(RoundedRectangle(cornerRadius: 7).strokeBorder(Brand.seam))
    }
}

// MARK: folders

struct FoldersColumn: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 20) {
                VStack(spacing: 2) {
                    ForEach(page.folders) { folder in FolderRow(folder: folder, selected: folder.id == page.folder) { page.folder = folder.id } }
                }
                downloads
                usualPlaces
                checked
            }
        }
    }

    var downloads: some View {
        let folder = page.places.downloadFolder, home = NSHomeDirectory()
        let mason = page.places.destination == nil
        let shown = folder.path.hasPrefix(home) ? "~" + folder.path.dropFirst(home.count) : folder.path
        let free = page.disk.free.map { " · \(ModelsWords.gb($0)) free on this disk" } ?? ""
        return VStack(alignment: .leading, spacing: 4) {
            Text("New downloads go to").font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
            Text((mason ? LibraryFolder.masons : shown) + free).font(.system(size: 12)).foregroundStyle(Brand.muted)
                .fixedSize(horizontal: false, vertical: true).help(folder.path)
            Button("Change") { model.chooseFolder("downloads") }.buttonStyle(LinkButtonStyle())
                .disabled(model.download != nil)
                .accessibilityLabel("Change where new downloads go")
        }
        .padding(.horizontal, 12)
    }

    var usualPlaces: some View {
        let found = page.folders.contains { $0.kind == .usual }
        return VStack(alignment: .leading, spacing: 4) {
            Toggle(isOn: Binding(get: { page.places.includeCommon }, set: { model.changePlaces("common", $0 ? "on" : "off") })) {
                Text("Also look in the usual places").font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
            .toggleStyle(.switch).controlSize(.mini)
            Text(ModelLibrary.usualPlaces + "." + (page.places.includeCommon && !found && page.lastScan != nil ? " Nothing found there yet." : ""))
                .font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
        }
        .padding(.horizontal, 12)
    }

    func scanned(_ now: Date) -> String {
        guard let last = page.lastScan else { return "Looking now" }
        return ModelsWords.checked(secondsAgo: max(0, Int(now.timeIntervalSince(last))), added: page.added, removed: page.removed)
    }

    var checked: some View {
        HStack(spacing: 8) {
            // The minutes go on counting while the page is open.
            TimelineView(.periodic(from: .now, by: 30)) { now in
                Text(scanned(now.date)).font(.system(size: 12)).foregroundStyle(Brand.muted)
            }
            Button("Check again") { model.lookAgain() }.buttonStyle(LinkButtonStyle())
        }
        .padding(.horizontal, 12)
    }
}

struct FolderRow: View {
    let folder: LibraryFolder
    let selected: Bool
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            HStack(spacing: 11) {
                Image(systemName: folder.kind == .all ? "square.stack" : "folder").font(.system(size: 14)).frame(width: 16).foregroundStyle(Brand.muted)
                VStack(alignment: .leading, spacing: 1) {
                    Text(folder.name).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1)
                    Text(folder.line).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1)
                }
                Spacer(minLength: 0)
            }
            .padding(.horizontal, 12).padding(.vertical, 9)
            .background(selected ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: 8))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(folder.path ?? folder.name)
        .accessibilityLabel(folder.name + ", " + folder.line)
        .accessibilityAddTraits(selected ? .isSelected : [])
    }
}

// MARK: files

struct FilesColumn: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let trash: (LocalModel) -> Void
    let test: (LocalModel) -> Void

    var folder: LibraryFolder? { page.folders.first { $0.id == page.folder } }
    var rows: [ModelRow] {
        let here = folder
        return ModelRow.matching(page.rows, page.filterText).filter { here?.holds($0.path) ?? true }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            heading
            DownloadRows(page: page)
            GeometryReader { space in
                let widths = FileColumns(space.size.width)
                VStack(spacing: 0) {
                    FileHeader(widths: widths)
                    ScrollView {
                        LazyVStack(spacing: 0) {
                            if rows.isEmpty { empty }
                            ForEach(rows) { row in FileRowView(page: page, row: row, widths: widths, trash: trash, test: test) }
                            if page.filterText.isEmpty, let line = LibraryFolder.visionFiles(model.localModels, in: folder) {
                                Text(line).font(.system(size: 12)).foregroundStyle(Brand.muted)
                                    .frame(maxWidth: .infinity, alignment: .leading).padding(.top, 12)
                            }
                        }
                    }
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
    }

    var empty: some View {
        Text(page.lastScan == nil ? "Looking for models" : page.filterText.isEmpty ? "No models here yet." : "Nothing here matches that.")
            .font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
            .frame(maxWidth: .infinity, alignment: .leading).padding(.vertical, 16)
    }

    var heading: some View {
        HStack(alignment: .center, spacing: 8) {
            VStack(alignment: .leading, spacing: 2) {
                Text(folder?.name ?? "All models").font(Brand.display(15, weight: .bold)).foregroundStyle(Brand.ink)
                Text(folder?.path ?? "Every model Mason found. Files stay where they are.").font(.system(size: 12)).foregroundStyle(Brand.muted)
                    .lineLimit(1).truncationMode(.middle).textSelection(.enabled)
            }
            Spacer(minLength: 8)
            if let path = folder?.path {
                QuietButton(title: "Show in Finder") { NSWorkspace.shared.open(URL(fileURLWithPath: path)) }
                if folder?.kind == .added { QuietButton(title: "Stop looking here") { model.changePlaces("remove", path) } }
            }
        }
        .frame(minHeight: 34)
    }
}

/// The widths of the table's columns: Model 36%, Reads images 17%, Context that fits 17%, Coding test 14%, Size 16%.
struct FileColumns {
    let name, images, fit, test, size: CGFloat
    init(_ width: CGFloat) {
        name = width * 0.36; images = width * 0.17; fit = width * 0.17; test = width * 0.14; size = width * 0.16
    }
}

struct FileHeader: View {
    let widths: FileColumns

    func cell(_ text: String, _ width: CGFloat) -> some View {
        Text(text).font(.system(size: 12, weight: .medium)).foregroundStyle(Brand.muted).lineLimit(1).frame(width: width, alignment: .leading)
    }

    var body: some View {
        HStack(spacing: 0) {
            cell("Model", widths.name)
            cell("Reads images", widths.images)
            cell("Context that fits", widths.fit)
            cell("Coding test", widths.test)
            cell("Size", widths.size)
        }
        .frame(height: 30)
        .overlay(alignment: .bottom) { Rectangle().fill(Brand.seam).frame(height: 1) }
    }
}

struct FileRowView: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let row: ModelRow
    let widths: FileColumns
    let trash: (LocalModel) -> Void
    let test: (LocalModel) -> Void

    var testing: Bool { page.testing?.path == row.path }

    var body: some View {
        HStack(spacing: 0) {
            VStack(alignment: .leading, spacing: 1) {
                ModelRowName(row: row)
                if let why = row.why { Text(why).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(2).help(why) }
                else if testing, let step = page.testing?.step { Text(step).font(.system(size: 12)).foregroundStyle(Brand.accent).lineLimit(1) }
            }
            .padding(.trailing, 10)
            .frame(width: widths.name, alignment: .leading)
            cell(row.images, widths.images)
            Group {
                if row.runnable { FitLabel(fit: row.fit) } else { Text("—").font(.system(size: 12)).foregroundStyle(Brand.muted) }
            }
            .frame(width: widths.fit, alignment: .leading)
            cell(testing ? "Running" : row.test, widths.test)
            HStack(spacing: 4) {
                Text(row.size).font(.system(size: 12)).foregroundStyle(Brand.muted)
                Spacer(minLength: 0)
                more
            }
            .frame(width: widths.size, alignment: .leading)
        }
        .padding(.vertical, 6)
        .frame(minHeight: 47)
        .overlay(alignment: .bottom) { Rectangle().fill(Brand.seam).frame(height: 1) }
        .contextMenu { choices }
    }

    func cell(_ text: String, _ width: CGFloat) -> some View {
        Text(text).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1).frame(width: width, alignment: .leading)
    }

    var more: some View {
        Menu { choices } label: { Image(systemName: "ellipsis").font(.system(size: 13)) }
            .menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize()
            .frame(width: 28, height: 28)
            .help("More for this model")
            .accessibilityLabel("More for \(row.name)")
    }

    @ViewBuilder var choices: some View {
        if let item = model.file(row) {
            if testing { Button("Cancel Coding Test") { model.cancelCodingTest() } }
            else if row.runnable { Button("Run Coding Test") { test(item) }.disabled(page.testing != nil || model.runWorking || model.modelBusy != nil) }
            Button("Details") { page.details = row.path }
            Button("Show in Finder") { NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: row.path)]) }
            Divider()
            Button("Delete…", role: .destructive) { trash(item) }.disabled(model.loaded.file(row.path) != nil || model.modelBusy != nil)
        }
    }
}

// MARK: downloads

/// Downloads above the table: the one in progress with Pause and Cancel, then the ones that stopped or wait.
struct DownloadRows: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage

    var body: some View {
        if model.download != nil || !page.failed.isEmpty || !page.paused.isEmpty {
            VStack(spacing: 8) {
                if let download = model.download, let running = page.running {
                    DownloadRow(name: running.name, fraction: download.fraction, color: Brand.accent, line: download.detail) {
                        QuietButton(title: ModelsWords.pause) { model.pauseDownload() }.disabled(page.downloadTask == nil)
                        QuietButton(title: ModelsWords.cancel) { model.cancelDownload() }
                    }
                }
                ForEach(page.failed) { failed in
                    let total = failed.download.total
                    DownloadRow(name: failed.download.name, fraction: total > 0 ? Double(failed.received) / Double(total) : 0, color: Brand.fitOver,
                                line: DownloadsWords.line(.attention, received: failed.received, total: total) + ". " + failed.problem) {
                        QuietButton(title: DownloadsWords.retry) { model.retryDownload(failed) }.disabled(model.download != nil)
                        QuietButton(title: ModelsWords.cancel) { model.cancelFailedDownload(failed) }
                    }
                }
                // Paused ones, also those left when Mason quit: Resume continues from the bytes already here.
                ForEach(page.paused) { paused in
                    DownloadRow(name: paused.download.name, fraction: paused.fraction, color: Brand.muted,
                                line: DownloadsWords.line(.paused, received: paused.received, total: paused.total)) {
                        QuietButton(title: ModelsWords.resume) { model.resumeDownload(paused) }.disabled(model.download != nil)
                        QuietButton(title: ModelsWords.cancel) { model.cancelPausedDownload(paused) }
                    }
                }
            }
        }
    }
}

struct DownloadRow<Buttons: View>: View {
    let name: String
    let fraction: Double
    let color: Color
    let line: String
    @ViewBuilder var buttons: () -> Buttons

    var body: some View {
        HStack(alignment: .center, spacing: 12) {
            VStack(alignment: .leading, spacing: 6) {
                HStack(spacing: 10) {
                    Text(name).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.middle)
                    Spacer(minLength: 0)
                    Text(line).font(.system(size: 12).monospacedDigit()).foregroundStyle(Brand.muted).lineLimit(1).help(line)
                }
                SegmentBar(fraction: fraction, color: color, height: 4)
            }
            HStack(spacing: 6) { buttons() }.fixedSize()
        }
        .padding(.horizontal, 14).padding(.vertical, 10)
        .modelsCard(radius: 10)
        .accessibilityElement(children: .contain)
        .accessibilityLabel(name + ", " + line)
    }
}

// MARK: details

/// Details of one model: what the user's own runs say, the context that fits, what it can do and its files.
struct ModelDetails: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let item: LocalModel
    @State private var copied = false

    var row: ModelRow? { page.rows.first { $0.path == item.path } }
    var record: ModelRecord? { ModelRecords.record(ModelRecords.key(file: item.path), home: model.dataHome) }
    var declared: DeclaredAbilities? { model.fileDeclarations[item.path] }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack(alignment: .firstTextBaseline) {
                Text(item.name).font(.system(size: 16, weight: .semibold)).lineLimit(3).textSelection(.enabled)
                Spacer()
                Button { page.details = nil } label: { Image(systemName: "xmark") }
                    .buttonStyle(.borderless).keyboardShortcut(.cancelAction).accessibilityLabel("Close")
            }
            ScrollView {
                VStack(alignment: .leading, spacing: 16) {
                    Text(row?.why ?? AbilityTable.sentence(record)).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                    if row?.runnable == true {
                        fits
                        abilities
                    }
                    files
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            buttons
        }
        .padding(20)
        .frame(width: 520, height: 480)
        .background(Brand.background)
    }

    @ViewBuilder var fits: some View {
        let profile = model.profile(of: item)
        if !profile.isUnknown {
            let memory = page.memory.reading(stopping: [item.path, model.server?.modelPath].compactMap { $0 })
            VStack(alignment: .leading, spacing: 6) {
                CapsLabel(text: "FIT ON THIS MAC")
                ForEach(FitRows.rows(profile, memory: memory), id: \.size) { row in
                    HStack {
                        Text(row.size).font(.system(size: 12, weight: .medium)).frame(width: 50, alignment: .leading)
                        Circle().fill(fitColor(row.state)).frame(width: 6, height: 6)
                        Text(row.text).font(.system(size: 12)).foregroundStyle(fitColor(row.state))
                    }
                }
            }
        }
    }

    var abilities: some View {
        let lines = AbilityTable.lines(declared: declared, readsImages: ModelAbilities.readsImages(server: nil, file: declared), record: record)
        return VStack(alignment: .leading, spacing: 6) {
            CapsLabel(text: "WHAT IT CAN DO")
            ForEach(lines, id: \.self) { line in
                Text(line).font(.system(size: 12)).foregroundStyle(line.hasPrefix("✓") ? Brand.ink : Brand.muted)
            }
        }
    }

    /// The model file, its other parts and the file that reads images for it, with sizes.
    var companions: [(name: String, bytes: Int64)] {
        let url = URL(fileURLWithPath: item.path)
        var list: [(name: String, bytes: Int64)] = ModelMemory.parts(of: url).map { (name: $0.lastPathComponent, bytes: ModelMemory.size($0)) }
        if list.isEmpty { list = [(name: url.lastPathComponent, bytes: item.bytes)] }
        if let projector = item.projector { list.append((name: projector.lastPathComponent, bytes: ModelMemory.size(projector))) }
        return list
    }

    var files: some View {
        VStack(alignment: .leading, spacing: 6) {
            CapsLabel(text: "FILES")
            ForEach(companions, id: \.name) { file in
                Text("\(file.name) · \(ModelsWords.gb(file.bytes))").font(.system(size: 11, design: .monospaced)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.middle)
            }
            Text(item.path).font(.system(size: 11)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true).textSelection(.enabled)
        }
    }

    var buttons: some View {
        HStack(spacing: 8) {
            if row?.runnable == true {
                AccentButton(title: "Open in Models") { page.details = nil; page.select(item.path); page.show(.card) }
            }
            QuietButton(title: copied ? "Copied" : "Copy path") {
                NSPasteboard.general.clearContents()
                NSPasteboard.general.setString(item.path, forType: .string)
                copied = true
            }
            if let repository = item.repository, let url = URL(string: "https://huggingface.co/" + repository) {
                QuietButton(title: "View on Hugging Face") { NSWorkspace.shared.open(url) }
            }
            Spacer()
        }
    }
}
