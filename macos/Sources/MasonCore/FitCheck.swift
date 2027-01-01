import Foundation

// What a model that isn't here needs, worked out by the engine itself (docs/design/model-pages.md, section 4). It gets
// stand-ins for the files: the header Mason read, in a file as long as the real one that takes no room on the disk.

/// The stand-ins for one build. They are deleted as soon as the engine has answered.
final class FitCheck {
    static let folderName = "fit-check"
    private let folder: URL
    private var parts: [String] = []
    private init(_ folder: URL) { self.folder = folder }
    deinit { close() }

    /// The file to ask the engine about: the first part of a split build.
    var model: String { parts.min() ?? "" }

    private static let lock = NSLock()
    /// Whether the disk of a data folder leaves the empty part of a file out. Asked once while Mason is open.
    private static var sparse: [String: Bool] = [:]

    /// A new, empty place for one build; nil when it can't be made, or when the disk would write the whole length out.
    static func open(_ home: URL) -> FitCheck? {
        let all = home.appendingPathComponent(folderName), files = FileManager.default
        lock.lock(); defer { lock.unlock() }
        if sparse[home.path] == nil {
            // What a Mason that was stopped left behind goes. Another Mason may be asking right now, so only what is older
            // than any question.
            for old in (try? files.contentsOfDirectory(at: all, includingPropertiesForKeys: nil)) ?? [] {
                let at = (try? files.attributesOfItem(atPath: old.path))?[.modificationDate] as? Date ?? .distantPast
                if Date().timeIntervalSince(at) > 3600 { try? files.removeItem(at: old) }
            }
            sparse[home.path] = leavesOut(all)
        }
        guard sparse[home.path] == true else { return nil }
        let mine = all.appendingPathComponent(UUID().uuidString)
        guard (try? files.createDirectory(at: mine, withIntermediateDirectories: true)) != nil else { return nil }
        return FitCheck(mine)
    }

    /// Proves it with a small file: APFS keeps only what was written, an older disk writes zeros over the whole length.
    static func leavesOut(_ folder: URL) -> Bool {
        let length: Int64 = 32 << 20, test = folder.appendingPathComponent(UUID().uuidString)
        guard (try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)) != nil else { return false }
        defer { try? FileManager.default.removeItem(at: test) }
        guard write(test, Data(repeating: 1, count: 4096), length: length), let room = taken(test) else { return false }
        return room < length / 8
    }
    /// What a file takes on the disk.
    static func taken(_ file: URL) -> Int64? {
        var found = stat()
        guard stat(file.path, &found) == 0 else { return nil }
        return Int64(found.st_blocks) * 512
    }
    private static func write(_ file: URL, _ start: Data, length: Int64) -> Bool {
        guard Int64(start.count) <= length, FileManager.default.createFile(atPath: file.path, contents: start), let handle = try? FileHandle(forWritingTo: file) else { return false }
        defer { try? handle.close() }
        return (try? handle.truncate(atOffset: UInt64(length))) != nil && (try? handle.synchronize()) != nil
    }

    /// Makes the stand-in for one file; false when that doesn't work.
    func add(_ file: String, header: Data, length: Int64) -> Bool {
        let place = folder.appendingPathComponent((file as NSString).lastPathComponent)
        guard FitCheck.write(place, header, length: length) else { return false }
        parts.append(place.path)
        return true
    }
    func close() { try? FileManager.default.removeItem(at: folder) }
}

/// What one build of a model weighs, from its own list of tensors. The rest of what a model needs is the same in every
/// build.
struct BuildWeights: Codable, Equatable {
    /// All of it but the layers that guess ahead, as ModelMemoryProfile.weightBytes counts it.
    var weight: Double
    var host: Double
    var tied: Double
    /// The layers that guess tokens ahead.
    var ahead: Double
    var layerBits: Double

    /// nil when the list can't be told apart the way the model's profile is.
    init?(_ tensors: GgufTensors?, of model: ModelMemoryProfile) {
        guard let tensors, !tensors.layers.isEmpty else { return nil }
        let guessing = model.prediction?.layers ?? 0
        guard tensors.predicts == (guessing > 0), guessing == 0 || tensors.layers.count == model.layerBytes.count else { return nil }
        host = tensors.host
        // The processor uses the token table itself for the output.
        tied = MacMemory.read().processor ? 0 : tensors.tied
        ahead = tensors.layers.suffix(guessing).reduce(0, +)
        weight = tensors.host + tied + tensors.rest + tensors.layers.reduce(0, +) - ahead
        layerBits = tensors.layerBits
        if weight <= 0 { return nil }
    }

    /// The profile of a build with its own weights instead of those that follow its size.
    func on(_ profile: ModelMemoryProfile) -> ModelMemoryProfile {
        let part = profile.weightBytes > 0 ? weight / profile.weightBytes : 1
        var other = profile
        other.weightBytes = weight; other.hostBytes = host; other.tiedBytes = tied
        other.layerBytes = profile.layerBytes.map { $0 * part }
        if layerBits > 0 { other.layerBits = layerBits }
        other.prediction?.weightBytes = ahead
        return other
    }
}
