import Foundation
#if canImport(PDFKit)
import PDFKit
#endif

/// Images, PDFs and notebooks (docs/design/harness-parity.md §13): read_file returns an image as an image when the
/// model declares vision and a short text note otherwise; PDFs and notebooks come back as text. Requests can carry
/// images too (`@image.png`, `mason exec -i FILE`).
public enum Documents {
    public static let imageTypes = ["png": "image/png", "jpg": "image/jpeg", "jpeg": "image/jpeg", "gif": "image/gif", "webp": "image/webp"]
    /// The largest picture sent to a model.
    public static let imageLimit = 10 * 1024 * 1024
    /// The most pictures one request carries.
    public static let imagesPerRequest = 6

    public static func isImage(_ path: String) -> Bool { imageTypes[(path as NSString).pathExtension.lowercased()] != nil }
    public static func isPDF(_ path: String) -> Bool { (path as NSString).pathExtension.lowercased() == "pdf" }
    public static func isNotebook(_ path: String) -> Bool { (path as NSString).pathExtension.lowercased() == "ipynb" }

    public static func dataURL(_ data: Data, path: String) -> String {
        "data:" + (imageTypes[(path as NSString).pathExtension.lowercased()] ?? "image/png") + ";base64," + data.base64EncodedString()
    }

    static func size(_ bytes: Int) -> String { bytes < 1024 * 1024 ? "\(max(1, bytes / 1024)) KB" : String(format: "%.1f MB", Double(bytes) / 1_048_576) }

    /// What read_file says beside an image it attached.
    public static func imageAttached(_ path: String, bytes: Int) -> String { "[\(path): an image, \(size(bytes)). It is attached after these results for you to look at.]" }
    /// What read_file says for an image the model cannot see.
    public static func imageNote(_ path: String, bytes: Int) -> String {
        "[\(path) is an image (\((path as NSString).pathExtension.uppercased()), \(size(bytes))). This model does not declare image input, so it cannot be shown; ask the user what it shows if it matters.]"
    }
    public static func tooLarge(_ path: String, bytes: Int) -> String { "[\(path) is an image of \(size(bytes)), larger than the 10 MB a model is sent.]" }

    /// A PDF's text, page by page: PDFKit on macOS, pdftotext where it is installed; nil when neither can read it.
    public static func pdfText(_ url: URL) -> String? {
        #if canImport(PDFKit)
        if let document = PDFDocument(url: url) {
            var pages: [String] = []
            for index in 0..<document.pageCount {
                let text = document.page(at: index)?.string?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
                pages.append("[Page \(index + 1)]\n" + text)
            }
            return pages.joined(separator: "\n\n")
        }
        #endif
        for tool in ["/opt/homebrew/bin/pdftotext", "/usr/local/bin/pdftotext", "/usr/bin/pdftotext"] where FileManager.default.isExecutableFile(atPath: tool) {
            let process = Process()
            process.executableURL = URL(fileURLWithPath: tool)
            process.arguments = ["-layout", url.path, "-"]
            let output = Pipe()
            process.standardOutput = output
            process.standardError = FileHandle.nullDevice
            guard (try? process.run()) != nil else { continue }
            let data = output.fileHandleForReading.readDataToEndOfFile()
            process.waitUntilExit()
            if process.terminationStatus == 0 {
                return String(decoding: data, as: UTF8.self).components(separatedBy: "\u{0C}").enumerated()
                    .filter { !$0.element.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || $0.offset == 0 }
                    .map { "[Page \($0.offset + 1)]\n" + $0.element.trimmingCharacters(in: .whitespacesAndNewlines) }.joined(separator: "\n\n")
            }
        }
        return nil
    }

    /// A Jupyter notebook as text: each cell with its kind, its source and its text outputs.
    public static func notebookText(_ data: Data) -> String? {
        guard let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any], let cells = object["cells"] as? [[String: Any]] else { return nil }
        func joined(_ value: Any?) -> String { (value as? [String])?.joined() ?? (value as? String) ?? "" }
        var parts: [String] = []
        for (index, cell) in cells.enumerated() {
            let kind = cell["cell_type"] as? String ?? "code"
            var text = "[Cell \(index + 1) · \(kind)]\n" + joined(cell["source"]).trimmingCharacters(in: .newlines)
            for output in cell["outputs"] as? [[String: Any]] ?? [] {
                var shown = joined(output["text"])
                if shown.isEmpty, let data = output["data"] as? [String: Any] {
                    shown = joined(data["text/plain"])
                    if shown.isEmpty, data.keys.contains(where: { $0.hasPrefix("image/") }) { shown = "[an image output]" }
                }
                if shown.isEmpty, let name = output["ename"] as? String { shown = name + ": " + (output["evalue"] as? String ?? "") }
                if !shown.isEmpty { text += "\n[Output]\n" + String(shown.trimmingCharacters(in: .newlines).prefix(4000)) }
            }
            parts.append(text)
        }
        return parts.joined(separator: "\n\n")
    }

    /// The pictures a request names with @path, as project paths, in order.
    public static func mentionedImages(_ request: String, workspace: Workspace) -> [String] {
        var found: [String] = []
        for match in Rx.matches(#"(?:^|\s)@("[^"]+"|\S+)"#, in: request) where match.count > 1 {
            var path = match[1].trimmingCharacters(in: CharacterSet(charactersIn: "\""))
            while let last = path.last, ".,;:!?)".contains(last) { path.removeLast() }
            guard isImage(path), workspace.exists(path), !found.contains(path) else { continue }
            found.append(path)
        }
        return Array(found.prefix(imagesPerRequest))
    }
}
