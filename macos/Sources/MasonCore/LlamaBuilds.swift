import Foundation
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

/// The llama.cpp builds Mason installed earlier (docs/design/review-fixes.md §21). Once a build has served a reply, the
/// ones it replaces go. A newer one stays, and so do the one chosen in settings, the one Mason starts next, one that runs
/// in any Mason, and whatever else lies in that folder. A build that can't go now is left for the next time, without a word.
enum LlamaBuilds {
    private static let going = ".removing-"

    /// `answered` is the llama-server that has just served a reply. `programs` are the paths of everything that runs here;
    /// when they can't be read, nothing goes.
    static func pruneOlder(than answered: String, programs: () -> [String]? = running) {
        let files = FileManager.default, root = LlamaRuntime.managedFolder
        // A link leads to a folder that isn't Mason's own.
        guard isFolder(root.deletingLastPathComponent()), isFolder(root), let home = real(root.path) else { return }
        /// The name of the build folder a program lies in, or nil when it isn't one of Mason's.
        func folder(_ path: String) -> String? {
            guard let place = real(path), place.hasPrefix(home + "/") else { return nil }
            return String(place.dropFirst(home.count + 1).prefix { $0 != "/" })
        }
        guard let newest = folder(answered).flatMap(LlamaRuntime.buildNumber) else { return }
        // Without its settings Mason doesn't know which build was chosen, so nothing goes.
        var chosen: String?
        if files.fileExists(atPath: Preferences.file.path) {
            guard let settings = try? JSONDecoder().decode(Preferences.self, from: Data(contentsOf: Preferences.file)) else { return }
            chosen = settings.llamaServer
        }
        let names = ((try? files.contentsOfDirectory(atPath: root.path)) ?? []).filter { isFolder(root.appendingPathComponent($0)) }
        // Ones that couldn't be removed completely the last time.
        for name in names where name.hasPrefix(".b") && name.contains(going) { try? files.removeItem(at: root.appendingPathComponent(name)) }
        let kept = Set([answered, chosen, LlamaRuntime.find(chosen: chosen)].compactMap { $0.flatMap(folder) })
        let replaced = names.filter { name in LlamaRuntime.buildNumber(name).map { $0 <= newest } == true && !kept.contains(name) }
        guard !replaced.isEmpty, let programs = programs() else { return }
        let inUse = Set(programs.compactMap(folder))
        for name in replaced where !inUse.contains(name) {
            // Moved aside first: a build is there whole or not at all, also when Mason is closed meanwhile. Its new name
            // starts with a dot, so it isn't taken for a build.
            let aside = root.appendingPathComponent("." + name + going + UUID().uuidString.prefix(8).lowercased())
            guard (try? files.moveItem(at: root.appendingPathComponent(name), to: aside)) != nil else { continue }
            try? files.removeItem(at: aside)
        }
    }

    /// The program of every process, as far as the system tells it; nil when it tells nothing.
    static func running() -> [String]? {
        #if canImport(Darwin)
        let now = proc_listallpids(nil, 0)
        guard now > 0 else { return nil }
        // With room for the ones that start meanwhile.
        var pids = [pid_t](repeating: 0, count: Int(now) + 64)
        let count = proc_listallpids(&pids, Int32(pids.count * MemoryLayout<pid_t>.size))
        guard count > 0 else { return nil }
        var path = [CChar](repeating: 0, count: 4 * Int(MAXPATHLEN))
        return pids.prefix(Int(count)).compactMap { proc_pidpath($0, &path, UInt32(path.count)) > 0 ? String(cString: path) : nil }
        #else
        guard let entries = try? FileManager.default.contentsOfDirectory(atPath: "/proc") else { return nil }
        return entries.filter { Int($0) != nil }.compactMap { try? FileManager.default.destinationOfSymbolicLink(atPath: "/proc/\($0)/exe") }
        #endif
    }

    /// A folder itself, not a link to one.
    private static func isFolder(_ url: URL) -> Bool {
        (try? FileManager.default.attributesOfItem(atPath: url.path))?[.type] as? FileAttributeType == .typeDirectory
    }
    /// The path with every link in it followed, as the system names a running program.
    private static func real(_ path: String) -> String? {
        guard let found = realpath(path, nil) else { return nil }
        defer { free(found) }
        return String(cString: found)
    }
}
