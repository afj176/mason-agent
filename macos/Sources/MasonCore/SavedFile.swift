import Foundation

/// A file Mason keeps in its data folder or in a project's .mason folder (docs/design/review-fixes.md §26). One that can't
/// be read is never written over, because everything in it would be lost. What the user entered stays as it is: a change is
/// refused, and the file is named. What Mason remembers for itself is put aside under another name, and a new file begins.
struct SavedFile<Value> {
    let url: URL
    /// What is in it, in the user's words: "The saved connections". nil for what Mason remembers for itself.
    let what: String?
    /// The file's name alone says nothing to the user, or work waits for it: the whole path is given in any case.
    var showsPath = false
    let decode: (Data) throws -> Value

    /// What the file holds, or nil when there is none or nothing is in it.
    func read() throws -> Value? {
        do { return try bytes().map(decode) } catch {
            guard let what else { throw error }
            throw MasonError(what + " could not be read" + (showsPath ? ". " + repair : ": " + url.lastPathComponent + "."))
        }
    }

    /// Why the file can't be read, for where its content is shown; nil when it can be, or when there is none.
    var problem: String? {
        do { _ = try read(); return nil } catch { return (error as? MasonError)?.description ?? error.localizedDescription }
    }

    /// What the file holds, before a change to it.
    func toChange() throws -> Value? {
        do {
            let data = try bytes()
            do { return try data.map(decode) } catch {
                guard what == nil else { throw error }
                try putAside()
                return nil
            }
        } catch {
            guard let what else { throw error }
            throw MasonError(what + " could not be read, so nothing was changed. " + repair)
        }
    }

    /// Replaces the file. One that can't be read is not replaced, whatever the program has in memory.
    func write(_ data: Data) throws {
        _ = try toChange()
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try data.write(to: url, options: .atomic)
    }

    private var repair: String { "Repair or remove this file first: " + url.path }

    /// The file's bytes, or nil when there is none or nothing is in it, as a power cut can leave it. One that can't be
    /// opened is tried again for a moment.
    private func bytes() throws -> Data? {
        var tries = 0
        while true {
            do {
                let data = try Data(contentsOf: url)
                return data.allSatisfy({ [0, 9, 10, 13, 32].contains($0) }) ? nil : data
            } catch {
                let code = (error as? CocoaError)?.code
                if code == .fileReadNoSuchFile || code == .fileNoSuchFile { return nil }
                guard tries < 5, code != .fileReadNoPermission else { throw error }
                tries += 1
                Thread.sleep(forTimeInterval: 0.04)
            }
        }
    }

    /// NAME.damaged.json, or NAME.damaged-2.json when there is one already.
    private func putAside() throws {
        let folder = url.deletingLastPathComponent(), name = url.deletingPathExtension().lastPathComponent
        var number = 1
        while true {
            let other = folder.appendingPathComponent(name + ".damaged" + (number == 1 ? "" : "-\(number)") + "." + url.pathExtension)
            guard FileManager.default.fileExists(atPath: other.path) else { return try FileManager.default.moveItem(at: url, to: other) }
            number += 1
        }
    }
}

extension SavedFile where Value: Decodable {
    init(_ url: URL, _ what: String? = nil, showsPath: Bool = false, decoder: JSONDecoder = JSONDecoder()) {
        self.init(url: url, what: what, showsPath: showsPath) { try decoder.decode(Value.self, from: $0) }
    }
}

extension SavedFile where Value == [String: Any] {
    /// A file of which Mason knows only some of the settings; the others are kept.
    init(object url: URL, _ what: String? = nil) {
        self.init(url: url, what: what) { data in
            guard let object = try JSONSerialization.jsonObject(with: data) as? [String: Any] else { throw MasonError("It is no JSON object.") }
            return object
        }
    }
}
